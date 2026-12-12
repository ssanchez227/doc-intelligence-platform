namespace DocIntel.Worker.Indexing;

/// <summary>
/// Runs the outbox processor one pass at a time (a sweep and a wake-up never overlap),
/// each pass in its own scope and database context, until a pass comes back short.
/// A document that fails is skipped for the rest of the run, so one run spends at most
/// one attempt on it.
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

    /// <summary>Runs until nothing is left; returns the documents that failed and will be tried again.</summary>
    public async Task<IReadOnlyCollection<Guid>> RunAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var failed = new HashSet<Guid>();
            OutboxProcessor.PassResult pass;
            do
            {
                using var scope = scopes.CreateScope();
                pass = await scope.ServiceProvider.GetRequiredService<OutboxProcessor>().ProcessPendingAsync(failed, ct);
                failed.UnionWith(pass.RetryLater);
            }
            while (pass.Handled == OutboxProcessor.BatchSize);
            return failed;
        }
        finally
        {
            _gate.Release();
        }
    }
}
