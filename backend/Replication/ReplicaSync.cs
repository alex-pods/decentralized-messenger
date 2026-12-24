using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Messenger.Api.Replication;

internal sealed partial class ReplicationNode
{
    private sealed record Media(string Id, string Name, long? Size);
    private sealed record Snapshot(Guid Generation, DateTimeOffset CompletedUtc,
        string DatabaseProof, Dictionary<string, string> MediaProofs);

    private string Manifest => Path.Combine(options.DirectoryPath, "current.json");
    private string SnapshotPath(Guid generation) => Path.Combine(options.DirectoryPath, generation.ToString("N") + ".db");

    private Snapshot? ReadCurrent() => File.Exists(Manifest)
        ? JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(Manifest)) ?? throw new InvalidDataException()
        : null;

    private void RequireUnusedDatabase(bool recoveringPromotion = false)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            if (!(recoveringPromotion && suffix == "") && File.Exists(options.Database + suffix))
                throw new InvalidOperationException("A replica requires a fresh state directory. Refusing to replace an existing database.");
    }

    internal async Task PreparePrimary()
    {
        if (!options.Promote) return;
        if (!Directory.Exists(options.DirectoryPath))
        {
            if (File.Exists(options.Database)) return; // Restart of an already promoted primary.
            throw new InvalidOperationException("Nothing to promote");
        }
        var (snapshot, database, recovering) = await CheckPromotion();
        if (!recovering) File.Move(database, options.Database);
        Directory.Move(options.DirectoryPath, options.DirectoryPath + ".promoted-" + snapshot.Generation.ToString("N"));
        Console.WriteLine($"Promoted snapshot completed at {snapshot.CompletedUtc:O}");
    }

    private async Task<(Snapshot, string, bool)> CheckPromotion()
    {
        var snapshot = ReadCurrent() ?? throw new InvalidOperationException("No completed snapshot to promote");
        var database = SnapshotPath(snapshot.Generation);
        // A process may have stopped between the two renames below.
        var recovering = !File.Exists(database) && File.Exists(options.Database);
        RequireUnusedDatabase(recovering);
        if (recovering) database = options.Database;
        if (!await Matches(database, "database", snapshot.DatabaseProof, default))
            throw new InvalidDataException("The snapshot or server keys have changed");
        foreach (var media in Inspect(database))
        {
            if (!snapshot.MediaProofs.TryGetValue(media.Name, out var proof) ||
                !await Matches(MediaPath(media.Name), media.Name, proof, default))
                throw new InvalidDataException("Incomplete replica media");
        }
        return (snapshot, database, recovering);
    }

    internal void CheckEmptyState()
    {
        RequireUnusedDatabase();
        if (!Directory.Exists(options.DirectoryPath))
        {
            foreach (var folder in new[] { "attachments", "avatars" })
            {
                var path = files.GetAbsolutePath(folder);
                if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
                    throw new InvalidOperationException("Use a separate, empty media directory for a new replica.");
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        CheckEmptyState();
        Directory.CreateDirectory(options.DirectoryPath);
        var current = ReadCurrent();
        foreach (var path in Directory.EnumerateFiles(options.DirectoryPath, "*.db"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) && id != current?.Generation)
                File.Delete(path);
        status = new Status("waiting", current?.CompletedUtc, Files: current?.MediaProofs.Count ?? 0);
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = options.Source, Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        while (!stoppingToken.IsCancellationRequested)
        {
            await changeGate.WaitAsync(stoppingToken);
            try
            {
                if (RestartRequested) return;
                status = status with { State = "syncing", LastAttemptUtc = DateTimeOffset.UtcNow };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(15));
                await Sync(client, timeout.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                var error = ex is HttpRequestException { StatusCode: { } code } ? $"HTTP {(int)code}" :
                    ex is CryptographicException ? "Key, identity or checksum mismatch" : ex.GetType().Name;
                status = status with { State = "retrying", Error = error };
                Console.Error.WriteLine($"Replication failed ({error}). Retrying in {options.Interval}s.");
            }
            finally { changeGate.Release(); }
            await Task.Delay(TimeSpan.FromSeconds(options.Interval), stoppingToken);
        }
    }

    private async Task Sync(HttpClient client, CancellationToken ct)
    {
        var previous = ReadCurrent();
        var generation = Guid.NewGuid();
        var database = SnapshotPath(generation);
        var pending = Manifest + ".tmp";
        var published = false;
        var additions = new List<string>();
        try
        {
            var dbProof = await Download(client, "snapshot", database, "database", null, ct);
            var proofs = new Dictionary<string, string>(StringComparer.Ordinal);
            var downloaded = 0;
            foreach (var item in Inspect(database))
            {
                ct.ThrowIfCancellationRequested();
                var path = MediaPath(item.Name);
                if (previous != null && previous.MediaProofs.TryGetValue(item.Name, out var oldProof)
                    && await Matches(path, item.Name, oldProof, ct))
                {
                    proofs.Add(item.Name, oldProof);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + ".incoming";
                try
                {
                    File.Delete(temp); // Recover a transfer interrupted by a hard stop.
                    var proof = await Download(client, "files/" + item.Id, temp, item.Name, item.Size, ct);
                    if (previous == null || !previous.MediaProofs.ContainsKey(item.Name)) additions.Add(path);
                    File.Move(temp, path, overwrite: true);
                    proofs.Add(item.Name, proof);
                    downloaded++;
                }
                finally { File.Delete(temp); }
            }
            var snapshot = new Snapshot(generation, DateTimeOffset.UtcNow, dbProof, proofs);
            await using (var stream = File.Create(pending))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, cancellationToken: ct);
                stream.Flush(flushToDisk: true);
            }
            // Only this atomic rename makes the new generation eligible for promotion.
            File.Move(pending, Manifest, overwrite: true);
            published = true;
            status = new Status("ready", snapshot.CompletedUtc, status.LastAttemptUtc, null, proofs.Count, downloaded);
            if (previous != null)
            {
                File.Delete(SnapshotPath(previous.Generation));
                foreach (var obsolete in previous.MediaProofs.Keys.Except(proofs.Keys))
                    File.Delete(MediaPath(obsolete));
            }
        }
        finally
        {
            if (!published)
            {
                File.Delete(database);
                foreach (var addition in additions) File.Delete(addition);
            }
            File.Delete(pending);
        }
    }

    private List<Media> Inspect(string database)
    {
        using var db = Open(database, SqliteOpenMode.ReadOnly);
        if (db.ExecuteScalar<string>("PRAGMA quick_check") != "ok" || db.Query("PRAGMA foreign_key_check").Any())
            throw new InvalidDataException("Invalid database snapshot");
        var schema = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Database", "Migrations"), "*.sql")
            .Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        if (!schema.SetEquals(db.Query<string>("SELECT id FROM schema_migrations")))
            throw new InvalidDataException("Replication requires matching server versions");
        var result = new List<Media>();
        foreach (var row in db.Query("SELECT id,storage_path,size_bytes FROM attachments"))
            result.Add(new Media($"attachments/{row.id}", cipher.Open((string)row.storage_path), (long)row.size_bytes));
        foreach (var row in db.Query("SELECT user_id,path FROM avatars"))
            result.Add(new Media($"avatars/{row.user_id}", cipher.Open((string)row.path), null));
        return result;
    }

    private async Task<bool> Matches(string path, string name, string expected, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        await using var input = File.OpenRead(path);
        return expected == Proof(name, await Hash(input, ct));
    }

    private async Task<string> Download(HttpClient client, string route, string path, string name, long? size,
        CancellationToken ct)
    {
        using var response = await client.GetAsync(route, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (!response.Headers.TryGetValues(ProofHeader, out var headers))
            throw new InvalidDataException("Missing replication proof");
        var expected = headers.Single();
        var length = response.Content.Headers.ContentLength;
        if (length == null || (size != null && size != length) || (name != "database" && length > 10 * 1024 * 1024))
            throw new InvalidDataException("Invalid replication payload size");
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous);
        await response.Content.CopyToAsync(output, ct);
        output.Flush(flushToDisk: true);
        output.Position = 0;
        if (output.Length != length || Proof(name, await Hash(output, ct)) != expected)
            throw new CryptographicException("Replication verification failed");
        return expected;
    }
}
