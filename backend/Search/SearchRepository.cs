using System.Security.Cryptography;
using System.Text;
using Dapper;
using Messenger.Api.Database;
using Messenger.Api.Infrastructure;

namespace Messenger.Api.Search;

public sealed record SearchJob(string Id, string Text, long Revision);
public sealed record SearchCandidate(string Id, string ChatId, long Sequence, string SenderId,
    string Name, string Text, string SentAt, string Vector, string SourceHash);
public sealed record SearchHit(string MessageId, long Sequence, string SenderId, string SenderName,
    string Text, string SentAt, double Score);
public sealed record SearchResults(IReadOnlyList<SearchHit> Items, bool Indexing);

public sealed class SearchRepository(DbConnectionFactory db, SecretCipher cipher, SearchOptions options)
{
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public void QueueMissing()
    {
        using var connection = db.Open();
        connection.Execute("""
            INSERT INTO message_search_jobs(message_id)
            SELECT m.id FROM messages m
            WHERE m.content_state='stored' AND NOT EXISTS (
                SELECT 1 FROM message_search_vectors v WHERE v.message_id=m.id AND v.model=@model)
            ON CONFLICT(message_id) DO NOTHING
            """, new { model = options.Model });
    }

    public List<SearchJob> Jobs()
    {
        using var connection = db.Open();
        return connection.Query<SearchJob>("""
            SELECT m.id, m.text, j.revision FROM message_search_jobs j
            JOIN messages m ON m.id=j.message_id WHERE m.content_state='stored'
            ORDER BY m.sequence, m.id LIMIT 8
            """).ToList();
    }

    public string Plaintext(SearchJob job) => cipher.Open(job.Text);

    public bool Complete(SearchJob job, IEnumerable<EmbeddingPart> parts)
    {
        using var connection = db.Open();
        using var tx = connection.BeginTransaction();
        var identity = new { id = job.Id, text = job.Text, revision = job.Revision };
        // Check both the queue revision and encrypted source: late inference cannot resurrect edited/deleted text.
        if (!connection.ExecuteScalar<bool>("""
            SELECT EXISTS(SELECT 1 FROM messages m JOIN message_search_jobs j ON j.message_id=m.id
                WHERE m.id=@id AND m.text=@text AND m.content_state='stored' AND j.revision=@revision)
            """, identity, tx)) return false;
        connection.Execute("DELETE FROM message_search_vectors WHERE message_id=@id", identity, tx);
        var hash = Hash(job.Text);
        foreach (var part in parts)
            connection.Execute("""
                INSERT INTO message_search_vectors(message_id,part,model,source_hash,vector)
                VALUES(@id,@part,@model,@hash,@vector)
                """, new { id = job.Id, part = part.Part, model = options.Model, hash,
                    vector = cipher.Seal(Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes(part.Vector.AsSpan()))) }, tx);
        connection.Execute("DELETE FROM message_search_jobs WHERE message_id=@id", identity, tx);
        tx.Commit();
        return true;
    }

    public SearchResults Search(string chatId, string viewerId, string query, float[] queryVector, int limit, CancellationToken ct)
    {
        var normalized = Normalize(query);
        var words = normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var best = new Dictionary<string, (SearchHit Hit, string Hash)>();
        using var connection = db.Open();
        var candidates = connection.Query<SearchCandidate>("""
            SELECT m.id, m.chat_id, m.sequence, m.sender_id, u.name, m.text, m.sent_at, v.vector, v.source_hash
            FROM messages m JOIN message_search_vectors v ON v.message_id=m.id
            JOIN users u ON u.id=m.sender_id
            WHERE m.chat_id=@chatId AND m.content_state='stored' AND v.model=@model
                AND NOT EXISTS(SELECT 1 FROM message_hidden h WHERE h.message_id=m.id AND h.user_id=@viewerId)
            ORDER BY m.sequence
            """, new { chatId, viewerId, model = options.Model }, buffered: false);
        foreach (var row in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (row.SourceHash != Hash(row.Text)) continue;
            var bytes = Convert.FromBase64String(cipher.Open(row.Vector));
            if (bytes.Length != options.Dimensions * sizeof(float)) continue;
            var vector = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
            double similarity = 0;
            for (var i = 0; i < vector.Length; i++) similarity += (double)vector[i] * queryVector[i];
            var text = cipher.Open(row.Text);
            var plain = Normalize(text);
            var exact = plain.Contains(normalized, StringComparison.Ordinal);
            var lexical = words.Length > 0 && words.All(w => plain.Contains(w, StringComparison.Ordinal));
            if (similarity < options.MinScore && !exact && !lexical) continue;
            var score = similarity + (exact ? .15 : lexical ? .08 : 0);
            if (!best.TryGetValue(row.Id, out var previous) || previous.Hit.Score < score)
                best[row.Id] = (new(row.Id, row.Sequence, row.SenderId, cipher.Open(row.Name), text,
                    SqliteTime.Parse(row.SentAt).ToString("O"), score), row.SourceHash);
        }
        var indexing = connection.ExecuteScalar<bool>("""
            SELECT EXISTS(SELECT 1 FROM messages m WHERE m.chat_id=@chatId AND m.content_state='stored'
                AND NOT EXISTS(SELECT 1 FROM message_hidden h WHERE h.message_id=m.id AND h.user_id=@viewerId)
                AND (EXISTS(SELECT 1 FROM message_search_jobs j WHERE j.message_id=m.id)
                    OR NOT EXISTS(SELECT 1 FROM message_search_vectors v WHERE v.message_id=m.id AND v.model=@model)))
            """, new { chatId, viewerId, model = options.Model });
        // Recheck current visibility and source after scoring, including concurrent edits/hides.
        var ranked = best.Values.OrderByDescending(h => h.Hit.Score).ThenByDescending(h => h.Hit.Sequence).ToArray();
        var hits = new List<SearchHit>();
        foreach (var batch in ranked.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            var visible = connection.Query<(string Id, string Text)>("""
                SELECT m.id, m.text FROM messages m WHERE m.id IN @ids AND m.chat_id=@chatId AND m.content_state='stored'
                    AND NOT EXISTS(SELECT 1 FROM message_hidden h WHERE h.message_id=m.id AND h.user_id=@viewerId)
                """, new { ids = batch.Select(v => v.Hit.MessageId).ToArray(), chatId, viewerId })
                .ToDictionary(m => m.Id, m => Hash(m.Text));
            foreach (var item in batch)
                if (visible.GetValueOrDefault(item.Hit.MessageId) == item.Hash) hits.Add(item.Hit);
            if (hits.Count >= limit) break;
        }
        return new(hits.Take(limit).ToArray(), indexing);
    }

    static string Normalize(string text) => text.Trim().ToLowerInvariant().Replace('ё', 'е');
}
