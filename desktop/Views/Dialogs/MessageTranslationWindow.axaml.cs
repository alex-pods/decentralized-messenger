using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MessengerDesktop.Settings;
using MessengerDesktop.Translation;

namespace MessengerDesktop.Views.Dialogs;

internal sealed partial class MessageTranslationWindow : Window
{
    readonly CancellationTokenSource _closed = new();
    Task _work = Task.CompletedTask;
    string _text = "";

    public MessageTranslationWindow() => InitializeComponent();

    internal static async Task ShowAsync(Window owner, string text)
    {
        var oldFocus = owner.FocusManager?.GetFocusedElement();
        var dialog = new MessageTranslationWindow { Width = Math.Clamp(owner.ClientSize.Width - 32, 320, 480), _text = text };
        using var lifetime = dialog._closed;
        dialog.Configure();
        await dialog.ShowDialog(owner);
        if (oldFocus is Control { IsEffectivelyVisible: true } previous) previous.Focus();
        await dialog._work;
    }

    void Configure()
    {
        SourceLanguage.ItemsSource = TargetLanguage.ItemsSource = TranslationLanguages.All;
        TargetLanguage.SelectedItem = TranslationLanguages.Find(AppPreferences.Current.TranslationTargetLanguage);
        SourceLanguage.SelectionChanged += (_, _) => OnLanguagesChanged();
        TargetLanguage.SelectionChanged += (_, _) => OnLanguagesChanged();
        Dismiss.Click += (_, _) => Close();
        RunTranslation.Click += (_, _) => _work = TranslateAsync();
        CopyResult.Click += async (_, _) =>
        {
            try
            {
                if (Clipboard is { } clipboard && Result.Text is { } translated)
                    await clipboard.SetTextAsync(translated);
            }
            catch { if (!_closed.IsCancellationRequested) SetStatus("Не удалось скопировать перевод."); }
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || SourceLanguage.IsDropDownOpen || TargetLanguage.IsDropDownOpen) return;
            e.Handled = true;
            Close();
        }, RoutingStrategies.Tunnel);
        Closed += (_, _) => _closed.Cancel();
        Opened += (_, _) => _work = DetectAndTranslateAsync();
    }

    async Task DetectAndTranslateAsync()
    {
        if (!MessageTranslator.IsSupported)
        {
            SetStatus("Для этой платформы нет сборки Bergamot.");
            return;
        }

        SourceLanguage.IsEnabled = TargetLanguage.IsEnabled = false;
        SetStatus("Определение языка оригинала…");
        TranslationLanguage? detected = null;
        try { detected = await Task.Run(() => TranslationLanguages.Detect(_text), _closed.Token); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception) { }
        if (_closed.IsCancellationRequested) return;

        SourceLanguage.IsEnabled = TargetLanguage.IsEnabled = true;
        SourceLanguage.SelectedItem = detected;
        OnLanguagesChanged();
        if (RunTranslation.IsEnabled) await TranslateAsync();
        else if (detected == null) SourceLanguage.Focus();
    }

    void OnLanguagesChanged()
    {
        SetResult(null);
        var source = SourceLanguage.SelectedItem as TranslationLanguage;
        var target = TargetLanguage.SelectedItem as TranslationLanguage;
        RunTranslation.IsEnabled = MessageTranslator.IsSupported && source != null && target != null && source != target;
        SetStatus(!MessageTranslator.IsSupported ? "Для этой платформы нет сборки Bergamot." :
            source == null ? "Не удалось определить язык автоматически. Выберите язык оригинала." :
            source == target ? "Языки совпадают. Выберите другой язык перевода." : null);
    }

    async Task TranslateAsync()
    {
        if (!RunTranslation.IsEnabled || SourceLanguage.SelectedItem is not TranslationLanguage source ||
            TargetLanguage.SelectedItem is not TranslationLanguage target) return;

        SourceLanguage.IsEnabled = TargetLanguage.IsEnabled = RunTranslation.IsEnabled = false;
        SetResult(null);
        SetStatus("Подготовка перевода…");
        var progress = new Progress<string>(message =>
        {
            if (!_closed.IsCancellationRequested && !RunTranslation.IsEnabled) SetStatus(message);
        });
        try
        {
            var translated = await MessageTranslator.TranslateAsync(_text, source, target, progress, _closed.Token);
            if (_closed.IsCancellationRequested) return;
            SetResult(translated);
            SetStatus(string.IsNullOrWhiteSpace(translated) ? "Перевод оказался пустым. Проверьте язык оригинала." : null);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_closed.IsCancellationRequested)
                SetStatus(ex is TranslationException ? ex.Message : "Не удалось перевести сообщение. Попробуйте ещё раз.");
        }
        finally
        {
            if (!_closed.IsCancellationRequested)
                SourceLanguage.IsEnabled = TargetLanguage.IsEnabled = RunTranslation.IsEnabled = true;
        }
    }

    void SetResult(string? text)
    {
        Result.Text = text;
        ResultScroll.IsVisible = CopyResult.IsVisible = !string.IsNullOrWhiteSpace(text);
    }

    void SetStatus(string? text)
    {
        Status.Text = text;
        Status.IsVisible = text != null;
    }
}
