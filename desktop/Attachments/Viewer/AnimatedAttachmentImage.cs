using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SkiaSharp;

namespace MessengerDesktop.Attachments.Viewer;

public sealed class AnimatedAttachmentImage : Image
{
    public static readonly StyledProperty<byte[]?> AnimationBytesProperty =
        AvaloniaProperty.Register<AnimatedAttachmentImage, byte[]?>(nameof(AnimationBytes));
    public byte[]? AnimationBytes { get => GetValue(AnimationBytesProperty); set => SetValue(AnimationBytesProperty, value); }
    public bool HasAnimation { get; private set; }
    public bool IsPlaying { get; private set; }
    public event Action? PlaybackChanged;
    readonly DispatcherTimer _timer = new();
    GifFrames? _frames;
    Bitmap? _frame;
    int _index, _generation;
    bool _decoding;

    public AnimatedAttachmentImage()
    {
        _timer.Tick += async (_, _) => await Advance();
        DetachedFromVisualTree += (_, _) => Clear();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AnimationBytesProperty)
        {
            Clear();
            HasAnimation = false;
            if (AnimationBytes is { Length: >= 6 } bytes && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F')
            {
                using var data = SKData.CreateCopy(bytes);
                using var codec = SKCodec.Create(data);
                HasAnimation = codec?.FrameCount > 1;
            }
            ToolTip.SetTip(this, HasAnimation ? "GIF · нажмите для запуска или паузы" : null);
            PlaybackChanged?.Invoke();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (HasAnimation && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _ = Toggle();
            e.Handled = true;
        }
        base.OnPointerPressed(e);
    }

    public async Task Toggle()
    {
        if (!HasAnimation) return;
        IsPlaying = !IsPlaying;
        PlaybackChanged?.Invoke();
        if (!IsPlaying) { _timer.Stop(); return; }
        await Advance();
    }

    async Task Advance()
    {
        _timer.Stop();
        if (_decoding || !IsPlaying || AnimationBytes is not { } bytes) return;
        _decoding = true;
        var generation = _generation;
        try
        {
            if (_frames == null)
            {
                var frames = await Task.Run(() => new GifFrames(bytes));
                if (generation != _generation) { frames.Dispose(); return; }
                _frames = frames;
            }
            var decoder = _frames;
            var index = _index;
            var next = await Task.Run(() => decoder.Read(index));
            if (generation != _generation) { next.Bitmap.Dispose(); return; }
            var previous = _frame;
            _frame = next.Bitmap;
            SetCurrentValue(SourceProperty, _frame);
            previous?.Dispose();
            _index = (index + 1) % decoder.Count;
            _timer.Interval = next.Delay;
            if (IsPlaying) _timer.Start();
        }
        catch (Exception)
        {
            if (generation == _generation)
            {
                IsPlaying = false;
                ToolTip.SetTip(this, "Не удалось воспроизвести GIF. Статичное превью остаётся доступно.");
                PlaybackChanged?.Invoke();
            }
        }
        finally
        {
            _decoding = false;
            // A new binding may have replaced the GIF while its previous frame was decoding.
            if (generation != _generation && IsPlaying) _ = Advance();
        }
    }

    public void Clear()
    {
        ++_generation;
        _timer.Stop();
        IsPlaying = false;
        _index = 0;
        _frames?.Dispose();
        _frames = null;
        if (_frame != null)
        {
            SetCurrentValue(SourceProperty, null);
            _frame.Dispose();
            _frame = null;
        }
        PlaybackChanged?.Invoke();
    }
}
