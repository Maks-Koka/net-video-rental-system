using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using StackExchange.Redis;
using VideoRental.Platform.Aggregator.Dtos;
using VideoRental.Platform.Aggregator.Services;

namespace VideoRental.Platform.Aggregator.Caching;

/* =============================================================================
   Кешування агрегованих відповідей у Redis (Лаб. 06, Частина 5.3).

   Декоратор над AggregationService:
     • ключ — з параметрів запиту:  aggregator:rental:{id}:full,
                                    aggregator:movie:{id}:card;
     • кеш перевіряється ДО паралельних gRPC-викликів — при попаданні жоден
       мікросервіс не опитується;
     • TTL лише 30 с — КОРОТШИЙ за TTL кешів окремих сервісів (2–10 хв), інакше
       зібрана відповідь виглядала б «свіжішою» за дані, з яких її зібрано;
     • ЧАСТКОВІ відповіді (є warnings) НЕ кешуються: інакше тимчасова
       недоступність Каталогу «законсервувалась» би на весь TTL;
     • інвалідація при змінах вихідних даних — короткий TTL (Aggregator не
       отримує подій про запис; подієва інвалідація з'явиться в Лаб. 08) та
       явне видалення ключа InvalidateRentalAsync / InvalidateMovieAsync;
     • збій Redis не ламає запит: відповідь збирається напряму (Лаб. 07, 1.7).
   ============================================================================= */

public sealed class CachedAggregationService(
    AggregationService inner,
    IDistributedCache cache,
    AggregatorCacheMetrics metrics,
    IConfiguration configuration,
    IHttpContextAccessor accessor,
    ILogger<CachedAggregationService> logger) : IAggregationService
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string Transport => configuration["Aggregator:Transport"] ?? "Grpc";

    public static string RentalKey(long id) => $"aggregator:rental:{id}:full";
    public static string MovieKey(long id) => $"aggregator:movie:{id}:card";

    public async Task<FullRentalDto?> GetFullRentalAsync(long rentalId, CancellationToken ct)
    {
        var key = RentalKey(rentalId);

        var cached = await TryGetAsync<FullRentalDto>(key, ct);
        if (cached is not null)
            return cached with { Meta = cached.Meta with { Transport = "cache", FromCache = true } };

        var result = await inner.GetFullRentalAsync(rentalId, ct);
        if (result is null) return null;

        result = result with { Meta = result.Meta with { Transport = Transport } };

        if (result.Warnings.Count == 0)                  // часткові відповіді не кешуємо
            await TrySetAsync(key, result, ct);
        else
            logger.LogInformation("Partial response for {CacheKey} is not cached ({WarningsCount} warnings)",
                key, result.Warnings.Count);

        return result;
    }

    public async Task<MovieCardDto?> GetMovieCardAsync(long movieId, CancellationToken ct)
    {
        var key = MovieKey(movieId);

        var cached = await TryGetAsync<MovieCardDto>(key, ct);
        if (cached is not null)
            return cached with { Meta = cached.Meta with { Transport = "cache", FromCache = true } };

        var result = await inner.GetMovieCardAsync(movieId, ct);
        if (result is null) return null;

        result = result with { Meta = result.Meta with { Transport = Transport } };

        if (result.Warnings.Count == 0)
            await TrySetAsync(key, result, ct);

        return result;
    }

    public Task InvalidateRentalAsync(long rentalId, CancellationToken ct) =>
        TryRemoveAsync(RentalKey(rentalId), "RentalChanged", ct);

    public Task InvalidateMovieAsync(long movieId, CancellationToken ct) =>
        TryRemoveAsync(MovieKey(movieId), "MovieChanged", ct);

    /// <summary>
    /// Клієнт може попросити свіжу відповідь заголовком <c>Cache-Control: no-cache</c>
    /// (так вимірюється чиста тривалість агрегації — tests/compare-transport.py).
    /// Свіжий результат при цьому все одно записується в кеш.
    /// </summary>
    private bool BypassRequested =>
        accessor.HttpContext?.Request.Headers.CacheControl.ToString()
            .Contains("no-cache", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<T?> TryGetAsync<T>(string key, CancellationToken ct) where T : class
    {
        if (BypassRequested)
        {
            logger.LogDebug("Cache bypass requested for {CacheKey}", key);
            return null;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var bytes = await cache.GetAsync(key, ct);
            metrics.RecordDuration("get", sw.Elapsed.TotalMilliseconds);

            if (bytes is null)
            {
                metrics.Miss();
                logger.LogDebug("Aggregator cache miss {CacheKey}", key);
                return null;
            }

            metrics.Hit();
            logger.LogInformation("Aggregator cache hit {CacheKey} — gRPC calls skipped", key);
            return JsonSerializer.Deserialize<T>(bytes, Json);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or JsonException)
        {
            metrics.Error();
            logger.LogWarning(ex, "Redis unavailable, aggregating {CacheKey} without cache", key);
            return null;
        }
    }

    private async Task TrySetAsync<T>(string key, T value, CancellationToken ct)
    {
        try
        {
            await cache.SetAsync(key, JsonSerializer.SerializeToUtf8Bytes(value, Json),
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = Ttl }, ct);

            logger.LogDebug("Aggregator cache set {CacheKey}, TTL {Ttl}", key, Ttl);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            metrics.Error();
            logger.LogWarning(ex, "Redis unavailable, value for {CacheKey} not cached", key);
        }
    }

    private async Task TryRemoveAsync(string key, string reason, CancellationToken ct)
    {
        try
        {
            await cache.RemoveAsync(key, ct);
            metrics.Invalidated(reason);
            logger.LogInformation("Aggregator cache invalidated {CacheKey}, reason {Reason}", key, reason);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            metrics.Error();
            logger.LogWarning(ex, "Redis unavailable, {CacheKey} not invalidated (expires in {Ttl})", key, Ttl);
        }
    }
}

/// <summary>Метрики кешу агрегованих відповідей (Meter "Aggregator.Cache").</summary>
public sealed class AggregatorCacheMetrics
{
    public const string MeterName = "Aggregator.Cache";

    private readonly Counter<long> _hits, _misses, _invalidations, _errors;
    private readonly Histogram<double> _duration;
    private static readonly KeyValuePair<string, object?> Level = new("cache.level", "L2");

    public AggregatorCacheMetrics(IMeterFactory factory)
    {
        var meter = factory.Create(MeterName);
        _hits = meter.CreateCounter<long>("cache.hits", "{hit}", "Aggregated responses served from Redis");
        _misses = meter.CreateCounter<long>("cache.misses", "{miss}", "Aggregations performed because of a cache miss");
        _invalidations = meter.CreateCounter<long>("cache.invalidations", "{key}", "Removed aggregated responses");
        _errors = meter.CreateCounter<long>("cache.errors", "{error}", "Failed Redis operations");
        _duration = meter.CreateHistogram<double>("cache.operation.duration", "ms", "Duration of Redis operations");
    }

    public void Hit() => _hits.Add(1, Level);
    public void Miss() => _misses.Add(1, Level);
    public void Error() => _errors.Add(1, Level);
    public void Invalidated(string reason) => _invalidations.Add(1, new KeyValuePair<string, object?>("reason", reason));
    public void RecordDuration(string operation, double ms) =>
        _duration.Record(ms, Level, new KeyValuePair<string, object?>("operation", operation));
}
