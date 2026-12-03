using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using VideoRental.Platform.Messaging.Events;

namespace VideoRental.Platform.Messaging.Consuming;

/// <summary>Обробник одного типу події (Лаб. 08, Частина 3.3). Реєструється як Scoped.</summary>
public interface IIntegrationEventHandler<in T> where T : IntegrationEvent
{
    /// <returns><c>true</c> — подію застосовано; <c>false</c> — дублікат (EventId уже оброблено).</returns>
    Task<bool> HandleAsync(T @event, CancellationToken ct);
}

/// <summary>
/// Постійний збій: повтор не допоможе (невалідні бізнес-дані) — повідомлення одразу йде в DLQ.
/// </summary>
public sealed class PermanentEventException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Налаштування одного споживача: черга, bindings і обробники за типом події.</summary>
public sealed class EventConsumerOptions
{
    public required string Queue { get; init; }
    public required IReadOnlyCollection<string> BindingKeys { get; init; }
    public int MaxRetries { get; init; } = 3;
    public ushort PrefetchCount { get; init; } = 10;

    internal Dictionary<string, Func<IServiceProvider, ReadOnlyMemory<byte>, CancellationToken, Task<bool>>> Handlers { get; } = new();

    /// <summary>Тип події (BasicProperties.Type) -> обробник.</summary>
    public EventConsumerOptions Handle<TEvent, THandler>()
        where TEvent : IntegrationEvent
        where THandler : IIntegrationEventHandler<TEvent>
    {
        HandlerTypes.Add(typeof(THandler));
        Handlers[typeof(TEvent).Name] = async (sp, body, ct) =>
        {
            var @event = JsonSerializer.Deserialize<TEvent>(body.Span, JsonDefaults.Options)
                         ?? throw new JsonException("Empty message body");
            return await sp.GetRequiredService<THandler>().HandleAsync(@event, ct);
        };
        return this;
    }

    internal List<Type> HandlerTypes { get; } = new();
}

/* =============================================================================
   Споживач подій як BackgroundService (Лаб. 08, Частини 3.1–3.4, 5.1–5.4).

   Старт: канал -> топологія (черга, DLQ, bindings) -> BasicQos(prefetch 10)
   -> AsyncEventingBasicConsumer -> BasicConsumeAsync(autoAck: false).

   Рішення щодо кожного повідомлення:
     успіх / дублікат                 -> BasicAck (повідомлення видаляється);
     JSON не читається, невідомий тип,
     PermanentEventException          -> BasicNack(requeue: false) -> DLX -> DLQ;
     інший виняток (БД недоступна...)  -> повтор: копія з x-retry-count + 1
                                         публікується в ТУ САМУ чергу (default
                                         exchange, routing key = ім'я черги —
                                         щоб не продублювати подію іншим
                                         сервісам), оригінал підтверджується;
                                         затримка 1 с / 2 с / 4 с;
     спроби вичерпано (MaxRetries)     -> BasicNack(requeue: false) -> DLQ.

   Чому не BasicNack(requeue: true): повернене повідомлення приходить без змін,
   лічильник спроб у заголовку не збільшити — отримали б нескінченний цикл.

   Кожне повідомлення обробляється у власному DI-scope (свій UnitOfWork/з'єднання),
   у span-і "<queue> process" (батько — span публікації з заголовка traceparent)
   і в logging-scope з EventId, EventType і CorrelationId — логи фільтруються
   за ними в Dashboard. Зупинка застосунку — через stoppingToken.
   ============================================================================= */

public sealed class EventConsumer(
    IConnection connection,
    IServiceScopeFactory scopes,
    EventConsumerOptions options,
    MessagingMetrics metrics,
    ILogger<EventConsumer> logger) : BackgroundService
{
    private static readonly TimeSpan DlqPollInterval = TimeSpan.FromSeconds(15);
    private IChannel? _channel;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
        await Topology.DeclareConsumerQueueAsync(_channel, options.Queue, options.BindingKeys, stoppingToken);
        await _channel.BasicQosAsync(prefetchSize: 0, prefetchCount: options.PrefetchCount, global: false, stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += (_, ea) => OnMessageAsync(ea, stoppingToken);
        await _channel.BasicConsumeAsync(options.Queue, autoAck: false, consumer, stoppingToken);

        logger.LogInformation(
            "Consuming {Queue} (bindings {Bindings}, prefetch {Prefetch}, max retries {MaxRetries})",
            options.Queue, string.Join(", ", options.BindingKeys), options.PrefetchCount, options.MaxRetries);

        // моніторинг глибини DLQ (gauge messaging.dlq.depth)
        var dlq = Topology.DeadLetterQueue(options.Queue);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var depth = await _channel.MessageCountAsync(dlq, stoppingToken);
                    metrics.SetDlqDepth(dlq, depth);
                    if (depth > 0)
                        logger.LogWarning("Dead letter queue {Dlq} holds {Depth} message(s) awaiting investigation", dlq, depth);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "Cannot read depth of {Dlq}", dlq);
                }

                await Task.Delay(DlqPollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // нормальна зупинка застосунку
        }
    }

    private async Task OnMessageAsync(BasicDeliverEventArgs ea, CancellationToken stoppingToken)
    {
        var channel = _channel!;
        var props = ea.BasicProperties;
        var eventType = props.Type ?? "unknown";
        var correlationId = MessageHeaders.GetString(props.Headers, MessageHeaders.CorrelationId);
        var attempt = MessageHeaders.GetInt(props.Headers, MessageHeaders.RetryCount);

        using var activity = TracePropagation.StartConsumerActivity(ea, options.Queue);
        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["EventId"] = props.MessageId,
            ["EventType"] = eventType,
            ["CorrelationId"] = correlationId,
            ["Queue"] = options.Queue,
            ["Attempt"] = attempt
        });
        var sw = Stopwatch.StartNew();

        logger.LogInformation("Received {EventType} {EventId} from {Exchange}/{RoutingKey} (attempt {Attempt})",
            eventType, props.MessageId, ea.Exchange, ea.RoutingKey, attempt);

        try
        {
            if (!options.Handlers.TryGetValue(eventType, out var handle))
                throw new PermanentEventException($"No handler for event type '{eventType}'");

            await using var di = scopes.CreateAsyncScope();
            var applied = await handle(di.ServiceProvider, ea.Body, stoppingToken);

            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, stoppingToken);
            metrics.Consumed(options.Queue, eventType, applied ? "processed" : "duplicate", sw.Elapsed.TotalMilliseconds);
            logger.LogInformation(applied
                    ? "Processed {EventType} {EventId} in {ElapsedMs} ms — ack"
                    : "Duplicate {EventType} {EventId} skipped in {ElapsedMs} ms — ack",
                eventType, props.MessageId, sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is JsonException or PermanentEventException or NotSupportedException)
        {
            // постійний збій: повтор не допоможе
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            logger.LogError(ex,
                "Permanent failure for {EventType} {EventId}: {Reason} — nack(requeue: false) -> DLQ {Dlq}",
                eventType, props.MessageId, ex.Message, Topology.DeadLetterQueue(options.Queue));
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, CancellationToken.None);
            metrics.Consumed(options.Queue, eventType, "dead_lettered", sw.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // застосунок зупиняється: без ack брокер поверне повідомлення в чергу
            logger.LogInformation("Shutdown while processing {EventId} — message stays in queue", props.MessageId);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            await RetryOrDeadLetterAsync(ea, eventType, attempt, ex, sw, stoppingToken);
        }
    }

    private async Task RetryOrDeadLetterAsync(
        BasicDeliverEventArgs ea, string eventType, int attempt, Exception ex, Stopwatch sw, CancellationToken ct)
    {
        var channel = _channel!;

        if (attempt >= options.MaxRetries)
        {
            logger.LogError(ex,
                "{EventType} {EventId} failed after {Attempts} retries: {Reason} — nack(requeue: false) -> DLQ {Dlq}",
                eventType, ea.BasicProperties.MessageId, attempt, ex.Message, Topology.DeadLetterQueue(options.Queue));
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, CancellationToken.None);
            metrics.Consumed(options.Queue, eventType, "dead_lettered", sw.Elapsed.TotalMilliseconds);
            return;
        }

        var next = attempt + 1;
        var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));    // 1 с, 2 с, 4 с
        logger.LogWarning(ex,
            "Transient failure for {EventType} {EventId}: {Reason} — retry {Attempt}/{MaxRetries} in {DelayMs} ms",
            eventType, ea.BasicProperties.MessageId, ex.Message, next, options.MaxRetries, delay.TotalMilliseconds);

        try
        {
            await Task.Delay(delay, ct);
        }
        catch (OperationCanceledException)
        {
            return;   // без ack — повідомлення повернеться в чергу
        }

        // заголовок змінити неможливо -> копія з новим лічильником, оригінал — ack
        var props = new BasicProperties(ea.BasicProperties)
        {
            Headers = new Dictionary<string, object?>(ea.BasicProperties.Headers ?? new Dictionary<string, object?>())
            {
                [MessageHeaders.RetryCount] = next,
                [MessageHeaders.LastError] = ex.GetType().Name + ": " + ex.Message
            }
        };

        // default exchange + routing key = ім'я черги: копія повертається ЛИШЕ в цю чергу
        await channel.BasicPublishAsync("", options.Queue, mandatory: false, props, ea.Body, CancellationToken.None);
        await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, CancellationToken.None);
        metrics.Consumed(options.Queue, eventType, "retried", sw.Elapsed.TotalMilliseconds);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (_channel is not null)
        {
            await _channel.CloseAsync(cancellationToken);
            _channel.Dispose();
        }
    }
}
