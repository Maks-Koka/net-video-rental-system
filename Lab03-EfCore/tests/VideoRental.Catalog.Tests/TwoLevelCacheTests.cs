using System.Diagnostics.Metrics;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using StackExchange.Redis;
using VideoRental.Catalog.Bll.Abstractions;
using VideoRental.Catalog.Bll.Caching;
using VideoRental.Catalog.Bll.Dtos;

namespace VideoRental.Catalog.Tests;

/// <summary>
/// Лаб. 06: дворівневий кеш L1 -> L2 -> БД, інвалідація та поведінка при
/// недоступному Redis. Redis замінено на MemoryDistributedCache або на мок,
/// що кидає RedisConnectionException.
/// </summary>
public class TwoLevelCacheTests
{
    private sealed class TestMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options);
        public void Dispose() { }
    }

    private static MovieDto Movie(long id, string title = "Inception") => new(
        id, title, "1234567890", 3.5m, 4, 2010, 1, "Nolan", null, [], ["sci-fi"], DateTime.UtcNow, null);

    private static (TwoLevelCache cache, MemoryCache memory, CacheMetrics metrics) Create(IDistributedCache? redis)
    {
        var memory = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100, TrackStatistics = true });
        var metrics = new CacheMetrics(new TestMeterFactory(), memory);
        return (new TwoLevelCache(memory, metrics, NullLogger<TwoLevelCache>.Instance, redis), memory, metrics);
    }

    private static IDistributedCache Redis() =>
        new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));

    [Fact]
    public async Task Second_read_is_served_from_L1_without_database()
    {
        var (cache, _, metrics) = Create(Redis());
        var dbCalls = 0;

        Task<MovieDto?> Db(CancellationToken _) { dbCalls++; return Task.FromResult<MovieDto?>(Movie(1)); }

        await cache.GetOrCreateAsync(CacheKeys.Movie(1), Db, CachePolicies.Movie);
        await cache.GetOrCreateAsync(CacheKeys.Movie(1), Db, CachePolicies.Movie);

        Assert.Equal(1, dbCalls);
        Assert.Equal(1, metrics.Snapshot().L1Hits);
    }

    [Fact]
    public async Task L2_value_is_shared_between_instances_and_fills_L1()
    {
        var redis = Redis();
        var (first, _, _) = Create(redis);
        var (second, _, secondMetrics) = Create(redis);   // друга «репліка» з власним L1

        await first.GetOrCreateAsync(CacheKeys.Movie(7), _ => Task.FromResult<MovieDto?>(Movie(7)), CachePolicies.Movie);

        var fromL2 = await second.GetOrCreateAsync<MovieDto>(CacheKeys.Movie(7),
            _ => throw new InvalidOperationException("must not hit database"), CachePolicies.Movie);

        Assert.Equal("Inception", fromL2!.Title);
        Assert.Equal(1, secondMetrics.Snapshot().L2Hits);
    }

    [Fact]
    public async Task Invalidation_removes_key_from_both_levels()
    {
        var redis = Redis();
        var (cache, _, _) = Create(redis);
        var title = "Old";

        Task<MovieDto?> Db(CancellationToken _) => Task.FromResult<MovieDto?>(Movie(2, title));

        await cache.GetOrCreateAsync(CacheKeys.Movie(2), Db, CachePolicies.Movie);
        title = "New";
        await cache.InvalidateAsync("MovieUpdated", default, CacheKeys.Movie(2));

        var fresh = await cache.GetOrCreateAsync(CacheKeys.Movie(2), Db, CachePolicies.Movie);

        Assert.Equal("New", fresh!.Title);
        Assert.NotNull(await redis.GetAsync(CacheKeys.Movie(2)));   // L2 заповнено свіжим значенням
    }

    [Fact]
    public async Task Redis_failure_falls_back_to_database()
    {
        var broken = new Mock<IDistributedCache>();
        broken.Setup(r => r.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "redis down"));

        var (cache, _, metrics) = Create(broken.Object);

        var movie = await cache.GetOrCreateAsync(CacheKeys.Movie(3),
            _ => Task.FromResult<MovieDto?>(Movie(3)), CachePolicies.Movie);

        Assert.NotNull(movie);
        Assert.True(metrics.Snapshot().Errors >= 1);
    }

    [Fact]
    public void Policy_with_L1_longer_than_L2_is_rejected() =>
        Assert.Throws<ArgumentException>(() =>
            new CacheEntrySettings(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1)));

    [Fact]
    public async Task Update_through_decorator_invalidates_card()
    {
        var (cache, _, _) = Create(Redis());
        var inner = new Mock<IMovieService>();
        var current = Movie(5, "Before");

        inner.Setup(s => s.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        inner.Setup(s => s.UpdateAsync(5, It.IsAny<UpdateMovieDto>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(() => current = Movie(5, "After"));

        var service = new CachedMovieService(inner.Object, cache);

        Assert.Equal("Before", (await service.GetByIdAsync(5)).Title);
        await service.UpdateAsync(5, new UpdateMovieDto { Title = "After", DailyRate = 4 });

        Assert.Equal("After", (await service.GetByIdAsync(5)).Title);
    }
}
