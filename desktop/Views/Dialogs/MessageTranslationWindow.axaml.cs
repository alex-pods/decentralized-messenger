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
    BergamotModels.Route? _pendingDownload;
    bool _busy;
    string _text = "";

    public MessageTranslationWindow() => InitializeComponent();

    internal static async Task ShowAsync(Window owner, string text)
    {
        var oldFocus = owner.FocusManager?.GetFocusedElement();
        var dialog = new MessageTranslationWindow { Width = Math.Clamp(owner.ClientSize.Width - 32, 320, 480), _text = text };
        using var lifetime = dialog._closed;
        dialog.Configure();
        try { await dialog.ShowDialog(owner); }
        finally
        {
            lifetime.Cancel();
            if (oldFocus is Control { IsEffectivelyVisible: true } previous) previous.Focus();
            await dialog._work;
        }
    }

    void Configure()
    {
        SourceLanguage.ItemsSource = TargetLanguage.ItemsSource = TranslationLanguages.All;
        TargetLanguage.SelectedItem = TranslationLanguages.Find(AppPreferences.Current.TranslationTargetLanguage);
        SourceLanguage.SelectionChanged += (_, _) => CheckSelection();
        TargetLanguage.SelectionChanged += (_, _) => CheckSelection();
        Dismiss.Click += (_, _) => Close();
        RunTranslation.Click += (_, _) => _work = TranslateAsync(_pendingDownload);
        CopyResult.Click += async (_, _) =>
        {
            try
            {
                if (Clipboard is { } clipboard && Result.Text is { } translated)
                    await clipboard.SetTextAsync(translated);
            }
            catch (Exception ex)
            {
                MessageTranslator.LogFailure("clipboard", ex);
                if (!_closed.IsCancellationRequested) SetStatus("Не удалось скопировать перевод.");
            }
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
            SourceLanguage.IsEnabled = TargetLanguage.IsEnabled = false;
            SetStatus(MessageTranslator.UnsupportedPlatformMessage);
            return;
        }

        _busy = true;
        SourceLanguage.IsEnabled = TargetLanguage.IsEnabled = false;
        SetStatus("Определение языка оригинала…");
        TranslationLanguage? detected = null;
        try { detected = await Task.Run(() => TranslationLanguages.Detect(_text), _closed.Token); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception ex) { MessageTranslator.LogFailure("language detection", ex); }
        if (_closed.IsCancellationRequested) return;

        SourceLanguage.SelectedItem = detected;
        _busy = false;
        SourceLanguage.IsEnabled = TargetLanguage.IsEnabled = true;
        if (detected == null) SourceLanguage.Focus();
        await PrepareSelectionAsync();
    }

    void CheckSelection()
    {
        if (!_busy && !_closed.IsCancellationRequested) _work = PrepareSelectionAsync();
    }

    Task PrepareSelectionAsync()
    {
        SetPendingDownload(null);
        SetResult(null);
        var source = SourceLanguage.SelectedItem as TranslationLanguage;
        var target = TargetLanguage.SelectedItem as TranslationLanguage;
        RunTranslation.IsEnabled = MessageTranslator.IsSupported && source != null && target != null && source != target;
        SetStatus(!MessageTranslator.IsSupported ? MessageTranslator.UnsupportedPlatformMessage :
            source == null ? "Не удалось определить язык автоматически. Выберите язык оригинала." :
            source == target ? "Языки совпадают. Выберите другой язык перевода." : null);
        return RunTranslation.IsEnabled ? TranslateAsync(null) : Task.CompletedTask;
    }

    async Task TranslateAsync(BergamotModels.Route? approvedDownload)
    {
        if (_busy || _closed.IsCancellationRequested || !RunTranslation.IsEnabled ||
            SourceLanguage.SelectedItem is not TranslationLanguage source ||
            TargetLanguage.SelectedItem is not TranslationLanguage target || source == target) return;

        _busy = true;
        SourceLanguage.IsEnabled = TargetLanguage.IsEnabled = RunTranslation.IsEnabled = false;
        SetPendingDownload(null);
        SetResult(null);
        var active = true;
        try
        {
            SetStatus(approvedDownload == null ? "Подготовка перевода…" : "Загрузка моделей Mozilla…");
            var route = approvedDownload ?? await MessageTranslator.PrepareAsync(source, target, _closed.Token);
            if (_closed.IsCancellationRequested) return;
            if (route.RequiresDownload && approvedDownload == null)
            {
                SetPendingDownload(route);
                SetStatus("Для перевода нужны языковые модели Mozilla.");
                return;
            }

            var downloading = approvedDownload != null;
            if (downloading)
                ShowDownloadProgress(new(0, route.DownloadSize));
            var transfer = new Progress<BergamotModels.TransferProgress>(bytes =>
            {
                if (!_closed.IsCancellationRequested && active && downloading) ShowDownloadProgress(bytes);
            });
            var status = new Progress<string>(message =>
            {
                if (_closed.IsCancellationRequested || !active) return;
                downloading = false;
                DownloadProgress.IsVisible = false;
                SetStatus(message);
            });
            var translated = await MessageTranslator.TranslateAsync(_text, route, approvedDownload != null, transfer, status, _closed.Token);
            if (_closed.IsCancellationRequested) return;
            SetResult(translated);
            SetStatus(string.IsNullOrWhiteSpace(translated) ? "Перевод оказался пустым. Проверьте язык оригинала." : null);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ex is not TranslationException) MessageTranslator.LogFailure("translation window", ex);
            if (!_closed.IsCancellationRequested)
                SetStatus(ex is TranslationException ? ex.Message : "Не удалось перевести сообщение. Попробуйте ещё раз.");
        }
        finally
        {
            active = false;
            _busy = false;
            if (!_closed.IsCancellationRequested)
            {
                DownloadProgress.IsVisible = false;
                SourceLanguage.IsEnabled = TargetLanguage.IsEnabled = RunTranslation.IsEnabled = true;
            }
        }
    }

    void SetPendingDownload(BergamotModels.Route? route)
    {
        _pendingDownload = route;
        RunTranslation.Content = route == null ? "Перевести" : "Скачать и перевести";
        DownloadDetails.IsVisible = route != null;
        if (route == null)
        {
            DownloadDetails.Text = null;
            return;
        }

        var missing = route.Steps.Where(step => step.Download != null).ToArray();
        var lines = new List<string>(missing.Length + 1);
        foreach (var step in missing)
        {
            var codes = step.Direction.Split('-');
            var from = TranslationLanguages.Find(codes[0])?.Name ?? codes[0];
            var to = TranslationLanguages.Find(codes[1])?.Name ?? codes[1];
            var download = step.Download!;
            var size = download.Size is { } bytes ? $" около {FormatBytes(bytes)}" : " размер неизвестен";
            lines.Add($"{from} → {to} ·{size}{(download.Repair ? " · повторная загрузка" : "")}");
        }
        if (missing.Length > 1 && route.DownloadSize is { } total)
            lines.Add($"Всего около {FormatBytes(total)}");
        DownloadDetails.Text = string.Join(Environment.NewLine, lines);
    }

    void ShowDownloadProgress(BergamotModels.TransferProgress progress)
    {
        DownloadProgress.IsVisible = true;
        var received = FormatBytes(progress.DownloadedBytes);
        if (progress.TotalBytes is { } total)
        {
            DownloadBar.IsIndeterminate = false;
            DownloadBar.Value = total > 0 ? Math.Min(100, 100.0 * progress.DownloadedBytes / total) : 0;
            DownloadedBytes.Text = $"Скачано {received} из {FormatBytes(total)}";
        }
        else
        {
            DownloadBar.IsIndeterminate = true;
            DownloadedBytes.Text = $"Скачано {received} · общий размер неизвестен";
        }
    }

    static string FormatBytes(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / (1024.0 * 1024):0.#} МиБ"
        : bytes >= 1024 ? $"{bytes / 1024.0:0.#} КиБ" : $"{bytes} Б";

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
