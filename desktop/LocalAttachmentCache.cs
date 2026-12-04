using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace MessengerDesktop;

internal sealed record CachedAttachment(string? ETag, byte[] Bytes);

internal sealed class LocalAttachmentCache(string directory, LocalHistoryKey key,
    long capacity = 100L * 1024 * 1024, int maxEntries = 256)
{
    internal const int MaxFileBytes = 10 * 1024 * 1024;
    private const int CipherOverhead = 28;
    private string DatabasePath => Path.Combine(directory, "attachments.db");
    internal bool Exists => File.Exists(DatabasePath);

    internal CachedAttachment? Read(string chatId, string messageId, long id)
    {
        if (!File.Exists(DatabasePath)) return null;
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var select = Command(db, tx, """
            SELECT etag, payload FROM files WHERE chat_id=$chat AND message_id=$message AND id=$id
              AND length(payload) <= $max
            """, ("$chat", chatId), ("$message", messageId), ("$id", id), ("$max", MaxFileBytes + CipherOverhead));
        using var reader = select.ExecuteReader();
        if (!reader.Read()) return null;

        var etag = reader.IsDBNull(0) ? null : reader.GetString(0);
        var encrypted = reader.GetFieldValue<byte[]>(1);
        reader.Close();

        byte[] bytes;
        try { bytes = key.DecryptBytes(Slot(chatId, messageId, id, etag), encrypted); }
        catch (CryptographicException)
        {
            Delete(db, tx, chatId, messageId, id);
            tx.Commit();
            return null;
        }

        Execute(db, tx, """
            UPDATE files SET used_at=(SELECT COALESCE(max(used_at),0)+1 FROM files)
            WHERE chat_id=$chat AND message_id=$message AND id=$id
            """, ("$chat", chatId), ("$message", messageId), ("$id", id));
        tx.Commit();
        return new CachedAttachment(etag, bytes);
    }

    internal void Write(string chatId, string messageId, long id, CachedAttachment attachment)
    {
        if (attachment.Bytes.Length is 0 or > MaxFileBytes || attachment.Bytes.LongLength + CipherOverhead > capacity)
            return;
        var payload = key.EncryptBytes(Slot(chatId, messageId, id, attachment.ETag), attachment.Bytes);
        using var db = Open();
        using var tx = db.BeginTransaction();
        Execute(db, tx, """
            INSERT INTO files(chat_id, message_id, id, etag, payload, used_at)
            VALUES ($chat, $message, $id, $etag, $data, (SELECT COALESCE(max(used_at),0)+1 FROM files))
            ON CONFLICT(chat_id, message_id, id) DO UPDATE SET
                etag=excluded.etag, payload=excluded.payload, used_at=excluded.used_at
            """, ("$chat", chatId), ("$message", messageId), ("$id", id),
            ("$etag", (object?)attachment.ETag ?? DBNull.Value), ("$data", payload));
        Execute(db, tx, """
            DELETE FROM files WHERE rowid IN (
                SELECT rowid FROM (
                    SELECT rowid, sum(length(payload)) OVER recent AS bytes, row_number() OVER recent AS position
                    FROM files WINDOW recent AS (ORDER BY used_at DESC, rowid DESC)
                ) WHERE bytes > $capacity OR position > $entries
            )
            """, ("$capacity", capacity), ("$entries", maxEntries));
        tx.Commit();
    }

    internal void Remove(string chatId, string messageId, long id)
    {
        if (!File.Exists(DatabasePath)) return;
        using var db = Open();
        Delete(db, null, chatId, messageId, id);
    }

    internal void RemoveMessages(string chatId, IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0 || !File.Exists(DatabasePath)) return;
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var id in ids)
            Execute(db, tx, "DELETE FROM files WHERE chat_id=$chat AND message_id=$message", ("$chat", chatId), ("$message", id));
        tx.Commit();
    }

    internal void RemoveChat(string chatId)
    {
        if (!File.Exists(DatabasePath)) return;
        using var db = Open();
        Execute(db, null, "DELETE FROM files WHERE chat_id=$chat", ("$chat", chatId));
    }

    internal void KeepChats(HashSet<string> allowed)
    {
        if (!File.Exists(DatabasePath)) return;
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = Command(db, tx, "SELECT DISTINCT chat_id FROM files");
        using var reader = command.ExecuteReader();
        var removed = new List<string>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            if (!allowed.Contains(id)) removed.Add(id);
        }
        reader.Close();
        foreach (var id in removed) Execute(db, tx, "DELETE FROM files WHERE chat_id=$chat", ("$chat", id));
        tx.Commit();
    }

    private SqliteConnection Open()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath, DefaultTimeout = 1, Pooling = false
        }.ToString());
        try
        {
            db.Open();
            Execute(db, null, """
                PRAGMA auto_vacuum = FULL;
                CREATE TABLE IF NOT EXISTS files (
                    chat_id TEXT NOT NULL, message_id TEXT NOT NULL, id INTEGER NOT NULL,
                    etag TEXT, payload BLOB NOT NULL, used_at INTEGER NOT NULL,
                    PRIMARY KEY (chat_id, message_id, id)
                )
                """);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static string Slot(string chatId, string messageId, long id, string? etag) =>
        FormattableString.Invariant($"attachment:{chatId}:{messageId}:{id}:{etag}");

    private static void Delete(SqliteConnection db, SqliteTransaction? tx, string chatId, string messageId, long id) =>
        Execute(db, tx, "DELETE FROM files WHERE chat_id=$chat AND message_id=$message AND id=$id",
            ("$chat", chatId), ("$message", messageId), ("$id", id));

    private static void Execute(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var command = Command(db, tx, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
