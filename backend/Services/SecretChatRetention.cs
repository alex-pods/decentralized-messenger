using Messenger.Api.Repositories;
using Microsoft.Data.Sqlite;

namespace Messenger.Api.Services;

internal sealed class SecretChatRetention(SecretChatOptions options, SecretChatsRepository store,
    TimeProvider clock, ILogger<SecretChatRetention> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15), clock);
        do
        {
            try
            {
                var cutoff = clock.GetUtcNow() - options.Retention;
                while (await store.PurgeDeliveredBefore(cutoff, stoppingToken) != 0)
                    await Task.Yield();
            }
            catch (SqliteException error)
            {
                logger.LogWarning("Secret-chat retention will retry. SQLite error {ErrorCode}.", error.SqliteErrorCode);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
