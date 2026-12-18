using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MessengerDesktop.Translation;

namespace MessengerDesktop.Settings;

/// <summary>Чем отправляется сообщение из поля ввода.</summary>
public enum SendMode
{
    /// <summary>Ctrl+Enter / ⌘+Enter отправляет, Enter — новая строка (как было раньше).</summary>
    CtrlEnter,
    /// <summary>Enter отправляет, Shift+Enter — новая строка.</summary>
    Enter
}

/// <summary>Что делает двойной клик по сообщению.</summary>
public enum DoubleClickAction
{
    None,
    React,
    Reply
}

/// <summary>Локальные настройки приложения (хранятся на этом компьютере, на сервер не уходят).</summary>
public sealed record UserPreferences
{
    public SendMode SendMode { get; init; } = SendMode.CtrlEnter;
    public DoubleClickAction DoubleClick { get; init; } = DoubleClickAction.None;
    public string DoubleClickReaction { get; init; } = ReactionCatalog.Main[0];
    public string TranslationTargetLanguage { get; init; } = TranslationLanguages.DefaultTarget;
}

public static class AppPreferences
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static UserPreferences Current { get; private set; } = new();

    /// <summary>Вызывается после любого изменения настроек.</summary>
    public static event Action? Changed;

    public static string? SaveError { get; private set; }

    internal static string FilePath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "messenger-desktop", "settings.json");

    public static void Load()
    {
        try
        {
            Current = new();
            SaveError = null;
            var db = AppDatabase.ForFile(FilePath);
            if (db.Exists(FilePath)) Current = Normalize(db.ReadJson<UserPreferences>(FilePath, Json));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException or CryptographicException)
        {
            Current = new();
        }
    }

    public static void Update(Func<UserPreferences, UserPreferences> change)
    {
        Current = Normalize(change(Current));
        try { AppDatabase.ForFile(FilePath).WriteJson(FilePath, Current, Json); SaveError = null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            SaveError = "Не удалось сохранить настройки на устройстве. Изменения действуют до закрытия приложения.";
        }
        Changed?.Invoke();
    }

    static UserPreferences Normalize(UserPreferences value)
    {
        var known = ReactionCatalog.Main.Concat(ReactionCatalog.More);
        return value with
        {
            SendMode = Enum.IsDefined(value.SendMode) ? value.SendMode : SendMode.CtrlEnter,
            DoubleClick = Enum.IsDefined(value.DoubleClick) ? value.DoubleClick : DoubleClickAction.None,
            DoubleClickReaction = known.Contains(value.DoubleClickReaction) ? value.DoubleClickReaction : ReactionCatalog.Main[0],
            TranslationTargetLanguage = TranslationLanguages.Find(value.TranslationTargetLanguage)?.Code ?? TranslationLanguages.DefaultTarget
        };
    }
}
