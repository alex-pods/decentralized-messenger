using Dapper;
using Messenger.Api.Database;
using Messenger.Api.Models;
using Messenger.Api.Common.Errors;

namespace Messenger.Api.Repositories;

public interface IAttachmentsRepository
{
    Task<List<Attachment>> GetByMessageIds(IReadOnlyCollection<string> messageIds);
    Task<Attachment?> GetById(long id);
    Task<bool> InsertMany(IReadOnlyCollection<Attachment> attachments, string? singleBatchMessageId = null);
}

public sealed class AttachmentsRepository(DbConnectionFactory db) : IAttachmentsRepository
{
    public async Task<List<Attachment>> GetByMessageIds(IReadOnlyCollection<string> messageIds)
    {
        if (messageIds.Count == 0) return [];
        using var connection = db.Open();
        var rows = await connection.QueryAsync<Attachment>(
            """
            SELECT id, message_id AS MessageId, file_name AS FileName, content_type AS ContentType,
                   size_bytes AS SizeBytes, storage_path AS StoragePath
            FROM attachments WHERE message_id IN @messageIds ORDER BY id
            """, new { messageIds });
        return rows.ToList();
    }

    public async Task<Attachment?> GetById(long id)
    {
        using var connection = db.Open();
        return await connection.QuerySingleOrDefaultAsync<Attachment>(
            """
            SELECT id, message_id AS MessageId, file_name AS FileName, content_type AS ContentType,
                   size_bytes AS SizeBytes, storage_path AS StoragePath
            FROM attachments WHERE id = @id
            """, new { id });
    }

    public async Task<bool> InsertMany(IReadOnlyCollection<Attachment> attachments, string? singleBatchMessageId = null)
    {
        using var connection = db.Open();
        using var transaction = connection.BeginTransaction();
        if (singleBatchMessageId != null && await connection.ExecuteScalarAsync<int>(
                "SELECT EXISTS(SELECT 1 FROM attachments WHERE message_id = @id)",
                new { id = singleBatchMessageId }, transaction) != 0)
            return false;
        foreach (var attachment in attachments)
        {
            var inserted = await connection.ExecuteAsync(
                """
                INSERT INTO attachments(
                    message_id, file_name, content_type, size_bytes, storage_path)
                SELECT id, @FileName, @ContentType, @SizeBytes, @StoragePath
                FROM messages
                WHERE id = @MessageId AND content_state = 'stored'
                """,
                attachment,
                transaction);

            if (inserted == 0)
            {
                throw AppException.Conflict(
                    "message_unavailable",
                    "message is no longer stored");
            }
        }
        transaction.Commit();
        return true;
    }
}
