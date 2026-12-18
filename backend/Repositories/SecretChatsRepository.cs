using System.Data;
using Dapper;
using Messenger.Api.Common.Errors;
using Messenger.Api.Database;
using Messenger.SecretChats;

namespace Messenger.Api.Repositories;

internal sealed partial class SecretChatsRepository(DbConnectionFactory db, TimeProvider clock)
{
    const int DeviceLimit = 12;
    const int RoomLimit = 100;
    const int EnvelopeLimit = 3000;
    const string DeviceFields = "id AS Id, user_id AS UserId, signing_key AS SigningKey, exchange_key AS ExchangeKey";
    const string RoomQuery = """
        SELECT r.id AS Id, r.prekey AS Prekey, r.prekey_signature AS PrekeySignature,
               r.initiator_confirmed AS InitiatorConfirmed, r.recipient_confirmed AS RecipientConfirmed,
               r.suite AS Suite,
               a.id AS InitiatorId, a.user_id AS InitiatorUser, a.signing_key AS InitiatorSigning, a.exchange_key AS InitiatorExchange,
               b.id AS RecipientId, b.user_id AS RecipientUser, b.signing_key AS RecipientSigning, b.exchange_key AS RecipientExchange
        FROM secret_rooms r
        JOIN secret_devices a ON a.id = r.initiator_id
        JOIN secret_devices b ON b.id = r.recipient_id
        WHERE (r.initiator_id = @deviceId OR r.recipient_id = @deviceId)
        """;
    const string EnvelopeFields = """
        sequence AS Sequence, id AS Id, sender_device_id AS SenderDeviceId, kind AS Kind,
        ciphertext AS Ciphertext, sent_at AS SentAt
        """;

    public async Task<string?> AuthKey(string userId, string deviceId)
    {
        using var c = db.Open();
        return await c.QuerySingleOrDefaultAsync<string>(
            "SELECT auth_key FROM secret_devices WHERE id = @deviceId AND user_id = @userId", new { deviceId, userId });
    }

    public async Task Register(string userId, string deviceId, SecretRegistration registration)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var existing = await c.QuerySingleOrDefaultAsync<SecretDevice>(
            $"SELECT {DeviceFields} FROM secret_devices WHERE id = @deviceId", new { deviceId }, tx);
        if (existing != null)
        {
            if (existing.UserId != userId || existing.SigningKey != registration.SigningKey ||
                existing.ExchangeKey != registration.ExchangeKey)
                throw Conflict();
        }
        else
        {
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM secret_devices WHERE user_id = @userId", new { userId }, tx) >= DeviceLimit)
                throw AppException.Conflict("secret_devices_full", "Достигнут лимит установок Desktop.");
            await c.ExecuteAsync("""
                INSERT INTO secret_devices(id, user_id, auth_key, signing_key, exchange_key)
                VALUES(@deviceId, @userId, @AuthKey, @SigningKey, @ExchangeKey)
                """, new { deviceId, userId, registration.AuthKey, registration.SigningKey, registration.ExchangeKey }, tx);
        }
        tx.Commit();
    }

    public async Task<IReadOnlyList<SecretDevice>> Devices(string userId)
    {
        using var c = db.Open();
        return (await c.QueryAsync<SecretDevice>(
            $"SELECT {DeviceFields} FROM secret_devices WHERE user_id = @userId ORDER BY id", new { userId })).ToArray();
    }

    public async Task<IReadOnlyList<SecretRoom>> List(string deviceId)
    {
        using var c = db.Open();
        return (await c.QueryAsync<RoomRow>(RoomQuery + " ORDER BY r.rowid DESC", new { deviceId }))
            .Select(room => room.ToRoom()).ToArray();
    }

    public async Task<SecretRoom> Invite(string userId, string deviceId, SecretInvite request)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var id = request.RecipientDeviceId;
        if (!await c.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM secret_devices WHERE id = @id AND user_id <> @userId)",
            new { id, userId }, tx))
            throw Missing();
        var existing = await Find(c, tx, deviceId, request.ChatId);
        if (existing != null)
        {
            if (existing.Initiator.Id != deviceId || existing.Recipient.Id != id) throw Conflict();
            tx.Commit();
            return existing;
        }
        var count = await c.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM secret_rooms WHERE initiator_id = @deviceId OR recipient_id = @deviceId
            """, new { deviceId }, tx);
        var recipientCount = await c.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM secret_rooms WHERE initiator_id = @id OR recipient_id = @id
            """, new { id }, tx);
        if (count >= RoomLimit || recipientCount >= RoomLimit)
            throw AppException.Conflict("secret_rooms_full", "Достигнут лимит секретных чатов.");
        var inserted = await c.ExecuteAsync("""
            INSERT OR IGNORE INTO secret_rooms (id, initiator_id, recipient_id, suite) VALUES (@chat, @deviceId, @id, @Suite)
            """, new { chat = request.ChatId, deviceId, id, request.Suite }, tx);
        if (inserted == 0) throw Conflict();
        var room = await Find(c, tx, deviceId, request.ChatId) ?? throw Missing();
        tx.Commit();
        return room;
    }

    public async Task<SecretRoom> Accept(string deviceId, SecretAccept request)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var room = await Find(c, tx, deviceId, request.ChatId) ?? throw Missing();
        if (room.Recipient.Id != deviceId) throw Missing();
        if (room.Accepted && (room.Prekey != request.Prekey || room.PrekeySignature != request.Signature)) throw Conflict();
        if (!room.Accepted)
            await c.ExecuteAsync("""
                UPDATE secret_rooms SET prekey = @Prekey, prekey_signature = @Signature WHERE id = @ChatId
                """, request, tx);
        tx.Commit();
        return room with { Prekey = request.Prekey, PrekeySignature = request.Signature };
    }

    public async Task<SecretRoom> Confirm(string deviceId, SecretConfirm request)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var room = await Find(c, tx, deviceId, request.ChatId) ?? throw Missing();
        if (!room.Accepted) throw NotReady();
        var initiator = room.Initiator.Id == deviceId;
        if (initiator)
        {
            if (request.Bootstrap == null || request.Bootstrap.Kind != 0) throw NotReady();
            if (room.InitiatorConfirmed)
            {
                var previous = await c.QuerySingleOrDefaultAsync<string>("""
                    SELECT id FROM secret_envelopes WHERE chat_id = @ChatId ORDER BY sequence LIMIT 1
                    """, request, tx);
                if (previous != request.Bootstrap.Id) throw Conflict();
            }
            await Insert(c, tx, request.ChatId, deviceId, request.Bootstrap);
        }
        else if (request.Bootstrap != null) throw NotReady();
        await c.ExecuteAsync(initiator
            ? "UPDATE secret_rooms SET initiator_confirmed = 1 WHERE id = @ChatId"
            : "UPDATE secret_rooms SET recipient_confirmed = 1 WHERE id = @ChatId", request, tx);
        tx.Commit();
        return initiator ? room with { InitiatorConfirmed = true } : room with { RecipientConfirmed = true };
    }

    public async Task<SecretEnvelope> Post(string deviceId, SecretPost request)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var room = await Find(c, tx, deviceId, request.ChatId) ?? throw Missing();
        if (!room.Active) throw NotReady();
        var result = await Insert(c, tx, request.ChatId, deviceId, request.Packet);
        tx.Commit();
        return result;
    }

    public async Task<IReadOnlyList<SecretEnvelope>> Read(string deviceId, SecretRead request)
    {
        using var c = db.Open();
        var room = await Find(c, null, deviceId, request.ChatId) ?? throw Missing();
        if (!room.Active) throw NotReady();
        await MarkDelivered(c, room.Peer(deviceId).Id, request);
        return (await c.QueryAsync<SecretEnvelope>($"""
            SELECT {EnvelopeFields} FROM secret_envelopes
            WHERE chat_id = @ChatId AND sequence > @After AND ciphertext <> ''
            ORDER BY sequence LIMIT 50
            """, request)).ToArray();
    }

    async Task<SecretEnvelope> Insert(IDbConnection c, IDbTransaction tx, string chatId, string deviceId, SecretPacket packet)
    {
        var prior = await c.QuerySingleOrDefaultAsync<SecretEnvelope>(
            $"SELECT {EnvelopeFields} FROM secret_envelopes WHERE id = @Id AND chat_id = @chatId",
            new { packet.Id, chatId }, tx);
        if (prior != null)
        {
            if (prior.SenderDeviceId != deviceId || prior.Kind != packet.Kind)
                throw Conflict();
            if (prior.Ciphertext == packet.Ciphertext) return prior;
            if (prior.Ciphertext.Length != 0 || !await MatchesDeliveryReceipt(c, tx, prior.Sequence, packet.Ciphertext))
                throw Conflict();
            return prior with { Ciphertext = packet.Ciphertext };
        }
        if (await c.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM secret_envelopes WHERE chat_id = @chatId AND delivered_at IS NULL
            """, new { chatId }, tx) >= EnvelopeLimit)
            throw AppException.Conflict("secret_storage_full", "Очередь доставки заполнена. Собеседник должен открыть этот чат.");
        return await c.QuerySingleAsync<SecretEnvelope>($"""
            INSERT INTO secret_envelopes (id, chat_id, sender_device_id, kind, ciphertext, sent_at)
            VALUES (@Id, @chatId, @deviceId, @Kind, @Ciphertext, @time) RETURNING {EnvelopeFields}
            """, new { packet.Id, chatId, deviceId, packet.Kind, packet.Ciphertext, time = clock.GetUtcNow().ToString("O") }, tx);
    }

    public async Task<string?> Suite(string chatId)
    {
        using var c = db.Open();
        return await c.QuerySingleOrDefaultAsync<string>("SELECT suite FROM secret_rooms WHERE id = @chatId", new { chatId });
    }

    static async Task<SecretRoom?> Find(IDbConnection c, IDbTransaction? tx, string deviceId, string chatId) =>
        (await c.QuerySingleOrDefaultAsync<RoomRow>(
            RoomQuery + " AND r.id = @chatId", new { deviceId, chatId }, tx))?.ToRoom();

    static AppException Missing() => AppException.NotFound("Секретный чат недоступен.");
    static AppException Conflict() => AppException.Conflict("secret_conflict", "Данные запроса не совпали с сохранёнными.");
    static AppException NotReady() => AppException.Conflict("secret_not_ready", "Сначала оба собеседника должны сверить код.");

    sealed class RoomRow
    {
        public string Id { get; set; } = "";
        public string? Prekey { get; set; }
        public string? PrekeySignature { get; set; }
        public bool InitiatorConfirmed { get; set; }
        public bool RecipientConfirmed { get; set; }
        public string InitiatorId { get; set; } = "";
        public string InitiatorUser { get; set; } = "";
        public string InitiatorSigning { get; set; } = "";
        public string InitiatorExchange { get; set; } = "";
        public string RecipientId { get; set; } = "";
        public string RecipientUser { get; set; } = "";
        public string RecipientSigning { get; set; } = "";
        public string RecipientExchange { get; set; } = "";
        public string Suite { get; set; } = "";
        public SecretRoom ToRoom() => new(Id,
            new(InitiatorId, InitiatorUser, InitiatorSigning, InitiatorExchange),
            new(RecipientId, RecipientUser, RecipientSigning, RecipientExchange),
            Prekey, PrekeySignature, InitiatorConfirmed, RecipientConfirmed, Suite);
    }
}
