using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MessengerDesktop;

// Paths identify legacy files during migration. Only their profile-relative names enter SQLite.
internal sealed class AppDatabase(string directory)
{
    internal string DatabasePath => Path.Combine(directory, "app.db");
    internal static AppDatabase ForFile(string path) => new(Path.GetDirectoryName(Path.GetFullPath(path))!);
    private string Slot(string path) => Path.GetRelativePath(directory, path).Replace('\\', '/');

    private T Access<T>(Func<SqliteConnection, LocalHistoryKey, T> action)
    {
        using var gate = LocalEncryptedFile.Lock(DatabasePath);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        LocalHistoryKey key;
        try { key = new LocalHistoryKey(DatabasePath + ".key", "app-db-v1", create: !File.Exists(DatabasePath)); }
        catch (FileNotFoundException ex) { throw new CryptographicException("Ключ базы приложения недоступен.", ex); }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath, Pooling = false
        }.ToString());
        try
        {
            db.Open();
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(DatabasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using var schema = db.CreateCommand();
            schema.CommandText = "CREATE TABLE IF NOT EXISTS records(name TEXT PRIMARY KEY, payload BLOB NOT NULL)";
            schema.ExecuteNonQuery();
            return action(db, key);
        }
        catch (SqliteException ex) { throw new IOException("Не удалось открыть или обновить локальную базу.", ex); }
    }

    internal bool Exists(string path) => File.Exists(path) || (File.Exists(DatabasePath) && Access((db, _) =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM records WHERE name=$name";
        cmd.Parameters.AddWithValue("$name", Slot(path));
        return cmd.ExecuteScalar() != null;
    }));

    internal T ReadJson<T>(string path, JsonSerializerOptions? options = null, Func<T>? legacy = null)
    {
        var bytes = ReadBytes(path, () => JsonSerializer.SerializeToUtf8Bytes(
            legacy == null ? LocalEncryptedFile.ReadJson<T>(path, options, sealLegacy: false) : legacy(), options));
        try { return JsonSerializer.Deserialize<T>(bytes, options) ?? throw new JsonException("Empty record"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal byte[] ReadBytes(string path, Func<byte[]> readLegacy, int maxBytes = int.MaxValue) => Access((db, key) =>
    {
        using var cmd = db.CreateCommand();
        var slot = Slot(path);
        cmd.CommandText = "SELECT length(payload),payload FROM records WHERE name=$name";
        cmd.Parameters.AddWithValue("$name", slot);
        using (var row = cmd.ExecuteReader())
        {
            if (row.Read())
            {
                if (row.GetInt64(0) > (long)maxBytes + LocalHistoryKey.Overhead)
                    throw new InvalidDataException("Сохранённая запись слишком велика.");
                var bytes = key.DecryptBytes(slot, row.GetFieldValue<byte[]>(1));
                if (File.Exists(path)) File.Delete(path); // Retry cleanup after an interrupted migration.
                return bytes;
            }
        }
        var migrated = readLegacy();
        Store(db, null, slot, key.EncryptBytes(slot, migrated));
        File.Delete(path); // The SQLite write has committed.
        return migrated;
    });

    internal void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, options);
        try { Write((path, bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void Write(params (string Path, byte[] Bytes)[] rows) => Access((db, key) =>
    {
        using var tx = db.BeginTransaction();
        foreach (var row in rows)
        {
            var slot = Slot(row.Path);
            Store(db, tx, slot, key.EncryptBytes(slot, row.Bytes));
        }
        tx.Commit();
        foreach (var row in rows)
            if (File.Exists(row.Path)) File.Delete(row.Path);
        return true;
    });

    private static void Store(SqliteConnection db, SqliteTransaction? tx, string slot, byte[] payload)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO records(name,payload) VALUES ($name,$payload)";
        cmd.Parameters.AddWithValue("$name", slot);
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.ExecuteNonQuery();
    }

    internal void PruneWallpapers(string folder, string? currentId, string? savedId) => Access((db, _) =>
    {
        using var cmd = db.CreateCommand();
        var prefix = Slot(folder) + "/";
        cmd.CommandText = """
            DELETE FROM records WHERE substr(name,1,length($prefix))=$prefix
              AND name LIKE '%.png' AND name NOT IN ($current,$saved)
            """;
        cmd.Parameters.AddWithValue("$prefix", prefix);
        cmd.Parameters.AddWithValue("$current", prefix + currentId + ".png");
        cmd.Parameters.AddWithValue("$saved", prefix + savedId + ".png");
        cmd.ExecuteNonQuery();
        return true;
    });
}
