using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MessengerDesktop;

internal static class LocalEncryptedFile
{
    private static ReadOnlySpan<byte> Header => "MSGDESK\0ENC\x01"u8;

    internal static T ReadJson<T>(string path, JsonSerializerOptions? options = null, bool sealLegacy = true)
    {
        T Parse(byte[] bytes)
        {
            ReadOnlySpan<byte> json = bytes;
            if (json.StartsWith("\uFEFF"u8)) json = json[3..];
            return JsonSerializer.Deserialize<T>(json, options) ?? throw new JsonException("Empty local file.");
        }

        return Read(path, bytes =>
        {
            try { return Parse(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }, Parse, sealLegacy: sealLegacy);
    }

    internal static void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(value, options);
        try { WriteBytes(path, plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    internal static byte[] ReadBytes(string path, Func<byte[], bool> isLegacy, int maxBytes, bool sealLegacy = true) =>
        Read(path, bytes => bytes, bytes => isLegacy(bytes) ? bytes
            : throw new InvalidDataException("Invalid legacy local file."), maxBytes, sealLegacy);

    internal static bool IsEncrypted(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Span<byte> header = stackalloc byte[Header.Length];
        return file.ReadAtLeast(header, header.Length, false) == Header.Length && header.SequenceEqual(Header);
    }

    private static T Read<T>(string path, Func<byte[], T> decode, Func<byte[], T> decodeLegacy, int? maxBytes = null, bool sealLegacy = true)
    {
        var bytes = ReadFile(path, maxBytes);
        if (bytes.AsSpan().StartsWith(Header)) return decode(Decrypt(path, bytes));
        if (!sealLegacy) return decodeLegacy(bytes);

        // Check the file again under the writer's lock before replacing a legacy copy.
        using var gate = Lock(path);
        bytes = ReadFile(path, maxBytes);
        if (bytes.AsSpan().StartsWith(Header)) return decode(Decrypt(path, bytes));
        var value = decodeLegacy(bytes);
        WriteEncrypted(path, bytes);
        return value;
    }

    internal static void WriteBytes(string path, byte[] plaintext)
    {
        using var gate = Lock(path);
        WriteEncrypted(path, plaintext);
    }

    internal static void Delete(string path)
    {
        using var gate = Lock(path);
        File.Delete(path);
    }

    private static byte[] ReadFile(string path, int? maxBytes)
    {
        // Allow other instances to atomically replace the file while this handle is open.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (maxBytes is int limit && file.Length > limit + Header.Length + LocalHistoryKey.Overhead)
            throw new InvalidDataException("Local file is too large.");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static byte[] Decrypt(string path, byte[] bytes)
    {
        try { return Key(path, create: false).DecryptBytes(Path.GetFileName(path), bytes.AsSpan(Header.Length)); }
        catch (FileNotFoundException ex) { throw new CryptographicException("Missing local file key.", ex); }
    }

    private static void WriteEncrypted(string path, byte[] plaintext)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var payload = Key(path, create: true).EncryptBytes(Path.GetFileName(path), plaintext);
        WriteAtomically(path, file =>
        {
            file.Write(Header);
            file.Write(payload);
        });
    }

    private static LocalHistoryKey Key(string path, bool create)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return new LocalHistoryKey(Path.Combine(directory, ".local-storage.key"), "files", create);
    }

    internal static IDisposable Lock(string path) => new WriterLock(path);

    private sealed class WriterLock : IDisposable
    {
        private readonly Mutex _gate;

        internal WriterLock(string path)
        {
            var fullPath = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows()) fullPath = fullPath.ToUpperInvariant();
            var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)));
            _gate = new Mutex(false, "MessengerDesktop.LocalFile." + name);
            try
            {
                if (!_gate.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException("Local file is busy.");
            }
            catch (AbandonedMutexException) { }
            catch { _gate.Dispose(); throw; }
        }

        public void Dispose()
        {
            _gate.ReleaseMutex();
            _gate.Dispose();
        }
    }

    internal static void WriteAtomically(string path, Action<FileStream> write)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
            {
                write(file);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
