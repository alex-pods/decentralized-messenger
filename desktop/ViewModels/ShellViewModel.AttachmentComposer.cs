using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MessengerDesktop.Attachments.Composer;

namespace MessengerDesktop;

public partial class ShellViewModel
{
    internal const string AttachmentComposerOverlay = "attachment-composer";
    readonly Dictionary<string, AttachmentDraft> _pendingAttachmentSends = new();
    [ObservableProperty] AttachmentDraft? _attachmentComposer;

    [RelayCommand]
    void OpenAttachmentComposer()
    {
        if (_closed || !CanOpenImageComposer || OverlayOpen || SelectedChat is not { } chat) return;
        AttachmentComposer = _pendingAttachmentSends.GetValueOrDefault(chat.Id) ??
            new AttachmentDraft(_api, chat.Id, Draft, ReplyTo?.Id) { AfterSequence = LastStoredMessage()?.Sequence ?? 0 };
        Error = null;
        Overlay = AttachmentComposerOverlay;
    }

    void CloseAttachmentComposer()
    {
        if (AttachmentComposer is not { } composer) return;
        AttachmentComposer = null;
        if (!_closed && composer.Locked) _pendingAttachmentSends[composer.ChatId] = composer;
        else composer.Clear();
    }

    internal async Task CompleteAttachmentSend(AttachmentDraft composer, string messageId)
    {
        if (_closed) return;
        _pendingAttachmentSends.Remove(composer.ChatId);
        if (SelectedChat?.Id != composer.ChatId ||
            Editing == null && Draft == composer.OriginalText && (ReplyTo == null || ReplyTo.Id == composer.ReplyToId))
            CompleteCompose(composer.ChatId, composer.OriginalText, editing: false);
        if (ReferenceEquals(AttachmentComposer, composer))
        {
            AttachmentComposer = null;
            CloseOverlay();
        }
        composer.Clear();
        if (SelectedChat is { } chat && chat.Id == composer.ChatId)
            await MergeAfter(chat, composer.AfterSequence);
        else await ReloadChats();
    }
}
