using Azure;
using Azure.Identity;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;
using DocIntel.Data;
using DocIntel.Data.Search;

namespace DocIntel.Worker.Indexing;

/// <summary>One chunk as stored in the index; see <see cref="ChunkFields"/>.</summary>
public sealed record Chunk(
    string Id,
    Guid DocumentId,
    Guid VersionId,
    string VersionNumber,
    string Status,
    bool IsRetired,
    int CategoryId,
    string Title,
    string OwnerOid,
    IReadOnlyList<string> AllowedGroups,
    int ChunkIndex,
    string Content,
    float[] ContentVector)
{
    public static string KeyFor(Guid versionId, int chunkIndex) => $"{versionId:N}_{chunkIndex}";

    public static Chunk Create(Guid documentId, Guid versionId, ChunkMetadata m, int chunkIndex, string content, float[] vector) =>
        new(KeyFor(versionId, chunkIndex), documentId, versionId, m.VersionNumber, m.Status, m.IsRetired, m.CategoryId,
            m.Title, m.OwnerOid, m.AllowedGroups, chunkIndex, content, vector);

    public ChunkMetadata Metadata => new(VersionNumber, Status, IsRetired, CategoryId, Title, OwnerOid, AllowedGroups);
}

/// <summary>
/// The part of a chunk copied from SQL, the same for every chunk of a version. SQL stays
/// the source of truth; <see cref="For"/> is the one place that says how the copy is made.
/// </summary>
public sealed record ChunkMetadata(
    string VersionNumber,
    string Status,
    bool IsRetired,
    int CategoryId,
    string Title,
    string OwnerOid,
    IReadOnlyList<string> AllowedGroups)
{
    // The document's group keys, sorted, plus its owner, so the owner always finds their
    // document. Administrators are not listed: the API lets them see everything.
    public static ChunkMetadata For(Document doc, DocumentVersion version) => new(
        version.Number,
        version.Status.ToString(),
        doc.IsRetired,
        doc.CategoryId,
        doc.Title,
        doc.OwnerOid,
        doc.Groups.Select(g => g.GroupKey).Order(StringComparer.Ordinal)
            .Append(ChunkFields.OwnerGroup(doc.OwnerOid))
            .ToList());
}

public interface IChunkIndex
{
    Task EnsureIndexAsync(CancellationToken ct);

    /// <summary>Replaces every chunk of one version with these (a re-index may make fewer).</summary>
    Task ReplaceVersionAsync(Guid versionId, IReadOnlyList<Chunk> chunks, CancellationToken ct);

    /// <summary>
    /// Rewrites the copy of SQL metadata (groups, status, retired, category, title) on every
    /// chunk of one version, leaving its text and vectors alone. Returns the chunks updated.
    /// </summary>
    Task<int> UpdateVersionMetadataAsync(Guid versionId, ChunkMetadata metadata, CancellationToken ct);
}

public sealed class SearchOptions
{
    public string? Endpoint { get; set; }
    public string IndexName { get; set; } = "chunks";
}

/// <summary>
/// The chunk index in Azure AI Search, through the worker's managed identity (Search
/// Service Contributor to create the index, Search Index Data Contributor to write).
/// Keys are off on the service. Removing a version's old chunks before writing its new
/// ones is not a deletion of content: the index is a copy rebuilt from SQL and Blob.
/// </summary>
public sealed class AzureSearchChunkIndex : IChunkIndex
{
    private readonly SearchIndexClient _indexes;
    private readonly SearchClient _search;
    private readonly string _indexName;
    private readonly int _dimensions;

    public AzureSearchChunkIndex(SearchOptions options, int dimensions)
    {
        var endpoint = new Uri(options.Endpoint ?? throw new InvalidOperationException("Search:Endpoint is not set."));
        var credential = new DefaultAzureCredential();
        _indexName = options.IndexName;
        _dimensions = dimensions;
        _indexes = new SearchIndexClient(endpoint, credential);
        _search = _indexes.GetSearchClient(_indexName);
    }

    public async Task EnsureIndexAsync(CancellationToken ct)
    {
        var index = new SearchIndex(_indexName)
        {
            Fields =
            {
                new SimpleField(ChunkFields.Id, SearchFieldDataType.String) { IsKey = true, IsFilterable = true },
                new SimpleField(ChunkFields.DocumentId, SearchFieldDataType.String) { IsFilterable = true },
                new SimpleField(ChunkFields.VersionId, SearchFieldDataType.String) { IsFilterable = true },
                new SimpleField(ChunkFields.VersionNumber, SearchFieldDataType.String) { IsFilterable = true },
                new SimpleField(ChunkFields.Status, SearchFieldDataType.String) { IsFilterable = true, IsFacetable = true },
                new SimpleField(ChunkFields.IsRetired, SearchFieldDataType.Boolean) { IsFilterable = true },
                new SimpleField(ChunkFields.CategoryId, SearchFieldDataType.Int32) { IsFilterable = true, IsFacetable = true },
                new SearchableField(ChunkFields.Title),
                new SimpleField(ChunkFields.OwnerOid, SearchFieldDataType.String) { IsFilterable = true },
                new SimpleField(ChunkFields.AllowedGroups, SearchFieldDataType.Collection(SearchFieldDataType.String)) { IsFilterable = true },
                new SimpleField(ChunkFields.ChunkIndex, SearchFieldDataType.Int32),
                new SearchableField(ChunkFields.Content) { AnalyzerName = LexicalAnalyzerName.EnMicrosoft },
                // Never returned. The stored copy (about 2 KB a chunk) is kept: without it a partial
                // merge (a metadata update) silently drops the vector (M3 step 4, decision log).
                new VectorSearchField(ChunkFields.ContentVector, _dimensions, "default") { IsHidden = true },
            },
            VectorSearch = new VectorSearch
            {
                Algorithms = { new HnswAlgorithmConfiguration("hnsw") },
                Profiles = { new VectorSearchProfile("default", "hnsw") },
            },
        };
        await _indexes.CreateOrUpdateIndexAsync(index, cancellationToken: ct);
    }

    public async Task ReplaceVersionAsync(Guid versionId, IReadOnlyList<Chunk> chunks, CancellationToken ct)
    {
        var keep = chunks.Select(c => c.Id).ToHashSet();
        var stale = (await ChunkIdsAsync(versionId, ct)).Where(id => !keep.Contains(id)).ToList();

        foreach (var batch in chunks.Chunk(100))
        {
            await _search.MergeOrUploadDocumentsAsync(batch.Select(ToDocument), new IndexDocumentsOptions { ThrowOnAnyError = true }, ct);
        }
        if (stale.Count > 0)
        {
            await _search.DeleteDocumentsAsync(ChunkFields.Id, stale, new IndexDocumentsOptions { ThrowOnAnyError = true }, ct);
        }
    }

    public async Task<int> UpdateVersionMetadataAsync(Guid versionId, ChunkMetadata m, CancellationToken ct)
    {
        var ids = await ChunkIdsAsync(versionId, ct);
        foreach (var batch in ids.Chunk(100))
        {
            // Merge, not upload: only these fields change. Safe because the vector copy is stored.
            var documents = batch.Select(id => new SearchDocument
            {
                [ChunkFields.Id] = id,
                [ChunkFields.VersionNumber] = m.VersionNumber,
                [ChunkFields.Status] = m.Status,
                [ChunkFields.IsRetired] = m.IsRetired,
                [ChunkFields.CategoryId] = m.CategoryId,
                [ChunkFields.Title] = m.Title,
                [ChunkFields.OwnerOid] = m.OwnerOid,
                [ChunkFields.AllowedGroups] = m.AllowedGroups.ToArray(),
            });
            await _search.MergeDocumentsAsync(documents, new IndexDocumentsOptions { ThrowOnAnyError = true }, ct);
        }
        return ids.Count;
    }

    // Every chunk key of one version. The filter is built as a plain string: SearchFilter.Create
    // would quote the field name too. A GUID's text needs no escaping.
    private async Task<List<string>> ChunkIdsAsync(Guid versionId, CancellationToken ct)
    {
        var options = new Azure.Search.Documents.SearchOptions
        {
            Filter = VersionFilter(versionId),
            Select = { ChunkFields.Id },
            Size = 1000,
        };
        var ids = new List<string>();
        var results = await _search.SearchAsync<SearchDocument>("*", options, ct);
        await foreach (var hit in results.Value.GetResultsAsync())
        {
            ids.Add(hit.Document.GetString(ChunkFields.Id));
        }
        return ids;
    }

    public static string VersionFilter(Guid versionId) => $"{ChunkFields.VersionId} eq '{versionId}'";

    private static SearchDocument ToDocument(Chunk c) => new()
    {
        [ChunkFields.Id] = c.Id,
        [ChunkFields.DocumentId] = c.DocumentId.ToString(),
        [ChunkFields.VersionId] = c.VersionId.ToString(),
        [ChunkFields.VersionNumber] = c.VersionNumber,
        [ChunkFields.Status] = c.Status,
        [ChunkFields.IsRetired] = c.IsRetired,
        [ChunkFields.CategoryId] = c.CategoryId,
        [ChunkFields.Title] = c.Title,
        [ChunkFields.OwnerOid] = c.OwnerOid,
        [ChunkFields.AllowedGroups] = c.AllowedGroups.ToArray(),
        [ChunkFields.ChunkIndex] = c.ChunkIndex,
        [ChunkFields.Content] = c.Content,
        [ChunkFields.ContentVector] = c.ContentVector,
    };
}
