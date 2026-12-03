using RabbitMQ.Client;

namespace VideoRental.Platform.Messaging;

/* =============================================================================
   Топологія брокера (Лаб. 08, Частини 1.3 і 5.2). Оголошується В КОДІ під час
   старту: повторне оголошення з тими самими параметрами безпечне.

     catalog-events          topic   — події Каталогу, routing key movie.<подія>
     catalog-events.dlx      direct  — dead letter exchange

     rentals.catalog-sync    durable, x-dead-letter-exchange = catalog-events.dlx,
                             x-dead-letter-routing-key = rentals.catalog-sync
        binding: movie.*     — усі події про фільм (копія довідника в Орендах)
     rentals.catalog-sync.dlq
     reviews.catalog-sync    те саме для Відгуків
        bindings: movie.renamed, movie.deleted — назва потрібна лише Відгукам
     reviews.catalog-sync.dlq

   DLX типу direct, а не fanout: з fanout відхилене повідомлення Оренд
   потрапило б і в DLQ Відгуків. Тут routing key = ім'я черги, тож кожна
   черга має СВОЮ DLQ.
   ============================================================================= */

public static class Topology
{
    public const string CatalogExchange = "catalog-events";
    public const string CatalogDeadLetterExchange = "catalog-events.dlx";

    public static class RoutingKeys
    {
        public const string MovieCreated = "movie.created";
        public const string MovieDailyRateChanged = "movie.daily_rate_changed";
        public const string MovieRenamed = "movie.renamed";
        public const string MovieDeleted = "movie.deleted";
    }

    public static string DeadLetterQueue(string queue) => $"{queue}.dlq";

    /// <summary>Exchange-і Каталогу — оголошує publisher.</summary>
    public static async Task DeclareExchangesAsync(IChannel ch, CancellationToken ct)
    {
        await ch.ExchangeDeclareAsync(CatalogExchange, ExchangeType.Topic, durable: true, cancellationToken: ct);
        await ch.ExchangeDeclareAsync(CatalogDeadLetterExchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
    }

    /// <summary>Черга споживача, її DLQ і bindings — оголошує consumer.</summary>
    public static async Task DeclareConsumerQueueAsync(
        IChannel ch, string queue, IReadOnlyCollection<string> bindingKeys, CancellationToken ct)
    {
        await DeclareExchangesAsync(ch, ct);

        await ch.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = CatalogDeadLetterExchange,
                ["x-dead-letter-routing-key"] = queue
            },
            cancellationToken: ct);

        foreach (var key in bindingKeys)
            await ch.QueueBindAsync(queue, CatalogExchange, routingKey: key, cancellationToken: ct);

        var dlq = DeadLetterQueue(queue);
        await ch.QueueDeclareAsync(dlq, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await ch.QueueBindAsync(dlq, CatalogDeadLetterExchange, routingKey: queue, cancellationToken: ct);
    }
}
