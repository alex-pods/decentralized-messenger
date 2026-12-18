using System.Security.Cryptography;
using System.Text;
using Messenger.SecretChats;

namespace MessengerDesktop.SecretChats;

internal sealed record SecretContent(string ChatId, string Id, string From, string To, string? Text);
internal sealed record SecretLine(string Id, long Sequence, string Text, bool Mine, string SentAt);
internal sealed record SecretPending(SecretPacket Packet, string Text);
internal sealed record SecretLocalRoom(SecretRoom Remote)
{
    public string? Session { get; init; }
    public string? VerifiedCode { get; init; }
    public SecretAccept? Acceptance { get; init; }
    /// ML-KEM decapsulation key of the "pq1" suite, kept until the bootstrap
    /// packet arrives and the session replaces it.
    public string? KemSecret { get; init; }
    public SecretPacket? Bootstrap { get; init; }
    public SecretPending? Pending { get; init; }
    public long After { get; init; }
    public bool RejectedPacket { get; init; }
    public SecretLine[] Messages { get; init; } = [];
}

internal sealed record SecretVaultState(string AuthPrivateKey, string AuthPublicKey, string SigningKey,
    string ExchangeKey, string Account)
{
    public Dictionary<string, SecretLocalRoom> Rooms { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, SecretInvite> Invitations { get; init; } = new(StringComparer.Ordinal);
}

internal sealed class SecretVault : IDisposable
{
    internal static string DirectoryPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "messenger-desktop", "secrets");
    const string Slot = "desktop-secret-chat-state-v1";
    readonly string _file;
    readonly LocalHistoryKey _key;
    readonly FileStream _lock;
    internal SecretVaultState State { get; private set; }

    internal SecretVault(string root, string server, string account, SecretCrypto crypto)
    {
        var scope = SecretChatWire.Hex(SHA256.HashData(Encoding.UTF8.GetBytes($"{server}\n{account}")));
        var folder = Path.Combine(root, scope);
        Directory.CreateDirectory(folder);
        _file = Path.Combine(folder, "vault");
        _lock = new FileStream(Path.Combine(folder, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            _key = new LocalHistoryKey(Path.Combine(folder, "key"), "messenger-secret-chat:" + scope);
            if (File.Exists(_file))
                State = _key.Decrypt<SecretVaultState>(Slot, File.ReadAllBytes(_file));
            else
            {
                var identity = crypto.Call<CryptoAccount>(new { op = "create" });
                using var auth = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var privateKey = auth.ExportPkcs8PrivateKey();
                try
                {
                    State = new(Convert.ToBase64String(privateKey), Convert.ToBase64String(auth.ExportSubjectPublicKeyInfo()),
                        identity.SigningKey, identity.ExchangeKey, identity.Account);
                    Save(State);
                }
                finally { CryptographicOperations.ZeroMemory(privateKey); }
            }
        }
        catch
        {
            _lock.Dispose();
            throw;
        }
    }

    internal void Save(SecretVaultState next)
    {
        var temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(_key.Encrypt(Slot, next));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _file, overwrite: true);
            State = next;
        }
        finally { File.Delete(temporary); }
    }

    public void Dispose() => _lock.Dispose();
}
