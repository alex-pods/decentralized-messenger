using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Messenger.SecretChats;

namespace MessengerDesktop.SecretChats;

internal sealed class SecretCrypto
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint Version();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] unsafe delegate IntPtr Run(byte* input, nuint length, out nuint replyLength);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Free(IntPtr reply, nuint length);
    readonly Run _run;
    readonly Free _free;
    static readonly Lazy<SecretCrypto?> Native = new(Load);
    internal static SecretCrypto? Available => Native.Value;

    SecretCrypto(IntPtr library)
    {
        if (Marshal.GetDelegateForFunctionPointer<Version>(NativeLibrary.GetExport(library, "messenger_secret_version"))() != SecretChatWire.Version)
            throw new InvalidOperationException("Unsupported secret chat library.");
        _run = Marshal.GetDelegateForFunctionPointer<Run>(NativeLibrary.GetExport(library, "messenger_secret_run"));
        _free = Marshal.GetDelegateForFunctionPointer<Free>(NativeLibrary.GetExport(library, "messenger_secret_free"));
    }

    static SecretCrypto? Load()
    {
        var file = OperatingSystem.IsWindows() ? "messenger_secret.dll" :
            OperatingSystem.IsMacOS() ? "libmessenger_secret.dylib" : "libmessenger_secret.so";
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, file), out var library)) return null;
        try { return new SecretCrypto(library); }
        catch (Exception ex) when (ex is EntryPointNotFoundException or InvalidOperationException)
        {
            NativeLibrary.Free(library);
            return null;
        }
    }

    internal unsafe T Call<T>(object operation) where T : class
    {
        var input = JsonSerializer.SerializeToUtf8Bytes(operation, SecretChatWire.Json);
        IntPtr reply;
        nuint length;
        try
        {
            fixed (byte* pointer = input) reply = _run(pointer, (nuint)input.Length, out length);
        }
        finally { CryptographicOperations.ZeroMemory(input); }
        if (reply == IntPtr.Zero) throw new CryptographicException("Не удалось проверить ключ или зашифрованное сообщение.");
        try
        {
            return JsonSerializer.Deserialize<T>(new ReadOnlySpan<byte>((void*)reply, checked((int)length)), SecretChatWire.Json)
                ?? throw new CryptographicException("Некорректный ответ модуля шифрования.");
        }
        finally { _free(reply, length); }
    }
}

internal sealed record CryptoAccount(string Account, string SigningKey, string ExchangeKey);
internal sealed record CryptoPrekey(string Account, string Prekey, string Signature);
internal sealed record CryptoMessage(string Session, int Kind, string Ciphertext);
internal sealed record CryptoReceived(string Account, string Session, string Plaintext);
internal sealed record CryptoPqPrekey(string Account, string PqKey, string Secret, string Signature);
internal sealed record CryptoPqMessage(string Session, string Data);
internal sealed record CryptoPqReceived(string Session, string Plaintext);
