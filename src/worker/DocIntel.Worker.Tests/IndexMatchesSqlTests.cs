using DocIntel.Data;
using DocIntel.Worker.Indexing;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Worker.Tests;

// M3 step 4, UC-15 (index check): after a permission change, a publish, a retire or an
// unretire, every chunk in the index carries what SQL says now. SQL is the source of
// truth; the index holds a copy that the search filter uses first.
public sealed partial class OutboxProcessorTests
{
    // Changes made the way the API makes them: the change and its outbox row together.
    private Task Change(Guid documentId, string reason, Action<DocIntelDb, Document> change) =>
        Query(async db =>
        {
            var doc = await db.Documents.Include(d => d.Groups).Include(d => d.Versions).SingleAsync(d => d.Id == documentId);
            change(db, doc);
            db.QueueIndexing(documentId, reason, DateTimeOffset.UtcNow);
            return await db.SaveChangesAsync();
        });

    private Task SetGroups(Guid documentId, params string[] keys) =>
        Change(documentId, IndexOutboxEntry.Reasons.PermissionsChanged, (db, doc) =>
        {
            db.DocumentGroups.RemoveRange(doc.Groups.Where(g => !keys.Contains(g.GroupKey)).ToList());
            db.DocumentGroups.AddRange(keys.Where(k => doc.Groups.All(g => g.GroupKey != k))
                .Select(k => new DocumentGroup { DocumentId = documentId, GroupKey = k }));
        });

    // Publishing: a new major version pointing at the same file, Published; the previous
    // published version becomes Archived.
    private async Task<Guid> Publish(Guid documentId, int major)
    {
        var id = Guid.NewGuid();
        await Change(documentId, IndexOutboxEntry.Reasons.Published, (db, doc) =>
        {
            var source = doc.Versions.OrderByDescending(v => v.Major).ThenByDescending(v => v.Minor).First();
            foreach (var old in doc.Versions.Where(v => v.Status == VersionStatus.Published)) old.Status = VersionStatus.Archived;
            db.Versions.Add(new DocumentVersion
            {
                Id = id, DocumentId = documentId, Major = major, Minor = 0, Status = VersionStatus.Published,
                FileName = source.FileName, ContentType = source.ContentType, SizeBytes = source.SizeBytes, Sha256 = source.Sha256,
                BlobPath = source.BlobPath, AuthorOid = Owner, AuthorName = "Owner", CreatedAt = DateTimeOffset.UtcNow,
            });
            doc.PublishedVersionId = id;
        });
        return id;
    }

    private Task SetRetired(Guid documentId, bool retired) =>
        Change(documentId, retired ? IndexOutboxEntry.Reasons.Retired : IndexOutboxEntry.Reasons.Unretired,
            (_, doc) => doc.IsRetired = retired);

    // The check itself: every indexed version has chunks, each carrying the document's and
    // version's SQL values; versions not indexed have none; nothing else is in the index.
    private async Task AssertIndexMatchesSql()
    {
        await using var db = NewDb();
        var docs = await db.Documents.Include(d => d.Groups).Include(d => d.Versions).ToListAsync();
        var versionIds = docs.SelectMany(d => d.Versions).Select(v => v.Id).ToHashSet();
        Assert.All(_index.Chunks.Keys, id => Assert.Contains(id, versionIds));

        foreach (var doc in docs)
        {
            var groups = doc.Groups.Select(g => g.GroupKey).Order(StringComparer.Ordinal).Append($"user:{doc.OwnerOid}").ToList();
            foreach (var version in doc.Versions)
            {
                if (version.IndexStatus != IndexStatus.Indexed)
                {
                    Assert.False(_index.Chunks.ContainsKey(version.Id), $"{version.Number} is {version.IndexStatus} but has chunks");
                    continue;
                }
                var chunks = _index.Chunks[version.Id];
                Assert.NotEmpty(chunks);
                Assert.All(chunks, c =>
                {
                    Assert.Equal(doc.Id, c.DocumentId);
                    Assert.Equal(version.Number, c.VersionNumber);
                    Assert.Equal(version.Status.ToString(), c.Status);
                    Assert.Equal(doc.IsRetired, c.IsRetired);
                    Assert.Equal(doc.CategoryId, c.CategoryId);
                    Assert.Equal(doc.Title, c.Title);
                    Assert.Equal(doc.OwnerOid, c.OwnerOid);
                    Assert.Equal(groups, c.AllowedGroups);
                });
            }
        }
    }

    private IEnumerable<Chunk> ChunksOf(Guid versionId) => _index.Chunks[versionId];

    [Fact]
    public async Task A_permission_change_reaches_every_chunk_of_every_indexed_version()
    {
        var (doc, versions) = await Seed("Payroll",
            ("a.md", Text("First draft"), IndexStatus.Pending),
            ("b.md", Text("Second draft"), IndexStatus.Pending));
        await RunAsync();
        Assert.All(versions, v => Assert.All(ChunksOf(v), c => Assert.Equal(["finance", $"user:{Owner}"], c.AllowedGroups)));

        await SetGroups(doc, "hr");
        var embedded = _embedder.Embedded;
        await RunAsync();

        Assert.All(versions, v => Assert.All(ChunksOf(v), c => Assert.Equal(["hr", $"user:{Owner}"], c.AllowedGroups)));
        Assert.Equal(embedded, _embedder.Embedded); // metadata only: no new embeddings
        await AssertIndexMatchesSql();

        var refreshed = await Query(db => db.AuditEvents.Where(a => a.DocumentId == doc && a.Action == SystemAudit.Actions.IndexRefreshed).ToListAsync());
        var audit = Assert.Single(refreshed);
        Assert.Equal(SystemAudit.ActorOid, audit.ActorOid);
        Assert.Contains("\"hr\"", audit.Details);
        Assert.NotNull(await Query(db => db.IndexOutbox.Where(o => o.DocumentId == doc).OrderBy(o => o.Id).Select(o => o.ProcessedAt).LastAsync()));
    }

    [Fact]
    public async Task Removing_a_group_takes_it_off_the_chunks_and_adding_one_puts_it_on()
    {
        var (doc, versions) = await Seed("Bonus plan", ("a.md", Text("Bonus"), IndexStatus.Pending));
        await RunAsync();

        await SetGroups(doc, "finance", "hr", "readers");
        await RunAsync();
        Assert.Equal(["finance", "hr", "readers", $"user:{Owner}"], Assert.Single(ChunksOf(versions[0])).AllowedGroups);

        await SetGroups(doc); // owner only
        await RunAsync();
        Assert.Equal([$"user:{Owner}"], Assert.Single(ChunksOf(versions[0])).AllowedGroups);
        await AssertIndexMatchesSql();
    }

    [Fact]
    public async Task Publishing_indexes_the_new_version_and_archives_the_previous_ones_chunks()
    {
        var (doc, versions) = await Seed("Handbook", ("handbook.md", Text("Handbook text"), IndexStatus.Pending));
        await RunAsync();

        var first = await Publish(doc, 1);
        await RunAsync();
        Assert.Equal("Published", Assert.Single(ChunksOf(first)).Status);
        Assert.Equal("Draft", Assert.Single(ChunksOf(versions[0])).Status);

        var second = await Publish(doc, 2);
        await RunAsync();
        Assert.Equal("Archived", Assert.Single(ChunksOf(first)).Status);
        Assert.Equal("Published", Assert.Single(ChunksOf(second)).Status);
        await AssertIndexMatchesSql();
    }

    [Fact]
    public async Task Retire_and_unretire_reach_the_chunks()
    {
        var (doc, versions) = await Seed("Old policy",
            ("a.md", Text("Old"), IndexStatus.Pending),
            ("b.md", Text("Older"), IndexStatus.Pending));
        await RunAsync();

        await SetRetired(doc, true);
        await RunAsync();
        Assert.All(versions, v => Assert.True(Assert.Single(ChunksOf(v)).IsRetired));
        await AssertIndexMatchesSql();

        await SetRetired(doc, false);
        await RunAsync();
        Assert.All(versions, v => Assert.False(Assert.Single(ChunksOf(v)).IsRetired));
        await AssertIndexMatchesSql();
    }

    [Fact]
    public async Task A_lifecycle_of_changes_across_documents_leaves_the_index_matching_sql()
    {
        var (finance, _) = await Seed("Forecast", ("f.md", Text("Forecast"), IndexStatus.Pending));
        var (hr, _) = await Seed("Leave", ("l.md", Text("Leave"), IndexStatus.Pending), ("l2.md", Text("Leave 2"), IndexStatus.Pending));
        var (broken, _) = await Seed("Broken", ("x.pdf", Text("not a pdf"), IndexStatus.Pending));
        await RunAsync();

        await SetGroups(hr, "hr");
        await Publish(finance, 1);
        await SetGroups(finance, "finance", "readers");
        await Publish(hr, 1);
        await SetRetired(finance, true);
        await SetGroups(broken, "hr");
        await RunAsync();
        await AssertIndexMatchesSql();

        await Publish(hr, 2);
        await SetRetired(finance, false);
        await RunAsync();
        await AssertIndexMatchesSql();
    }

    [Fact]
    public async Task A_change_made_while_the_index_is_down_reaches_it_on_the_next_try()
    {
        var (doc, versions) = await Seed("Delayed", ("a.md", Text("Text"), IndexStatus.Pending));
        await RunAsync();

        await SetGroups(doc, "hr");
        _index.FailFor.Add(versions[0]);
        Assert.Equal([doc], (await PassAsync()).RetryLater);
        Assert.Equal(["finance", $"user:{Owner}"], Assert.Single(ChunksOf(versions[0])).AllowedGroups);

        _index.FailFor.Clear();
        Assert.Empty((await PassAsync()).RetryLater);
        await AssertIndexMatchesSql();
    }

    [Fact]
    public void Chunk_metadata_lists_the_groups_in_order_and_the_owner_last()
    {
        var doc = new Document
        {
            Id = Guid.NewGuid(), Title = "T", CategoryId = 2, OwnerOid = "oid-1", OwnerName = "O",
            Groups = [new DocumentGroup { GroupKey = "readers" }, new DocumentGroup { GroupKey = "finance" }],
        };
        var version = new DocumentVersion { Id = Guid.NewGuid(), Major = 1, Minor = 0, Status = VersionStatus.Published, FileName = "f", ContentType = "t", Sha256 = "x", BlobPath = "p", AuthorOid = "a", AuthorName = "A" };

        var m = ChunkMetadata.For(doc, version);

        Assert.Equal(["finance", "readers", "user:oid-1"], m.AllowedGroups);
        Assert.Equal(("1.0", "Published", false, 2), (m.VersionNumber, m.Status, m.IsRetired, m.CategoryId));
    }

    // The filter that finds a version's chunks names the field bare and quotes the value
    // (step 2's SearchFilter.Create quoted the field name too, so it matched nothing).
    [Fact]
    public void The_version_filter_names_the_field_and_quotes_the_id()
    {
        var id = Guid.Parse("0b6f6f53-1c3e-4c55-9d43-2f0f1c4b8a11");
        Assert.Equal("versionId eq '0b6f6f53-1c3e-4c55-9d43-2f0f1c4b8a11'", AzureSearchChunkIndex.VersionFilter(id));
    }
}
