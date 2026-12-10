using System.Text.Json.Serialization;
using Messenger.Api.Common.Errors;
using Messenger.Api.Repositories;
using Messenger.Api.Repositories.Models;
using Messenger.Api.Services;

namespace Messenger.Api.Search;

public sealed record SearchRequest(string Query, int Limit = 20);
public sealed record ContextRequest([property: JsonPropertyName("message_id")] string MessageId);
public sealed record BoundedSearchBody;

public static class SearchEndpoints
{
    static readonly SemaphoreSlim SearchSlots = new(2);

    public static void MapSearch(this WebApplication app)
    {
        app.MapPost("/chats/{chatId}/search", async (string chatId, SearchRequest request, HttpContext context,
            IChatsRepository chats, SearchOptions options, SearchRepository repository, EmbeddingClient embeddings, CancellationToken ct) =>
        {
            var viewer = CurrentUser.GetId(context);
            await Access(chats, chatId, viewer, ct);
            context.Response.Headers.CacheControl = "no-store";
            if (string.IsNullOrWhiteSpace(request.Query) || request.Query.Trim().Length is < 2 or > 512 || request.Limit is < 1 or > 50)
                throw AppException.BadRequest("Search query must be 2..512 characters and limit 1..50");
            if (!options.Enabled) throw new AppException(503, "search_disabled", "Search is disabled on this server");
            if (!await SearchSlots.WaitAsync(0, ct)) throw new AppException(429, "search_busy", "Search is busy; try again");
            try
            {
                EmbeddingResponse encoded;
                try { encoded = await embeddings.Encode([request.Query.Trim()], true, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { throw new AppException(503, "search_unavailable", "Search service is temporarily unavailable"); }
                var result = repository.Search(chatId, viewer, request.Query, encoded.Items[0].Vector, request.Limit, ct);
                await Access(chats, chatId, viewer, ct);
                return Results.Ok(new { items = result.Items.Select(h => new
                {
                    message_id = h.MessageId, sequence = h.Sequence, sender_id = h.SenderId, sender_name = h.SenderName,
                    text = h.Text, sent_at = h.SentAt, score = h.Score
                }), indexing = result.Indexing });
            }
            finally { SearchSlots.Release(); }
        }).WithMetadata(new BoundedSearchBody());

        app.MapPost("/chats/{chatId}/messages/context", async (string chatId, ContextRequest request, HttpContext context,
            IChatsRepository chats, IMessagesRepository messages, IReactionsService reactions, IAttachmentsRepository attachments, CancellationToken ct) =>
        {
            var viewer = CurrentUser.GetId(context);
            await Access(chats, chatId, viewer, ct);
            var target = await messages.GetByIdAsync(request.MessageId, ct);
            if (target == null || target.ChatId != chatId || target.ContentState != MessageContentState.Stored ||
                await messages.IsHiddenAsync(target.Id, viewer)) throw AppException.NotFound("Message not found");
            var before = await messages.GetHistoryAsync(chatId, viewer, new HistoryQuery(25, BeforeSequence: target.Sequence + 1), ct);
            var after = await messages.GetHistoryAsync(chatId, viewer, new HistoryQuery(25, AfterSequence: target.Sequence), ct);
            var result = new List<Messenger.Api.Contracts.Responses.MessageResponse>();
            foreach (var row in before.Concat(after).OrderBy(m => m.Sequence))
                result.Add(await MessageResponseFactory.CreateAsync(row, viewer, reactions, attachments, ct));
            await Access(chats, chatId, viewer, ct);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { messages = result, has_older = before.Count == 25, has_newer = after.Count == 25 });
        }).WithMetadata(new BoundedSearchBody());
    }

    static async Task Access(IChatsRepository chats, string chatId, string viewer, CancellationToken ct)
    {
        if (!Messenger.Identifiers.EntityIds.IsChat(chatId) || await chats.GetAccessAsync(chatId, viewer, ct) == null)
            throw AppException.NotFound("Chat not found");
    }
}
