using System.Text.Json;

namespace Messenger.Api.Replication;

internal sealed record NodeSettings(string Role, string? Source, int Interval, bool Promote);

internal sealed class ReplicationOptions
{
    internal required string Role { get; init; }
    internal required string Database { get; init; }
    internal required string Token { get; init; }
    internal Uri? Source { get; init; }
    internal int Interval { get; init; }
    internal bool Promote { get; init; }
    internal string? AdminToken { get; init; }
    internal bool Enabled => Role != "standalone" || AdminToken != null;
    internal bool IsSetup => Role == "setup";
    internal string SettingsFile => Database + ".replication.json";
    internal bool IsReplica => Role == "replica";
    internal string DirectoryPath => Database + ".replica";

    internal static ReplicationOptions Read(IConfiguration config, string database, string identityPath)
    {
        database = Path.GetFullPath(database);
        var settingsFile = database + ".replication.json";
        var saved = File.Exists(settingsFile) ? JsonSerializer.Deserialize<NodeSettings>(File.ReadAllBytes(settingsFile))
            ?? throw new InvalidDataException("Invalid replication settings") : null;
        var role = saved?.Role ?? (config["MESSENGER_REPLICATION_ROLE"] ?? "standalone").ToLowerInvariant();
        if (role is not ("primary" or "replica" or "standalone" or "setup"))
            throw new InvalidOperationException("Invalid MESSENGER_REPLICATION_ROLE");
        var token = config["MESSENGER_REPLICATION_TOKEN"] ?? "";
        var admin = config["MESSENGER_REPLICATION_ADMIN_TOKEN"];
        if (string.IsNullOrEmpty(admin)) admin = null;
        if (admin != null && (admin == token || admin.Length < 32 || admin.Any(c => c < 33 || c > 126)))
            throw new InvalidOperationException("Use a separate random MESSENGER_REPLICATION_ADMIN_TOKEN (32+ ASCII characters)");
        if (role == "setup" && admin == null)
            throw new InvalidOperationException("Setup requires an administration token");
        if ((role != "standalone" || admin != null) && (token.Length < 32 || token.Any(c => c < 33 || c > 126)))
            throw new InvalidOperationException("Set a random MESSENGER_REPLICATION_TOKEN (32+ printable ASCII characters)");
        var promote = saved?.Promote ?? string.Equals(config["MESSENGER_REPLICATION_PROMOTE"], "true", StringComparison.OrdinalIgnoreCase);
        if (promote && role != "primary")
            throw new InvalidOperationException("Promotion requires the primary role");
        var pending = Directory.Exists(database + ".replica");
        if (pending && role != "replica" && !promote)
            throw new InvalidOperationException("Standby state found. Explicit promotion required.");
        if ((role != "standalone" || admin != null) && (role is "setup" or "replica" || pending || promote || File.Exists(database)))
        {
            if (!File.Exists(identityPath) ||
                (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MESSENGER_KEY")) &&
                 !File.Exists(Path.Combine(AppContext.BaseDirectory, "app.key"))))
                throw new InvalidOperationException("Provision the original application and server identity keys first");
        }
        Uri? source = null;
        var interval = 30;
        if (role == "replica")
        {
            source = ParseSource(saved?.Source ?? config["MESSENGER_REPLICATION_SOURCE"]);
            if (!int.TryParse(saved?.Interval.ToString() ?? config["MESSENGER_REPLICATION_INTERVAL"] ?? "30", out interval) || interval is < 1 or > 86400)
                throw new InvalidOperationException("Replication interval must be 1..86400 seconds");
        }
        return new ReplicationOptions { Role = role, Database = database, Token = token,
            Source = source, Interval = interval, Promote = promote, AdminToken = admin };
    }

    internal static Uri ParseSource(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var source)
            || (source.Scheme != "https" && !(source.Scheme == "http" && source.IsLoopback))
            || source.Query.Length != 0 || source.Fragment.Length != 0 || source.UserInfo.Length != 0)
            throw new InvalidOperationException("Set an HTTPS replication source (HTTP only on loopback)");
        return new Uri(source.AbsoluteUri.TrimEnd('/') + "/replication/");
    }

    internal FileStream? LockState()
    {
        if (!Enabled) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(Database)!);
        return new FileStream(Database + ".node.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
}
