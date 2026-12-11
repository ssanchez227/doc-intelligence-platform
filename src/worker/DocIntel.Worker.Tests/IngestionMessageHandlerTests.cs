using Microsoft.Extensions.Logging.Abstractions;

namespace DocIntel.Worker.Tests;

public class IngestionMessageHandlerTests
{
    private readonly IngestionMessageHandler _handler = new(NullLogger<IngestionMessageHandler>.Instance);

    [Fact]
    public void Reads_the_wake_up_the_api_sends()
    {
        var id = Guid.NewGuid();

        var wakeUp = _handler.Handle($$"""{"documentId":"{{id}}"}""");

        Assert.Equal(new IndexWakeUp(id), wakeUp);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"documentId":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData("""{"documentId":"not-a-guid"}""")]
    public void Rejects_a_bad_message_so_it_is_retried_then_dead_lettered(string body)
    {
        Assert.Throws<InvalidDataException>(() => _handler.Handle(body));
    }
}
