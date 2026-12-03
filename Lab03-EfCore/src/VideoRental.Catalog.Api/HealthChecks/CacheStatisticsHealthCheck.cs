using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using VideoRental.Catalog.Bll.Caching;

namespace VideoRental.Catalog.Api.HealthChecks;

/// <summary>
/// Статистика кешу в health check сервісу (Лаб. 06, Частина 2.4).
/// </summary>
/// <remarks>
/// Завжди Healthy — це не перевірка залежності, а «приладова панель»:
/// у JSON-відповіді /health видно частку попадань L1/L2, кількість записів
/// у пам'яті, інвалідації та збої Redis. Низький hit ratio — сигнал, що
/// ключі чи TTL підібрано неефективно.
/// </remarks>
public sealed class CacheStatisticsHealthCheck(CacheMetrics metrics, IMemoryCache memory) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var s = metrics.Snapshot();
        var memoryStats = memory.GetCurrentStatistics();

        var data = new Dictionary<string, object>
        {
            ["l1.hits"] = s.L1Hits,
            ["l1.misses"] = s.L1Misses,
            ["l1.hitRatio"] = s.L1HitRatio,
            ["l1.entries"] = memoryStats?.CurrentEntryCount ?? 0,
            ["l1.estimatedSize"] = memoryStats?.CurrentEstimatedSize ?? 0,
            ["l2.hits"] = s.L2Hits,
            ["l2.misses"] = s.L2Misses,
            ["l2.hitRatio"] = s.L2HitRatio,
            ["invalidations"] = s.Invalidations,
            ["redisErrors"] = s.Errors
        };

        return Task.FromResult(HealthCheckResult.Healthy(
            $"L1 hit ratio {s.L1HitRatio:P0}, L2 hit ratio {s.L2HitRatio:P0}", data));
    }
}
