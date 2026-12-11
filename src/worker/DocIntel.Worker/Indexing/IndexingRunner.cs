namespace DocIntel.Worker.Indexing;

/// <summary>
/// Runs the outbox processor one pass at a time (a sweep and a wake-up never overlap),
/// each pass in its own scope and database context, until a pass comes back short.
/// </summary>
public sealed class IndexingRunner(IServiceScopeFactory scopes, ILogger<IndexingRunner> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task EnsureIndexAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IChunkIndex>().EnsureIndexAsync(ct);
        logger.LogInformation("Chunk index is in place.");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            int handled;
            do
            {
                using var scope = scopes.CreateScope();
                handled = await scope.ServiceProvider.GetRequiredService<OutboxProcessor>().ProcessPendingAsync(ct);
            }
            while (handled == OutboxProcessor.BatchSize);
        }
        finally
        {
            _gate.Release();
        }
    }
}
