using VideoRental.Catalog.Bll.Abstractions;
using VideoRental.Catalog.Bll.Dtos;
using VideoRental.Catalog.Dal.Specifications;
using VideoRental.Platform.Messaging;
using VideoRental.Platform.Messaging.Events;
using VideoRental.Platform.Messaging.Publishing;
using VideoRental.Platform.ServiceDefaults;

namespace VideoRental.Catalog.Api.Messaging;

/* =============================================================================
   Публікація подій Каталогу (Лаб. 08, Частина 2.3) — декоратор IMovieService.

   Межі транзакції: спершу внутрішній сервіс зберігає зміни
   (SaveChangesAsync, кеш Лаб. 06 інвалідовано), і ЛИШЕ ПІСЛЯ цього
   публікується подія. Якщо збереження кинуло виняток (валідація, конфлікт,
   недоступна БД), до публікації справа не доходить.

   Які операції породжують події:
     CreateAsync  -> MovieCreatedEvent               movie.created
     UpdateAsync  -> MovieRenamedEvent               movie.renamed            (якщо змінилася назва)
                  -> MovieDailyRateChangedEvent      movie.daily_rate_changed (якщо змінилася ціна)
     DeleteAsync  -> MovieDeletedEvent               movie.deleted
   Зміна залишку дисків подій не породжує: кількість дисків в Орендах — власні
   дані того контексту (політика дублювання з Лаб. 01).

   Якщо брокер недоступний, запит НЕ падає: зміна вже збережена, а
   RabbitMqEventPublisher записав у лог подію повністю (Error, з JSON) для
   ручного відтворення. Гарантію доставки без ручної роботи дав би
   Transactional Outbox (за бажанням у цій роботі).
   ============================================================================= */

public sealed class PublishingMovieService(
    IMovieService inner,
    IEventPublisher publisher,
    IHttpContextAccessor http) : IMovieService
{
    private string? CorrelationId =>
        http.HttpContext?.Request.Headers[VideoRental.Platform.ServiceDefaults.CorrelationId.HeaderName].ToString() is { Length: > 0 } id
            ? id
            : http.HttpContext?.TraceIdentifier;

    public async Task<MovieDto> CreateAsync(CreateMovieDto input, CancellationToken ct = default)
    {
        var created = await inner.CreateAsync(input, ct);           // 1) збережено

        await PublishAsync(new MovieCreatedEvent(                    // 2) подія
                created.Id, created.Title, created.DirectorName, created.Barcode, created.DailyRate)
            {
                CorrelationId = CorrelationId,
                OccurredAt = created.CreatedAt
            },
            Topology.RoutingKeys.MovieCreated, ct);

        return created;
    }

    public async Task<MovieDto> UpdateAsync(long id, UpdateMovieDto input, CancellationToken ct = default)
    {
        var before = await inner.GetByIdAsync(id, ct);
        var after = await inner.UpdateAsync(id, input, ct);           // 1) збережено
        var occurredAt = after.UpdatedAt ?? DateTime.UtcNow;

        if (!string.Equals(before.Title, after.Title, StringComparison.Ordinal))
        {
            await PublishAsync(new MovieRenamedEvent(
                    id, before.Title, after.Title, after.DirectorName, after.Barcode, after.DailyRate)
                { CorrelationId = CorrelationId, OccurredAt = occurredAt },
                Topology.RoutingKeys.MovieRenamed, ct);
        }

        if (before.DailyRate != after.DailyRate)
        {
            await PublishAsync(new MovieDailyRateChangedEvent(
                    id, after.Title, after.DirectorName, after.Barcode, before.DailyRate, after.DailyRate)
                { CorrelationId = CorrelationId, OccurredAt = occurredAt },
                Topology.RoutingKeys.MovieDailyRateChanged, ct);
        }

        return after;
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        var before = await inner.GetByIdAsync(id, ct);
        await inner.DeleteAsync(id, ct);                              // 1) збережено

        await PublishAsync(new MovieDeletedEvent(id, before.Title) { CorrelationId = CorrelationId },
            Topology.RoutingKeys.MovieDeleted, ct);
    }

    private async Task PublishAsync<T>(T @event, string routingKey, CancellationToken ct) where T : IntegrationEvent
    {
        try
        {
            await publisher.PublishAsync(@event, Topology.CatalogExchange, routingKey, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // уже залоговано publisher-ом (Error + JSON події); зміну збережено — запит успішний
        }
    }

    // ---- операції без подій — делегуються як є ----
    public Task<PagedResult<MovieListItemDto>> GetListAsync(MovieQuery query, CancellationToken ct = default) => inner.GetListAsync(query, ct);
    public Task<MovieDto> GetByIdAsync(long id, CancellationToken ct = default) => inner.GetByIdAsync(id, ct);
    public Task<MovieDto> RemoveStockAsync(long id, ChangeStockDto input, CancellationToken ct = default) => inner.RemoveStockAsync(id, input, ct);
    public Task<MovieDto> AddStockAsync(long id, ChangeStockDto input, CancellationToken ct = default) => inner.AddStockAsync(id, input, ct);
    public Task<MovieDto> AddDiscAsync(long id, AddDiscDto input, CancellationToken ct = default) => inner.AddDiscAsync(id, input, ct);
    public Task<MovieDto> AssignGenreAsync(long id, AssignGenreDto input, CancellationToken ct = default) => inner.AssignGenreAsync(id, input, ct);
    public Task<IReadOnlyList<MovieListItemDto>> GetOutOfStockAsync(CancellationToken ct = default) => inner.GetOutOfStockAsync(ct);
    public Task<IReadOnlyList<MovieListItemDto>> GetTopByGenreSlugAsync(string slug, int take, CancellationToken ct = default) => inner.GetTopByGenreSlugAsync(slug, take, ct);
}

public static class CatalogMessagingExtensions
{
    /// <summary>RabbitMQ + publisher і декоратор подій поверх IMovieService (кешованого, Лаб. 06).</summary>
    public static WebApplicationBuilder AddCatalogEvents(this WebApplicationBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString(MessagingExtensions.ConnectionName)))
            return builder;   // запуск без AppHost: без брокера, як у Лаб. 03

        builder.AddPlatformMessaging();

        var services = builder.Services;
        var original = services.Last(d => d.ServiceType == typeof(IMovieService));
        services.Remove(original);
        services.AddScoped<IMovieService>(sp => new PublishingMovieService(
            (IMovieService)(original.ImplementationFactory?.Invoke(sp)
                            ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!)),
            sp.GetRequiredService<IEventPublisher>(),
            sp.GetRequiredService<IHttpContextAccessor>()));

        return builder;
    }
}
