using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Messenger.SecretChats;

internal static class SecretChatWire
{
    public const int Version = 2;
    public const int RequestLimit = 32 * 1024;
    public const int CiphertextLimit = 16 * 1024;

    /// Cipher suites: "olm" is the classic elliptic-curve Olm session, "pq1"
    /// establishes the session with ML-KEM-768 and advances a symmetric ratchet.
    public const string OlmSuite = "olm";
    public const string Pq1Suite = "pq1";

    public static bool IsSuite(string? suite) => suite is OlmSuite or Pq1Suite;

    /// Byte length of the raw prekey for the suite: a Curve25519 one-time key
    /// for "olm", an ML-KEM-768 encapsulation key for "pq1".
    public static int PrekeyBytes(string suite) => suite == Pq1Suite ? 1184 : 32;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string DeviceId(byte[] publicKey) => Hex(SHA256.HashData(publicKey));
    public static string Hex(byte[] value) => Convert.ToHexString(value).ToLowerInvariant();
    public static bool IsHex(string? value, int length) =>
        value?.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static byte[] RequestProof(string server, string account, string device, string nonce, string operation, string content) =>
        Encoding.UTF8.GetBytes(string.Join('\n', "messenger-secret-request-v1", server, account, device, nonce,
            operation, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(content)))));

    public static string PrekeyContext(string server, SecretRoom room) =>
        string.Join('\n', "messenger-secret-prekey-v1", server, room.Id, room.Initiator.Id, room.Recipient.Id);

    /// Context for the "pq1" suite: signs the ML-KEM key and keys the session
    /// root, binding both to the server, the chat and the two devices.
    public static string PqContext(string server, SecretRoom room) =>
        string.Join('\n', "messenger-secret-pq1-v1", server, room.Id, room.Initiator.Id, room.Recipient.Id);

    public static string VerificationCode(string server, SecretRoom room)
    {
        var data = string.Join('\n', "messenger-secret-verification-v1", server, room.Id,
            room.Initiator.UserId, room.Initiator.Id, room.Initiator.SigningKey, room.Initiator.ExchangeKey,
            room.Recipient.UserId, room.Recipient.Id, room.Recipient.SigningKey, room.Recipient.ExchangeKey,
            room.Prekey, room.PrekeySignature);
        var code = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data)).AsSpan(0, 12));
        return string.Join(" ", Enumerable.Range(0, 6).Select(i => code.Substring(i * 4, 4)));
    }

    public static bool Base64(string? value, int length)
    {
        if (value is null || value.Length != ((length + 2) / 3) * 4) return false;
        var buffer = new byte[length];
        return Convert.TryFromBase64String(value, buffer, out var read) && read == length &&
            value == Convert.ToBase64String(buffer);
    }
}

internal sealed record SecretChallenge(string Nonce);
internal sealed record SecretRequest(string DeviceId, string Nonce, string Operation, string Content, string Signature);
internal sealed record SecretRegistration(string AuthKey, string SigningKey, string ExchangeKey);
internal sealed record SecretDirectory(string UserId);
internal sealed record SecretDevice(string Id, string UserId, string SigningKey, string ExchangeKey)
{
    public string Label => "Desktop " + Id[..6].ToUpperInvariant();
}
internal sealed record SecretInvite(string ChatId, string RecipientDeviceId, string Suite);
internal sealed record SecretAccept(string ChatId, string Prekey, string Signature);
internal sealed record SecretConfirm(string ChatId, SecretPacket? Bootstrap);
internal sealed record SecretPacket(string Id, int Kind, string Ciphertext);
internal sealed record SecretPost(string ChatId, SecretPacket Packet);
internal sealed record SecretRead(string ChatId, long After);
internal sealed record SecretEnvelope(long Sequence, string Id, string SenderDeviceId, long Kind, string Ciphertext, string SentAt);
internal sealed record SecretRoom(string Id, SecretDevice Initiator, SecretDevice Recipient,
    string? Prekey, string? PrekeySignature, bool InitiatorConfirmed, bool RecipientConfirmed,
    string Suite)
{
    public bool Accepted => Prekey is not null;
    public bool Active => InitiatorConfirmed && RecipientConfirmed;
    public SecretDevice Peer(string deviceId) => deviceId == Initiator.Id ? Recipient : Initiator;
}
