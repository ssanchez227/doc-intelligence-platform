using System.Text.RegularExpressions;
using DocIntel.Api.Auth;
using DocIntel.Api.Content;
using DocIntel.Api.Data;
using DocIntel.Data.Search;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Search;

public sealed record SearchResult(
    Guid DocumentId, string Title, string Category, Guid VersionId, string VersionNumber, string Status,
    IReadOnlyList<SnippetPart> Snippet);

// Count is the number of results after the SQL re-check, so it never counts a document
// the caller may not see (UC-20).
public sealed record SearchResponse(string Query, int Count, IReadOnlyList<SearchResult> Results);

/// <summary>
/// UC-20: keyword search with category, status and version filters, one result per
/// document (its best-matching chunk).
///
/// Two checks, in this order (CLAUDE.md: SQL is the source of truth for permissions):
/// 1. The index filter: retired never, the caller's groups or ownership (administrators
///    excepted), and only the states the caller may see (drafts for contributors and
///    administrators only, UC-26).
/// 2. The SQL re-check of every hit: the document exists, is not retired and the caller
///    may read it, and the version is theirs to see, in a requested state, matching the
///    filters, all as SQL says now. A hit the index allowed but SQL refuses (a permission
///    change the worker has not applied yet) is dropped and counted in the audit event.
/// </summary>
public sealed partial class SearchService(DocIntelDb db, IChunkSearch search, TimeProvider clock, ILogger<SearchService> logger)
{
    public const int MaxQueryLength = 200;

    public async Task<SearchResponse> SearchAsync(CurrentUser user, string? q, int? category, string? status, string? version,
        CancellationToken ct)
    {
        var text = (q ?? "").Trim();
        if (text.Length > MaxQueryLength) throw ContentException.Invalid($"Search text is limited to {MaxQueryLength} characters.");
        if (version is not null && !VersionPattern().IsMatch(version))
        {
            throw ContentException.Invalid("Version must look like 1.0 or 0.2.");
        }

        var canSeeDrafts = user.IsContributor || user.IsAdministrator;
        var visible = canSeeDrafts
            ? new[] { VersionStatus.Published, VersionStatus.Draft, VersionStatus.Archived }
            : [VersionStatus.Published, VersionStatus.Archived];
        List<VersionStatus> statuses;
        if (status is null)
        {
            // By default the current text: published, plus drafts for those who may see them.
            statuses = visible.Where(s => s != VersionStatus.Archived).ToList();
        }
        else if (Enum.TryParse<VersionStatus>(status, ignoreCase: true, out var asked) && Enum.IsDefined(asked))
        {
            // A reader asking for drafts gets none, the same as a search with no matches.
            statuses = visible.Contains(asked) ? [asked] : [];
        }
        else
        {
            throw ContentException.Invalid("Status must be Draft, Published or Archived.");
        }

        var results = new List<SearchResult>();
        var hits = 0;
        var dropped = 0;
        if (statuses.Count > 0)
        {
            var query = new ChunkQuery(
                text,
                user.IsAdministrator ? null : user.GroupKeys.Append(ChunkFields.OwnerGroup(user.Oid)).ToList(),
                statuses.Select(s => s.ToString()).ToList(),
                category,
                version);
            var found = await search.SearchAsync(query, ct);
            hits = found.Count;
            var kept = await RecheckAsync(user, found, statuses, category, version, ct);
            dropped = found.Count - kept.Count;
            results = kept;
        }

        if (dropped > 0)
        {
            logger.LogWarning("Search for {Oid}: the SQL re-check dropped {Dropped} of {Hits} hits the index allowed.", user.Oid, dropped, hits);
        }
        db.Record(user, Audit.Actions.SearchPerformed, null, null, new
        {
            query = text,
            category,
            status,
            version,
            results = results.Count,
            documents = results.Select(r => r.DocumentId),
            hits,
            droppedByRecheck = dropped,
        }, clock);
        await db.SaveChangesAsync(ct);

        return new SearchResponse(text, results.Count, results);
    }

    private async Task<List<SearchResult>> RecheckAsync(CurrentUser user, IReadOnlyList<ChunkHit> hits,
        IReadOnlyList<VersionStatus> statuses, int? category, string? version, CancellationToken ct)
    {
        if (hits.Count == 0) return [];
        var documentIds = hits.Select(h => h.DocumentId).Distinct().ToList();
        var versionIds = hits.Select(h => h.VersionId).Distinct().ToList();
        var docs = await db.Documents.Include(d => d.Groups).Include(d => d.Category)
            .Where(d => documentIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        var versions = await db.Versions.Where(v => versionIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, ct);

        bool Allowed(ChunkHit h) =>
            docs.TryGetValue(h.DocumentId, out var doc)
            && !doc.IsRetired
            && DocumentService.CanReadDocument(user, doc)
            && (category is null || doc.CategoryId == category)
            && versions.TryGetValue(h.VersionId, out var v)
            && v.DocumentId == doc.Id
            && DocumentService.CanSeeVersion(user, v)
            && statuses.Contains(v.Status)
            && (version is null || v.Number == version);

        return hits.Where(Allowed)
            .GroupBy(h => h.DocumentId)
            .Select(g => g.OrderByDescending(h => h.Score).First())
            .OrderByDescending(h => h.Score)
            .Select(h =>
            {
                var doc = docs[h.DocumentId];
                var v = versions[h.VersionId];
                // Title, number and state from SQL, not from the index copy.
                return new SearchResult(doc.Id, doc.Title, doc.Category!.Name, v.Id, v.Number, v.Status.ToString(), h.Snippet);
            })
            .ToList();
    }

    [GeneratedRegex(@"^\d{1,4}\.\d{1,4}$")]
    private static partial Regex VersionPattern();
}
