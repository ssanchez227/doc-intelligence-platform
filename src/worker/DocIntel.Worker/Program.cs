using Azure.Monitor.OpenTelemetry.Exporter;
using DocIntel.Data;
using DocIntel.Worker;
using DocIntel.Worker.Embeddings;
using DocIntel.Worker.Indexing;
using OpenTelemetry.Trace;

var builder = Host.CreateApplicationBuilder(args);

// Traces (including the Azure SDKs' own) and logs go to Application Insights
// whenever the connection string is present.
if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
{
    builder.Services.AddOpenTelemetry()
        .WithTracing(tracing => tracing
            .AddSource("Azure.*")
            .AddAzureMonitorTraceExporter());
    builder.Logging.AddOpenTelemetry(logging => logging.AddAzureMonitorLogExporter());
}

// SQL (versions, groups, outbox) and Blob (files) through the shared data library.
builder.Services.AddDocIntelData(builder.Configuration);

// Embeddings and the chunk index. Created on first use, so a worker without these
// settings starts (and idles) instead of failing.
var openAI = builder.Configuration.GetSection("OpenAI").Get<OpenAIOptions>() ?? new OpenAIOptions();
var search = builder.Configuration.GetSection("Search").Get<SearchOptions>() ?? new SearchOptions();
builder.Services.AddSingleton<IEmbedder>(_ => new AzureOpenAIEmbedder(openAI));
builder.Services.AddSingleton<IChunkIndex>(_ => new AzureSearchChunkIndex(search, openAI.EmbeddingDimensions));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<OutboxProcessor>();
builder.Services.AddSingleton<IndexingRunner>();
builder.Services.AddSingleton<IngestionMessageHandler>();
builder.Services.AddHostedService<Worker>();

builder.Build().Run();
