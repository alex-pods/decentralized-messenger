using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Messenger.Identifiers;
using Messenger.SecretChats;

namespace MessengerDesktop.SecretChats;

internal sealed class SecretChatClient : IDisposable
{
    const int TextLimit = 2000;
    readonly MessengerClient _api;
    readonly string _user;
    readonly string _server;
    readonly SecretCrypto _crypto;
    readonly SecretVault _vault;
    readonly ECDsa _auth;
    readonly SemaphoreSlim _gate = new(1);
    readonly object _shutdownLock = new();
    Task? _shutdown;
    volatile bool _closed;

    internal string DeviceId { get; }
    internal string DeviceLabel => "Desktop " + DeviceId[..6].ToUpperInvariant();
    internal IReadOnlyList<SecretRoom> Rooms { get; private set; } = [];
    internal SecretLocalRoom? Cached(string chatId) => _vault.State.Rooms.GetValueOrDefault(chatId);
    internal bool IsOwner(SecretRoom room) => room.Initiator.Id == DeviceId;
    internal bool HasVerified(SecretRoom room) => Cached(room.Id)?.VerifiedCode == Code(room);
    internal string Code(SecretRoom room) => SecretChatWire.VerificationCode(_server, room);

    SecretChatClient(MessengerClient api, string user, string server, SecretCrypto crypto, string path)
    {
        (_api, _user, _server, _crypto) = (api, user, server, crypto);
        _vault = new(path, server, user, crypto);
        _auth = ECDsa.Create();
        try
        {
            var secret = Convert.FromBase64String(_vault.State.AuthPrivateKey);
            try { _auth.ImportPkcs8PrivateKey(secret, out _); }
            finally { CryptographicOperations.ZeroMemory(secret); }
            var pub = _auth.ExportSubjectPublicKeyInfo();
            if (Convert.ToBase64String(pub) != _vault.State.AuthPublicKey)
                throw new CryptographicException("Ключ установки повреждён.");
            DeviceId = SecretChatWire.DeviceId(pub);
        }
        catch
        {
            _auth.Dispose();
            _vault.Dispose();
            throw;
        }
    }

    internal static async Task<SecretChatClient?> Connect(MessengerClient api, string user, string? path, CancellationToken ct)
    {
        if (SecretCrypto.Available is not { } crypto) return null;
        var caps = await api.Send<JsonElement>(HttpMethod.Get, "capabilities", null, ct);
        if (caps.ValueKind != JsonValueKind.Object || !caps.TryGetProperty("secret_chat", out var version) ||
            !version.TryGetInt32(out var value) || value != SecretChatWire.Version) return null;
        if (api.ServerFingerprint is not { } fingerprint)
            throw new CryptographicException("Сначала подтвердите ключ сервера.");
        var client = new SecretChatClient(api, user, fingerprint, crypto, path ?? SecretVault.DirectoryPath);
        try
        {
            var state = client._vault.State;
            await client.Request<object>("register", new SecretRegistration(state.AuthPublicKey, state.SigningKey, state.ExchangeKey), ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal Task<SecretDevice[]> Devices(string otherUser, CancellationToken ct) =>
        Locked(async () =>
        {
            var devices = await Request<SecretDevice[]>("devices", new SecretDirectory(otherUser), ct) ?? [];
            if (devices.Any(device => !ValidDevice(device) || device.UserId != otherUser))
                throw NewKeys();
            return devices;
        }, ct);

    internal Task<IReadOnlyList<SecretRoom>> List(CancellationToken ct) => Locked(async () =>
    {
        var rooms = await Request<SecretRoom[]>("list", new { }, ct) ?? [];
        var local = new Dictionary<string, SecretLocalRoom>(_vault.State.Rooms);
        var changed = false;
        foreach (var room in rooms)
        {
            CheckRoom(room, local.GetValueOrDefault(room.Id)?.Remote);
            if (local.TryGetValue(room.Id, out var saved) && saved.Remote == room) continue;
            local[room.Id] = saved == null ? new(room) : saved with { Remote = room };
            changed = true;
        }
        if (changed) _vault.Save(_vault.State with { Rooms = local });
        return Rooms = rooms;
    }, ct);

    internal Task<SecretRoom> Invite(SecretDevice peer, CancellationToken ct) => Locked(async () =>
    {
        var old = Rooms.FirstOrDefault(room => room.Peer(DeviceId) == peer);
        if (old != null) return old;
        var drafts = new Dictionary<string, SecretInvite>(_vault.State.Invitations);
        if (!drafts.TryGetValue(peer.Id, out var request))
        {
            request = new(EntityIds.NewChat(), peer.Id, SecretChatWire.Pq1Suite);
            drafts.Add(peer.Id, request);
            _vault.Save(_vault.State with { Invitations = drafts });
        }
        var room = await Required<SecretRoom>("invite", request, ct);
        if (room.Id != request.ChatId || room.Initiator.Id != DeviceId || room.Recipient != peer || room.Suite != request.Suite)
            throw new CryptographicException("Устройство собеседника изменилось.");
        var saved = SaveRemote(room);
        var withoutDraft = new Dictionary<string, SecretInvite>(_vault.State.Invitations);
        if (withoutDraft.Remove(peer.Id)) _vault.Save(_vault.State with { Invitations = withoutDraft });
        return saved.Remote;
    }, ct);

    internal Task<SecretRoom> Accept(string chatId, CancellationToken ct) => Locked(async () =>
    {
        var local = RequireRoom(chatId);
        if (local.Remote.Recipient.Id != DeviceId) throw Missing();
        if (local.Remote.Accepted) return local.Remote;
        if (local.Acceptance is not { } acceptance)
        {
            if (_vault.State.Rooms.Values.Count(room => room.Acceptance != null && room.Session == null) >= 30)
                throw new InvalidOperationException("Слишком много приглашений ожидают завершения.");
            if (local.Remote.Suite == SecretChatWire.Pq1Suite)
            {
                var created = _crypto.Call<CryptoPqPrekey>(new
                {
                    op = "pq_prekey", account = _vault.State.Account, context = SecretChatWire.PqContext(_server, local.Remote)
                });
                acceptance = new(chatId, created.PqKey, created.Signature);
                Save(local with { Acceptance = acceptance, KemSecret = created.Secret }, created.Account);
            }
            else
            {
                var created = _crypto.Call<CryptoPrekey>(new
                {
                    op = "prekey", account = _vault.State.Account, context = SecretChatWire.PrekeyContext(_server, local.Remote)
                });
                acceptance = new(chatId, created.Prekey, created.Signature);
                Save(local with { Acceptance = acceptance }, created.Account);
            }
        }
        var result = await Required<SecretRoom>("accept", acceptance, ct);
        if (result.Id != chatId || result.Prekey != acceptance.Prekey || result.PrekeySignature != acceptance.Signature)
            throw new CryptographicException("Сервер вернул другой ключ приглашения.");
        return SaveRemote(result).Remote;
    }, ct);

    internal Task<SecretRoom> Verify(string chatId, CancellationToken ct) => Locked(async () =>
    {
        var local = RequireRoom(chatId);
        var room = local.Remote;
        if (!room.Accepted) throw new InvalidOperationException("Сначала собеседник должен принять приглашение.");
        VerifyPrekey(room);
        var code = Code(room);
        if (local.VerifiedCode != null && local.VerifiedCode != code) throw NewKeys();
        if (IsOwner(room) && local.Bootstrap == null)
        {
            var messageId = EntityIds.NewMessage(room.Id);
            var payload = new SecretContent(room.Id, messageId, DeviceId, room.Recipient.Id, null);
            if (room.Suite == SecretChatWire.Pq1Suite)
            {
                var sealedMessage = _crypto.Call<CryptoPqMessage>(new
                {
                    op = "pq_start", context = SecretChatWire.PqContext(_server, room),
                    peer_key = room.Prekey, plaintext = Encode(payload)
                });
                local = local with { Session = sealedMessage.Session, Bootstrap = new(messageId, 0, sealedMessage.Data) };
            }
            else
            {
                var sealedMessage = _crypto.Call<CryptoMessage>(new
                {
                    op = "start", account = _vault.State.Account, peer = room.Recipient.ExchangeKey,
                    prekey = room.Prekey, plaintext = Encode(payload)
                });
                local = local with { Session = sealedMessage.Session, Bootstrap = Packet(messageId, sealedMessage) };
            }
        }
        local = local with { VerifiedCode = code };
        Save(local);
        var updated = await Required<SecretRoom>("confirm", new SecretConfirm(room.Id, local.Bootstrap), ct);
        if (updated.Id != room.Id) throw NewKeys();
        return SaveRemote(updated).Remote;
    }, ct);

    internal bool CanSend(SecretRoom room) => room.Active && HasVerified(room) &&
        Cached(room.Id) is { Session: not null, Pending: null };

    internal Task Queue(string chatId, string text, CancellationToken ct) => Locked(() =>
    {
        var local = RequireRoom(chatId);
        var room = local.Remote;
        if (!CanSend(room)) throw new InvalidOperationException("Секретный чат ещё не готов к отправке.");
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > TextLimit)
            throw new InvalidOperationException("Сообщение должно содержать от 1 до 2000 байт текста.");
        var messageId = EntityIds.NewMessage(room.Id);
        var payload = new SecretContent(room.Id, messageId, DeviceId, room.Peer(DeviceId).Id, text);
        if (room.Suite == SecretChatWire.Pq1Suite)
        {
            var encrypted = _crypto.Call<CryptoPqMessage>(new { op = "pq_encrypt", session = local.Session, plaintext = Encode(payload) });
            Save(local with { Session = encrypted.Session, Pending = new(new(messageId, 1, encrypted.Data), text) });
        }
        else
        {
            var encrypted = _crypto.Call<CryptoMessage>(new { op = "encrypt", session = local.Session, plaintext = Encode(payload) });
            Save(local with { Session = encrypted.Session, Pending = new(Packet(messageId, encrypted), text) });
        }
        return Task.FromResult(true);
    }, ct);

    internal Task<SecretLocalRoom> Sync(string chatId, CancellationToken ct) => Locked(async () =>
    {
        var local = RequireRoom(chatId);
        if (!local.Remote.Active || local.VerifiedCode == null) return local;
        if (!HasVerified(local.Remote)) throw NewKeys();
        ApiException? queueFull = null;
        if (local.Pending is { } pending)
        {
            try
            {
                var result = await Required<SecretEnvelope>("send", new SecretPost(chatId, pending.Packet), ct);
                if (result.Id != pending.Packet.Id || result.SenderDeviceId != DeviceId ||
                    result.Kind != pending.Packet.Kind || result.Ciphertext != pending.Packet.Ciphertext || result.Sequence <= 0)
                    throw new CryptographicException("Квитанция не совпадает с отправленным сообщением.");
                local = AddLine(local with { Pending = null }, new(result.Id, result.Sequence, pending.Text, true, result.SentAt));
                Save(local);
            }
            catch (ApiException ex) when (ex.Code == "secret_storage_full")
            {
                queueFull = ex;
            }
        }

        var peer = local.Remote.Peer(DeviceId);
        for (var page = 0; page < 8; page++)
        {
            var rows = await Request<SecretEnvelope[]>("read", new SecretRead(chatId, local.After), ct) ?? [];
            var account = _vault.State.Account;
            foreach (var row in rows)
            {
                if (row.Sequence <= local.After) continue;
                local = local with { After = row.Sequence };
                if (row.SenderDeviceId == DeviceId) continue;
                try
                {
                    if (row.SenderDeviceId != peer.Id || !EntityIds.IsMessageInChat(row.Id, chatId) ||
                        row.Kind is not (0 or 1) || row.Ciphertext is not { Length: > 0 and <= SecretChatWire.CiphertextLimit })
                        throw new CryptographicException("Некорректный конверт.");
                    var bootstrap = local.Session == null && !IsOwner(local.Remote);
                    string plaintext, nextSession, nextAccount = account;
                    if (local.Remote.Suite == SecretChatWire.Pq1Suite)
                    {
                        var opened = _crypto.Call<CryptoPqReceived>(new
                        {
                            op = "pq_open", context = SecretChatWire.PqContext(_server, local.Remote),
                            secret = local.Session == null ? local.KemSecret : null,
                            session = local.Session, kind = (int)row.Kind, data = row.Ciphertext
                        });
                        (plaintext, nextSession) = (opened.Plaintext, opened.Session);
                    }
                    else
                    {
                        var opened = _crypto.Call<CryptoReceived>(new
                        {
                            op = "open", account, session = local.Session,
                            peer = peer.ExchangeKey, prekey = local.Remote.Prekey,
                            kind = row.Kind, data = row.Ciphertext
                        });
                        (plaintext, nextSession, nextAccount) = (opened.Plaintext, opened.Session, opened.Account);
                    }
                    var payload = JsonSerializer.Deserialize<SecretContent>(plaintext, SecretChatWire.Json);
                    if (payload == null || payload.ChatId != chatId || payload.Id != row.Id || payload.From != peer.Id ||
                        payload.To != DeviceId || (payload.Text == null) != bootstrap ||
                        (payload.Text != null && (string.IsNullOrWhiteSpace(payload.Text) ||
                            Encoding.UTF8.GetByteCount(payload.Text) > TextLimit)))
                        throw new CryptographicException("Конверт не соответствует переписке.");
                    local = local with
                    {
                        Session = nextSession,
                        KemSecret = local.Session == null ? null : local.KemSecret
                    };
                    account = nextAccount;
                    if (payload.Text is { } text)
                        local = AddLine(local, new(row.Id, row.Sequence, text, false, row.SentAt));
                }
                catch (Exception ex) when (ex is CryptographicException or JsonException)
                {
                    local = local with { RejectedPacket = true };
                }
            }
            if (rows.Length > 0) Save(local, account);
            if (rows.Length < 50) break;
        }
        if (queueFull != null) throw queueFull;
        return local;
    }, ct);

    SecretLocalRoom SaveRemote(SecretRoom room)
    {
        var previous = Cached(room.Id);
        CheckRoom(room, previous?.Remote);
        var next = previous == null ? new(room) : previous with { Remote = room };
        Save(next);
        Rooms = Rooms.Where(item => item.Id != room.Id).Prepend(room).ToArray();
        return next;
    }

    void CheckRoom(SecretRoom room, SecretRoom? previous)
    {
        if (!ValidDevice(room.Initiator) || !ValidDevice(room.Recipient) ||
            room.Initiator.UserId == room.Recipient.UserId || room.Initiator.Id == room.Recipient.Id ||
            !SecretChatWire.IsSuite(room.Suite) ||
            !room.Accepted && (room.InitiatorConfirmed || room.RecipientConfirmed))
            throw NewKeys();
        var mine = room.Initiator.Id == DeviceId ? room.Initiator : room.Recipient;
        var state = _vault.State;
        if (!EntityIds.IsChat(room.Id) || mine.Id != DeviceId || mine.UserId != _user ||
            mine.SigningKey != state.SigningKey || mine.ExchangeKey != state.ExchangeKey ||
            (previous != null && (previous.Initiator != room.Initiator || previous.Recipient != room.Recipient ||
                                  previous.Suite != room.Suite ||
                                  previous.InitiatorConfirmed && !room.InitiatorConfirmed ||
                                  previous.RecipientConfirmed && !room.RecipientConfirmed ||
                                  previous.Accepted && (previous.Prekey != room.Prekey || previous.PrekeySignature != room.PrekeySignature))))
            throw NewKeys();
        if (room.Accepted) VerifyPrekey(room);
    }

    static bool ValidDevice(SecretDevice device) => device != null && SecretChatWire.IsHex(device.Id, 64) &&
        EntityIds.IsUser(device.UserId) && device.SigningKey?.Length == 43 && device.ExchangeKey?.Length == 43;

    void VerifyPrekey(SecretRoom room)
    {
        var context = room.Suite == SecretChatWire.Pq1Suite
            ? SecretChatWire.PqContext(_server, room)
            : SecretChatWire.PrekeyContext(_server, room);
        _crypto.Call<object>(new
        {
            op = "verify", key = room.Recipient.SigningKey, signature = room.PrekeySignature,
            data = $"{context}\n{room.Prekey}"
        });
    }

    void Save(SecretLocalRoom room, string? account = null)
    {
        var state = _vault.State;
        var rooms = new Dictionary<string, SecretLocalRoom>(state.Rooms) { [room.Remote.Id] = room };
        _vault.Save(state with { Rooms = rooms, Account = account ?? state.Account });
    }

    static SecretLocalRoom AddLine(SecretLocalRoom room, SecretLine line) =>
        room.Messages.Any(previous => previous.Id == line.Id)
            ? room : room with { Messages = [.. room.Messages, line] };

    SecretLocalRoom RequireRoom(string chatId) =>
        Rooms.Any(room => room.Id == chatId) && Cached(chatId) is { } local ? local : throw Missing();

    static string Encode(SecretContent payload) => JsonSerializer.Serialize(payload, SecretChatWire.Json);
    static SecretPacket Packet(string id, CryptoMessage message) => new(id, message.Kind, message.Ciphertext);
    static InvalidOperationException Missing() => new("Секретный чат недоступен.");
    static CryptographicException NewKeys() => new("Ключи секретного чата изменились. Подключение остановлено.");

    async Task<T> Required<T>(string operation, object data, CancellationToken ct) where T : class =>
        await Request<T>(operation, data, ct) ?? throw new InvalidDataException("Сервер не вернул данные секретного чата.");

    async Task<T?> Request<T>(string operation, object data, CancellationToken ct) where T : class
    {
        var challenge = await _api.Send<SecretChallenge>(HttpMethod.Post, "secret/challenge", null, ct)
            ?? throw new InvalidDataException("Сервер не вернул запрос на подтверждение устройства.");
        var content = JsonSerializer.Serialize(data, SecretChatWire.Json);
        var signature = _auth.SignData(SecretChatWire.RequestProof(_server, _user, DeviceId, challenge.Nonce, operation, content),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return await _api.Send<T>(HttpMethod.Post, "secret/request",
            new SecretRequest(DeviceId, challenge.Nonce, operation, content, Convert.ToBase64String(signature)), ct);
    }

    async Task<T> Locked<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            return await action();
        }
        finally { _gate.Release(); }
    }

    public void Dispose() => _ = Stop();

    internal Task Stop()
    {
        lock (_shutdownLock)
        {
            _closed = true;
            return _shutdown ??= CloseAsync();
        }
    }

    async Task CloseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _auth.Dispose(); _vault.Dispose(); }
        finally { _gate.Release(); }
    }
}
