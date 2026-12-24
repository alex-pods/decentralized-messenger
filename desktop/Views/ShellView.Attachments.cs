using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MessengerDesktop.Attachments.Viewer;

namespace MessengerDesktop.Views;

public partial class ShellView
{
    readonly Dictionary<long, CancellationTokenSource> _attachmentSaves = new();

    AttachmentCard? AttachmentCardFor(AttachmentDto attachment) => this.GetVisualDescendants().OfType<AttachmentCard>()
        .FirstOrDefault(c => c.DataContext is AttachmentDto file && file.Id == attachment.Id && file.MessageId == attachment.MessageId);

    void AddAttachmentActions(ContextMenu menu, MessageItem message)
    {
        if (message.IsDeleted || message.IsNotStored) return;
        var files = message.Attachments.Concat(message.Images).DistinctBy(a => a.Id).ToArray();
        if (files.Length == 0) return;
        MenuItem SaveEntry(AttachmentDto file, string title)
        {
            var item = new MenuItem { Header = title,
                IsEnabled = AttachmentCardFor(file)?.IsSaving != true && !_attachmentSaves.ContainsKey(file.Id) };
            item.Click += async (_, _) => await SaveAttachment(file);
            return item;
        }
        if (files.Length == 1) menu.Items.Add(SaveEntry(files[0], "Сохранить вложение…"));
        else
        {
            var submenu = new MenuItem { Header = "Сохранить вложение" };
            for (var i = 0; i < files.Length; i++)
            {
                var file = files[i];
                var kind = file.IsImage ? "Изображение" : AttachmentPresentation.Kind(file) switch
                {
                    AttachmentKind.Video => "Видео", AttachmentKind.Audio => "Аудио", _ => "Файл"
                };
                submenu.Items.Add(SaveEntry(file, $"{kind} {i + 1}"));
            }
            menu.Items.Add(submenu);
        }
        if (files.Any(f => AttachmentCardFor(f)?.IsSaving == true || _attachmentSaves.ContainsKey(f.Id)))
        {
            var cancel = new MenuItem { Header = "Отменить скачивание" };
            cancel.Click += (_, _) =>
            {
                foreach (var file in files)
                {
                    AttachmentCardFor(file)?.CancelDownload();
                    if (_attachmentSaves.TryGetValue(file.Id, out var load)) load.Cancel();
                }
            };
            menu.Items.Add(cancel);
        }
    }

    async Task SaveAttachment(AttachmentDto file)
    {
        if (AttachmentCardFor(file) is { } card) { await card.ChooseDestination(); return; }
        if (_vm is not { } vm || vm.SelectedChat is not { } chat || _attachmentSaves.ContainsKey(file.Id)) return;
        try
        {
            if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanSave: true } storage) return;
            var destination = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Сохранить вложение", SuggestedFileName = AttachmentPresentation.Name(file), ShowOverwritePrompt = true
            });
            if (destination == null || _vm != vm || vm.SelectedChat?.Id != chat.Id) return;
            using var load = new CancellationTokenSource();
            _attachmentSaves[file.Id] = load;
            try
            {
                var bytes = await vm.GetAttachmentBytes(file, load.Token);
                load.Token.ThrowIfCancellationRequested();
                await using var stream = await destination.OpenWriteAsync();
                stream.SetLength(0);
                await stream.WriteAsync(bytes, load.Token);
                await stream.FlushAsync(load.Token);
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested) { }
            finally { _attachmentSaves.Remove(file.Id); }
        }
        catch (Exception)
        {
            if (_vm == vm && vm.SelectedChat?.Id == chat.Id) vm.Error = "Не удалось сохранить вложение. Попробуйте снова.";
        }
    }

    void CancelAttachmentSaves()
    {
        foreach (var load in _attachmentSaves.Values) load.Cancel();
        foreach (var card in this.GetVisualDescendants().OfType<AttachmentCard>()) card.CancelDownload();
    }
}
