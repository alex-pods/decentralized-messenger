using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BergamotTranslatorSharp;

namespace MessengerDesktop.Translation;

internal sealed class TranslationException(string message, Exception? inner = null) : Exception(message, inner);

internal static class MessageTranslator
{
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    static readonly SemaphoreSlim Gate = new(1);
    static readonly CancellationTokenSource Lifetime = new();
    static readonly Lazy<Version?> GlibcVersion = new(ReadGlibcVersion);
    static readonly BergamotModels Models = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "messenger-desktop", "translation-models"), Http);

    static BlockingService? _translator;
    static string[] _loadedConfigs = [];

    // Both Linux ELF files in 0.7.0 (x64 and ARM64) import GLIBC_2.38 symbols.
    internal static bool IsSupported => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 or Architecture.Arm64 => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || HasLinuxGlibc(2, 38),
        Architecture.X86 => OperatingSystem.IsWindows(),
        _ => false
    };

    internal static string UnsupportedPlatformMessage => OperatingSystem.IsLinux() &&
        RuntimeInformation.ProcessArchitecture is (Architecture.X64 or Architecture.Arm64)
        ? "Для Bergamot в Linux требуется glibc 2.38 или новее."
        : "Для этой платформы нет сборки Bergamot.";

    internal static bool HasLinuxGlibc(int major, int minor) => OperatingSystem.IsLinux() &&
        GlibcVersion.Value is { } version && (version.Major > major || version.Major == major && version.Minor >= minor);

    static Version? ReadGlibcVersion()
    {
        try { return Version.TryParse(Marshal.PtrToStringAnsi(gnu_get_libc_version()), out var version) ? version : null; }
        catch (Exception ex) when (IsNativeLoadError(ex))
        {
            LogFailure("glibc availability check", ex);
            return null;
        }
    }

    [DllImport("libc.so.6")]
    static extern IntPtr gnu_get_libc_version();

    internal static Task<BergamotModels.Route> PrepareAsync(TranslationLanguage from, TranslationLanguage to, CancellationToken token) =>
        RunAsync("route preparation", token, async operation =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(operation);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try { return await Models.PrepareAsync(from.Code, to.Code, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException ex) when (!operation.IsCancellationRequested)
            {
                throw new TranslationException("Каталог моделей Mozilla не ответил вовремя. Попробуйте ещё раз.", ex);
            }
        });

    internal static Task<string> TranslateAsync(string text, BergamotModels.Route route, bool downloadApproved,
        IProgress<BergamotModels.TransferProgress> downloadProgress, IProgress<string> status, CancellationToken token) =>
        RunAsync("message translation", token, async operation =>
        {
            if (route.From == route.To) return text;
            string[] configs;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(operation))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                try
                {
                    configs = await Models.GetConfigsAsync(route, downloadApproved, downloadProgress, timeout.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!operation.IsCancellationRequested)
                {
                    throw new TranslationException("Загрузка моделей заняла слишком много времени. Попробуйте ещё раз.", ex);
                }
            }

            operation.ThrowIfCancellationRequested();
            status.Report("Перевод на устройстве…");
            var result = Translate(text, configs);
            // The synchronous Bergamot 0.7.0 API has no cancellation. Finish the native call
            // under the gate and discard its result if the window was closed in the meantime.
            operation.ThrowIfCancellationRequested();
            return result;
        });

    static string Translate(string text, string[] configs)
    {
        try
        {
            if (_translator == null || !_loadedConfigs.SequenceEqual(configs))
            {
                DisposeTranslator();
                _translator = configs.Length == 2 ? new BlockingService(configs[0], configs[1]) : new BlockingService(configs[0]);
                _loadedConfigs = configs;
            }
            return _translator.Translate(text);
        }
        catch (Exception ex) when (IsNativeLoadError(ex))
        {
            DisposeTranslator();
            throw new TranslationException("Не удалось загрузить нативную библиотеку Bergamot для этой сборки.", ex);
        }
        catch (Exception ex)
        {
            DisposeTranslator();
            throw new TranslationException("Bergamot не смог загрузить модели или завершить перевод. Попробуйте ещё раз.", ex);
        }
    }

    static async Task<T> RunAsync<T>(string stage, CancellationToken token, Func<CancellationToken, Task<T>> action)
    {
        if (!IsSupported) throw new TranslationException(UnsupportedPlatformMessage);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime.Token);
        await Gate.WaitAsync(operation.Token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => action(operation.Token), operation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (ex is TranslationException { InnerException: { } inner }) LogFailure(stage, inner);
            else if (ex is not TranslationException) LogFailure(stage, ex);
            if (ex is TranslationException) throw;
            throw new TranslationException(ex switch
            {
                HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError } =>
                    "Нет подключения к каталогу Mozilla. Проверьте интернет и повторите попытку.",
                HttpRequestException or HttpIOException =>
                    "Не удалось получить каталог или скачать файлы модели Mozilla. Попробуйте ещё раз.",
                JsonException => "Не удалось прочитать каталог моделей Mozilla. Попробуйте ещё раз.",
                InvalidDataException => "Не удалось проверить целостность модели или данных каталога Mozilla. Попробуйте ещё раз.",
                IOException io when (io.HResult & 0xFFFF) is 0x1C or 0x27 or 0x70 =>
                    "Недостаточно места на диске для модели. Освободите место и повторите попытку.",
                IOException or UnauthorizedAccessException =>
                    "Не удалось сохранить или прочитать модель на устройстве. Проверьте доступ к папке моделей.",
                _ => "Не удалось подготовить локальный перевод. Попробуйте ещё раз."
            }, ex);
        }
        finally { Gate.Release(); }
    }

    internal static bool IsNativeLoadError(Exception ex) =>
        ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or FileLoadException ||
        (ex is TypeInitializationException { InnerException: { } inner } && IsNativeLoadError(inner));

    internal static void LogFailure(string stage, Exception ex) =>
        Trace.TraceWarning("Local translation {0} failed ({1}, 0x{2:X8}).", stage, ex.GetType().Name, ex.HResult);

    internal static void Shutdown()
    {
        Lifetime.Cancel();
        Gate.Wait();
        try { DisposeTranslator(); }
        finally
        {
            Http.Dispose();
            Gate.Release();
        }
    }

    static void DisposeTranslator()
    {
        var previous = _translator;
        _translator = null;
        _loadedConfigs = [];
        try { previous?.Dispose(); }
        catch (Exception ex) { LogFailure("native translator disposal", ex); }
    }
}
