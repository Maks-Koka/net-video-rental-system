using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VideoRental.Rentals.Bll.Abstractions;
using VideoRental.Rentals.Bll.Dtos;
using VideoRental.Rentals.Bll.Services;

namespace VideoRental.Rentals.Bll.Caching;

/* =============================================================================
   Кешування Сервісу оренд — декоратори над сервісами Лаб. 02 (Лаб. 06).

   Cache-aside: CachedMovieService / CachedCustomerService читають через
   ITwoLevelCache (L1 -> L2 -> БД). Інвалідація — синхронно після запису:
     • SyncFromCatalog               -> rentals:movie:{id}
     • блокування / видалення клієнта -> rentals:customer:{id}
     • видача, повернення, скасування оренди змінюють DiscsAvailable фільмів
       -> CachedRentalService видаляє rentals:movie:{id} для кожної позиції.
   ============================================================================= */

public sealed class CachedMovieService(IMovieService inner, ITwoLevelCache cache) : IMovieService
{
    public async Task<MovieDto> GetByIdAsync(long id, CancellationToken ct = default) =>
        (await cache.GetOrCreateAsync(
            CacheKeys.Movie(id),
            async token => await inner.GetByIdAsync(id, token),
            CachePolicies.Movie,
            ct))!;

    /// <summary>Пошук за довільним рядком не кешується: ключі практично унікальні.</summary>
    public Task<IReadOnlyList<MovieDto>> SearchAsync(string? title, CancellationToken ct = default) =>
        inner.SearchAsync(title, ct);

    public async Task<MovieDto> SyncFromCatalogAsync(SyncMovieDto input, CancellationToken ct = default)
    {
        var result = await inner.SyncFromCatalogAsync(input, ct);
        await cache.InvalidateAsync("MovieSynced", ct, CacheKeys.Movie(input.Id));
        return result;
    }
}

public sealed class CachedCustomerService(ICustomerService inner, ITwoLevelCache cache) : ICustomerService
{
    public async Task<CustomerDto> GetByIdAsync(long id, CancellationToken ct = default) =>
        (await cache.GetOrCreateAsync(
            CacheKeys.Customer(id),
            async token => await inner.GetByIdAsync(id, token),
            CachePolicies.Customer,
            ct))!;

    /// <summary>Повний список клієнтів — персональні дані у великому обсязі, не кешується.</summary>
    public Task<IReadOnlyList<CustomerDto>> GetAllAsync(CancellationToken ct = default) =>
        inner.GetAllAsync(ct);

    public Task<CustomerDto> CreateAsync(CreateCustomerDto input, CancellationToken ct = default) =>
        inner.CreateAsync(input, ct);

    public async Task SetBlockedAsync(long id, bool isBlocked, CancellationToken ct = default)
    {
        await inner.SetBlockedAsync(id, isBlocked, ct);
        await cache.InvalidateAsync(isBlocked ? "CustomerBlocked" : "CustomerUnblocked", ct, CacheKeys.Customer(id));
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await inner.DeleteAsync(id, ct);
        await cache.InvalidateAsync("CustomerDeleted", ct, CacheKeys.Customer(id));
    }
}

/// <summary>
/// Оренди не кешуються, але операції над ними змінюють залишок дисків
/// у кешованій копії довідника фільмів — її треба інвалідувати.
/// </summary>
public sealed class CachedRentalService(IRentalService inner, ITwoLevelCache cache) : IRentalService
{
    public Task<RentalDto> GetByIdAsync(long id, CancellationToken ct = default) => inner.GetByIdAsync(id, ct);

    public Task<IReadOnlyList<RentalDto>> GetByCustomerAsync(long customerId, string? status, CancellationToken ct = default) =>
        inner.GetByCustomerAsync(customerId, status, ct);

    public Task<IReadOnlyList<RentalDto>> GetOverdueAsync(CancellationToken ct = default) => inner.GetOverdueAsync(ct);

    public Task<RentalDto> CreateAsync(CreateRentalDto input, CancellationToken ct = default) =>
        inner.CreateAsync(input, ct);

    public Task<RentalDto> ConfirmAndPickUpAsync(long rentalId, CancellationToken ct = default) =>
        InvalidateMoviesAsync("RentalPickedUp", inner.ConfirmAndPickUpAsync(rentalId, ct), ct);

    public Task<RentalDto> ConfirmDiscsAsync(long rentalId, CancellationToken ct = default) =>
        InvalidateMoviesAsync("DiscsConfirmed", inner.ConfirmDiscsAsync(rentalId, ct), ct);

    public Task<RentalDto> ReturnAsync(long rentalId, ReturnRentalDto input, CancellationToken ct = default) =>
        InvalidateMoviesAsync("RentalReturned", inner.ReturnAsync(rentalId, input, ct), ct);

    public Task<RentalDto> CancelAsync(long rentalId, CancelRentalDto input, CancellationToken ct = default) =>
        InvalidateMoviesAsync("RentalCancelled", inner.CancelAsync(rentalId, input, ct), ct);

    public Task<IReadOnlyList<RentalStatusHistoryDto>> GetStatusHistoryAsync(long rentalId, CancellationToken ct = default) =>
        inner.GetStatusHistoryAsync(rentalId, ct);

    public Task<IReadOnlyList<RentalSummaryDto>> GetCustomerSummaryAsync(long customerId, string? status, CancellationToken ct = default) =>
        inner.GetCustomerSummaryAsync(customerId, status, ct);

    public Task<LateFeePaymentDto> PayLateFeeAsync(long rentalId, PayLateFeeDto input, CancellationToken ct = default) =>
        inner.PayLateFeeAsync(rentalId, input, ct);

    public Task<IReadOnlyList<LateFeePaymentDto>> GetLateFeePaymentsAsync(long rentalId, CancellationToken ct = default) =>
        inner.GetLateFeePaymentsAsync(rentalId, ct);

    private async Task<RentalDto> InvalidateMoviesAsync(string reason, Task<RentalDto> write, CancellationToken ct)
    {
        var rental = await write;

        var keys = rental.Items.Select(i => CacheKeys.Movie(i.MovieId)).Distinct().ToArray();
        await cache.InvalidateAsync(reason, ct, keys);

        return rental;
    }
}

public static class CachingServiceCollectionExtensions
{
    /// <summary>
    /// IMemoryCache з обмеженням розміру (L1), TwoLevelCache і декоратори.
    /// IDistributedCache (L2) реєструє Program.cs через AddRedisDistributedCache.
    /// </summary>
    public static IServiceCollection AddRentalsCaching(this IServiceCollection services)
    {
        services.AddMemoryCache(o =>
        {
            o.SizeLimit = 5_000;
            o.CompactionPercentage = 0.2;
            o.TrackStatistics = true;
        });

        services.AddSingleton<CacheMetrics>();
        services.AddSingleton<ITwoLevelCache>(sp => new TwoLevelCache(
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<CacheMetrics>(),
            sp.GetRequiredService<ILogger<TwoLevelCache>>(),
            sp.GetService<IDistributedCache>()));

        services.AddScoped<MovieService>();
        services.AddScoped<IMovieService>(sp =>
            new CachedMovieService(sp.GetRequiredService<MovieService>(), sp.GetRequiredService<ITwoLevelCache>()));

        services.AddScoped<CustomerService>();
        services.AddScoped<ICustomerService>(sp =>
            new CachedCustomerService(sp.GetRequiredService<CustomerService>(), sp.GetRequiredService<ITwoLevelCache>()));

        services.AddScoped<RentalService>();
        services.AddScoped<IRentalService>(sp =>
            new CachedRentalService(sp.GetRequiredService<RentalService>(), sp.GetRequiredService<ITwoLevelCache>()));

        return services;
    }
}
