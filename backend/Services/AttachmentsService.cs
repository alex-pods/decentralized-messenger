using System.Security.Cryptography;
using System.Text;
using Messenger.Api.Common.Errors;
using Messenger.Api.Contracts.Responses;
using Messenger.Api.Infrastructure;
using Messenger.Api.Models;
using Messenger.Api.Repositories;
using Messenger.Api.Repositories.Models;
using Messenger.Api.Realtime;

namespace Messenger.Api.Services;

public sealed record AttachmentDownload(string Path, string FileName, string ETag);

public interface IAttachmentsService
{
    Task<List<AttachmentResponse>> Upload(string messageId, string userId, IReadOnlyList<IFormFile> formFiles,
        CancellationToken cancellationToken, bool singleBatch = false);
    Task<AttachmentDownload> GetDownload(long attachmentId, string userId);
}

public sealed class AttachmentsService(
    IAttachmentsRepository attachments,
    IMessagesRepository messages,
    IChatMembershipRepository memberships,
    IFileStorage files,
    ILogger<AttachmentsService> logger,
    WsEventPublisher publisher,
    Messenger.Api.Antispam.AntispamService antispam) : IAttachmentsService
{
    private const long MaxFileBytes = 10 * 1024 * 1024;
    private const int MaxFiles = 10;

    public async Task<List<AttachmentResponse>> Upload(
        string messageId, string userId, IReadOnlyList<IFormFile> formFiles, CancellationToken cancellationToken,
        bool singleBatch = false)
    {
        if (formFiles.Count == 0) throw AppException.BadRequest("file is required");
        if (formFiles.Count > MaxFiles) throw AppException.BadRequest("up to 10 files may be uploaded at once");

        var message = await messages.GetByIdAsync(messageId, cancellationToken)
            ?? throw AppException.NotFound("message not found");
        await RequireMember(message.ChatId, userId);
        if (message.SenderId != userId)
            throw AppException.Forbidden("only the message author may attach files");
        antispam.RequireUnblocked(userId);
        if (message.ContentState == MessageContentState.Deleted)
            throw AppException.Conflict("message_deleted", "message has been deleted");
        if (message.ContentState == MessageContentState.NotStored)
            throw AppException.Conflict("content_not_stored", "message content is not stored");

        foreach (var file in formFiles)
            if (file.Length > MaxFileBytes)
                throw AppException.PayloadTooLarge($"file {file.FileName} exceeds 10 MB");

        if (singleBatch && await ExistingBatch(messageId) is { Count: > 0 } existing)
            return existing;

        var uploadedPaths = new List<string>();
        var rows = new List<Attachment>();
        try
        {
            foreach (var file in formFiles)
            {
                var path = $"attachments/{Guid.NewGuid():N}.bin";
                uploadedPaths.Add(path);
                
                await using (var source = file.OpenReadStream())
                    await files.Write(path, source, cancellationToken);
                

                var fileName = Path.GetFileName(file.FileName.Replace('\\', '/'));
                rows.Add(new Attachment(0, messageId,
                    string.IsNullOrWhiteSpace(fileName) ? "file" : fileName,
                    string.IsNullOrWhiteSpace(file.ContentType) ? null : file.ContentType,
                    file.Length, path));
            }

            if (!await attachments.InsertMany(rows, singleBatch ? messageId : null))
            {
                await CleanupFiles(uploadedPaths);
                return await ExistingBatch(messageId);
            }
        }
        catch
        {
            await CleanupFiles(uploadedPaths);
            throw;
        }

        var saved = await attachments.GetByMessageIds([messageId]);

        var result = saved
            .Where(a => uploadedPaths.Contains(a.StoragePath))
            .Select(AttachmentResponse.From)
            .ToList();

        foreach (var attachment in result)
        {
            await publisher.PublishToChatSafelyAsync(
                message.ChatId,
                userId,
                new WsEventResponse(
                    "attachment_added",
                    ChatId: message.ChatId,
                    MessageId: messageId,
                    Attachment: attachment));
        }

        return result;
    }

    private async Task<List<AttachmentResponse>> ExistingBatch(string messageId) =>
        (await attachments.GetByMessageIds([messageId])).Select(AttachmentResponse.From).ToList();

    public async Task<AttachmentDownload> GetDownload(long attachmentId, string userId)
    {
        var attachment = await attachments.GetById(attachmentId)
            ?? throw AppException.NotFound("attachment not found");
        var message = await messages.GetByIdAsync(attachment.MessageId)
            ?? throw AppException.NotFound("message not found");
        await RequireMember(message.ChatId, userId);
        if (message.ContentState != MessageContentState.Stored || await messages.IsHiddenAsync(message.Id, userId))
            throw AppException.NotFound("attachment not found");
        var path = files.GetAbsolutePath(attachment.StoragePath);
        var file = new FileInfo(path);
        if (!file.Exists)
            throw AppException.NotFound("attachment file not found");
        var version = FormattableString.Invariant($"{attachment.StoragePath}:{file.Length}:{file.LastWriteTimeUtc.Ticks}");
        var etag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version)));
        return new AttachmentDownload(path, attachment.FileName, etag);
    }

    private async Task RequireMember(string chatId, string userId)
    {
        if (!await memberships.IsMember(chatId, userId))
            throw AppException.NotFound("Chat not found");
    }

    private async Task CleanupFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try
            {
                await files.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogError(exception, "Failed to clean up attachment file {AttachmentPath}", path);
            }
        }
    }
}
