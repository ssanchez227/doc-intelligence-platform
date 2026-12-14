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
public sealed partial class OutboxProcessorTests : IDisposable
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

    private async Task<int> RunAsync() => (await PassAsync()).Handled;

    private async Task<OutboxProcessor.PassResult> PassAsync(params Guid[] skip)
    {
        await using var db = NewDb();
        var processor = new OutboxProcessor(db, _store, _embedder, _index, TimeProvider.System, NullLogger<OutboxProcessor>.Instance);
        return await processor.ProcessPendingAsync(skip.ToHashSet(), CancellationToken.None);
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

    // UC-28: a file that cannot be read fails at once with its reason; the others carry on.
    [Fact]
    public async Task An_unreadable_file_marks_its_version_failed_with_the_reason_and_the_others_still_index()
    {
        var (bad, badVersions) = await Seed("Broken", ("broken.pdf", Text("%PDF-1.7 not a pdf"), IndexStatus.Pending));
        var (good, goodVersions) = await Seed("Fine", ("fine.md", Text("Readable"), IndexStatus.Pending));

        var pass = await PassAsync();

        Assert.Equal(2, pass.Handled);
        Assert.Empty(pass.RetryLater);
        Assert.Single(_index.Chunks[goodVersions[0]]);
        Assert.False(_index.Chunks.ContainsKey(badVersions[0]));

        var version = await Query(db => db.Versions.SingleAsync(v => v.Id == badVersions[0]));
        Assert.Equal(IndexStatus.Failed, version.IndexStatus);
        Assert.Contains("could not be read as a PDF", version.IndexError);
        Assert.NotNull(version.IndexedAt);

        var audit = await Query(db => db.AuditEvents.SingleAsync(a => a.DocumentId == bad));
        Assert.Equal(SystemAudit.Actions.VersionIndexFailed, audit.Action);
        Assert.Equal(badVersions[0], audit.VersionId);
        Assert.Contains("\"permanent\":true", audit.Details);

        // The failure is settled on the version, so the row is done: no retry would help.
        var badRow = await Query(db => db.IndexOutbox.SingleAsync(o => o.DocumentId == bad));
        Assert.NotNull(badRow.ProcessedAt);
        Assert.NotNull(await Query(db => db.IndexOutbox.Where(o => o.DocumentId == good).Select(o => o.ProcessedAt).SingleAsync()));
    }

    [Fact]
    public async Task An_unreadable_version_does_not_stop_the_documents_other_versions()
    {
        var (_, versions) = await Seed("Two files",
            ("empty.txt", Text("   "), IndexStatus.Pending),
            ("good.md", Text("Second version"), IndexStatus.Pending));

        await RunAsync();

        Assert.Equal(IndexStatus.Failed, await Query(db => db.Versions.Where(v => v.Id == versions[0]).Select(v => v.IndexStatus).SingleAsync()));
        Assert.Equal(IndexStatus.Indexed, await Query(db => db.Versions.Where(v => v.Id == versions[1]).Select(v => v.IndexStatus).SingleAsync()));
    }

    // UC-28: a passing failure (here the index) is tried again; the document waits.
    [Fact]
    public async Task A_service_failure_leaves_the_document_pending_with_the_error_for_another_try()
    {
        var (bad, badVersions) = await Seed("Unlucky", ("a.md", Text("Unlucky text"), IndexStatus.Pending));
        var (_, goodVersions) = await Seed("Fine", ("b.md", Text("Fine text"), IndexStatus.Pending));
        _index.FailFor.Add(badVersions[0]);

        var pass = await PassAsync();

        Assert.Equal([bad], pass.RetryLater);
        Assert.Single(_index.Chunks[goodVersions[0]]);
        var row = await Query(db => db.IndexOutbox.SingleAsync(o => o.DocumentId == bad));
        Assert.Null(row.ProcessedAt);
        Assert.Equal(1, row.Attempts);
        Assert.Contains("index unavailable", row.LastError);
        Assert.Equal(IndexStatus.Pending, await Query(db => db.Versions.Where(v => v.Id == badVersions[0]).Select(v => v.IndexStatus).SingleAsync()));
        Assert.Equal(0, await Query(db => db.AuditEvents.CountAsync(a => a.DocumentId == bad)));

        // Once the service is back, the next pass indexes it.
        _index.FailFor.Clear();
        Assert.Empty((await PassAsync()).RetryLater);
        Assert.Single(_index.Chunks[badVersions[0]]);
    }

    [Fact]
    public async Task After_the_last_attempt_the_waiting_versions_are_marked_failed_and_the_row_is_parked()
    {
        var (doc, versions) = await Seed("Never", ("a.md", Text("Text"), IndexStatus.Pending));
        _index.FailFor.Add(versions[0]);

        for (var i = 1; i < OutboxProcessor.MaxAttempts; i++)
        {
            Assert.Equal([doc], (await PassAsync()).RetryLater);
        }
        Assert.Empty((await PassAsync()).RetryLater);

        var version = await Query(db => db.Versions.SingleAsync(v => v.Id == versions[0]));
        Assert.Equal(IndexStatus.Failed, version.IndexStatus);
        Assert.Equal(OutboxProcessor.GaveUpReason, version.IndexError);
        var audit = await Query(db => db.AuditEvents.SingleAsync(a => a.DocumentId == doc));
        Assert.Equal(SystemAudit.Actions.VersionIndexFailed, audit.Action);
        Assert.Contains("\"permanent\":false", audit.Details);
        Assert.DoesNotContain("index unavailable", version.IndexError);

        var row = await Query(db => db.IndexOutbox.SingleAsync(o => o.DocumentId == doc));
        Assert.Null(row.ProcessedAt);
        Assert.Equal(OutboxProcessor.MaxAttempts, row.Attempts);
        Assert.Equal(0, await RunAsync());
    }

    [Fact]
    public async Task A_pass_leaves_out_documents_that_already_failed_in_the_same_run()
    {
        var (doc, versions) = await Seed("Skipped", ("a.md", Text("Text"), IndexStatus.Pending));

        Assert.Equal(0, (await PassAsync(doc)).Handled);
        Assert.False(_index.Chunks.ContainsKey(versions[0]));
        Assert.Equal(0, await Query(db => db.IndexOutbox.Where(o => o.DocumentId == doc).Select(o => o.Attempts).SingleAsync()));
    }

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(4, 120)]
    [InlineData(9, 120)]
    public void Redelivery_waits_longer_each_time_within_the_message_lock(int delivery, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), Worker.RetryDelay(delivery));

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

    // Versions whose upload fails, as when the search service is unreachable.
    public HashSet<Guid> FailFor { get; } = [];

    public Task EnsureIndexAsync(CancellationToken ct) => Task.CompletedTask;

    public Task ReplaceVersionAsync(Guid versionId, IReadOnlyList<Chunk> chunks, CancellationToken ct)
    {
        if (FailFor.Contains(versionId)) throw new HttpRequestException("index unavailable");
        Chunks[versionId] = chunks;
        return Task.CompletedTask;
    }

    public int MetadataUpdates { get; private set; }

    public Task<int> UpdateVersionMetadataAsync(Guid versionId, ChunkMetadata m, CancellationToken ct)
    {
        if (FailFor.Contains(versionId)) throw new HttpRequestException("index unavailable");
        if (!Chunks.TryGetValue(versionId, out var chunks)) return Task.FromResult(0);
        MetadataUpdates++;
        // Like a merge: the metadata fields change, the text and vector stay.
        Chunks[versionId] = chunks.Select(c => Chunk.Create(c.DocumentId, c.VersionId, m, c.ChunkIndex, c.Content, c.ContentVector)).ToList();
        return Task.FromResult(chunks.Count);
    }
}
