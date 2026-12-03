using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace VideoRental.Platform.Messaging;

/* =============================================================================
   Метрики обміну подіями (Лаб. 08, Частина 5.4). Meter "Platform.Messaging".

     messaging.events.published         Counter  теги: event.type, result (ok|failed)
     messaging.events.consumed          Counter  теги: queue, event.type,
                                                 result (processed|duplicate|retried|dead_lettered)
     messaging.process.duration (ms)    Histogram теги: queue, event.type
     messaging.dlq.depth                ObservableGauge тег: queue — глибина DLQ
                                        (значення оновлює consumer раз на 15 с)
   ============================================================================= */

public sealed class MessagingMetrics
{
    public const string MeterName = "Platform.Messaging";

    private readonly Counter<long> _published;
    private readonly Counter<long> _consumed;
    private readonly Histogram<double> _duration;
    private readonly ConcurrentDictionary<string, long> _dlqDepth = new();

    public MessagingMetrics(IMeterFactory factory)
    {
        var meter = factory.Create(MeterName);

        _published = meter.CreateCounter<long>("messaging.events.published", "{event}", "Integration events published");
        _consumed = meter.CreateCounter<long>("messaging.events.consumed", "{event}", "Integration events consumed by result");
        _duration = meter.CreateHistogram<double>("messaging.process.duration", "ms", "Event processing duration");

        meter.CreateObservableGauge("messaging.dlq.depth",
            () => _dlqDepth.Select(kv => new Measurement<long>(kv.Value, new KeyValuePair<string, object?>("queue", kv.Key))),
            "{message}", "Messages waiting in dead letter queues");
    }

    public void Published(string eventType, bool success) =>
        _published.Add(1,
            new KeyValuePair<string, object?>("event.type", eventType),
            new KeyValuePair<string, object?>("result", success ? "ok" : "failed"));

    public void Consumed(string queue, string eventType, string result, double ms)
    {
        _consumed.Add(1,
            new KeyValuePair<string, object?>("queue", queue),
            new KeyValuePair<string, object?>("event.type", eventType),
            new KeyValuePair<string, object?>("result", result));
        _duration.Record(ms,
            new KeyValuePair<string, object?>("queue", queue),
            new KeyValuePair<string, object?>("event.type", eventType));
    }

    public void SetDlqDepth(string dlq, long depth) => _dlqDepth[dlq] = depth;
}
