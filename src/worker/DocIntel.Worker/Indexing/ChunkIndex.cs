using Azure;
using Azure.Identity;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;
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
}

public interface IChunkIndex
{
    Task EnsureIndexAsync(CancellationToken ct);

    /// <summary>Replaces every chunk of one version with these (a re-index may make fewer).</summary>
    Task ReplaceVersionAsync(Guid versionId, IReadOnlyList<Chunk> chunks, CancellationToken ct);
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
                // Never returned and its extra stored copy dropped, to save the Free tier's storage.
                new VectorSearchField(ChunkFields.ContentVector, _dimensions, "default") { IsHidden = true, IsStored = false },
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
        var stale = new List<string>();
        var options = new Azure.Search.Documents.SearchOptions
        {
            Filter = SearchFilter.Create($"{ChunkFields.VersionId} eq {versionId.ToString()}"),
            Select = { ChunkFields.Id },
            Size = 1000,
        };
        var existing = await _search.SearchAsync<SearchDocument>("*", options, ct);
        await foreach (var hit in existing.Value.GetResultsAsync())
        {
            var id = hit.Document.GetString(ChunkFields.Id);
            if (!keep.Contains(id)) stale.Add(id);
        }

        foreach (var batch in chunks.Chunk(100))
        {
            await _search.MergeOrUploadDocumentsAsync(batch.Select(ToDocument), new IndexDocumentsOptions { ThrowOnAnyError = true }, ct);
        }
        if (stale.Count > 0)
        {
            await _search.DeleteDocumentsAsync(ChunkFields.Id, stale, new IndexDocumentsOptions { ThrowOnAnyError = true }, ct);
        }
    }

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
