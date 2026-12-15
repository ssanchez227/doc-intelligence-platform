using DocIntel.Api.Search;
using DocIntel.Data.Search;
using DocIntel.Data.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocIntel.Api.Tests;

/// <summary>
/// Stands in for the chunk index in AI Search. It applies a <see cref="ChunkQuery"/> the
/// way the OData filter from <see cref="ChunkFilter"/> does, and matches every word of the
/// text, case-insensitively, in a chunk's content or title. One chunk per version, built
/// from SQL as the worker builds it, so a test can also leave it stale on purpose.
/// </summary>
public sealed class FakeChunkSearch : IChunkSearch
{
    public sealed record FakeChunk(
        Guid DocumentId, Guid VersionId, string VersionNumber, string Status, bool IsRetired, int CategoryId,
        string Title, IReadOnlyList<string> AllowedGroups, string Content);

    private readonly object _gate = new();
    private List<FakeChunk> _chunks = [];

    public List<ChunkQuery> Queries { get; } = [];

    // A broken index that ignores the filter: the SQL re-check must still hold.
    public bool IgnoreFilter { get; set; }

    public IReadOnlyList<FakeChunk> Chunks { get { lock (_gate) return _chunks.ToList(); } }

    /// <summary>What the worker would write now: every version not Failed, from SQL and Blob.</summary>
    public async Task IndexFromSqlAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocIntelDb>();
        var files = scope.ServiceProvider.GetRequiredService<IFileStore>();
        var docs = await db.Documents.Include(d => d.Groups).Include(d => d.Versions).ToListAsync();
        var chunks = new List<FakeChunk>();
        foreach (var doc in docs)
        {
            var groups = ChunkFields.AllowedGroupsFor(doc.Groups.Select(g => g.GroupKey), doc.OwnerOid);
            foreach (var v in doc.Versions.Where(v => v.IndexStatus != IndexStatus.Failed))
            {
                await using var stream = await files.OpenReadAsync(v.BlobPath, CancellationToken.None);
                var text = await new StreamReader(stream).ReadToEndAsync();
                chunks.Add(new FakeChunk(doc.Id, v.Id, v.Number, v.Status.ToString(), doc.IsRetired, doc.CategoryId,
                    doc.Title, groups, text));
            }
        }
        lock (_gate) _chunks = chunks;
    }

    public Task<IReadOnlyList<ChunkHit>> SearchAsync(ChunkQuery query, CancellationToken ct)
    {
        List<FakeChunk> chunks;
        lock (_gate)
        {
            Queries.Add(query);
            chunks = _chunks.ToList();
        }
        var words = query.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.ToLowerInvariant()).Where(w => w != "*").ToList();

        IReadOnlyList<ChunkHit> hits = chunks
            .Where(c => IgnoreFilter || Passes(c, query))
            .Select(c => (Chunk: c, Score: words.Sum(w => Count(c.Content, w) + Count(c.Title, w))))
            .Where(x => words.All(w => x.Chunk.Content.Contains(w, StringComparison.OrdinalIgnoreCase)
                                       || x.Chunk.Title.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(x => x.Score)
            .Take(query.Top)
            .Select(x => new ChunkHit($"{x.Chunk.VersionId:N}_0", x.Chunk.DocumentId, x.Chunk.VersionId,
                x.Chunk.VersionNumber, x.Chunk.Status, x.Score, Snippet(x.Chunk.Content, words)))
            .ToList();
        return Task.FromResult(hits);
    }

    private static bool Passes(FakeChunk c, ChunkQuery q) =>
        !c.IsRetired
        && (q.AllowedGroups is null || c.AllowedGroups.Any(q.AllowedGroups.Contains))
        && q.Statuses.Contains(c.Status)
        && (q.CategoryId is null || c.CategoryId == q.CategoryId)
        && (q.VersionNumber is null || c.VersionNumber == q.VersionNumber);

    private static int Count(string text, string word)
    {
        var n = 0;
        for (var i = text.IndexOf(word, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = text.IndexOf(word, i + word.Length, StringComparison.OrdinalIgnoreCase)) n++;
        return n;
    }

    private static IReadOnlyList<SnippetPart> Snippet(string content, IReadOnlyList<string> words)
    {
        var first = words.Select(w => (Word: w, At: content.IndexOf(w, StringComparison.OrdinalIgnoreCase)))
            .Where(x => x.At >= 0).OrderBy(x => x.At).FirstOrDefault();
        if (first.Word is null) return Snippets.Plain(content);
        return Snippets.Split(content[..first.At] + "\u0002" + content.Substring(first.At, first.Word.Length) + "\u0003"
            + content[(first.At + first.Word.Length)..], "\u0002", "\u0003");
    }
}
