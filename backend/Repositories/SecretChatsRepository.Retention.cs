using System.Data;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Messenger.SecretChats;
using Microsoft.Data.Sqlite;

namespace Messenger.Api.Repositories;

internal sealed partial class SecretChatsRepository
{
    const int RetentionBatch = 256;

    async Task MarkDelivered(IDbConnection connection, string sender, SecretRead request)
    {
        if (request.After == 0) return;
        const string pending = """
            chat_id = @ChatId AND sender_device_id = @sender AND sequence <= @After AND delivered_at IS NULL
            """;
        var parameters = new { request.ChatId, request.After, sender, now = clock.GetUtcNow().ToString("O") };
        // The signed cursor is sent after Desktop saves the processed page and its ratchet state.
        if (await connection.ExecuteScalarAsync<bool>($"SELECT EXISTS (SELECT 1 FROM secret_envelopes WHERE {pending})", parameters))
            await connection.ExecuteAsync($"UPDATE secret_envelopes SET delivered_at = @now WHERE {pending}", parameters);
    }

    internal async Task<int> PurgeDeliveredBefore(DateTimeOffset cutoff, CancellationToken ct)
    {
        // Keep only an idempotency receipt. A retry can prove it has the exact same ciphertext.
        using var c = (SqliteConnection)db.Open();
        c.CreateFunction<string, string>("secret_packet_digest", Digest, isDeterministic: true);
        await c.ExecuteAsync(new CommandDefinition("PRAGMA secure_delete = ON", cancellationToken: ct));
        try
        {
            return await c.ExecuteAsync(new CommandDefinition("""
                UPDATE secret_envelopes
                SET ciphertext_digest = secret_packet_digest(ciphertext), ciphertext = ''
                WHERE sequence IN (
                    SELECT sequence FROM secret_envelopes
                    WHERE ciphertext <> '' AND delivered_at IS NOT NULL AND delivered_at <= @cutoff
                    ORDER BY delivered_at LIMIT @batch
                )
                """, new { cutoff = cutoff.ToUniversalTime().ToString("O"), batch = RetentionBatch }, cancellationToken: ct));
        }
        finally { c.Execute("PRAGMA secure_delete = OFF"); }
    }

    static async Task<bool> MatchesDeliveryReceipt(IDbConnection c, IDbTransaction tx, long sequence, string ciphertext)
    {
        var digest = await c.QuerySingleAsync<string?>(
            "SELECT ciphertext_digest FROM secret_envelopes WHERE sequence = @sequence", new { sequence }, tx);
        return digest == Digest(ciphertext);
    }

    static string Digest(string ciphertext) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ciphertext)));
}
