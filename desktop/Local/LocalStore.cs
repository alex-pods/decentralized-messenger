using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;

namespace MessengerDesktop.Local;

public sealed record LocalStoreKey(string ServerFingerprint, string UserId);

/// <summary>
/// Локальное SQLite-хранилище с шифрованием JSON-полезных нагрузок.
/// Сервер остаётся source of truth; кэш обновляется из успешных ответов API и WebSocket-событий.
/// </summary>
public sealed class LocalStore : IDisposable
{
    private const string SchemaResourceName = "MessengerDesktop.Local.LocalStoreSchema.sql";

    private readonly SqliteConnection _connection;
    private readonly LocalCipher _cipher;

    public LocalStore(LocalStoreKey key) : this(key, Path.GetDirectoryName(DbPath(key))!) { }

    public LocalStore(LocalStoreKey key, string baseDirectory)
    {
        var dbPath = Path.Combine(baseDirectory, $"{Hash(Encoding.UTF8.GetBytes(key.ServerFingerprint + "\0" + key.UserId))}.db");
        Directory.CreateDirectory(baseDirectory);

        _connection = new SqliteConnection($"Data Source={dbPath};Foreign Keys=True");
        _connection.Open();

        _cipher = new LocalCipher(MasterKey(key));
        InitializeSchema();
    }

    public static string DbPath(LocalStoreKey key)
    {
        var scope = Hash(Encoding.UTF8.GetBytes(key.ServerFingerprint + "\0" + key.UserId));
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "messenger-desktop", "stores", $"{scope}.db");
    }

    public static string DirectoryPath(LocalStoreKey key) => Path.GetDirectoryName(DbPath(key))!;

    public static byte[] MasterKey(LocalStoreKey key)
    {
        var input = Encoding.UTF8.GetBytes(key.ServerFingerprint + "\0" + key.UserId + "\0messenger-desktop-local");
        return SHA256.HashData(input);
    }

    public void PutMessages(string chatId, IEnumerable<MessageDto> messages)
    {
        const string sql = @"
            INSERT INTO messages (id, chat_id, sequence, sender_id, reply_to_id, payload)
            VALUES (@id, @chatId, @sequence, @senderId, @replyToId, @payload)
            ON CONFLICT(id) DO UPDATE SET
                chat_id = excluded.chat_id,
                sequence = excluded.sequence,
                sender_id = excluded.sender_id,
                reply_to_id = excluded.reply_to_id,
                payload = excluded.payload";

        foreach (var message in messages)
        {
            _connection.Execute(sql, new
            {
                id = message.Id,
                chatId,
                sequence = message.Sequence,
                senderId = message.SenderId,
                replyToId = message.ReplyToId,
                payload = _cipher.Seal(JsonSerializer.Serialize(message, MessengerClient.Json))
            });
        }
    }

    public List<MessageDto> ReadMessages(string chatId, int limit, long? beforeSequence = null, long? afterSequence = null)
    {
        if (beforeSequence is not null && afterSequence is not null)
            throw new ArgumentException("Only one cursor type is allowed.");

        string sql;
        object parameters;
        var reverse = afterSequence is null;

        if (beforeSequence is { } before)
        {
            sql = @"SELECT payload FROM messages
                     WHERE chat_id = @chatId AND sequence < @before
                     ORDER BY sequence DESC LIMIT @limit";
            parameters = new { chatId, before, limit };
        }
        else if (afterSequence is { } after)
        {
            sql = @"SELECT payload FROM messages
                     WHERE chat_id = @chatId AND sequence > @after
                     ORDER BY sequence ASC LIMIT @limit";
            parameters = new { chatId, after, limit };
        }
        else
        {
            sql = @"SELECT payload FROM messages
                     WHERE chat_id = @chatId
                     ORDER BY sequence DESC LIMIT @limit";
            parameters = new { chatId, limit };
        }

        var rows = _connection.Query<string>(sql, parameters);
        var messages = rows.Select(Decrypt<MessageDto>).ToList();
        if (reverse) messages.Reverse();
        return messages;
    }

    public MessageDto? ReadMessage(string messageId)
    {
        const string sql = "SELECT payload FROM messages WHERE id = @messageId";
        var payload = _connection.QuerySingleOrDefault<string>(sql, new { messageId });
        return payload is null ? null : Decrypt<MessageDto>(payload);
    }

    public void DeleteMessage(string messageId) =>
        _connection.Execute("DELETE FROM messages WHERE id = @messageId", new { messageId });

    public long? MaxSequence(string chatId) =>
        _connection.ExecuteScalar<long?>("SELECT MAX(sequence) FROM messages WHERE chat_id = @chatId", new { chatId });

    public void PutMembers(string chatId, IEnumerable<MemberDto> members)
    {
        const string sql = @"
            INSERT INTO members (chat_id, user_id, payload)
            VALUES (@chatId, @userId, @payload)
            ON CONFLICT(chat_id, user_id) DO UPDATE SET payload = excluded.payload";

        foreach (var member in members)
        {
            _connection.Execute(sql, new
            {
                chatId,
                userId = member.Id,
                payload = _cipher.Seal(JsonSerializer.Serialize(member, MessengerClient.Json))
            });
        }
    }

    public List<MemberDto> ReadMembers(string chatId)
    {
        const string sql = "SELECT payload FROM members WHERE chat_id = @chatId";
        return _connection.Query<string>(sql, new { chatId }).Select(Decrypt<MemberDto>).ToList();
    }

    public void PutPins(string chatId, IEnumerable<PinDto> pins)
    {
        const string sql = @"
            INSERT INTO pins (chat_id, message_id, sequence, payload)
            VALUES (@chatId, @messageId, @sequence, @payload)
            ON CONFLICT(chat_id, message_id) DO UPDATE SET
                sequence = excluded.sequence,
                payload = excluded.payload";

        foreach (var pin in pins)
        {
            _connection.Execute(sql, new
            {
                chatId,
                messageId = pin.MessageId,
                sequence = pin.Message?.Sequence ?? 0,
                payload = _cipher.Seal(JsonSerializer.Serialize(pin, MessengerClient.Json))
            });
        }
    }

    public List<PinDto> ReadPins(string chatId)
    {
        const string sql = "SELECT payload FROM pins WHERE chat_id = @chatId ORDER BY sequence DESC";
        return _connection.Query<string>(sql, new { chatId }).Select(Decrypt<PinDto>).ToList();
    }

    public void PutActivity(string chatId, IEnumerable<GroupActivityItem> events)
    {
        const string sql = @"
            INSERT INTO activity (chat_id, event_id, payload)
            VALUES (@chatId, @eventId, @payload)
            ON CONFLICT(chat_id, event_id) DO UPDATE SET payload = excluded.payload";

        foreach (var e in events)
        {
            _connection.Execute(sql, new
            {
                chatId,
                eventId = e.Id,
                payload = _cipher.Seal(JsonSerializer.Serialize(e, MessengerClient.Json))
            });
        }
    }

    public List<GroupActivityItem> ReadActivity(string chatId, int limit)
    {
        const string sql = @"SELECT payload FROM activity
                              WHERE chat_id = @chatId
                              ORDER BY event_id DESC LIMIT @limit";
        return _connection.Query<string>(sql, new { chatId, limit }).Select(Decrypt<GroupActivityItem>).ToList();
    }

    public void PutAttachmentMetadata(IEnumerable<AttachmentDto> attachments)
    {
        const string sql = @"
            INSERT INTO attachments (id, message_id, payload)
            VALUES (@id, @messageId, @payload)
            ON CONFLICT(id) DO UPDATE SET
                message_id = excluded.message_id,
                payload = excluded.payload";

        foreach (var attachment in attachments)
        {
            _connection.Execute(sql, new
            {
                id = attachment.Id,
                messageId = attachment.MessageId,
                payload = _cipher.Seal(JsonSerializer.Serialize(attachment, MessengerClient.Json))
            });
        }
    }

    public AttachmentDto? ReadAttachmentMetadata(long attachmentId)
    {
        const string sql = "SELECT payload FROM attachments WHERE id = @attachmentId";
        var payload = _connection.QuerySingleOrDefault<string>(sql, new { attachmentId });
        return payload is null ? null : Decrypt<AttachmentDto>(payload);
    }

    public void SetMetadata(string key, string value)
    {
        const string sql = @"
            INSERT INTO metadata (key, value) VALUES (@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        _connection.Execute(sql, new { key, value });
    }

    public string? GetMetadata(string key) =>
        _connection.QuerySingleOrDefault<string>("SELECT value FROM metadata WHERE key = @key", new { key });

    public void Dispose()
    {
        _cipher.Dispose();
        _connection.Dispose();
    }

    private void InitializeSchema()
    {
        var sql = LoadSchema();
        _connection.Execute(sql);
    }

    private string LoadSchema()
    {
        var assembly = typeof(LocalStore).Assembly;
        using var stream = assembly.GetManifestResourceStream(SchemaResourceName)
            ?? throw new InvalidOperationException($"Schema resource {SchemaResourceName} not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private T Decrypt<T>(string payload) where T : notnull
    {
        var json = _cipher.Open(payload);
        return JsonSerializer.Deserialize<T>(json, MessengerClient.Json)
            ?? throw new InvalidOperationException($"Failed to deserialize {typeof(T).Name}.");
    }

    private static string Hash(byte[] input) =>
        Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
}
