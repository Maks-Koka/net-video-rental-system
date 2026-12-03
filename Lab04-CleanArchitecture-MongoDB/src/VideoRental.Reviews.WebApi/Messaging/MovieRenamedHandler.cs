using MediatR;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using VideoRental.Platform.Messaging;
using VideoRental.Platform.Messaging.Consuming;
using VideoRental.Platform.Messaging.Events;
using VideoRental.Reviews.Application.Reviews.Commands;
using VideoRental.Reviews.Infrastructure.Persistence;

namespace VideoRental.Reviews.WebApi.Messaging;

/* =============================================================================
   Обробник подій Каталогу в Сервісі відгуків (Лаб. 08, Частини 3.3, 3.5, 5.3).

   Політика дублювання з Лаб. 01: movieTitle у документах відгуків —
   денормалізована копія назви з Каталогу, «оновлюється подіями».

   MovieRenamedEvent -> RefreshMovieTitleCommand (MediatR): UpdateMany по всіх
   відгуках про фільм + інвалідація кешу читання (CacheInvalidationBehavior,
   Лаб. 06). Read model — поле movieTitle у самих документах відгуків.

   Ідемпотентність. Колекція processed_events з _id = EventId (унікальний за
   визначенням). Окремий MongoDB без replica set не підтримує транзакцій,
   тому порядок такий:
     1) EventId уже є в processed_events -> дублікат, пропуск;
     2) UpdateMany з умовою movieTitleChangedAt < OccurredAt — САМ є
        ідемпотентним: повторне застосування тієї самої події (наприклад, якщо
        процес упав між кроками 2 і 3) нічого не змінює вдруге;
     3) вставка EventId (дублікат ключа ігнорується).
   Так повторна доставка ніколи не змінює дані двічі навіть без транзакції.
   ============================================================================= */

public sealed class ProcessedEvent
{
    [BsonId, BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid EventId { get; init; }
    public string EventType { get; init; } = "";
    public string Consumer { get; init; } = "";
    public DateTime ProcessedAt { get; init; } = DateTime.UtcNow;
}

public sealed class MovieRenamedHandler(
    ISender mediator,
    MongoDbContext context,
    ILogger<MovieRenamedHandler> logger) : IIntegrationEventHandler<MovieRenamedEvent>
{
    public const string ConsumerName = "reviews.catalog-sync";

    private IMongoCollection<ProcessedEvent> Processed =>
        context.Database.GetCollection<ProcessedEvent>("processed_events");

    public async Task<bool> HandleAsync(MovieRenamedEvent e, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(e.NewTitle) || e.NewTitle.Length > 300)
            throw new PermanentEventException($"Invalid new title for movie {e.MovieId}: '{e.NewTitle}'");

        if (await Processed.Find(p => p.EventId == e.EventId).AnyAsync(ct))
        {
            logger.LogInformation("Duplicate event {EventType} {EventId} for movie {MovieId} skipped",
                nameof(MovieRenamedEvent), e.EventId, e.MovieId);
            return false;
        }

        var updated = await mediator.Send(new RefreshMovieTitleCommand(e.MovieId, e.NewTitle, e.OccurredAt), ct);

        try
        {
            await Processed.InsertOneAsync(new ProcessedEvent
            {
                EventId = e.EventId,
                EventType = nameof(MovieRenamedEvent),
                Consumer = ConsumerName
            }, cancellationToken: ct);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // паралельний споживач встиг першим — дані від цього не змінилися
        }

        logger.LogInformation(
            "movieTitle of {Count} review(s) for movie {MovieId} changed '{OldTitle}' -> '{NewTitle}' by {EventId}",
            updated, e.MovieId, e.OldTitle, e.NewTitle, e.EventId);
        return true;
    }
}

/// <summary>Видалення фільму в Каталозі: відгуки лишаються (історія), лише фіксуємо факт.</summary>
public sealed class MovieDeletedHandler(MongoDbContext context, ILogger<MovieDeletedHandler> logger)
    : IIntegrationEventHandler<MovieDeletedEvent>
{
    public async Task<bool> HandleAsync(MovieDeletedEvent e, CancellationToken ct)
    {
        var processed = context.Database.GetCollection<ProcessedEvent>("processed_events");
        try
        {
            await processed.InsertOneAsync(new ProcessedEvent
            {
                EventId = e.EventId,
                EventType = nameof(MovieDeletedEvent),
                Consumer = MovieRenamedHandler.ConsumerName
            }, cancellationToken: ct);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            logger.LogInformation("Duplicate event {EventType} {EventId} skipped", nameof(MovieDeletedEvent), e.EventId);
            return false;
        }

        var count = await context.Reviews.CountDocumentsAsync(new BsonDocument("movieId", e.MovieId), cancellationToken: ct);
        logger.LogInformation(
            "Movie {MovieId} '{Title}' deleted in Catalog; its {Count} review(s) are kept as history",
            e.MovieId, e.Title, count);
        return true;
    }
}

public static class ReviewsMessagingExtensions
{
    /// <summary>RabbitMQ і споживач черги reviews.catalog-sync (лише movie.renamed і movie.deleted).</summary>
    public static WebApplicationBuilder AddReviewsCatalogSync(this WebApplicationBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString(MessagingExtensions.ConnectionName)))
            return builder;

        builder.AddPlatformMessaging();
        builder.Services.AddEventConsumer(MovieRenamedHandler.ConsumerName,
            [Topology.RoutingKeys.MovieRenamed, Topology.RoutingKeys.MovieDeleted], o => o
                .Handle<MovieRenamedEvent, MovieRenamedHandler>()
                .Handle<MovieDeletedEvent, MovieDeletedHandler>());

        return builder;
    }
}
