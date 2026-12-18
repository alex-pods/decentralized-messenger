using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NAudio.Wave;

namespace MessengerDesktop.Attachments.Composer;

/// <summary>One compose session for the supplied chat. Removal from the visual tree ends the session.</summary>
public partial class AttachmentComposerView : UserControl, IDisposable
{
    private readonly MessengerClient _client;
    private readonly AttachmentDraft _draft;
    private readonly IVoiceAudio _audio;
    private readonly bool _ownsDraft;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _closed, _selecting, _recording, _stopping, _discard, _playing;
    private TimeSpan _duration;

    public event Action? Cancelled;
    public event Action<string>? Sent;

    public AttachmentComposerView(MessengerClient client, string chatId, string originalText, string? replyToId = null)
        : this(client, chatId, originalText, replyToId, new WindowsVoiceAudio()) { }

    internal AttachmentComposerView(MessengerClient client, string chatId, string originalText, string? replyToId,
        IVoiceAudio audio)
        : this(client, new AttachmentDraft(client, chatId, originalText, replyToId), audio, true) { }

    internal AttachmentComposerView(MessengerClient client, AttachmentDraft draft, IVoiceAudio? audio = null)
        : this(client, draft, audio ?? new WindowsVoiceAudio(), false) { }

    private AttachmentComposerView(MessengerClient client, AttachmentDraft draft, IVoiceAudio audio, bool ownsDraft)
    {
        _client = client;
        _audio = audio;
        _draft = draft;
        _ownsDraft = ownsDraft;
        InitializeComponent();
        FileList.ItemsSource = _draft.Files;
        CaptionBox.Text = draft.Caption;
        if (draft.Voice)
        {
            using var reader = new WaveFileReader(new MemoryStream(draft.Files[0].Bytes, writable: false));
            _duration = reader.TotalTime;
            ShowDuration();
        }
        _draft.SendingChanged += SendingChanged;
        _client.AntispamChanged += AntispamChanged;
        _audio.Recorded += Recorded;
        _audio.PreviewEnded += PreviewEnded;
        _timer.Tick += Tick;
        Refresh();
    }

    private bool Idle => !_closed && !_selecting && !_recording && !_draft.Sending;
    private bool Editable => Idle && !_draft.Locked;
    private void SendingChanged() => Dispatcher.UIThread.Post(Refresh);
    internal bool FocusFirstAction() => Choose.Focus() || SendButton.Focus();
    private void AntispamChanged(bool _) => Dispatcher.UIThread.Post(Refresh);

    private void Refresh()
    {
        if (_closed) return;
        Choose.IsEnabled = Editable && !_draft.Voice && _draft.Files.Count < AttachmentDraft.MaxFiles;
        Record.IsEnabled = Editable && _draft.Files.Count == 0;
        Stop.IsVisible = Discard.IsVisible = _recording;
        Stop.IsEnabled = Discard.IsEnabled = !_stopping;
        Preview.IsVisible = _draft.Voice;
        Preview.IsEnabled = Idle;
        Preview.Content = _playing ? "Остановить прослушивание" : "Прослушать";
        DurationLabel.IsVisible = _recording || _draft.Voice;
        FileList.IsEnabled = Editable;
        CaptionBox.IsReadOnly = _draft.Locked || _draft.Sending;
        Cancel.IsEnabled = !_draft.Sending;
        SendButton.IsEnabled = Idle && _draft.CanSend;
        SendButton.Content = _draft.Sending ? "Отправляем…" : _draft.Locked ? "Повторить" : "Отправить";
        Status.Text = _client.AntispamBlocked ? "Для отправки пройдите проверку антиспама."
            : _draft.Caption.Length > AttachmentDraft.MaxCaption ? "Подпись длиннее 4096 символов."
            : _selecting ? "Чтение файлов…" : _draft.Locked && !_draft.Sending ? "Повтор отправит тот же пакет." : null;
        Status.IsVisible = !string.IsNullOrEmpty(Status.Text);
        ErrorLabel.IsVisible = !string.IsNullOrEmpty(ErrorLabel.Text);
    }

    private void CaptionChanged(object? sender, TextChangedEventArgs e)
    {
        if (_closed || SendButton == null) return;
        _draft.SetCaption(CaptionBox.Text ?? "");
        Refresh();
    }

    private async void ChooseClicked(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage)
        {
            ErrorLabel.Text = "Системное окно выбора файлов недоступно.";
            Refresh();
            return;
        }
        await ChooseFiles(() => storage.OpenFilePickerAsync(new() { Title = "Выберите файлы", AllowMultiple = true }));
    }

    internal async Task ChooseFiles(Func<Task<IReadOnlyList<IStorageFile>>> pick)
    {
        if (!Editable || _draft.Voice) return;
        _selecting = true;
        ErrorLabel.Text = null;
        Refresh();
        var ct = _lifetime.Token;
        IReadOnlyList<IStorageFile> files = [];
        try
        {
            files = await pick();
            ct.ThrowIfCancellationRequested();
            if (_draft.Files.Count + files.Count > AttachmentDraft.MaxFiles)
                throw new InvalidDataException("Можно выбрать до 10 файлов.");
            List<SelectedFile> batch = [];
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                await using var stream = await file.OpenReadAsync();
                batch.Add(await AttachmentDraft.ReadFile(file.Name, stream, ct));
            }
            if (!_closed) _draft.Add(batch);
        }
        catch (Exception ex) { if (!_closed) ErrorLabel.Text = ex.Message; }
        finally
        {
            foreach (var file in files) file.Dispose();
            _selecting = false;
            Refresh();
        }
    }

    private void RemoveClicked(object? sender, RoutedEventArgs e)
    {
        if (!Editable || sender is not Button { DataContext: SelectedFile file }) return;
        StopPreview();
        _draft.Remove(file);
        ErrorLabel.Text = null;
        Refresh();
    }

    private void RecordClicked(object? sender, RoutedEventArgs e)
    {
        if (!Editable || _draft.Files.Count != 0) return;
        ErrorLabel.Text = null;
        try
        {
            _audio.Record();
            _recording = true;
            _discard = _stopping = false;
            Tick(null, EventArgs.Empty);
            _timer.Start();
        }
        catch (Exception ex) { ErrorLabel.Text = $"Не удалось открыть микрофон. Проверьте устройство и разрешение на запись. {ex.Message}"; }
        Refresh();
    }

    private void Tick(object? sender, EventArgs e)
    {
        _duration = _audio.Duration;
        ShowDuration();
    }

    private void ShowDuration() => DurationLabel.Text = $"{(_recording ? "Запись" : "Голосовое сообщение")} · {_duration:mm\\:ss}";

    private void StopClicked(object? sender, RoutedEventArgs e) => EndRecording(false);
    private void DiscardClicked(object? sender, RoutedEventArgs e) => EndRecording(true);

    private void EndRecording(bool discard)
    {
        if (!_recording || _stopping || _closed) return;
        _discard = discard;
        _stopping = true;
        try { _audio.StopRecording(); }
        catch (Exception ex)
        {
            _audio.Dispose();
            Recorded(null, ex);
        }
        Refresh();
    }

    private void Recorded(byte[]? wav, Exception? error)
    {
        if (_closed || !_recording) return;
        _timer.Stop();
        _recording = _stopping = false;
        if (error != null) ErrorLabel.Text = $"Ошибка записи. {error.Message}";
        else if (!_discard)
        {
            if (wav is not { Length: > 0 }) ErrorLabel.Text = "Микрофон не записал звук.";
            else
            {
                using var reader = new WaveFileReader(new MemoryStream(wav, writable: false));
                _duration = reader.TotalTime;
                _draft.Add([new("voice.wav", "audio/wav", wav)], voice: true);
                ShowDuration();
            }
        }
        Refresh();
    }

    private void PreviewClicked(object? sender, RoutedEventArgs e)
    {
        if (!Idle || !_draft.Voice) return;
        ErrorLabel.Text = null;
        try
        {
            if (_playing) StopPreview();
            else { _audio.Play(_draft.Files[0].Bytes); _playing = true; }
        }
        catch (Exception ex) { ErrorLabel.Text = $"Не удалось воспроизвести запись. {ex.Message}"; }
        Refresh();
    }

    private void StopPreview()
    {
        _audio.StopPreview();
        _playing = false;
    }

    private void PreviewEnded(Exception? error)
    {
        _playing = false;
        if (error != null) ErrorLabel.Text = $"Ошибка воспроизведения. {error.Message}";
        Refresh();
    }

    private async void SendClicked(object? sender, RoutedEventArgs e)
    {
        if (!Idle) return;
        _draft.SetCaption(CaptionBox.Text ?? "");
        if (!_draft.CanSend) { Refresh(); return; }
        ErrorLabel.Text = null;
        string? id;
        try
        {
            StopPreview();
            var send = _draft.Send(_lifetime.Token);
            Refresh();
            id = await send;
        }
        catch (Exception ex)
        {
            if (!_closed) ErrorLabel.Text = $"Отправку не удалось подтвердить. {ex.Message}";
            Refresh();
            return;
        }
        if (_closed || id == null) return;
        Dispose();
        Sent?.Invoke(id);
    }

    private void CancelClicked(object? sender, RoutedEventArgs e)
    {
        if (_closed || _draft.Sending) return;
        Dispose();
        Cancelled?.Invoke();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Dispose();
        base.OnDetachedFromVisualTree(e);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        IsEnabled = false;
        _client.AntispamChanged -= AntispamChanged;
        _draft.SendingChanged -= SendingChanged;
        _timer.Stop();
        _timer.Tick -= Tick;
        _audio.Recorded -= Recorded;
        _audio.PreviewEnded -= PreviewEnded;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _audio.Dispose();
        if (_ownsDraft) _draft.Clear();
    }
}
