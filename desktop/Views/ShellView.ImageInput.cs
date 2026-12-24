using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace MessengerDesktop.Views;

public partial class ShellView
{
    void OnComposerDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = _vm is { CanOpenImageComposer: true, OverlayOpen: false } &&
                        e.Data.GetFiles()?.OfType<IStorageFile>().Any() == true
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    async void OnComposerDrop(object? sender, DragEventArgs e)
    {
        if (_vm is not { CanOpenImageComposer: true, OverlayOpen: false } vm) return;
        var files = e.Data.GetFiles()?.OfType<IStorageFile>().ToArray();
        if (files is not { Length: > 0 }) return;
        e.Handled = true;
        await OpenImageFiles(vm, files);
    }

    async void OnComposerPaste(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || e.KeyModifiers is not (KeyModifiers.Control or KeyModifiers.Meta) ||
            _vm is not { CanOpenImageComposer: true, OverlayOpen: false } vm ||
            vm.SelectedChat is not { } chat || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;

        e.Handled = true;
        try
        {
            var formats = await clipboard.GetFormatsAsync();
            if (!SameComposer(vm, chat.Id)) return;
            if (formats.Contains(DataFormats.Files, StringComparer.Ordinal) &&
                await clipboard.GetDataAsync(DataFormats.Files) is IEnumerable<IStorageItem> items)
            {
                var files = items.OfType<IStorageFile>().ToArray();
                if (files.Length > 0)
                {
                    if (SameComposer(vm, chat.Id)) await OpenImageFiles(vm, files);
                    else foreach (var file in files) file.Dispose();
                    return;
                }
            }
            var png = formats.FirstOrDefault(format => format is "PNG" or "image/png");
            if (png != null && await clipboard.GetDataAsync(png) is byte[] bytes && SameComposer(vm, chat.Id))
            {
                vm.OpenImageComposerCommand.Execute(null);
                if (vm.ImageComposer is { } composer) await composer.AddPastedImage(bytes);
                return;
            }
            var text = await clipboard.GetTextAsync();
            if (text != null && SameComposer(vm, chat.Id) && ComposerInput.IsFocused)
                ComposerInput.SelectedText = text;
        }
        catch (Exception)
        {
            if (SameComposer(vm, chat.Id)) vm.Error = "Не удалось прочитать буфер обмена.";
        }
    }

    bool SameComposer(ShellViewModel vm, string id) =>
        ReferenceEquals(_vm, vm) && !vm.IsClosed && vm.SelectedChat?.Id == id &&
        vm.CanOpenImageComposer && !vm.OverlayOpen;

    async Task OpenImageFiles(ShellViewModel vm, IStorageFile[] files)
    {
        if (files.Any(file => Path.GetExtension(file.Name).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp")))
        {
            vm.OpenAttachmentComposerCommand.Execute(null);
            if (_attachmentComposeView is { } attachments)
                await attachments.ChooseFiles(() => Task.FromResult<IReadOnlyList<IStorageFile>>(files));
            else foreach (var file in files) file.Dispose();
            return;
        }
        vm.OpenImageComposerCommand.Execute(null);
        if (vm.ImageComposer is { CanChoose: true } composer)
            await composer.ChooseImages(() => Task.FromResult<IReadOnlyList<IStorageFile>>(files));
        else
            foreach (var file in files) file.Dispose();
    }
}
