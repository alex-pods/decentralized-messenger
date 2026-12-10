using System.Text.Json.Serialization;

namespace MessengerDesktop;

public sealed class MessageSearchHit
{
    [JsonPropertyName("message_id")] public string MessageId { get; set; } = "";
    [JsonPropertyName("sequence")] public long Sequence { get; set; }
    [JsonPropertyName("sender_id")] public string SenderId { get; set; } = "";
    [JsonPropertyName("sender_name")] public string SenderName { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("sent_at")] public string SentAt { get; set; } = "";
    [JsonPropertyName("score")] public double Score { get; set; }
    public string Caption => $"{SenderName} · {(DateTimeOffset.TryParse(SentAt, out var date) ? date.LocalDateTime.ToString("dd.MM.yyyy HH:mm") : "")}";
}

public sealed class MessageSearchResponse
{
    [JsonPropertyName("items")] public List<MessageSearchHit> Items { get; set; } = [];
    [JsonPropertyName("indexing")] public bool Indexing { get; set; }
}

public sealed class MessageContextResponse
{
    [JsonPropertyName("messages")] public List<MessageDto> Messages { get; set; } = [];
    [JsonPropertyName("has_older")] public bool HasOlder { get; set; }
    [JsonPropertyName("has_newer")] public bool HasNewer { get; set; }
}

public partial class MessengerClient
{
    public async Task<MessageSearchResponse> SearchMessages(string chatId, string query, CancellationToken ct = default) =>
        await Send<MessageSearchResponse>(HttpMethod.Post, $"chats/{chatId}/search", new { query, limit = 20 }, ct) ?? new();

    public async Task<MessageContextResponse> GetMessageContext(string chatId, string messageId, CancellationToken ct = default) =>
        await Send<MessageContextResponse>(HttpMethod.Post, $"chats/{chatId}/messages/context", new { message_id = messageId }, ct)
            ?? throw new InvalidDataException("Сервер не вернул контекст сообщения.");
}
