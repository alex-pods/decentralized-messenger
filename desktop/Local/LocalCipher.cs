using System.Security.Cryptography;
using System.Text;

namespace MessengerDesktop.Local;

/// <summary>
/// AES-256-CBC с HMAC-SHA256-derived IV и HKDF-выводом ключей.
/// Зеркало серверного <see cref="Messenger.Api.Infrastructure.SecretCipher"/>.
/// </summary>
public sealed class LocalCipher : IDisposable
{
    private const int IvSize = 16;
    private const int KeySize = 32;

    private readonly byte[] _encKey;
    private readonly byte[] _macKey;

    public LocalCipher(byte[] masterKey)
    {
        if (masterKey is null || masterKey.Length != KeySize)
            throw new ArgumentException($"Master key must be exactly {KeySize} bytes.", nameof(masterKey));

        _encKey = DeriveKey(masterKey, "messenger:enc");
        _macKey = DeriveKey(masterKey, "messenger:mac");
    }

    public string Seal(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var iv = HMACSHA256.HashData(_macKey, data)[..IvSize];

        using var aes = Aes.Create();
        aes.Key = _encKey;
        var cipher = aes.EncryptCbc(data, iv);

        return Convert.ToBase64String(iv.Concat(cipher).ToArray());
    }

    public string Open(string b64)
    {
        byte[] raw;
        try { raw = Convert.FromBase64String(b64); }
        catch (FormatException) { throw new CryptographicException("Encrypted value is not valid base64."); }

        if (raw.Length < IvSize + 16)
            throw new CryptographicException("Encrypted value is too short.");

        var iv = raw[..IvSize];

        using var aes = Aes.Create();
        aes.Key = _encKey;
        var data = aes.DecryptCbc(raw[IvSize..], iv);

        if (!CryptographicOperations.FixedTimeEquals(iv, HMACSHA256.HashData(_macKey, data)[..IvSize]))
            throw new CryptographicException("Encrypted value failed integrity check.");

        return Encoding.UTF8.GetString(data);
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_encKey);
        CryptographicOperations.ZeroMemory(_macKey);
    }

    private static byte[] DeriveKey(byte[] master, string purpose) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, master, KeySize, info: Encoding.ASCII.GetBytes(purpose));
}
