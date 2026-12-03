using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace VideoRental.Reviews.Application.Caching;

/* =============================================================================
   Дворівневий кеш (Лаб. 06, Частина 3.3) з graceful degradation (Лаб. 07, 1.7).

        запит ──► L1: IMemoryCache ──hit──► відповідь                 (~мкс)
                    │ miss
                    ▼
                  L2: Redis (IDistributedCache) ──hit──► L1 ──► відповідь (~мс)
                    │ miss
                    ▼
                  БД (factory) ──► L2 ──► L1 ──► відповідь          (десятки мс)

   Рівні заповнюються на ЗВОРОТНОМУ шляху: значення з Redis кладеться в L1,
   значення з бази — спершу в Redis (спільний для всіх реплік), потім у L1.

   Redis — НЕОБОВ'ЯЗКОВА залежність:
     • будь-який збій Redis (RedisConnectionException, RedisTimeoutException,
       таймаут) перехоплюється й логується як Warning, запит іде далі — до БД;
     • після збою рівень L2 «вимикається» на 30 с (простий запобіжник), щоб
       кожен запит не чекав таймауту підключення до мертвого Redis;
     • сервіс без Redis повільніший, але НЕ падає — це і є graceful degradation.

   Серіалізація — System.Text.Json; великі значення (> 4 КБ) стискаються GZip
   перед записом у Redis: перший байт payload-у — маркер формату.
   ============================================================================= */

/// <summary>Кеш L1 (пам'ять) → L2 (Redis) → БД.</summary>
public interface ITwoLevelCache
{
    /// <summary>Cache-aside: повертає значення з кешу або обчислює його й кешує.</summary>
    Task<T?> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> factory,
        CacheEntrySettings settings,
        CancellationToken ct = default) where T : class;

    /// <summary>Синхронно з операцією запису видаляє ключі з обох рівнів.</summary>
    Task InvalidateAsync(string reason, CancellationToken ct, params string[] keys);

    /// <summary>Поточна версія групи ключів (для масової інвалідації списків).</summary>
    Task<long> GetVersionAsync(string versionKey, CancellationToken ct = default);

    /// <summary>Збільшує версію: усі сторінки зі старою версією стають недосяжними.</summary>
    Task BumpVersionAsync(string versionKey, string reason, CancellationToken ct = default);

    /// <summary>Записує значення в обидва рівні (прогрівання кешу).</summary>
    Task SetAsync<T>(string key, T value, CacheEntrySettings settings, CancellationToken ct = default)
        where T : class;
}

public sealed class TwoLevelCache : ITwoLevelCache
{
    private const byte FormatRaw = 0;
    private const byte FormatGzip = 1;
    private const int CompressionThreshold = 4 * 1024;

    private static readonly TimeSpan L2Cooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan VersionL1Ttl = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IMemoryCache _memory;
    private readonly IDistributedCache? _redis;
    private readonly CacheMetrics _metrics;
    private readonly ILogger<TwoLevelCache> _logger;

    // момент (UTC ticks), до якого L2 вважається недоступним після збою
    private long _l2DisabledUntil;

    /// <param name="redis">
    /// <c>null</c>, якщо Redis не налаштовано (сервіс запущено поза Aspire) —
    /// тоді кеш працює лише як L1.
    /// </param>
    public TwoLevelCache(
        IMemoryCache memory,
        CacheMetrics metrics,
        ILogger<TwoLevelCache> logger,
        IDistributedCache? redis = null)
    {
        _memory = memory;
        _metrics = metrics;
        _logger = logger;
        _redis = redis;
    }

    private bool L2Available =>
        _redis is not null && DateTime.UtcNow.Ticks >= Interlocked.Read(ref _l2DisabledUntil);

    public async Task<T?> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> factory,
        CacheEntrySettings settings,
        CancellationToken ct = default) where T : class
    {
        // ---------- L1: пам'ять процесу ----------
        if (_memory.TryGetValue(key, out T? fromMemory) && fromMemory is not null)
        {
            _metrics.Hit(CacheLevels.L1);
            _logger.LogDebug("Cache hit {CacheLevel} {CacheKey}", CacheLevels.L1, key);
            return fromMemory;
        }

        _metrics.Miss(CacheLevels.L1);

        // ---------- L2: Redis ----------
        var fromRedis = await TryGetFromRedisAsync<T>(key, ct);
        if (fromRedis is not null)
        {
            _metrics.Hit(CacheLevels.L2);
            _logger.LogDebug("Cache hit {CacheLevel} {CacheKey}, L1 TTL {Ttl}",
                CacheLevels.L2, key, settings.L1Absolute);

            SetMemory(key, fromRedis, settings);       // заповнення L1 на зворотному шляху
            return fromRedis;
        }

        _logger.LogDebug("Cache miss {CacheKey} — читаю з бази даних", key);

        // ---------- БД ----------
        var value = await factory(ct);
        if (value is null)
            return null;                               // «немає даних» не кешується

        await TrySetRedisAsync(key, value, settings, ct);
        SetMemory(key, value, settings);

        return value;
    }

    public async Task SetAsync<T>(string key, T value, CacheEntrySettings settings, CancellationToken ct = default)
        where T : class
    {
        await TrySetRedisAsync(key, value, settings, ct);
        SetMemory(key, value, settings);
    }

    public async Task InvalidateAsync(string reason, CancellationToken ct, params string[] keys)
    {
        if (keys.Length == 0) return;

        foreach (var key in keys)
            _memory.Remove(key);

        if (L2Available)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                foreach (var key in keys)
                    await _redis!.RemoveAsync(key, ct);

                _metrics.RecordDuration(CacheLevels.L2, "remove", sw.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex) when (IsRedisFailure(ex))
            {
                // запис у БД уже відбувся; ключ у Redis доживе свій TTL —
                // тому L2 TTL і обрано обмеженим
                OnRedisFailure(ex, "remove", keys[0]);
            }
        }

        _metrics.Invalidated(reason, keys.Length);
        _logger.LogInformation(
            "Cache invalidated {CacheKeys}, reason {Reason}", keys, reason);
    }

    public async Task<long> GetVersionAsync(string versionKey, CancellationToken ct = default)
    {
        if (_memory.TryGetValue(versionKey, out long cached))
            return cached;

        long version = 0;
        if (L2Available)
        {
            try
            {
                var raw = await _redis!.GetStringAsync(versionKey, ct);
                _ = long.TryParse(raw, out version);
            }
            catch (Exception ex) when (IsRedisFailure(ex))
            {
                OnRedisFailure(ex, "get-version", versionKey);
            }
        }

        // версія в L1 живе недовго: так інші репліки швидко бачать новий bump
        _memory.Set(versionKey, version, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = VersionL1Ttl,
            Priority = CacheItemPriority.High
        });

        return version;
    }

    public async Task BumpVersionAsync(string versionKey, string reason, CancellationToken ct = default)
    {
        var version = DateTime.UtcNow.Ticks;             // монотонно зростає між репліками

        _memory.Set(versionKey, version, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = VersionL1Ttl,
            Priority = CacheItemPriority.High
        });

        if (L2Available)
        {
            try
            {
                await _redis!.SetStringAsync(versionKey, version.ToString(), ct);
            }
            catch (Exception ex) when (IsRedisFailure(ex))
            {
                OnRedisFailure(ex, "bump-version", versionKey);
            }
        }

        _metrics.Invalidated(reason, 1);
        _logger.LogInformation(
            "Cache version {CacheKey} bumped to {Version}, reason {Reason}", versionKey, version, reason);
    }

    // ----------------------------------------------------------------- L1 ---

    private void SetMemory<T>(string key, T value, CacheEntrySettings settings)
    {
        var options = new MemoryCacheEntryOptions
        {
            Size = settings.Size,                       // обов'язково при SizeLimit
            AbsoluteExpirationRelativeToNow = settings.L1Absolute,
            SlidingExpiration = settings.L1Sliding,
            Priority = settings.Priority
        };

        options.RegisterPostEvictionCallback((evictedKey, _, reason, _) =>
        {
            // Removed/Replaced — це наша інвалідація або перезапис, не витіснення
            if (reason is EvictionReason.Capacity or EvictionReason.Expired)
            {
                _metrics.Evicted(reason.ToString());
                _logger.LogDebug("Cache evicted {CacheKey}, reason {EvictionReason}", evictedKey, reason);
            }
        });

        _memory.Set(key, value, options);
    }

    // ----------------------------------------------------------------- L2 ---

    private async Task<T?> TryGetFromRedisAsync<T>(string key, CancellationToken ct) where T : class
    {
        if (!L2Available)
            return null;

        var sw = Stopwatch.StartNew();
        try
        {
            var bytes = await _redis!.GetAsync(key, ct);
            _metrics.RecordDuration(CacheLevels.L2, "get", sw.Elapsed.TotalMilliseconds);

            if (bytes is null || bytes.Length == 0)
            {
                _metrics.Miss(CacheLevels.L2);
                return null;
            }

            return Deserialize<T>(bytes);
        }
        catch (Exception ex) when (IsRedisFailure(ex))
        {
            OnRedisFailure(ex, "get", key);
            return null;                                 // далі — читання з бази
        }
        catch (JsonException ex)
        {
            // несумісний формат (наприклад, після зміни DTO) — просто промах
            _logger.LogWarning(ex, "Cache entry {CacheKey} has incompatible format — ignoring", key);
            _metrics.Miss(CacheLevels.L2);
            return null;
        }
    }

    private async Task TrySetRedisAsync<T>(string key, T value, CacheEntrySettings settings, CancellationToken ct)
    {
        if (!L2Available)
            return;

        var sw = Stopwatch.StartNew();
        try
        {
            var payload = Serialize(value);

            await _redis!.SetAsync(key, payload, new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = settings.L2Absolute
            }, ct);

            _metrics.RecordDuration(CacheLevels.L2, "set", sw.Elapsed.TotalMilliseconds);
            _logger.LogDebug("Cache set {CacheLevel} {CacheKey}, TTL {Ttl}, {Bytes} bytes",
                CacheLevels.L2, key, settings.L2Absolute, payload.Length);
        }
        catch (Exception ex) when (IsRedisFailure(ex))
        {
            OnRedisFailure(ex, "set", key);              // значення просто не закешовано
        }
    }

    private static byte[] Serialize<T>(T value)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, Json);

        if (json.Length <= CompressionThreshold)
            return [FormatRaw, .. json];

        using var output = new MemoryStream();
        output.WriteByte(FormatGzip);
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(json);

        return output.ToArray();
    }

    private static T? Deserialize<T>(byte[] payload)
    {
        if (payload[0] == FormatGzip)
        {
            using var input = new MemoryStream(payload, 1, payload.Length - 1);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<T>(gzip, Json);
        }

        return JsonSerializer.Deserialize<T>(payload.AsSpan(1), Json);
    }

    // ------------------------------------------------- graceful degradation ---

    private static bool IsRedisFailure(Exception ex) =>
        ex is RedisException or RedisTimeoutException or TimeoutException or ObjectDisposedException;

    private void OnRedisFailure(Exception ex, string operation, string key)
    {
        _metrics.Error(CacheLevels.L2);
        Interlocked.Exchange(ref _l2DisabledUntil, DateTime.UtcNow.Add(L2Cooldown).Ticks);

        _logger.LogWarning(ex,
            "Redis unavailable during {CacheOperation} for {CacheKey} — falling back to database, "
            + "L2 disabled for {Cooldown}", operation, key, L2Cooldown);
    }
}
