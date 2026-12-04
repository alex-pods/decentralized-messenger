using System.Security.Cryptography;
using Messenger.Api.Common.Errors;
using Messenger.Api.Infrastructure;
using Messenger.Identity;
using Messenger.SecretChats;

namespace Messenger.Api.Services;

internal sealed class SecretDeviceProof(TimeProvider time, ServerIdentity server)
{
    const int Capacity = 16384;
    readonly Dictionary<string, (string UserId, DateTimeOffset Expires)> _challenges = new();
    readonly object _gate = new();
    DateTimeOffset _nextCleanup;
    readonly string _server = ServerIdentityProof.Fingerprint(Convert.FromBase64String(server.PublicKey));

    internal SecretChallenge Issue(string userId)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (now >= _nextCleanup || _challenges.Count >= Capacity)
            {
                foreach (var nonce in _challenges.Where(item => item.Value.Expires <= now).Select(item => item.Key).ToArray())
                    _challenges.Remove(nonce);
                _nextCleanup = now.AddSeconds(15);
            }
            if (_challenges.Count >= Capacity)
                throw new AppException(429, "secret_busy", "Слишком много запросов. Попробуйте позже.");
            var value = SecretChatWire.Hex(RandomNumberGenerator.GetBytes(32));
            _challenges.Add(value, (userId, now.AddSeconds(45)));
            return new(value);
        }
    }

    internal void Verify(string userId, SecretRequest request, string authKey)
    {
        lock (_gate)
        {
            if (!_challenges.TryGetValue(request.Nonce, out var challenge) || challenge.UserId != userId ||
                challenge.Expires <= time.GetUtcNow())
                throw InvalidProof();
            _challenges.Remove(request.Nonce);
        }

        try
        {
            if (authKey is not { Length: > 0 and <= 200 } || !SecretChatWire.Base64(request.Signature, 64))
                throw InvalidProof();
            var key = Convert.FromBase64String(authKey);
            if (!string.Equals(SecretChatWire.DeviceId(key), request.DeviceId, StringComparison.Ordinal))
                throw InvalidProof();
            using var signer = ECDsa.Create();
            signer.ImportSubjectPublicKeyInfo(key, out var read);
            if (read != key.Length || signer.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
                !signer.VerifyData(SecretChatWire.RequestProof(_server, userId, request.DeviceId, request.Nonce,
                    request.Operation, request.Content), Convert.FromBase64String(request.Signature), HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw InvalidProof();
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            throw InvalidProof();
        }
    }

    static AppException InvalidProof() => AppException.Unauthorized("Не удалось подтвердить устройство.");
}
