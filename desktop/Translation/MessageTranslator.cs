using System.Runtime.InteropServices;
using System.Text.Json;
using BergamotTranslatorSharp;

namespace MessengerDesktop.Translation;

internal sealed class TranslationException(string message) : Exception(message);

internal static class MessageTranslator
{
    static readonly HttpClient Http = new();
    static readonly SemaphoreSlim Gate = new(1);
    static readonly BergamotModels Models = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "messenger-desktop", "translation-models"), Http);

    internal static bool IsSupported => (OperatingSystem.IsWindows() &&
            RuntimeInformation.ProcessArchitecture is Architecture.X86 or Architecture.X64 or Architecture.Arm64) ||
        ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) &&
            RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64);

    internal static async Task<string> TranslateAsync(string text, TranslationLanguage from, TranslationLanguage to,
        IProgress<string> progress, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var configs = await Models.GetConfigsAsync(from.Code, to.Code, progress, timeout.Token).ConfigureAwait(false);
            progress.Report("Перевод на устройстве…");
            return await Task.Run(() =>
            {
                using var translator = configs.Length == 2
                    ? new BlockingService(configs[0], configs[1])
                    : new BlockingService(configs[0]);
                return translator.Translate(text);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TranslationException("Загрузка модели заняла слишком много времени. Попробуйте ещё раз.");
        }
        catch (HttpRequestException)
        {
            throw new TranslationException("Не удалось скачать модель Mozilla. Проверьте подключение и повторите попытку.");
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            throw new TranslationException("Не удалось прочитать модель Mozilla. Попробуйте ещё раз.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TranslationException("Не удалось сохранить или прочитать модель на устройстве. Проверьте доступ и свободное место.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new TranslationException("Не удалось загрузить Bergamot для этой сборки приложения.");
        }
        finally { Gate.Release(); }
    }
}
