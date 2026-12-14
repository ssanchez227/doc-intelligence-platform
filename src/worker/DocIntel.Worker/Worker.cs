using Azure.Identity;
using Azure.Messaging.ServiceBus;
using DocIntel.Worker.Indexing;

namespace DocIntel.Worker;

/// <summary>
/// The ingestion worker (M3). On start it makes sure the chunk index exists and works
/// through any pending outbox rows (the worker scales to zero, so work may have queued
/// while it slept). Then each queue message from the API wakes another pass. Without
/// Service Bus (local runs) it sweeps every 30 seconds instead.
///
/// It idles, with a warning, until the database, search and embedding settings are all
/// present. Queue access uses the app's managed identity (AZURE_CLIENT_ID).
/// </summary>
public sealed class Worker(
    IConfiguration configuration,
    IngestionMessageHandler handler,
    IServiceProvider services,
    ILogger<Worker> logger) : BackgroundService
{
    public static bool IsConfigured(IConfiguration c) =>
        !string.IsNullOrEmpty(c["Database:Provider"]) &&
        !string.IsNullOrEmpty(c["Search:Endpoint"]) &&
        !string.IsNullOrEmpty(c["OpenAI:Endpoint"]);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsConfigured(configuration))
        {
            logger.LogWarning("Database:Provider, Search:Endpoint and OpenAI:Endpoint must all be set; the worker is idle.");
            await IdleAsync(stoppingToken);
            return;
        }

        var runner = services.GetRequiredService<IndexingRunner>();
        // A failure here (the index service or database unreachable, a missing role) is
        // logged, not fatal: the worker keeps listening and the next wake-up tries again.
        await TryAsync("Preparing the chunk index", () => runner.EnsureIndexAsync(stoppingToken));
        await TryAsync("The startup sweep", () => runner.RunAsync(stoppingToken));

        var ns = configuration["ServiceBus:FullyQualifiedNamespace"];
        if (string.IsNullOrEmpty(ns))
        {
            logger.LogInformation("No Service Bus configured; sweeping the outbox every 30 seconds.");
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    await TryAsync("A sweep", () => runner.RunAsync(stoppingToken));
                }
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
            return;
        }

        var queue = configuration["ServiceBus:QueueName"] ?? "ingestion";
        await using var client = new ServiceBusClient(ns, new DefaultAzureCredential());
        await using var processor = client.CreateProcessor(queue, new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = false,
            MaxConcurrentCalls = 1,
        });

        processor.ProcessMessageAsync += async args =>
        {
            // A bad message, or a run that fails outright (the database unreachable),
            // throws here: Service Bus redelivers it, and after the queue's max delivery
            // count (5) moves it to the dead-letter queue.
            handler.Handle(args.Message.Body.ToString());
            var retryLater = await runner.RunAsync(args.CancellationToken);
            if (retryLater.Count == 0)
            {
                await args.CompleteMessageAsync(args.Message, args.CancellationToken);
                return;
            }

            // Some documents failed for a passing reason and will be tried again (UC-28).
            // Wait, then hand the message back so it comes round again; the worker would
            // otherwise sleep until the next upload. The outbox gives up on a document after
            // five attempts, and Service Bus on the message after five deliveries.
            var wait = RetryDelay(args.Message.DeliveryCount);
            logger.LogWarning("{Count} document(s) will be tried again in {Seconds} s (delivery {Delivery}).",
                retryLater.Count, wait.TotalSeconds, args.Message.DeliveryCount);
            await Task.Delay(wait, args.CancellationToken);
            await args.AbandonMessageAsync(args.Message, cancellationToken: args.CancellationToken);
        };
        processor.ProcessErrorAsync += args =>
        {
            logger.LogError(args.Exception, "Ingestion message failed ({Source}); it will be retried or dead-lettered.", args.ErrorSource);
            return Task.CompletedTask;
        };

        await processor.StartProcessingAsync(stoppingToken);
        logger.LogInformation("Listening on {Namespace}/{Queue}", ns, queue);
        await IdleAsync(stoppingToken);
        await processor.StopProcessingAsync();
    }

    // 30 s, 60 s, 90 s, then 2 minutes: well inside the queue's 5-minute lock.
    public static TimeSpan RetryDelay(int deliveryCount) =>
        TimeSpan.FromSeconds(Math.Min(30 * Math.Max(deliveryCount, 1), 120));

    private async Task TryAsync(string what, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "{What} failed; the worker keeps running.", what);
        }
    }

    private static Task IdleAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { });
}
