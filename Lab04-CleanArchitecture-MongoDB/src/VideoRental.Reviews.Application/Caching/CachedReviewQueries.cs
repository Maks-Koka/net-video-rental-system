using MediatR;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VideoRental.Reviews.Application.Common.Interfaces;
using VideoRental.Reviews.Application.Common.Messaging;
using VideoRental.Reviews.Application.Common.Models;
using VideoRental.Reviews.Application.Reviews.Commands;

namespace VideoRental.Reviews.Application.Caching;

/* =============================================================================
   Кешування сторони ЧИТАННЯ CQRS (Лаб. 06).

   CachedReviewQueries — декоратор над IReviewQueries (реалізація в
   Infrastructure на MongoDB). Обробники запитів MediatR не змінюються:
   вони, як і раніше, залежать від IReviewQueries, а отримують кешовану версію.

   CacheInvalidationBehavior — Pipeline Behavior для КОМАНД: після успішного
   обробника синхронно інвалідує кеш. Так жодна команда (зокрема й нова,
   додана пізніше) не забуде про інвалідацію.
   ============================================================================= */

public sealed class CachedReviewQueries(IReviewQueries inner, ITwoLevelCache cache) : IReviewQueries
{
    public Task<ReviewDetailsDto?> GetByIdAsync(string id, CancellationToken ct = default) =>
        cache.GetOrCreateAsync(
            CacheKeys.Review(id),
            token => inner.GetByIdAsync(id, token),
            CachePolicies.Review,
            ct);

    public async Task<PagedResult<ReviewDto>> GetListAsync(
        long? movieId, int? minRating, int page, int pageSize, CancellationToken ct = default)
    {
        var version = await cache.GetVersionAsync(CacheKeys.ListVersion, ct);

        return (await cache.GetOrCreateAsync(
            CacheKeys.List(version, movieId, minRating, page, pageSize),
            async token => await inner.GetListAsync(movieId, minRating, page, pageSize, token),
            CachePolicies.List,
            ct))!;
    }

    /// <summary>Курсорна пагінація — для «нескінченної стрічки», не кешується.</summary>
    public Task<CursorPage<ReviewDto>> GetPageByCursorAsync(
        long? movieId, string? cursor, int pageSize, CancellationToken ct = default) =>
        inner.GetPageByCursorAsync(movieId, cursor, pageSize, ct);

    public async Task<IReadOnlyList<MovieRatingDto>> GetMovieRatingsAsync(CancellationToken ct = default) =>
        (await cache.GetOrCreateAsync<IReadOnlyList<MovieRatingDto>>(
            CacheKeys.RatingsAll,
            async token => await inner.GetMovieRatingsAsync(token),
            CachePolicies.Ratings,
            ct))!;

    /// <summary>Повнотекстовий пошук за довільним рядком не кешується.</summary>
    public Task<IReadOnlyList<ReviewDto>> SearchAsync(string term, int limit, CancellationToken ct = default) =>
        inner.SearchAsync(term, limit, ct);
}

/// <summary>Інвалідація кешу після кожної успішної команди запису.</summary>
public sealed class CacheInvalidationBehavior<TRequest, TResponse>(ITwoLevelCache cache)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(
        TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
    {
        var response = await next(ct);

        if (request is not (ICommand or ICommand<string> or ICommand<long>))
            return response;                              // запити кеш не змінюють

        var reason = typeof(TRequest).Name.Replace("Command", "");

        var reviewId = request switch
        {
            UpdateReviewCommand c => c.Id,
            DeleteReviewCommand c => c.Id,
            AddCommentCommand c => c.ReviewId,
            _ => null
        };

        var keys = reviewId is null
            ? [CacheKeys.RatingsAll]
            : new[] { CacheKeys.RatingsAll, CacheKeys.Review(reviewId) };

        await cache.InvalidateAsync(reason, ct, keys);
        await cache.BumpVersionAsync(CacheKeys.ListVersion, reason, ct);

        return response;
    }
}

public static class CachingServiceCollectionExtensions
{
    /// <summary>
    /// L1 (IMemoryCache з SizeLimit), TwoLevelCache, декоратор IReviewQueries
    /// та Pipeline Behavior інвалідації. Викликається ПІСЛЯ AddInfrastructure —
    /// декорується вже зареєстрована реалізація на MongoDB.
    /// </summary>
    public static IServiceCollection AddReviewsCaching(this IServiceCollection services)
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

        var original = services.LastOrDefault(d => d.ServiceType == typeof(IReviewQueries))
            ?? throw new InvalidOperationException("AddReviewsCaching must be called after AddInfrastructure");

        services.Remove(original);
        services.Add(new ServiceDescriptor(original.ImplementationType!, original.ImplementationType!, original.Lifetime));
        services.Add(new ServiceDescriptor(typeof(IReviewQueries),
            sp => new CachedReviewQueries(
                (IReviewQueries)sp.GetRequiredService(original.ImplementationType!),
                sp.GetRequiredService<ITwoLevelCache>()),
            original.Lifetime));

        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(CacheInvalidationBehavior<,>));

        return services;
    }
}
