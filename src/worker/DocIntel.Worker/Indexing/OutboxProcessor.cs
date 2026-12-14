using DocIntel.Data;
using DocIntel.Data.Search;
using DocIntel.Data.Storage;
using DocIntel.Worker.Chunking;
using DocIntel.Worker.Embeddings;
using DocIntel.Worker.Extraction;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Worker.Indexing;

/// <summary>
/// Works through the index outbox (decision log, M3). For each document with pending
/// rows it indexes every version still Pending: read the file, extract text, split it
/// into chunks, embed them and write them to the index with a copy of the document's
/// current groups, owner, status and category, read from SQL as it is now, not as it
/// was when the row was written. Then the rows seen are marked processed.
///
/// Failures (UC-28) come in two kinds. A file that cannot be read (<see cref="ExtractionException"/>)
/// will not get better by retrying: that version is marked Failed with the reason at once,
/// and the document's other versions carry on. Anything else (the embedding service, the
/// index or Blob unreachable) is treated as passing: the document's rows record the attempt
/// and the error and stay pending, and after <see cref="MaxAttempts"/> the versions still
/// waiting are marked Failed so the author sees it and can retry. One document's failure
/// never stops the others.
/// </summary>
public sealed class OutboxProcessor(
    DocIntelDb db,
    IFileStore files,
    IEmbedder embedder,
    IChunkIndex index,
    TimeProvider clock,
    ILogger<OutboxProcessor> logger)
{
    // Documents handled per run; the caller runs again while a full batch came back.
    public const int BatchSize = 20;

    // A row that has failed this often is parked: it stays in the outbox, unprocessed, as
    // the record of what failed, and is no longer retried. The versions it was waiting
    // for are marked Failed; a retry (the API) writes a new row.
    public const int MaxAttempts = 5;

    // Shown to the author when the services, not the file, kept failing. The technical
    // error stays in the outbox row and the log.
    public const string GaveUpReason = "The file could not be indexed after several attempts. Try again later.";

    /// <summary>The documents handled in a pass, and those that failed and will be tried again.</summary>
    public sealed record PassResult(int Handled, IReadOnlyList<Guid> RetryLater);

    /// <summary>
    /// Processes up to <see cref="BatchSize"/> documents with pending rows, leaving out
    /// <paramref name="skip"/>: documents that already failed earlier in the same run, so
    /// one run never spends several attempts on them.
    /// </summary>
    public async Task<PassResult> ProcessPendingAsync(IReadOnlySet<Guid> skip, CancellationToken ct)
    {
        var pending = await db.IndexOutbox
            .Where(o => o.ProcessedAt == null && o.Attempts < MaxAttempts)
            .OrderBy(o => o.Id)
            .Select(o => new { o.Id, o.DocumentId })
            .Take(500)
            .ToListAsync(ct);

        var documents = pending
            .Where(o => !skip.Contains(o.DocumentId))
            .GroupBy(o => o.DocumentId)
            .Take(BatchSize)
            .Select(g => (DocumentId: g.Key, LastRowId: g.Max(o => o.Id)))
            .ToList();

        var retryLater = new List<Guid>();
        foreach (var (documentId, lastRowId) in documents)
        {
            if (!await ProcessDocumentAsync(documentId, lastRowId, ct)) retryLater.Add(documentId);
        }
        return new PassResult(documents.Count, retryLater);
    }

    /// <summary>One pass with nothing to skip.</summary>
    public Task<PassResult> ProcessPendingAsync(CancellationToken ct) => ProcessPendingAsync(new HashSet<Guid>(), ct);

    // True when the document is settled (indexed, or its versions marked Failed);
    // false when it failed and will be tried again.
    private async Task<bool> ProcessDocumentAsync(Guid documentId, long lastRowId, CancellationToken ct)
    {
        try
        {
            await IndexPendingVersionsAsync(documentId, ct);
            await CloseRowsAsync(documentId, lastRowId, error: null, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            var attempts = await CloseRowsAsync(documentId, lastRowId, $"{ex.GetType().Name}: {ex.Message}", ct);
            if (attempts < MaxAttempts)
            {
                logger.LogWarning(ex, "Indexing document {DocumentId} failed (attempt {Attempts} of {Max}); it will be tried again.",
                    documentId, attempts, MaxAttempts);
                return false;
            }
            logger.LogError(ex, "Indexing document {DocumentId} failed {Max} times; its waiting versions are marked failed.",
                documentId, MaxAttempts);
            await GiveUpAsync(documentId, ct);
            return true;
        }
    }

    private async Task IndexPendingVersionsAsync(Guid documentId, CancellationToken ct)
    {
        var doc = await db.Documents
            .Include(d => d.Groups)
            .Include(d => d.Versions)
            .SingleOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc is null)
        {
            logger.LogWarning("Outbox names document {DocumentId}, which does not exist.", documentId);
            return;
        }

        var indexedNow = new HashSet<Guid>();
        foreach (var version in doc.Versions.Where(v => v.IndexStatus == IndexStatus.Pending).OrderBy(v => v.Major).ThenBy(v => v.Minor))
        {
            string text;
            try
            {
                await using var content = await files.OpenReadAsync(version.BlobPath, ct);
                text = TextExtractor.Extract(content, version.FileName);
            }
            catch (ExtractionException ex)
            {
                // The file itself: no retry will help. The version fails with the reason
                // and the document's other versions carry on.
                MarkFailed(version, ex.Message, clock.GetUtcNow(), permanent: true);
                await db.SaveChangesAsync(ct);
                logger.LogInformation("Document {DocumentId} version {Version} cannot be indexed: {Reason}",
                    doc.Id, version.Number, ex.Message);
                continue;
            }

            var metadata = ChunkMetadata.For(doc, version);
            var pieces = Chunker.Split(text);
            var vectors = await embedder.EmbedAsync(pieces, ct);
            var chunks = pieces.Select((piece, i) => Chunk.Create(doc.Id, version.Id, metadata, i, piece, vectors[i])).ToList();

            await index.ReplaceVersionAsync(version.Id, chunks, ct);

            var now = clock.GetUtcNow();
            version.IndexStatus = IndexStatus.Indexed;
            version.IndexError = null;
            version.IndexedAt = now;
            db.RecordSystem(SystemAudit.Actions.VersionIndexed, now, doc.Id, version.Id,
                new { version = version.Number, chunks = chunks.Count, characters = text.Length });
            await db.SaveChangesAsync(ct);
            indexedNow.Add(version.Id);

            logger.LogInformation("Indexed document {DocumentId} version {Version}: {Chunks} chunks", doc.Id, version.Number, chunks.Count);
        }

        await RefreshIndexedVersionsAsync(doc, indexedNow, ct);
    }

    // UC-15 and the M3 lifecycle: a permission change, a publish (the previous published
    // version becomes Archived), a retire or an unretire changes what every chunk of the
    // document's indexed versions must carry. The copy is rewritten from SQL as it is now,
    // whatever the row's reason, so a missed or reordered row cannot leave it stale.
    // Text and vectors are not touched, so no embedding call is needed.
    private async Task RefreshIndexedVersionsAsync(Document doc, IReadOnlySet<Guid> indexedNow, CancellationToken ct)
    {
        var updated = new List<object>();
        var chunks = 0;
        foreach (var version in doc.Versions.Where(v => v.IndexStatus == IndexStatus.Indexed && !indexedNow.Contains(v.Id))
                     .OrderBy(v => v.Major).ThenBy(v => v.Minor))
        {
            var metadata = ChunkMetadata.For(doc, version);
            var count = await index.UpdateVersionMetadataAsync(version.Id, metadata, ct);
            chunks += count;
            updated.Add(new { version = version.Number, status = metadata.Status, chunks = count });
        }
        if (updated.Count == 0) return;

        var current = ChunkMetadata.For(doc, doc.Versions.First());
        db.RecordSystem(SystemAudit.Actions.IndexRefreshed, clock.GetUtcNow(), doc.Id, null,
            new { versions = updated, allowedGroups = current.AllowedGroups, isRetired = doc.IsRetired });
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Refreshed the index copy of document {DocumentId}: {Versions} versions, {Chunks} chunks",
            doc.Id, updated.Count, chunks);
    }

    private async Task GiveUpAsync(Guid documentId, CancellationToken ct)
    {
        var waiting = await db.Versions
            .Where(v => v.DocumentId == documentId && v.IndexStatus == IndexStatus.Pending)
            .ToListAsync(ct);
        var now = clock.GetUtcNow();
        foreach (var version in waiting)
        {
            MarkFailed(version, GaveUpReason, now, permanent: false);
        }
        await db.SaveChangesAsync(ct);
    }

    private void MarkFailed(DocumentVersion version, string reason, DateTimeOffset now, bool permanent)
    {
        version.IndexStatus = IndexStatus.Failed;
        version.IndexError = reason.Length > 1000 ? reason[..1000] : reason;
        version.IndexedAt = now;
        db.RecordSystem(SystemAudit.Actions.VersionIndexFailed, now, version.DocumentId, version.Id,
            new { version = version.Number, reason = version.IndexError, permanent });
    }

    // Rows up to the last one seen; rows written while this ran stay pending, so a change
    // that lands mid-run is picked up by the next run. Returns the highest attempt count
    // among the rows closed.
    private async Task<int> CloseRowsAsync(Guid documentId, long lastRowId, string? error, CancellationToken ct)
    {
        var rows = await db.IndexOutbox
            .Where(o => o.DocumentId == documentId && o.ProcessedAt == null && o.Attempts < MaxAttempts && o.Id <= lastRowId)
            .ToListAsync(ct);
        var now = clock.GetUtcNow();
        foreach (var row in rows)
        {
            row.Attempts++;
            if (error is null)
            {
                row.ProcessedAt = now;
                row.LastError = null;
            }
            else
            {
                row.LastError = error.Length > 2000 ? error[..2000] : error;
            }
        }
        await db.SaveChangesAsync(ct);
        return rows.Count == 0 ? 0 : rows.Max(r => r.Attempts);
    }
}
