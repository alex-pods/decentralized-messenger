using System.Security.Cryptography;
using System.Text;
using Dapper;
using Messenger.Api.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Messenger.Api.Replication;

internal sealed partial class ReplicationNode(
    ReplicationOptions options, SecretCipher cipher, ServerIdentity identity, FileStorage files) : BackgroundService
{
    private const string ProofHeader = "X-Messenger-Snapshot";
    private readonly SemaphoreSlim backupSlot = new(1);
    private sealed record Status(string State, DateTimeOffset? LastSuccessUtc = null,
        DateTimeOffset? LastAttemptUtc = null, string? Error = null, int Files = 0, int Downloaded = 0);
    private volatile Status status = new(options.IsReplica ? "waiting" : options.Role);

    // Reserved namespace: never use a user session to authorize database access.
    internal async Task Handle(HttpContext context, RequestDelegate next)
    {
        if (!context.Request.Path.StartsWithSegments("/replication", out var path))
        {
            await next(context);
            return;
        }
        context.Response.Headers.CacheControl = "no-store";
        if (path == "/admin" || path == "/admin/promote")
        {
            await Admin(context, path == "/admin/promote");
            return;
        }
        if (options.Role is "standalone" or "setup")
        {
            context.Response.StatusCode = 404;
            return;
        }
        if (!CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()),
            Encoding.UTF8.GetBytes("Bearer " + options.Token)))
        {
            context.Response.StatusCode = 401;
            return;
        }
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.StatusCode = 405;
            return;
        }
        if (path == "/status")
        {
            await context.Response.WriteAsJsonAsync(new { role = options.Role, status });
            return;
        }
        if (!options.IsReplica)
        {
            if (path == "/snapshot")
            {
                await SendSnapshot(context);
                return;
            }
            if (path.StartsWithSegments("/files", out var relative))
            {
                await SendMedia(context, relative.Value?.TrimStart('/') ?? "");
                return;
            }
        }
        context.Response.StatusCode = 404;
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = mode, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private async Task SendSnapshot(HttpContext context)
    {
        var ct = context.RequestAborted;
        // The container's /tmp may be smaller than the database. Stage beside it instead.
        var temp = options.Database + ".snapshot-" + Guid.NewGuid().ToString("N");
        await backupSlot.WaitAsync(ct);
        try
        {
            using var source = Open(options.Database, SqliteOpenMode.ReadOnly);
            using var destination = Open(temp, SqliteOpenMode.ReadWriteCreate);
            source.BackupDatabase(destination);
            // A transferred snapshot must never depend on a WAL or shared-memory file.
            if (destination.ExecuteScalar<string>("PRAGMA journal_mode=DELETE") != "delete")
                throw new InvalidDataException("Snapshot is not self-contained");
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
        finally { backupSlot.Release(); }

        try
        {
            await Send(context, temp, "database");
        }
        finally { File.Delete(temp); }
    }

    private async Task SendMedia(HttpContext context, string id)
    {
        using var db = Open(options.Database, SqliteOpenMode.ReadOnly);
        var parts = id.Split('/');
        var encrypted = parts switch
        {
            ["attachments", var key] when long.TryParse(key, out var number) =>
                db.QuerySingleOrDefault<string>("SELECT storage_path FROM attachments WHERE id=@number", new { number }),
            ["avatars", var user] =>
                db.QuerySingleOrDefault<string>("SELECT path FROM avatars WHERE user_id=@user", new { user }),
            _ => null
        };
        if (encrypted == null)
        {
            context.Response.StatusCode = 404;
            return;
        }
        var name = cipher.Open(encrypted);
        var path = MediaPath(name);
        if (!File.Exists(path))
        {
            context.Response.StatusCode = 404;
            return;
        }
        await Send(context, path, name);
    }

    private string MediaPath(string name)
    {
        var parts = name.Split('/');
        if (parts.Length != 2 || parts[0] is not ("attachments" or "avatars") ||
            parts[1].Length is 0 or > 150 || parts[1].StartsWith('.') ||
            parts[1].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new InvalidDataException("Invalid media path");
        var path = files.GetAbsolutePath(name);
        if (new FileInfo(path).LinkTarget != null || new DirectoryInfo(Path.GetDirectoryName(path)!).LinkTarget != null)
            throw new InvalidDataException("Linked media paths are not supported");
        return path;
    }

    // Bind the bytes to this server's identity, storage key and immutable media path.
    private string Proof(string name, string hash) =>
        cipher.Seal($"replication-v1\n{identity.PublicKey}\n{name}\n{hash}");

    private static async Task<string> Hash(Stream stream, CancellationToken ct) =>
        Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));

    private async Task Send(HttpContext context, string path, string name)
    {
        var ct = context.RequestAborted;
        await using var stream = File.OpenRead(path);
        var hash = await Hash(stream, ct);
        stream.Position = 0;
        context.Response.Headers[ProofHeader] = Proof(name, hash);
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = stream.Length;
        await stream.CopyToAsync(context.Response.Body, ct);
    }

    public override void Dispose()
    {
        backupSlot.Dispose();
        changeGate.Dispose();
        base.Dispose();
    }
}
