using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using MessengerDesktop.Attachments.Viewer;

namespace MessengerDesktop;

/// <summary>Loads a thumbnail only while its message is attached to the view.</summary>
public sealed class MessageImagePreview : Button
{
    readonly AnimatedAttachmentImage _image = new() { Stretch = Stretch.UniformToFill };
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), FontSize = 12 };
    readonly Border _more = new()
    {
        Background = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)),
        IsVisible = false,
        Child = new TextBlock { Foreground = Brushes.White, FontSize = 28, FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
    };
    CancellationTokenSource? _load;
    Bitmap? _bitmap;
    bool _attached;

    public MessageImagePreview()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Padding = new Thickness(0);
        MinWidth = MinHeight = 0;
        ClipToBounds = true;
        Content = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true,
            Child = new Grid { ClipToBounds = true, Children = { _image, _status, _more } } };
        _image.PlaybackChanged += () =>
        {
            if (!_image.HasAnimation)
            {
                if (_image.Source != null) _status.IsVisible = false;
                return;
            }
            _status.Text = _image.IsPlaying ? "GIF · Ⅱ" : "GIF · ▶";
            _status.IsVisible = true;
            _status.VerticalAlignment = VerticalAlignment.Bottom;
        };
        DataContextChanged += (_, _) => { if (_attached) Load(); };
        Click += (_, e) =>
        {
            if (_image.HasAnimation) { _ = _image.Toggle(); e.Handled = true; return; }
            var message = this.GetVisualAncestors().OfType<ItemsControl>()
                .Select(c => c.DataContext).OfType<MessageItem>().FirstOrDefault();
            var vm = this.FindAncestorOfType<Views.ShellView>()?.DataContext as ShellViewModel;
            if (message != null) vm?.ShowImagesCommand.Execute(message);
            e.Handled = true;
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Load();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Clear();
        base.OnDetachedFromVisualTree(e);
    }

    async void Load()
    {
        Clear();
        if (DataContext is not AttachmentDto attachment ||
            this.FindAncestorOfType<Views.ShellView>()?.DataContext is not ShellViewModel vm) return;
        var cancellation = _load = new CancellationTokenSource();
        var ct = cancellation.Token;
        var message = this.GetVisualAncestors().OfType<ItemsControl>()
            .Select(c => c.DataContext).OfType<MessageItem>().FirstOrDefault();
        var remaining = message != null && message.Images.Count > 4 && message.Images[3].Id == attachment.Id
            ? message.Images.Count - 4 : 0;
        _more.IsVisible = remaining > 0;
        ((TextBlock)_more.Child!).Text = "+" + remaining;
        _status.Text = "Загрузка картинки…";
        _status.IsVisible = true;
        Avalonia.Automation.AutomationProperties.SetName(this, "Открыть картинку: " + attachment.FileName);
        try
        {
            var bytes = await vm.GetImageBytes(attachment, ct);
            var bitmap = await Task.Run(() => ImagePreviewItem.Decode(bytes, 480), ct);
            if (ct.IsCancellationRequested) { bitmap.Dispose(); return; }
            _image.Source = _bitmap = bitmap;
            _status.IsVisible = false;
            _image.AnimationBytes = bytes.Length >= 3 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' ? bytes : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested)
                _status.Text = "Картинка недоступна. Нажмите, чтобы открыть повторно.";
        }
    }

    void Clear()
    {
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
        _image.AnimationBytes = null;
        _image.Clear();
        _image.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
        _status.VerticalAlignment = VerticalAlignment.Top;
    }
}
