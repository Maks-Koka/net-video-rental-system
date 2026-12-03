using System.Diagnostics;
using System.Text;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace VideoRental.Platform.Messaging;

/* =============================================================================
   Передача контексту трасування через брокер (Лаб. 08, Частина 4).

   Publisher: span "catalog-events publish" (Producer) і заголовок W3C
   traceparent у властивостях повідомлення (пропагатор OpenTelemetry).
   Consumer: контекст витягується із заголовків (значення приходять як byte[])
   і стає БАТЬКОМ span-а "<queue> process" (Consumer). Так утворюється один
   наскрізний trace: HTTP PUT /api/movies/{id} -> publish -> process в
   rentals-api і reviews-api -> SQL / MongoDB.
   ActivitySource "Platform.Messaging" підключено в ServiceDefaults (AddSource).
   ============================================================================= */

public static class TracePropagation
{
    public const string SourceName = "Platform.Messaging";
    public static readonly ActivitySource Source = new(SourceName);

    private static TextMapPropagator Propagator => Propagators.DefaultTextMapPropagator;

    public static Activity? StartPublishActivity(string exchange, string routingKey, IntegrationEventInfo info)
    {
        var activity = Source.StartActivity($"{exchange} publish", ActivityKind.Producer);
        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.operation.type", "publish");
        activity?.SetTag("messaging.destination.name", exchange);
        activity?.SetTag("messaging.rabbitmq.destination.routing_key", routingKey);
        activity?.SetTag("messaging.message.id", info.EventId);
        activity?.SetTag("messaging.message.type", info.EventType);
        activity?.SetTag("correlation.id", info.CorrelationId);
        return activity;
    }

    public static void Inject(BasicProperties props)
    {
        if (Activity.Current is not { } activity) return;

        props.Headers ??= new Dictionary<string, object?>();
        Propagator.Inject(new PropagationContext(activity.Context, Baggage.Current), props.Headers,
            static (headers, key, value) => headers[key] = value);
    }

    public static Activity? StartConsumerActivity(BasicDeliverEventArgs ea, string queue)
    {
        var parent = Propagator.Extract(default, ea.BasicProperties.Headers,
            static (headers, key) => headers is not null && headers.TryGetValue(key, out var v)
                ? [v switch { byte[] bytes => Encoding.UTF8.GetString(bytes), _ => v?.ToString() ?? "" }]
                : []);
        Baggage.Current = parent.Baggage;

        var activity = Source.StartActivity($"{queue} process", ActivityKind.Consumer, parent.ActivityContext);
        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.operation.type", "process");
        activity?.SetTag("messaging.destination.name", queue);
        activity?.SetTag("messaging.rabbitmq.destination.routing_key", ea.RoutingKey);
        activity?.SetTag("messaging.message.id", ea.BasicProperties.MessageId);
        activity?.SetTag("messaging.message.type", ea.BasicProperties.Type);
        activity?.SetTag("correlation.id", MessageHeaders.GetString(ea.BasicProperties.Headers, MessageHeaders.CorrelationId));
        return activity;
    }
}

/// <summary>Метадані події для логів і span-ів.</summary>
public readonly record struct IntegrationEventInfo(string EventType, string EventId, string? CorrelationId);

/// <summary>Імена заголовків повідомлень і читання їх значень.</summary>
public static class MessageHeaders
{
    public const string CorrelationId = "x-correlation-id";
    public const string SchemaVersion = "x-schema-version";
    public const string OccurredAt = "x-occurred-at";
    public const string RetryCount = "x-retry-count";
    public const string LastError = "x-last-error";

    public static string? GetString(IDictionary<string, object?>? headers, string key) =>
        headers is not null && headers.TryGetValue(key, out var v)
            ? v switch { byte[] b => Encoding.UTF8.GetString(b), null => null, _ => v.ToString() }
            : null;

    public static int GetInt(IDictionary<string, object?>? headers, string key) =>
        headers is not null && headers.TryGetValue(key, out var v)
            ? v switch
            {
                byte[] b when int.TryParse(Encoding.UTF8.GetString(b), out var i) => i,
                IConvertible c => c.ToInt32(null),
                _ => 0
            }
            : 0;
}
