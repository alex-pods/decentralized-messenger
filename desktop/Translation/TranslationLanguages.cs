using System.Runtime.InteropServices;
using LanguageDetection;
using Panlingo.LanguageIdentification.FastText;

namespace MessengerDesktop.Translation;

internal sealed record TranslationLanguage(string Code, string Name, string DetectionCode)
{
    public override string ToString() => Name;
}

internal static class TranslationLanguages
{
    internal const string DefaultTarget = "ru";

    internal static IReadOnlyList<TranslationLanguage> All { get; } =
    [
        new("ru", "Русский", "rus"),
        new("en", "Английский", "eng"),
        new("ar", "Арабский", "ara"),
        new("es", "Испанский", "spa"),
        new("it", "Итальянский", "ita"),
        new("zh", "Китайский (упрощённый)", "zho"),
        new("ko", "Корейский", "kor"),
        new("de", "Немецкий", "deu"),
        new("nl", "Нидерландский", "nld"),
        new("pl", "Польский", "pol"),
        new("pt", "Португальский", "por"),
        new("tr", "Турецкий", "tur"),
        new("uk", "Украинский", "ukr"),
        new("fr", "Французский", "fra"),
        new("cs", "Чешский", "ces"),
        new("ja", "Японский", "jpn")
    ];

    static readonly object FastTextGate = new();
    static bool _shuttingDown;
    static bool _fastTextUnavailable;

    static readonly Lazy<FastTextDetector> FastText = new(() =>
    {
        var detector = new FastTextDetector();
        try
        {
            detector.LoadDefaultModel();
            return detector;
        }
        catch
        {
            detector.Dispose();
            throw;
        }
    });

    static readonly Lazy<LanguageDetector> ManagedDetector = new(() =>
    {
        var settings = LanguageDetectorSettings.Default();
        settings.ProbabilityThreshold = 0.65;
        var detector = new LanguageDetector(settings);
        detector.AddAllLanguages();
        return detector;
    });

    internal static TranslationLanguage? Find(string? code) => All.FirstOrDefault(language => language.Code == code);

    internal static TranslationLanguage? Detect(string text)
    {
        if (!text.Any(char.IsLetter)) return null;
        // FastText 0.8.1 ships native libraries for x64 and arm64 on these three OSes.
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || MessageTranslator.HasLinuxGlibc(2, 32)) &&
            RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
        {
            lock (FastTextGate)
            {
                if (_shuttingDown) return null;
                if (!_fastTextUnavailable)
                {
                    try { return DetectWithFastText(text); }
                    catch (Exception ex) when (MessageTranslator.IsNativeLoadError(ex))
                    {
                        MessageTranslator.LogFailure("native language detector loading", ex);
                        _fastTextUnavailable = true;
                    }
                }
            }
        }
        var code = ManagedDetector.Value.Detect(text);
        return All.FirstOrDefault(language => language.DetectionCode == code);
    }

    static TranslationLanguage? DetectWithFastText(string text)
    {
        var predictions = FastText.Value.Predict(text.ReplaceLineEndings(" "), count: 2).ToArray();
        if (predictions is not [var best, ..] || best.Probability < 0.25 ||
            (predictions is [_, var second] && best.Probability - second.Probability < 0.10)) return null;

        const string prefix = "__label__";
        return best.Label.StartsWith(prefix, StringComparison.Ordinal) ? Find(best.Label[prefix.Length..]) : null;
    }

    internal static void Shutdown()
    {
        lock (FastTextGate)
        {
            _shuttingDown = true;
            if (!FastText.IsValueCreated) return;
            try { FastText.Value.Dispose(); }
            catch (Exception ex) { MessageTranslator.LogFailure("native language detector disposal", ex); }
        }
    }
}
