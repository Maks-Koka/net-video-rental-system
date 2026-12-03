using VideoRental.Platform.Messaging;
using VideoRental.Platform.Messaging.Consuming;
using VideoRental.Platform.Messaging.Events;
using VideoRental.Rentals.Bll.Caching;
using VideoRental.Rentals.Dal.Abstractions;
using VideoRental.Rentals.Domain.Entities;

namespace VideoRental.Rentals.Api.Messaging;

/* =============================================================================
   Обробники подій Каталогу в Сервісі оренд (Лаб. 08, Частини 3.3, 3.5, 5.3).

   Політика дублювання з Лаб. 01: dbo.Movies у базі Оренд — локальна копія
   довідника Каталогу («оновлюється подіями з Каталогу»). Обробник:

     1) відкриває транзакцію Unit of Work;
     2) INSERT EventId у dbo.ProcessedEvents — якщо ключ уже є, подія
        дублікат: rollback, «Duplicate event skipped», ack;
     3) MERGE знімка в dbo.Movies з умовою CatalogChangedAt <= OccurredAt
        (out-of-order подія нічого не змінює, але теж фіксується як оброблена);
     4) commit — запис EventId і зміна копії атомарні;
     5) інвалідація кешу копії фільму (Лаб. 06), щоб читання одразу бачили зміну.

   Ціни вже оформлених оренд (RentalItems.DailyCharge) не змінюються — це
   знімок ціни на момент оформлення.
   Будь-який виняток (наприклад, недоступний SQL Server) -> rollback і
   повтор через EventConsumer (x-retry-count, потім DLQ).
   ============================================================================= */

public sealed class CatalogMovieSnapshotHandler(
    IUnitOfWork uow,
    ITwoLevelCache cache,
    ILogger<CatalogMovieSnapshotHandler> logger)
    : IIntegrationEventHandler<MovieCreatedEvent>,
      IIntegrationEventHandler<MovieDailyRateChangedEvent>,
      IIntegrationEventHandler<MovieRenamedEvent>,
      IIntegrationEventHandler<MovieDeletedEvent>
{
    public const string ConsumerName = "rentals.catalog-sync";

    public Task<bool> HandleAsync(MovieCreatedEvent e, CancellationToken ct) => ApplySnapshotAsync(e, e, ct);
    public Task<bool> HandleAsync(MovieDailyRateChangedEvent e, CancellationToken ct) => ApplySnapshotAsync(e, e, ct);
    public Task<bool> HandleAsync(MovieRenamedEvent e, CancellationToken ct) => ApplySnapshotAsync(e, e, ct);

    public Task<bool> HandleAsync(MovieDeletedEvent e, CancellationToken ct) =>
        InTransactionAsync(e, e.MovieId, () => uow.Movies.MarkDeletedInCatalogAsync(e.MovieId, e.OccurredAt, ct), ct);

    private Task<bool> ApplySnapshotAsync(IntegrationEvent e, IMovieSnapshot s, CancellationToken ct)
    {
        if (s.DailyRate <= 0 || string.IsNullOrWhiteSpace(s.Title))
            // помилка бізнес-даних від повтору не зникне -> одразу DLQ
            throw new PermanentEventException(
                $"Invalid movie snapshot for movie {s.MovieId}: title '{s.Title}', daily rate {s.DailyRate}");

        var movie = new Movie
        {
            Id = s.MovieId,
            Title = s.Title,
            Director = s.Director,
            Barcode = s.Barcode,
            DailyRate = s.DailyRate
        };

        return InTransactionAsync(e, s.MovieId, () => uow.Movies.ApplyCatalogSnapshotAsync(movie, e.OccurredAt, ct), ct);
    }

    private async Task<bool> InTransactionAsync(IntegrationEvent e, long movieId, Func<Task<int>> apply, CancellationToken ct)
    {
        var eventType = e.GetType().Name;

        await uow.BeginTransactionAsync(ct: ct);
        try
        {
            if (!await uow.ProcessedEvents.TryAddAsync(e.EventId, eventType, ConsumerName, ct))
            {
                await uow.RollbackAsync(ct);
                logger.LogInformation("Duplicate event {EventType} {EventId} for movie {MovieId} skipped",
                    eventType, e.EventId, movieId);
                return false;
            }

            var rows = await apply();
            await uow.CommitAsync(ct);

            if (rows == 0)
                logger.LogWarning(
                    "Stale {EventType} {EventId} for movie {MovieId} (occurred {OccurredAt:O}) ignored: a newer change is already applied",
                    eventType, e.EventId, movieId, e.OccurredAt);
            else
                logger.LogInformation(
                    "Local copy of movie {MovieId} updated from {EventType} {EventId} (occurred {OccurredAt:O})",
                    movieId, eventType, e.EventId, e.OccurredAt);
        }
        catch
        {
            await uow.RollbackAsync(CancellationToken.None);
            throw;
        }

        // поза транзакцією: збій кешу не повинен відкочувати застосовану подію
        await cache.InvalidateAsync($"{eventType} {e.EventId}", ct, CacheKeys.Movie(movieId));
        return true;
    }
}

public static class RentalsMessagingExtensions
{
    /// <summary>RabbitMQ і споживач черги rentals.catalog-sync (усі події movie.*).</summary>
    public static WebApplicationBuilder AddRentalsCatalogSync(this WebApplicationBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString(MessagingExtensions.ConnectionName)))
            return builder;   // запуск без AppHost: копія оновлюється ендпоінтом sync, як у Лаб. 02

        builder.AddPlatformMessaging();
        builder.Services.AddEventConsumer(CatalogMovieSnapshotHandler.ConsumerName, ["movie.*"], o => o
            .Handle<MovieCreatedEvent, CatalogMovieSnapshotHandler>()
            .Handle<MovieDailyRateChangedEvent, CatalogMovieSnapshotHandler>()
            .Handle<MovieRenamedEvent, CatalogMovieSnapshotHandler>()
            .Handle<MovieDeletedEvent, CatalogMovieSnapshotHandler>());

        return builder;
    }
}
