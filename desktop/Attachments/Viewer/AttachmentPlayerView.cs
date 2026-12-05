using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MessengerDesktop.Attachments.Viewer;

public sealed class AttachmentPlayerView : UserControl
{
    static WeakReference<AttachmentPlayerView>? _audible;
    public static readonly StyledProperty<MediaViewerRequest?> RequestProperty =
        AvaloniaProperty.Register<AttachmentPlayerView, MediaViewerRequest?>(nameof(Request));
    public MediaViewerRequest? Request { get => GetValue(RequestProperty); set => SetValue(RequestProperty, value); }
    public bool Compact { get; init; }
    public bool InlineVideo { get; init; }
    public bool AutoPlay { get; init; }
    readonly Image _video = new() { Stretch = Stretch.Uniform, MaxHeight = 300, IsVisible = false };
    readonly PlaybackSurface _videoSurface = new() { CornerRadius = new CornerRadius(8), ClipToBounds = true, IsVisible = false };
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, IsVisible = false };
    readonly TextBlock _name = new() { FontSize = 13, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _time = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    readonly MediaPlayButton _play = new();
    readonly Button _retry = new() { Content = "Повторить", IsVisible = false };
    readonly Slider _seek = new MediaSeekSlider { Minimum = 0, Maximum = 1, IsEnabled = false };
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    CancellationTokenSource? _load;
    AttachmentPlayback? _player;
    WriteableBitmap? _frame;
    bool _updating;

    public AttachmentPlayerView()
    {
        _retry.Classes.Add("secondaryAction");
        _time.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("LabelBrush"));
        _status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("LabelBrush"));
        var controls = new Grid { ColumnDefinitions = new ColumnDefinitions("48,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto") };
        Grid.SetRowSpan(_play, 3);
        _play.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_name, 1);
        Grid.SetColumn(_seek, 1); Grid.SetRow(_seek, 1);
        Grid.SetColumn(_time, 1); Grid.SetRow(_time, 2);
        foreach (var control in new Control[] { _name, _seek, _time }) control.Margin = new Thickness(10, 0, 0, 0);
        controls.Children.AddRange([_play, _name, _seek, _time]);
        _videoSurface.Child = _video;
        Content = new StackPanel { Spacing = 8, Children = { _videoSurface, controls, _status, _retry } };
        Avalonia.Automation.AutomationProperties.SetName(_seek, "Позиция воспроизведения");
        _play.Click += async (_, e) =>
        {
            e.Handled = true;
            if (_player == null) { await Load(startPlaying: true); return; }
            try
            {
                if (_audible?.TryGetTarget(out var previous) == true && previous != this) previous._player?.Pause();
                _audible = new(this);
                _player?.Toggle();
                Refresh();
            }
            catch (Exception) { Fail("Не удалось воспроизвести файл."); }
        };
        _retry.Click += async (_, _) => await Load(startPlaying: Compact || AutoPlay);
        _seek.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty && !_updating) _player?.Seek((long)_seek.Value);
        };
        _timer.Tick += (_, _) => Refresh();
        AttachedToVisualTree += (_, _) => Configure();
        DetachedFromVisualTree += (_, _) => Clear();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RequestProperty || change.Property == IsVisibleProperty)
        {
            Configure();
        }
    }

    void Configure()
    {
        Clear();
        if (Request is not { } request || !IsVisible || this.GetVisualRoot() == null) return;
        _name.IsVisible = false;
        _time.Text = AttachmentPresentation.Size(request.Attachment.FileSizeBytes);
        _play.IsEnabled = true;
        _video.MaxHeight = InlineVideo ? 220 : 300;
        _videoSurface.Inline = InlineVideo;
        if (!Compact) _ = Load(startPlaying: AutoPlay);
    }

    async Task Load(bool startPlaying = false)
    {
        Clear();
        if (Request is not { } request) return;
        using var load = new CancellationTokenSource();
        _load = load;
        Status("Скачиваем вложение…");
        try
        {
            var bytes = await request.LoadBytes(load.Token);
            load.Token.ThrowIfCancellationRequested();
            Status("Подготавливаем воспроизведение…");
            var player = await AttachmentPlayback.Open(bytes, AttachmentPresentation.Kind(request.Attachment) == AttachmentKind.Video, load.Token);
            if (load.IsCancellationRequested) { await Task.Run(player.Dispose); return; }
            _player = player;
            if (player.Width > 0)
            {
                _frame = player.CreateFrame();
                _video.Source = _frame;
                _video.IsVisible = true;
                _videoSurface.IsVisible = true;
                _videoSurface.Aspect = (double)player.Width / player.Height;
                _videoSurface.InvalidateMeasure();
            }
            Status("");
            _play.IsEnabled = true;
            if (startPlaying)
            {
                if (_audible?.TryGetTarget(out var previous) == true && previous != this) previous._player?.Pause();
                _audible = new(this);
                player.Toggle();
            }
            Refresh();
            _timer.Start();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!load.IsCancellationRequested) Fail(ex is ApiException { Status: 401 or 403 or 404 }
                ? "Вложение больше недоступно." : "Не удалось открыть медиафайл. Проверьте формат или повторите загрузку.");
        }
        finally { if (ReferenceEquals(_load, load)) _load = null; }
    }

    void Refresh()
    {
        if (_player is not { } player) return;
        if (player.Failed) { Fail("Ошибка воспроизведения. Файл повреждён или формат не поддерживается."); return; }
        if (_frame != null && player.CopyFrame(_frame)) _video.InvalidateVisual();
        _play.SetState(player.IsPlaying, player.Ended);
        _updating = true;
        _seek.Maximum = Math.Max(1, player.Duration);
        _seek.Value = Math.Min(player.Position, _seek.Maximum);
        _seek.IsEnabled = player.CanSeek && player.Duration > 0;
        _updating = false;
        _time.Text = Compact
            ? $"{Clock(player.IsPlaying || player.Position > 0 ? player.Position : player.Duration)} · {AttachmentPresentation.Size(Request!.Attachment.FileSizeBytes)}"
            : $"{Clock(player.Position)} / {Clock(player.Duration)}";
    }

    static string Clock(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }

    void Status(string text) { _status.Text = text; _status.IsVisible = text.Length > 0; }

    void Fail(string text)
    {
        Clear();
        Status(text);
        _retry.IsVisible = true;
    }

    void Clear()
    {
        _load?.Cancel();
        _load = null;
        _timer.Stop();
        var old = _player;
        _player = null;
        if (old != null) _ = Task.Run(old.Dispose);
        _video.Source = null;
        _video.IsVisible = false;
        _videoSurface.IsVisible = false;
        _frame?.Dispose();
        _frame = null;
        _play.IsEnabled = false;
        _play.SetState(false);
        _seek.IsEnabled = false;
        _retry.IsVisible = false;
        _time.Text = "";
        Status("");
    }

    sealed class PlaybackSurface : Border
    {
        public bool Inline { get; set; }
        public double Aspect { get; set; } = 16d / 9;
        protected override Size MeasureOverride(Size availableSize)
        {
            if (!Inline) return base.MeasureOverride(availableSize);
            var width = Math.Min(320, availableSize.Width);
            var size = new Size(width, Math.Clamp(width / Aspect, 100, 220));
            base.MeasureOverride(size);
            return size;
        }
    }
}
