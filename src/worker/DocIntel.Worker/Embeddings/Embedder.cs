using Azure.AI.OpenAI;
using Azure.Identity;
using OpenAI.Embeddings;

namespace DocIntel.Worker.Embeddings;

public interface IEmbedder
{
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct);
}

public sealed class OpenAIOptions
{
    public string? Endpoint { get; set; }
    public string EmbeddingDeployment { get; set; } = "text-embedding-3-small";
    public int EmbeddingDimensions { get; set; } = 512;
}

/// <summary>
/// Azure OpenAI embeddings through the worker's managed identity (Cognitive Services
/// OpenAI User; the account has keys turned off). Sends batches of 16 texts.
/// </summary>
public sealed class AzureOpenAIEmbedder : IEmbedder
{
    private const int BatchSize = 16;
    private readonly EmbeddingClient _client;
    private readonly EmbeddingGenerationOptions _options;

    public AzureOpenAIEmbedder(OpenAIOptions options)
    {
        var endpoint = options.Endpoint ?? throw new InvalidOperationException("OpenAI:Endpoint is not set.");
        _client = new AzureOpenAIClient(new Uri(endpoint), new DefaultAzureCredential()).GetEmbeddingClient(options.EmbeddingDeployment);
        _options = new EmbeddingGenerationOptions { Dimensions = options.EmbeddingDimensions };
    }

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var vectors = new List<float[]>(texts.Count);
        foreach (var batch in texts.Chunk(BatchSize))
        {
            var result = await _client.GenerateEmbeddingsAsync(batch, _options, ct);
            vectors.AddRange(result.Value.OrderBy(e => e.Index).Select(e => e.ToFloats().ToArray()));
        }
        return vectors;
    }
}
