using System.Text;
using DocIntel.Data;
using DocIntel.Data.Storage;
using DocIntel.Worker.Embeddings;
using DocIntel.Worker.Indexing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocIntel.Worker.Tests;

// M3 step 2: the worker turns pending outbox rows into chunks in the index, with a copy
// of the document's groups and owner read from SQL. SQLite in memory, files in a temp
// folder, and stand-ins for the embedding service and the search index.
public sealed class OutboxProcessorTests : IDisposable
{
    private const string Owner = "oid-owner";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly string _files = Path.Combine(Path.GetTempPath(), "docintel-worker-tests", Guid.NewGuid().ToString("N"));
    private readonly LocalFileStore _store;
    private readonly FakeEmbedder _embedder = new();
    private readonly FakeChunkIndex _index = new();

    public OutboxProcessorTests()
    {
        _connection.Open();
        _store = new LocalFileStore(new StorageOptions { LocalPath = _files });
        using var db = NewDb();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _connection.Dispose();
        if (Directory.Exists(_files)) Directory.Delete(_files, recursive: true);
    }

    private DocIntelDb NewDb() => new(new DbContextOptionsBuilder<DocIntelDb>().UseSqlite(_connection).Options);

    private async Task<int> RunAsync()
    {
        await using var db = NewDb();
        var processor = new OutboxProcessor(db, _store, _embedder, _index, TimeProvider.System, NullLogger<OutboxProcessor>.Instance);
        return await processor.ProcessPendingAsync(CancellationToken.None);
    }

    // A document in Finance (category 3, groups finance) with one version per file given,
    // each queued in the outbox the way the API does it.
    private async Task<(Guid Doc, List<Guid> Versions)> Seed(string title, params (string FileName, byte[] Content, IndexStatus Status)[] versions)
    {
        await using var db = NewDb();
        var doc = new Document
        {
            Id = Guid.NewGuid(), Title = title, CategoryId = 3, OwnerOid = Owner, OwnerName = "Owner",
            CreatedAt = DateTimeOffset.UtcNow, ConcurrencyStamp = Guid.NewGuid(),
            Groups = [new DocumentGroup { GroupKey = "finance" }],
        };
        db.Documents.Add(doc);
        var ids = new List<Guid>();
        for (var i = 0; i < versions.Length; i++)
        {
            var (fileName, content, status) = versions[i];
            var path = $"{doc.Id:N}/{i}/{fileName}";
            await _store.WriteAsync(path, new MemoryStream(content), "application/octet-stream", CancellationToken.None);
            var version = new DocumentVersion
            {
                Id = Guid.NewGuid(), DocumentId = doc.Id, Major = 0, Minor = i + 1, Status = VersionStatus.Draft,
                FileName = fileName, ContentType = "application/octet-stream", SizeBytes = content.Length, Sha256 = "x",
                BlobPath = path, AuthorOid = Owner, AuthorName = "Owner", CreatedAt = DateTimeOffset.UtcNow, IndexStatus = status,
            };
            db.Versions.Add(version);
            ids.Add(version.Id);
            db.QueueIndexing(doc.Id, IndexOutboxEntry.Reasons.VersionAdded, DateTimeOffset.UtcNow);
        }
        await db.SaveChangesAsync();
        return (doc.Id, ids);
    }

    private static byte[] Text(string s) => Encoding.UTF8.GetBytes(s);

    private async Task<T> Query<T>(Func<DocIntelDb, Task<T>> query)
    {
        await using var db = NewDb();
        return await query(db);
    }

    [Fact]
    public async Task A_pending_version_is_chunked_embedded_and_indexed_with_the_documents_groups_and_owner()
    {
        var (doc, versions) = await Seed("Forecast", ("forecast.md", Text("# Forecast\n\nRevenue grows in Q3."), IndexStatus.Pending));

        Assert.Equal(1, await RunAsync());

        var chunk = Assert.Single(_index.Chunks[versions[0]]);
        Assert.Equal(Chunk.KeyFor(versions[0], 0), chunk.Id);
        Assert.Equal(doc, chunk.DocumentId);
        Assert.Equal("0.1", chunk.VersionNumber);
        Assert.Equal("Draft", chunk.Status);
        Assert.Equal(3, chunk.CategoryId);
        Assert.False(chunk.IsRetired);
        Assert.Equal(["finance", $"user:{Owner}"], chunk.AllowedGroups);
        Assert.Equal("# Forecast\n\nRevenue grows in Q3.", chunk.Content);
        Assert.Equal(FakeEmbedder.Dimensions, chunk.ContentVector.Length);

        var version = await Query(db => db.Versions.SingleAsync(v => v.Id == versions[0]));
        Assert.Equal(IndexStatus.Indexed, version.IndexStatus);
        Assert.NotNull(version.IndexedAt);
        Assert.Null(version.IndexError);

        var row = await Query(db => db.IndexOutbox.SingleAsync(o => o.DocumentId == doc));
        Assert.NotNull(row.ProcessedAt);
        Assert.Equal(1, row.Attempts);

        var audit = await Query(db => db.AuditEvents.SingleAsync(a => a.DocumentId == doc));
        Assert.Equal(SystemAudit.Actions.VersionIndexed, audit.Action);
        Assert.Equal(SystemAudit.ActorOid, audit.ActorOid);
        Assert.Equal(versions[0], audit.VersionId);
    }

    [Fact]
    public async Task A_long_file_becomes_several_chunks_with_one_vector_each()
    {
        var words = string.Join(' ', Enumerable.Range(0, 1200).Select(i => $"budget{i}"));
        var (_, versions) = await Seed("Budget", ("budget.txt", Text(words), IndexStatus.Pending));

        await RunAsync();

        var chunks = _index.Chunks[versions[0]];
        Assert.True(chunks.Count > 1);
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.ChunkIndex));
        Assert.Equal(chunks.Count, _embedder.Embedded);
    }

    [Fact]
    public async Task Only_pending_versions_are_indexed()
    {
        var (_, versions) = await Seed("Mixed",
            ("old.md", Text("Indexed before"), IndexStatus.Indexed),
            ("new.md", Text("New text"), IndexStatus.Pending));

        await RunAsync();

        Assert.False(_index.Chunks.ContainsKey(versions[0]));
        Assert.Equal("New text", Assert.Single(_index.Chunks[versions[1]]).Content);
    }

    [Fact]
    public async Task A_document_that_fails_does_not_stop_the_others_and_its_rows_stay_pending_with_the_error()
    {
        var (bad, badVersions) = await Seed("Broken", ("broken.pdf", Text("%PDF-1.7 not a pdf"), IndexStatus.Pending));
        var (good, goodVersions) = await Seed("Fine", ("fine.md", Text("Readable"), IndexStatus.Pending));

        Assert.Equal(2, await RunAsync());

        Assert.Single(_index.Chunks[goodVersions[0]]);
        Assert.False(_index.Chunks.ContainsKey(badVersions[0]));

        var badRow = await Query(db => db.IndexOutbox.SingleAsync(o => o.DocumentId == bad));
        Assert.Null(badRow.ProcessedAt);
        Assert.Equal(1, badRow.Attempts);
        Assert.Contains("could not be read as a PDF", badRow.LastError);
        Assert.NotNull(await Query(db => db.IndexOutbox.Where(o => o.DocumentId == good).Select(o => o.ProcessedAt).SingleAsync()));
    }

    [Fact]
    public async Task A_row_that_has_failed_too_often_is_left_alone()
    {
        var (doc, versions) = await Seed("Given up", ("x.md", Text("Text"), IndexStatus.Pending));
        await using (var db = NewDb())
        {
            var row = await db.IndexOutbox.SingleAsync(o => o.DocumentId == doc);
            row.Attempts = OutboxProcessor.MaxAttempts;
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await RunAsync());
        Assert.False(_index.Chunks.ContainsKey(versions[0]));
    }

    [Fact]
    public async Task Nothing_pending_means_nothing_to_do()
    {
        Assert.Equal(0, await RunAsync());
        Assert.Empty(_index.Chunks);
    }
}

public sealed class FakeEmbedder : IEmbedder
{
    public const int Dimensions = 4;

    public int Embedded { get; private set; }

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        Embedded += texts.Count;
        IReadOnlyList<float[]> vectors = texts.Select(t => new float[] { t.Length, 1, 2, 3 }).ToList();
        return Task.FromResult(vectors);
    }
}

public sealed class FakeChunkIndex : IChunkIndex
{
    public Dictionary<Guid, IReadOnlyList<Chunk>> Chunks { get; } = [];

    public Task EnsureIndexAsync(CancellationToken ct) => Task.CompletedTask;

    public Task ReplaceVersionAsync(Guid versionId, IReadOnlyList<Chunk> chunks, CancellationToken ct)
    {
        Chunks[versionId] = chunks;
        return Task.CompletedTask;
    }
}
