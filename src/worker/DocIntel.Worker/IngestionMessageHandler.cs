using System.Text.Json;

namespace DocIntel.Worker;

/// <summary>
/// A wake-up from the API: this document has pending rows in the index outbox.
/// The outbox in SQL is the record of the work; the message only says "look now"
/// (decision log, M3).
/// </summary>
public sealed record IndexWakeUp(Guid DocumentId);

/// <summary>
/// Turns a queue message into a wake-up. A message that cannot be read throws,
/// so Service Bus retries it and, after the queue's max delivery count, dead-letters it.
/// </summary>
public sealed class IngestionMessageHandler(ILogger<IngestionMessageHandler> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public IndexWakeUp Handle(string body)
    {
        IndexWakeUp? wakeUp;
        try
        {
            wakeUp = JsonSerializer.Deserialize<IndexWakeUp>(body, Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Ingestion message is not valid JSON.", ex);
        }

        if (wakeUp is null || wakeUp.DocumentId == Guid.Empty)
        {
            throw new InvalidDataException("Ingestion message needs a documentId.");
        }

        logger.LogInformation("Index wake-up received for document {DocumentId}", wakeUp.DocumentId);
        return wakeUp;
    }
}
