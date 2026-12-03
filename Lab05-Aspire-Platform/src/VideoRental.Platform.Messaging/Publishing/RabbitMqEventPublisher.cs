using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using VideoRental.Platform.Messaging.Events;

namespace VideoRental.Platform.Messaging.Publishing;

/// <summary>Публікація інтеграційних подій (Лаб. 08, Частина 2.2).</summary>
public interface IEventPublisher
{
    Task PublishAsync<T>(T @event, string exchange, string routingKey, CancellationToken ct = default)
        where T : IntegrationEvent;
}

/* =============================================================================
   RabbitMqEventPublisher.

   • IConnection — один на застосунок (singleton від Aspire.RabbitMQ.Client);
     канал (IChannel) створюється на одну публікацію й одразу закривається;
   • publisher confirms: BasicPublishAsync повертається лише після того, як
     брокер ПІДТВЕРДИВ, що прийняв повідомлення (інакше — виняток);
   • BasicProperties: Persistent (DeliveryMode = 2, переживає рестарт
     брокера разом із durable-чергою), ContentType, MessageId = EventId,
     Type = назва події, Timestamp; заголовки x-correlation-id,
     x-schema-version, x-occurred-at і W3C traceparent;
   • тіло — JSON (System.Text.Json, camelCase).

   Викликається ПІСЛЯ успішного SaveChanges (див. PublishingMovieService у
   Каталозі). Якщо публікація не вдалася, зміна в БД уже збережена — виняток
   прокидається далі, а подія логується повністю (тип, EventId, JSON), щоб її
   можна було відтворити вручну. Повну гарантію дав би Transactional Outbox.
   ============================================================================= */

public sealed class RabbitMqEventPublisher(
    IConnection connection,
    MessagingMetrics metrics,
    ILogger<RabbitMqEventPublisher> logger) : IEventPublisher
{
    private static readonly CreateChannelOptions ConfirmedChannel = new(
        publisherConfirmationsEnabled: true,
        publisherConfirmationTrackingEnabled: true);

    public async Task PublishAsync<T>(T @event, string exchange, string routingKey, CancellationToken ct = default)
        where T : IntegrationEvent
    {
        var eventType = typeof(T).Name;
        var info = new IntegrationEventInfo(eventType, @event.EventId.ToString(), @event.CorrelationId);

        using var activity = TracePropagation.StartPublishActivity(exchange, routingKey, info);
        var body = JsonSerializer.SerializeToUtf8Bytes(@event, JsonDefaults.Options);

        var props = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            ContentEncoding = "utf-8",
            MessageId = info.EventId,
            Type = eventType,
            CorrelationId = @event.CorrelationId,
            Timestamp = new AmqpTimestamp(new DateTimeOffset(@event.OccurredAt).ToUnixTimeSeconds()),
            AppId = AppDomain.CurrentDomain.FriendlyName,
            Headers = new Dictionary<string, object?>
            {
                [MessageHeaders.CorrelationId] = @event.CorrelationId,
                [MessageHeaders.SchemaVersion] = @event.SchemaVersion,
                [MessageHeaders.OccurredAt] = @event.OccurredAt.ToString("O")
            }
        };
        TracePropagation.Inject(props);

        try
        {
            await using var channel = await connection.CreateChannelAsync(ConfirmedChannel, ct);
            await Topology.DeclareExchangesAsync(channel, ct);
            await channel.BasicPublishAsync(exchange, routingKey, mandatory: false, props, body, ct);

            metrics.Published(eventType, success: true);
            logger.LogInformation(
                "Published {EventType} {EventId} to {Exchange}/{RoutingKey} (CorrelationId {CorrelationId})",
                eventType, info.EventId, exchange, routingKey, @event.CorrelationId);
        }
        catch (Exception ex)
        {
            metrics.Published(eventType, success: false);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            logger.LogError(ex,
                "Failed to publish {EventType} {EventId} to {Exchange}/{RoutingKey} (CorrelationId {CorrelationId}). " +
                "The change is already saved; event payload for manual replay: {Payload}",
                eventType, info.EventId, exchange, routingKey, @event.CorrelationId,
                System.Text.Encoding.UTF8.GetString(body));
            throw;
        }
    }
}
