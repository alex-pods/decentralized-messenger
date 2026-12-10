namespace Messenger.Api.Search;

public sealed class SearchIndexer(SearchOptions options, SearchRepository repository, EmbeddingClient embeddings,
    ILogger<SearchIndexer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled) return;
        repository.QueueMissing();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var jobs = repository.Jobs();
                if (jobs.Count == 0) { await Task.Delay(1000, stoppingToken); continue; }
                var encoded = await embeddings.Encode(jobs.Select(repository.Plaintext).ToArray(), false, stoppingToken);
                for (var i = 0; i < jobs.Count; i++)
                    repository.Complete(jobs[i], encoded.Items.Where(p => p.Document == i));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // Never log document text, request bodies or inference responses.
                logger.LogWarning("Search indexing paused ({Failure}, HTTP {Status}); retrying the durable queue in 15 seconds",
                    ex.GetType().Name, (ex as HttpRequestException)?.StatusCode is { } status ? (int)status : null);
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
    }
}
