using System.Diagnostics.Metrics;
using Microsoft.Extensions.Caching.Memory;

namespace VideoRental.Reviews.Application.Caching;

/* =============================================================================
   Метрики ефективності кешу (Лаб. 06, Частина 6.3).

   Meter "Reviews.Cache" додано в ServiceDefaults (AddMeter), тому інструменти
   нижче експортуються по OTLP і видні у вкладці Metrics Aspire Dashboard.

   Теги з НИЗЬКОЮ кардинальністю: рівень (L1 / L2), операція, причина.
   Ключ кешу тегом НЕ є — кожен id фільму створив би окремий часовий ряд.

     cache.hits / cache.misses        — Counter, тег cache.level (L1|L2)
     cache.invalidations              — Counter, тег reason
     cache.evictions                  — Counter, тег reason (Capacity|Expired)
     cache.errors                     — Counter, тег cache.level (збої Redis)
     cache.operation.duration         — Histogram, мс
     cache.hit_ratio                  — ObservableGauge, частка попадань по рівнях
     cache.l1.entries / cache.l1.size — ObservableGauge, стан IMemoryCache
   ============================================================================= */

/// <summary>Метрики кешу Сервісу відгуків. Singleton.</summary>
public sealed class CacheMetrics
{
    public const string MeterName = "Reviews.Cache";

    private readonly Counter<long> _hits;
    private readonly Counter<long> _misses;
    private readonly Counter<long> _invalidations;
    private readonly Counter<long> _evictions;
    private readonly Counter<long> _errors;
    private readonly Histogram<double> _duration;

    // сирі лічильники для hit ratio і health check (Interlocked — потокобезпечно)
    private long _l1Hits, _l1Misses, _l2Hits, _l2Misses, _invalidationsTotal, _errorsTotal;

    public CacheMetrics(IMeterFactory meterFactory, IMemoryCache memory)
    {
        var meter = meterFactory.Create(MeterName);

        _hits = meter.CreateCounter<long>("cache.hits", "{hit}", "Cache hits by level");
        _misses = meter.CreateCounter<long>("cache.misses", "{miss}", "Cache misses by level");
        _invalidations = meter.CreateCounter<long>(
            "cache.invalidations", "{key}", "Keys removed from cache after writes");
        _evictions = meter.CreateCounter<long>(
            "cache.evictions", "{entry}", "Entries evicted from the in-memory cache");
        _errors = meter.CreateCounter<long>(
            "cache.errors", "{error}", "Failed cache operations (e.g. Redis unavailable)");
        _duration = meter.CreateHistogram<double>(
            "cache.operation.duration", "ms", "Duration of cache operations");

        meter.CreateObservableGauge("cache.hit_ratio", () => new[]
        {
            new Measurement<double>(Ratio(_l1Hits, _l1Misses), new KeyValuePair<string, object?>("cache.level", "L1")),
            new Measurement<double>(Ratio(_l2Hits, _l2Misses), new KeyValuePair<string, object?>("cache.level", "L2"))
        }, unit: "1", description: "Share of cache hits per level");

        // IMemoryCache рахує статистику сам (TrackStatistics = true у реєстрації)
        meter.CreateObservableGauge("cache.l1.entries",
            () => memory.GetCurrentStatistics()?.CurrentEntryCount ?? 0,
            unit: "{entry}", description: "Entries currently held in the in-memory cache");

        meter.CreateObservableGauge("cache.l1.size",
            () => memory.GetCurrentStatistics()?.CurrentEstimatedSize ?? 0,
            unit: "{unit}", description: "Estimated size of the in-memory cache (SizeLimit units)");
    }

    public void Hit(string level)
    {
        _hits.Add(1, new KeyValuePair<string, object?>("cache.level", level));
        Interlocked.Increment(ref level == CacheLevels.L1 ? ref _l1Hits : ref _l2Hits);
    }

    public void Miss(string level)
    {
        _misses.Add(1, new KeyValuePair<string, object?>("cache.level", level));
        Interlocked.Increment(ref level == CacheLevels.L1 ? ref _l1Misses : ref _l2Misses);
    }

    public void Invalidated(string reason, int keys)
    {
        _invalidations.Add(keys, new KeyValuePair<string, object?>("reason", reason));
        Interlocked.Add(ref _invalidationsTotal, keys);
    }

    public void Evicted(string reason) =>
        _evictions.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void Error(string level)
    {
        _errors.Add(1, new KeyValuePair<string, object?>("cache.level", level));
        Interlocked.Increment(ref _errorsTotal);
    }

    public void RecordDuration(string level, string operation, double ms) =>
        _duration.Record(ms,
            new KeyValuePair<string, object?>("cache.level", level),
            new KeyValuePair<string, object?>("operation", operation));

    /// <summary>Знімок для health check (Лаб. 06, Частина 2.4).</summary>
    public CacheStatisticsSnapshot Snapshot() => new(
        Interlocked.Read(ref _l1Hits), Interlocked.Read(ref _l1Misses),
        Interlocked.Read(ref _l2Hits), Interlocked.Read(ref _l2Misses),
        Interlocked.Read(ref _invalidationsTotal), Interlocked.Read(ref _errorsTotal));

    private static double Ratio(long hits, long misses) =>
        hits + misses == 0 ? 0 : (double)hits / (hits + misses);
}

public static class CacheLevels
{
    public const string L1 = "L1";
    public const string L2 = "L2";
}

public sealed record CacheStatisticsSnapshot(
    long L1Hits, long L1Misses, long L2Hits, long L2Misses, long Invalidations, long Errors)
{
    public double L1HitRatio => L1Hits + L1Misses == 0 ? 0 : Math.Round((double)L1Hits / (L1Hits + L1Misses), 3);
    public double L2HitRatio => L2Hits + L2Misses == 0 ? 0 : Math.Round((double)L2Hits / (L2Hits + L2Misses), 3);
}
