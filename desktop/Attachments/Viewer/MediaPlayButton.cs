using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace MessengerDesktop.Attachments.Viewer;

/// <summary>The same accent-aware play/pause control for audio and video.</summary>
public sealed class MediaPlayButton : Button
{
    static readonly Bitmap Play = LoadGlyph("play.png");
    static readonly Bitmap Pause = LoadGlyph("pause.png");
    readonly Border _icon = new() { Width = 48, Height = 48 };
    readonly Border _circle;
    string _action = "";

    public MediaPlayButton()
    {
        Width = Height = 48;
        MinWidth = MinHeight = 48;
        Padding = new Thickness(0);
        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        _icon.Bind(Border.BackgroundProperty, new DynamicResourceExtension("ActionTextBrush"));
        _icon.HorizontalAlignment = HorizontalAlignment.Center;
        _icon.VerticalAlignment = VerticalAlignment.Center;
        _circle = new Border { CornerRadius = new CornerRadius(24), Child = new Grid { Children = { _icon } } };
        _circle.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AccentBrush"));
        _circle.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("FocusBrush"));
        Template = new FuncControlTemplate<Button>((_, _) => _circle);
        SetState(false);
    }

    public void SetState(bool playing, bool ended = false)
    {
        var action = playing ? "Пауза" : ended ? "Повторить" : "Воспроизвести";
        if (action == _action) return;
        _action = action;
        _icon.OpacityMask = new ImageBrush(playing ? Pause : Play) { Stretch = Stretch.Uniform };
        AutomationProperties.SetName(this, action);
        ToolTip.SetTip(this, action);
    }

    // Keep the supplied PNGs unchanged. Use their white symbols as masks, so the
    // rounded glyphs retain their alignment while the circle follows the theme accent.
    static Bitmap LoadGlyph(string name)
    {
        using var stream = AssetLoader.Open(new Uri("avares://MessengerDesktop/Assets/Media/" + name));
        using var source = SKBitmap.Decode(stream) ?? throw new InvalidDataException("Не удалось загрузить значок.");
        var left = source.Width; var top = source.Height; var right = 0; var bottom = 0;
        for (var y = 0; y < source.Height; y++)
        for (var x = 0; x < source.Width; x++)
        {
            var color = source.GetPixel(x, y);
            if (color.Alpha > 0 && color.Blue > color.Red + 40)
            { left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x); bottom = Math.Max(bottom, y); }
        }
        if (left > right || top > bottom) { left = top = 0; right = source.Width - 1; bottom = source.Height - 1; }
        using var mask = new SKBitmap(right - left + 1, bottom - top + 1);
        for (var y = 0; y < mask.Height; y++)
        for (var x = 0; x < mask.Width; x++)
        {
            var color = source.GetPixel(x + left, y + top);
            var white = Math.Min(color.Red, Math.Min(color.Green, color.Blue));
            var alpha = (byte)(Math.Clamp((white - 90) / 140d, 0, 1) * color.Alpha);
            mask.SetPixel(x, y, new SKColor(255, 255, 255, alpha));
        }
        using var encoded = mask.Encode(SKEncodedImageFormat.Png, 100);
        using var bytes = new MemoryStream(encoded.ToArray());
        return new Bitmap(bytes);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_circle == null) return;
        _circle.Opacity = !IsEnabled ? .45 : IsPressed ? .75 : IsPointerOver ? .9 : 1;
        _circle.BorderThickness = IsFocused ? new Thickness(2) : default;
    }
}
