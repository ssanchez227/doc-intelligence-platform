using System.Text.Json;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocIntel.Api.Indexing;

// M3: the index outbox in SQL is the record of what the search index must catch up
// with; a queue message only wakes the worker (decision log, M3). Losing a message
// delays the work until the worker next runs, but never loses it.
public interface IIndexWakeUp
{
    Task SendAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken ct);
}

// Used when ServiceBus:FullyQualifiedNamespace is not set (local runs and tests).
public sealed class NoIndexWakeUp : IIndexWakeUp
{
    public Task SendAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken ct) => Task.CompletedTask;
}

// One message per document: {"documentId":"..."}. The API's managed identity has
// the Sender role on the ingestion queue.
public sealed class ServiceBusIndexWakeUp : IIndexWakeUp, IAsyncDisposable
{
    private readonly ServiceBusClient _client;
    private readonly ServiceBusSender _sender;

    public ServiceBusIndexWakeUp(string fullyQualifiedNamespace, string queueName)
    {
        _client = new ServiceBusClient(fullyQualifiedNamespace, new DefaultAzureCredential());
        _sender = _client.CreateSender(queueName);
    }

    public async Task SendAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken ct)
    {
        var messages = documentIds.Select(id => new ServiceBusMessage(
            JsonSerializer.Serialize(new { documentId = id }, JsonSerializerOptions.Web))
        {
            ContentType = "application/json",
            Subject = "index-outbox",
        });
        await _sender.SendMessagesAsync(messages, ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _sender.DisposeAsync();
        await _client.DisposeAsync();
    }
}

// Sends the wake-up after a SaveChanges that added outbox rows has committed, never
// before (the worker would find nothing) and never instead of it. A failed send is
// logged, not thrown: the change is already saved and the outbox row stays pending.
public sealed class IndexWakeUpInterceptor(IIndexWakeUp wakeUp, ILogger<IndexWakeUpInterceptor> logger)
    : SaveChangesInterceptor
{
    private readonly HashSet<Guid> _pending = [];

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
    {
        await SendPendingAsync(ct);
        return result;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        SendPendingAsync(CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => _pending.Clear();

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken ct = default)
    {
        _pending.Clear();
        return Task.CompletedTask;
    }

    private void Collect(DbContext? context)
    {
        if (context is null) return;
        foreach (var entry in context.ChangeTracker.Entries<IndexOutboxEntry>())
        {
            if (entry.State == EntityState.Added) _pending.Add(entry.Entity.DocumentId);
        }
    }

    private async Task SendPendingAsync(CancellationToken ct)
    {
        if (_pending.Count == 0) return;
        var ids = _pending.ToList();
        _pending.Clear();
        try
        {
            await wakeUp.SendAsync(ids, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not wake the ingestion worker for {Count} document(s); the outbox rows stay pending.", ids.Count);
        }
    }
}

public static class IndexingSetup
{
    public static IServiceCollection AddIndexWakeUp(this IServiceCollection services, IConfiguration config)
    {
        var ns = config["ServiceBus:FullyQualifiedNamespace"];
        if (string.IsNullOrEmpty(ns))
        {
            services.AddSingleton<IIndexWakeUp, NoIndexWakeUp>();
        }
        else
        {
            services.AddSingleton<IIndexWakeUp>(new ServiceBusIndexWakeUp(ns, config["ServiceBus:QueueName"] ?? "ingestion"));
        }
        // Scoped, like the DbContext: one interceptor per request holds that request's pending IDs.
        services.AddScoped<IInterceptor, IndexWakeUpInterceptor>();
        return services;
    }
}
