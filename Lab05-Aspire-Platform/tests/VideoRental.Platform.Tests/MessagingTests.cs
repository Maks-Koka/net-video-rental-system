using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RabbitMQ.Client;
using VideoRental.Platform.Messaging;
using VideoRental.Platform.Messaging.Events;

namespace VideoRental.Platform.Tests;

/* =============================================================================
   Тести обміну подіями (Лаб. 08) без брокера: формат повідомлень, заголовки,
   передача контексту трасування.
   ============================================================================= */

public class MessagingTests
{
    [Fact]
    public void Event_IsImmutableRecord_WithIdentityAndCorrelation()
    {
        var e = new MovieDailyRateChangedEvent(7, "Film", "Director", "1234567890", 3.5m, 4m) { CorrelationId = "c-1" };
        var copy = e with { };

        Assert.NotEqual(Guid.Empty, e.EventId);
        Assert.Equal(e, copy);                                   // порівняння за значенням
        Assert.Equal(4m, ((IMovieSnapshot)e).DailyRate);         // знімок несе НОВУ ціну
        Assert.Equal("c-1", e.CorrelationId);
    }

    [Fact]
    public void Json_IsCamelCase_AndRoundTrips()
    {
        var e = new MovieRenamedEvent(7, "Old", "New", "Dir", "1234567890", 3.5m) { CorrelationId = "c-2" };

        var json = JsonSerializer.Serialize(e, JsonDefaults.Options);
        var back = JsonSerializer.Deserialize<MovieRenamedEvent>(json, JsonDefaults.Options);

        Assert.Contains("\"eventId\"", json);
        Assert.Contains("\"newTitle\":\"New\"", json);
        Assert.Equal(e, back);
    }

    [Fact]
    public void MalformedJson_ThrowsJsonException_SoMessageGoesToDlq()
    {
        Assert.ThrowsAny<JsonException>(() =>
            JsonSerializer.Deserialize<MovieRenamedEvent>("{not valid json", JsonDefaults.Options));
    }

    [Fact]
    public void Headers_ReadByteArraysAndNumbers()
    {
        var headers = new Dictionary<string, object?>
        {
            [MessageHeaders.CorrelationId] = Encoding.UTF8.GetBytes("abc"),     // так рядки приходять від брокера
            [MessageHeaders.RetryCount] = 2,
            ["x-text-number"] = Encoding.UTF8.GetBytes("3")
        };

        Assert.Equal("abc", MessageHeaders.GetString(headers, MessageHeaders.CorrelationId));
        Assert.Equal(2, MessageHeaders.GetInt(headers, MessageHeaders.RetryCount));
        Assert.Equal(3, MessageHeaders.GetInt(headers, "x-text-number"));
        Assert.Equal(0, MessageHeaders.GetInt(headers, "missing"));
    }

    [Fact]
    public void TraceContext_IsInjectedAsW3CTraceparent()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TracePropagation.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = TracePropagation.StartPublishActivity("catalog-events", "movie.renamed",
            new IntegrationEventInfo("MovieRenamedEvent", Guid.NewGuid().ToString(), "c-3"));
        var props = new BasicProperties();
        TracePropagation.Inject(props);

        Assert.NotNull(activity);
        var traceparent = Assert.IsType<string>(props.Headers!["traceparent"]);
        Assert.Contains(activity!.TraceId.ToHexString(), traceparent);
    }

    [Fact]
    public void Topology_DeadLetterQueue_IsPerConsumerQueue()
    {
        Assert.Equal("rentals.catalog-sync.dlq", Topology.DeadLetterQueue("rentals.catalog-sync"));
        Assert.StartsWith("movie.", Topology.RoutingKeys.MovieDailyRateChanged);
    }
}
