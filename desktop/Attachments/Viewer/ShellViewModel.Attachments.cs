using CommunityToolkit.Mvvm.ComponentModel;
using MessengerDesktop.Attachments.Viewer;

namespace MessengerDesktop;

public partial class ShellViewModel
{
    [ObservableProperty] MediaViewerRequest? _mediaViewer;

    internal Task<byte[]> GetImageBytes(AttachmentDto attachment, CancellationToken ct) => GetAttachmentBytes(attachment, ct);

    internal void OpenMediaAttachment(AttachmentDto attachment)
    {
        if (_closed || AttachmentPresentation.Kind(attachment) == AttachmentKind.File ||
            !Messages.Any(m => m.Id == attachment.MessageId && !m.IsDeleted && !m.IsNotStored &&
                m.Attachments.Any(a => a.Id == attachment.Id))) return;
        Error = null;
        MediaViewer = new(attachment, ct => GetAttachmentBytes(attachment, ct));
        Overlay = "media";
    }
}
