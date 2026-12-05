using System.Security.Cryptography;
using System.Text;

namespace MessengerDesktop;

/// <summary>Файлы личных закрепов старых версий, которые импортируются в локальную историю.</summary>
public static class LocalPinStore
{
    public sealed record Entry(string ChatId, string MessageId, string Text, string? SenderId = null,
        DateTimeOffset? SentAt = null, long? Sequence = null);
    internal static string DirectoryPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "messenger-desktop", "pins");

    internal static string ConvertedDirectoryPath => Path.Combine(DirectoryPath, "migrated-numeric");

    static string FilePath(string server, string userId, string? directory = null)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server.TrimEnd('/') + ":" + userId)));
        return Path.Combine(directory ?? DirectoryPath, key + ".json");
    }

    public static List<Entry> Load(string server, string userId)
    {
        var path = FilePath(server, userId);
        return File.Exists(path)
            ? LocalEncryptedFile.ReadJson<List<Entry>>(path)
            : new();
    }

    internal static List<Entry>? LoadConverted(string server, string userId)
    {
        var path = FilePath(server, userId, ConvertedDirectoryPath);
        return File.Exists(path)
            ? LocalEncryptedFile.ReadJson<List<Entry>>(path)
            : null;
    }

    public static void Save(string server, string userId, List<Entry> entries) =>
        LocalEncryptedFile.WriteJson(FilePath(server, userId), entries);
}
