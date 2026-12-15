using Azure;
using Azure.Identity;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;
using DocIntel.Data.Search;

namespace DocIntel.Api.Search;

/// <summary>
/// One query against the chunk index (UC-20). Everything that narrows the hits is typed
/// here, so the filter sent to AI Search is built in one place (<see cref="ChunkFilter"/>)
/// and a stand-in index in tests can apply the same rules.
/// </summary>
/// <param name="Text">The words to look for; empty means every chunk the filter allows.</param>
/// <param name="AllowedGroups">
/// The caller's group keys plus <c>user:{oid}</c>; a chunk must list one of them. Null only
/// for administrators, who read everything.
/// </param>
/// <param name="Statuses">The version states to include; never empty.</param>
public sealed record ChunkQuery(
    string Text,
    IReadOnlyList<string>? AllowedGroups,
    IReadOnlyList<string> Statuses,
    int? CategoryId,
    string? VersionNumber,
    int Top = 50);

/// <summary>A piece of a snippet; <see cref="Match"/> marks the words that matched.</summary>
public sealed record SnippetPart(string Text, bool Match);

public sealed record ChunkHit(
    string ChunkId, Guid DocumentId, Guid VersionId, string VersionNumber, string Status, double Score,
    IReadOnlyList<SnippetPart> Snippet);

public interface IChunkSearch
{
    Task<IReadOnlyList<ChunkHit>> SearchAsync(ChunkQuery query, CancellationToken ct);
}

/// <summary>Search is not configured (no Search:Endpoint), as in a local run without Azure.</summary>
public sealed class SearchUnavailableException() : Exception("Search is not configured.");

public sealed class NoChunkSearch : IChunkSearch
{
    public Task<IReadOnlyList<ChunkHit>> SearchAsync(ChunkQuery query, CancellationToken ct) =>
        throw new SearchUnavailableException();
}

/// <summary>The OData filter for a <see cref="ChunkQuery"/>. Retired documents are never included.</summary>
public static class ChunkFilter
{
    public static string Build(ChunkQuery q)
    {
        var parts = new List<string> { $"{ChunkFields.IsRetired} eq false" };
        if (q.AllowedGroups is not null)
        {
            // search.in with a comma delimiter: values are group keys and "user:{oid}",
            // which hold no commas (checked), and quotes are doubled for OData.
            parts.Add($"{ChunkFields.AllowedGroups}/any(g: search.in(g, '{InList(q.AllowedGroups)}', ','))");
        }
        parts.Add($"search.in({ChunkFields.Status}, '{InList(q.Statuses)}', ',')");
        if (q.CategoryId is { } category) parts.Add($"{ChunkFields.CategoryId} eq {category}");
        if (q.VersionNumber is { } version) parts.Add($"{ChunkFields.VersionNumber} eq '{Quote(version)}'");
        return string.Join(" and ", parts);
    }

    private static string InList(IReadOnlyList<string> values)
    {
        if (values.Count == 0) throw new ArgumentException("A search.in list needs at least one value.");
        if (values.Any(v => v.Contains(','))) throw new ArgumentException("search.in values cannot contain commas.");
        return Quote(string.Join(',', values));
    }

    private static string Quote(string value) => value.Replace("'", "''");
}

public sealed class SearchSettings
{
    public string? Endpoint { get; set; }
    public string IndexName { get; set; } = "chunks";
}

/// <summary>
/// AI Search through the API's managed identity (Search Index Data Reader; keys are off).
/// Matches are marked with control characters and split into <see cref="SnippetPart"/>s,
/// so no markup from a document ever reaches the browser as HTML.
/// </summary>
public sealed class AzureChunkSearch(SearchSettings settings) : IChunkSearch
{
    private const string Pre = "\u0002";
    private const string Post = "\u0003";

    private readonly SearchClient _client = new(
        new Uri(settings.Endpoint ?? throw new InvalidOperationException("Search:Endpoint is not set.")),
        settings.IndexName, new DefaultAzureCredential());

    public async Task<IReadOnlyList<ChunkHit>> SearchAsync(ChunkQuery query, CancellationToken ct)
    {
        var options = new SearchOptions
        {
            Filter = ChunkFilter.Build(query),
            Size = query.Top,
            SearchMode = SearchMode.All,
            QueryType = SearchQueryType.Simple,
            SearchFields = { ChunkFields.Content, ChunkFields.Title },
            Select = { ChunkFields.Id, ChunkFields.DocumentId, ChunkFields.VersionId, ChunkFields.VersionNumber, ChunkFields.Status, ChunkFields.Content },
            HighlightFields = { ChunkFields.Content },
            HighlightPreTag = Pre,
            HighlightPostTag = Post,
        };
        var text = string.IsNullOrWhiteSpace(query.Text) ? "*" : query.Text;
        Response<SearchResults<SearchDocument>> response = await _client.SearchAsync<SearchDocument>(text, options, ct);

        var hits = new List<ChunkHit>();
        await foreach (var result in response.Value.GetResultsAsync())
        {
            var d = result.Document;
            string? highlight = null;
            if (result.Highlights is { } marks && marks.TryGetValue(ChunkFields.Content, out var fragments)) highlight = fragments.FirstOrDefault();
            hits.Add(new ChunkHit(
                d.GetString(ChunkFields.Id),
                Guid.Parse(d.GetString(ChunkFields.DocumentId)),
                Guid.Parse(d.GetString(ChunkFields.VersionId)),
                d.GetString(ChunkFields.VersionNumber),
                d.GetString(ChunkFields.Status),
                result.Score ?? 0,
                highlight is null ? Snippets.Plain(d.GetString(ChunkFields.Content)) : Snippets.Split(highlight, Pre, Post)));
        }
        return hits;
    }
}

public static class Snippets
{
    public const int PlainLength = 240;

    // Text with Pre...Post markers into parts.
    public static IReadOnlyList<SnippetPart> Split(string marked, string pre, string post)
    {
        var parts = new List<SnippetPart>();
        var rest = marked;
        while (rest.Length > 0)
        {
            var start = rest.IndexOf(pre, StringComparison.Ordinal);
            if (start < 0) { parts.Add(new(rest, false)); break; }
            if (start > 0) parts.Add(new(rest[..start], false));
            var end = rest.IndexOf(post, start + pre.Length, StringComparison.Ordinal);
            if (end < 0) { parts.Add(new(rest[(start + pre.Length)..], true)); break; }
            parts.Add(new(rest[(start + pre.Length)..end], true));
            rest = rest[(end + post.Length)..];
        }
        return parts;
    }

    // The start of a chunk, when there is no match to show (a filter-only search).
    public static IReadOnlyList<SnippetPart> Plain(string? content)
    {
        var text = content ?? "";
        return [new(text.Length <= PlainLength ? text : text[..PlainLength] + "…", false)];
    }
}
