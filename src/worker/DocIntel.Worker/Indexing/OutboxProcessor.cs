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
/// One document's failure never stops the others: its rows record the attempt and the
/// error, and stay pending for the next run.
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

    // A row that has failed this often is left for the failure handling (UC-28, step 3)
    // instead of being retried on every wake-up.
    public const int MaxAttempts = 5;

    /// <summary>Processes up to <see cref="BatchSize"/> documents; returns how many it handled.</summary>
    public async Task<int> ProcessPendingAsync(CancellationToken ct)
    {
        var pending = await db.IndexOutbox
            .Where(o => o.ProcessedAt == null && o.Attempts < MaxAttempts)
            .OrderBy(o => o.Id)
            .Select(o => new { o.Id, o.DocumentId })
            .Take(500)
            .ToListAsync(ct);

        var documents = pending
            .GroupBy(o => o.DocumentId)
            .Take(BatchSize)
            .Select(g => (DocumentId: g.Key, LastRowId: g.Max(o => o.Id)))
            .ToList();

        foreach (var (documentId, lastRowId) in documents)
        {
            await ProcessDocumentAsync(documentId, lastRowId, ct);
        }
        return documents.Count;
    }

    private async Task ProcessDocumentAsync(Guid documentId, long lastRowId, CancellationToken ct)
    {
        try
        {
            await IndexPendingVersionsAsync(documentId, ct);
            await CloseRowsAsync(documentId, lastRowId, error: null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Indexing document {DocumentId} failed; its outbox rows stay pending.", documentId);
            db.ChangeTracker.Clear();
            await CloseRowsAsync(documentId, lastRowId, ex.Message, ct);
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

        var allowed = doc.Groups.Select(g => g.GroupKey).Order()
            .Append(ChunkFields.OwnerGroup(doc.OwnerOid))
            .ToList();

        foreach (var version in doc.Versions.Where(v => v.IndexStatus == IndexStatus.Pending).OrderBy(v => v.Major).ThenBy(v => v.Minor))
        {
            string text;
            await using (var content = await files.OpenReadAsync(version.BlobPath, ct))
            {
                text = TextExtractor.Extract(content, version.FileName);
            }

            var pieces = Chunker.Split(text);
            var vectors = await embedder.EmbedAsync(pieces, ct);
            var chunks = pieces.Select((piece, i) => new Chunk(
                Chunk.KeyFor(version.Id, i),
                doc.Id,
                version.Id,
                version.Number,
                version.Status.ToString(),
                doc.IsRetired,
                doc.CategoryId,
                doc.Title,
                doc.OwnerOid,
                allowed,
                i,
                piece,
                vectors[i])).ToList();

            await index.ReplaceVersionAsync(version.Id, chunks, ct);

            var now = clock.GetUtcNow();
            version.IndexStatus = IndexStatus.Indexed;
            version.IndexError = null;
            version.IndexedAt = now;
            db.RecordSystem(SystemAudit.Actions.VersionIndexed, now, doc.Id, version.Id,
                new { version = version.Number, chunks = chunks.Count, characters = text.Length });
            await db.SaveChangesAsync(ct);

            logger.LogInformation("Indexed document {DocumentId} version {Version}: {Chunks} chunks", doc.Id, version.Number, chunks.Count);
        }
    }

    // Rows up to the last one seen; rows written while this ran stay pending, so a change
    // that lands mid-run is picked up by the next run.
    private async Task CloseRowsAsync(Guid documentId, long lastRowId, string? error, CancellationToken ct)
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
    }
}
