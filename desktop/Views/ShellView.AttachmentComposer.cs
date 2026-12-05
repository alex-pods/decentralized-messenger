using Avalonia.Controls;
using Avalonia.Interactivity;
using MessengerDesktop.Attachments.Composer;

namespace MessengerDesktop.Views;

public partial class ShellView
{
    AttachmentComposerView? _attachmentComposeView;

    void OnAttachClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor || _vm is not { CanOpenImageComposer: true, OverlayOpen: false } vm) return;
        var menu = CreateMenu();
        menu.Items.Add(new MenuItem { Header = "Фото", Command = vm.OpenImageComposerCommand });
        menu.Items.Add(new MenuItem { Header = "Файлы, видео и аудио", Command = vm.OpenAttachmentComposerCommand });
        anchor.ContextMenu = menu;
        menu.Closed += (_, _) => { if (ReferenceEquals(anchor.ContextMenu, menu)) anchor.ContextMenu = null; };
        menu.Open(anchor);
        e.Handled = true;
    }

    void SyncAttachmentComposer()
    {
        _attachmentComposeView?.Dispose();
        _attachmentComposeView = null;
        AttachmentComposerHost.Content = null;
        if (_vm is not { IsClosed: false, AttachmentComposer: { } draft } vm) return;
        var composer = new AttachmentComposerView(vm.ThemeApi, draft);
        composer.Cancelled += () =>
        {
            if (ReferenceEquals(vm.AttachmentComposer, draft)) vm.CloseOverlayCommand.Execute(null);
        };
        composer.Sent += async id => await vm.CompleteAttachmentSend(draft, id);
        AttachmentComposerHost.Content = _attachmentComposeView = composer;
    }
}
