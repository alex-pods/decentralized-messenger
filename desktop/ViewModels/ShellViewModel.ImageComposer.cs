using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MessengerDesktop;

public partial class ShellViewModel
{
    internal const string ImageComposerOverlay = "image-composer";
    readonly Dictionary<string, ImageComposerDraft> _pendingImageSends = new();

    [ObservableProperty] ImageComposerDraft? _imageComposer;

    public bool CanOpenImageComposer => HasChat && Editing == null && !RelayArmed && !Busy && !AntispamRequired;

    [RelayCommand]
    void OpenImageComposer()
    {
        if (!CanOpenImageComposer || OverlayOpen || SelectedChat is not { } chat) return;

        ImageComposer = _pendingImageSends.GetValueOrDefault(chat.Id) ?? new(chat.Id, Draft, ReplyTo?.Id);
        Error = null;
        Overlay = ImageComposerOverlay;
    }

    void CloseImageComposer()
    {
        var composer = ImageComposer;
        ImageComposer = null;
        if (composer != null && !_pendingImageSends.ContainsKey(composer.ChatId))
            composer.Dispose();
    }

    [RelayCommand]
    async Task SendImages()
    {
        if (ImageComposer is not { CanSend: true } composer || SelectedChat is not { } chat ||
            chat.Id != composer.ChatId || !CanOpenImageComposer || _api.AntispamBlocked) return;

        var firstAttempt = composer.Attempt == null;
        var caption = composer.Caption?.Trim();
        var attempt = composer.Attempt ??= new(string.IsNullOrEmpty(caption) ? "Фото" : caption);
        var images = composer.Images.Select(image => image.Upload).ToArray();
        _pendingImageSends[chat.Id] = composer;
        composer.Error = null;
        composer.IsSending = true;
        var afterSequence = LastStoredMessage()?.Sequence ?? 0;
        List<AttachmentDto>? uploaded = null;
        var sent = false;
        try
        {
            attempt.MessageId ??= await _api.SendMessage(chat.Id, attempt.Text, composer.ReplyToId, attempt.ClientRef);
            uploaded = await _api.UploadImages(attempt.MessageId, images);
            if (!MatchesUpload(uploaded, attempt.MessageId, images))
                throw new InvalidOperationException("Сервер подтвердил другой набор вложений.");
            sent = true;
        }
        catch (Exception ex)
        {
            if (firstAttempt && attempt.MessageId == null &&
                ex is ApiException { Status: >= 400 and < 500 and not 408, Code: not "antispam_required" })
                composer.Attempt = null;
            composer.Error = attempt.MessageId == null ? Friendly(ex) : ex switch
            {
                HttpRequestException or TaskCanceledException => "Не удалось подтвердить отправку фото.",
                _ => $"Фото не подтверждено. {Friendly(ex)}"
            };

            if (ReferenceEquals(ImageComposer, composer) && ex is ApiException { Code: "antispam_required" })
                CloseOverlay();
        }
        finally
        {
            composer.IsSending = false;
            if (sent || composer.Attempt == null)
            {
                _pendingImageSends.Remove(chat.Id);
                if (!ReferenceEquals(ImageComposer, composer)) composer.Dispose();
            }
        }

        if (!sent || _closed) return;
        if (SelectedChat?.Id != chat.Id || Editing == null && Draft == composer.OriginalDraft && ReplyTo?.Id == composer.ReplyToId)
            CompleteCompose(chat.Id, composer.OriginalDraft, editing: false);
        if (ReferenceEquals(ImageComposer, composer)) CloseOverlay();
        if (SelectedChat is { } current && current.Id == chat.Id)
        {
            await MergeAfter(current, afterSequence);
            foreach (var attachment in uploaded!)
            {
                var evt = new WsEventDto { Type = "attachment_added", ChatId = chat.Id,
                    MessageId = attempt.MessageId, Attachment = attachment };
                Apply(evt);
            }
        }
        else await ReloadChats();
    }

    static bool MatchesUpload(
        IReadOnlyList<AttachmentDto> attachments, string messageId,
        IReadOnlyList<(string FileName, string ContentType, byte[] Bytes)> images) =>
        attachments.Count == images.Count && attachments.Zip(images).All(pair =>
            pair.First.MessageId == messageId &&
            pair.First.FileName == pair.Second.FileName &&
            pair.First.FileType == pair.Second.ContentType &&
            pair.First.FileSizeBytes == pair.Second.Bytes.LongLength);
}
