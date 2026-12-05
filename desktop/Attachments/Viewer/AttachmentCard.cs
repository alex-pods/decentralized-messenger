using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace MessengerDesktop.Attachments.Viewer;

public sealed class AttachmentCard : UserControl
{
    static readonly SemaphoreSlim PosterGate = new(1);
    readonly TextBlock _name = new() { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _details = new() { FontSize = 12 };
    readonly TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    readonly Image _poster = new() { Stretch = Stretch.UniformToFill, IsVisible = false };
    readonly MediaPlayButton _open = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly AttachmentPlayerView _audio = new() { Compact = true, IsVisible = false };
    readonly AttachmentPlayerView _inlineVideo = new() { InlineVideo = true, AutoPlay = true, IsVisible = false };
    readonly VideoPreviewSurface _video = new() { CornerRadius = new CornerRadius(8), ClipToBounds = true, Background = Brushes.Black };
    readonly StackPanel _file;
    CancellationTokenSource? _work, _posterLoad;
    WriteableBitmap? _posterBitmap;

    public AttachmentCard()
    {
        MaxWidth = 320;
        MinWidth = 200;
        Margin = new Thickness(0, 3);
        _details.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("LabelBrush"));
        _status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("LabelBrush"));
        _file = new StackPanel { Spacing = 3, Margin = new Thickness(0, 2, 0, 2), Children = { _name, _details } };
        _video.Child = new Grid { Children = { _poster, _open } };
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto") };
        root.Children.AddRange([_file, _video, _audio, _inlineVideo, _status]);
        Grid.SetRow(_status, 1);
        Content = root;
        DataContextChanged += (_, _) => Reset();
        AttachedToVisualTree += (_, _) => { Reset(); _ = LoadPoster(); };
        DetachedFromVisualTree += (_, _) => Clear();
        _open.Click += (_, e) =>
        {
            if (DataContext is AttachmentDto file && Model is { } model)
            {
                _posterLoad?.Cancel();
                _inlineVideo.Request = new(file, ct => model.GetAttachmentBytes(file, ct));
                _inlineVideo.IsVisible = true;
                _video.IsVisible = false;
            }
            e.Handled = true;
        };
    }

    ShellViewModel? Model => this.FindAncestorOfType<Views.ShellView>()?.DataContext as ShellViewModel;

    void Reset()
    {
        Clear();
        if (DataContext is not AttachmentDto file) return;
        _name.Text = "Файл";
        _details.Text = AttachmentPresentation.Details(file);
        var kind = AttachmentPresentation.Kind(file);
        _file.IsVisible = kind == AttachmentKind.File;
        _video.IsVisible = kind == AttachmentKind.Video;
        _audio.IsVisible = kind == AttachmentKind.Audio;
        if (kind == AttachmentKind.Audio && Model is { } model)
            _audio.Request = new(file, ct => model.GetAttachmentBytes(file, ct));
        ToolTip.SetTip(_video, "Воспроизвести видео");
    }

    public bool IsSaving => _work != null;
    public void CancelDownload() => _work?.Cancel();

    public async Task ChooseDestination()
    {
        if (_work != null || DataContext is not AttachmentDto file) return;
        try
        {
            if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanSave: true } storage) return;
            var destination = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Сохранить вложение", SuggestedFileName = AttachmentPresentation.Name(file), ShowOverwritePrompt = true
            });
            if (destination == null) return;
            if (DataContext != file || Model == null) return;
            await SaveTo(destination);
        }
        catch (Exception) { ShowStatus("Не удалось сохранить файл. Попробуйте снова."); }
    }

    public async Task SaveTo(IStorageFile destination)
    {
        if (_work != null || DataContext is not AttachmentDto file || Model is not { } model) return;
        using var work = new CancellationTokenSource();
        _work = work;
        ShowStatus("Скачиваем файл…");
        try
        {
            var bytes = await model.GetAttachmentBytes(file, work.Token);
            work.Token.ThrowIfCancellationRequested();
            // Open the destination only after download succeeded, preserving an existing file on network failure.
            await using var stream = await destination.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(bytes, work.Token);
            await stream.FlushAsync(work.Token);
            if (ReferenceEquals(_work, work)) ShowStatus("Файл сохранён");
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            if (ReferenceEquals(_work, work)) ShowStatus("Скачивание отменено");
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_work, work)) ShowStatus(ex is ApiException { Status: 401 or 403 or 404 }
                ? "Файл больше недоступен." : "Не удалось сохранить файл. Попробуйте снова.");
        }
        finally
        {
            if (ReferenceEquals(_work, work)) _work = null;
        }
    }

    async Task LoadPoster()
    {
        if (DataContext is not AttachmentDto file || AttachmentPresentation.Kind(file) != AttachmentKind.Video || Model is not { } model) return;
        using var load = new CancellationTokenSource();
        _posterLoad = load;
        AttachmentPlayback? player = null;
        var entered = false;
        try
        {
            await PosterGate.WaitAsync(load.Token);
            entered = true;
            var bytes = await model.GetAttachmentBytes(file, load.Token);
            player = await AttachmentPlayback.Open(bytes, video: true, load.Token);
            load.Token.ThrowIfCancellationRequested();
            _posterBitmap = player.CreateFrame();
            player.CopyFrame(_posterBitmap);
            _poster.Source = _posterBitmap;
            _poster.IsVisible = true;
            _video.Aspect = (double)player.Width / player.Height;
            _video.InvalidateMeasure();
        }
        catch (Exception) { /* The file card and playback button remain available if no poster can be decoded. */ }
        finally
        {
            if (player != null) await Task.Run(player.Dispose);
            if (entered) PosterGate.Release();
            if (ReferenceEquals(_posterLoad, load)) _posterLoad = null;
        }
    }

    void ShowStatus(string text) { _status.Text = text; _status.IsVisible = true; }

    void Clear()
    {
        _inlineVideo.Request = null;
        _inlineVideo.IsVisible = false;
        _audio.Request = null;
        _audio.IsVisible = false;
        _work?.Cancel();
        _work = null;
        _posterLoad?.Cancel();
        _posterLoad = null;
        _poster.Source = null;
        _poster.IsVisible = false;
        _posterBitmap?.Dispose();
        _posterBitmap = null;
        _status.IsVisible = false;
    }

    sealed class VideoPreviewSurface : Border
    {
        public double Aspect { get; set; } = 16d / 9;
        protected override Size MeasureOverride(Size availableSize)
        {
            var width = Math.Min(320, availableSize.Width);
            var size = new Size(width, Math.Clamp(width / Aspect, 100, 220));
            base.MeasureOverride(size);
            return size;
        }
    }
}
