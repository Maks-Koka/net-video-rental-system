using Microsoft.Extensions.Caching.Memory;

namespace VideoRental.Rentals.Bll.Caching;

/* =============================================================================
   Політики кешування Сервісу оренд (Лаб. 06, Частина 2.2).

   Що кешується, а що — ні:
     • локальна копія довідника фільмів (rentals:movie:{id}) — читається на
       кожну картку оренди та агрегацію, змінюється лише при синхронізації з
       Каталогом і при видачі/поверненні дисків -> кешується, інвалідується;
     • клієнт (rentals:customer:{id}) — ПЕРСОНАЛЬНІ дані (email, телефон),
       тому лише з КОРОТКИМ TTL: 30 с у пам'яті, 2 хв у Redis;
     • самі оренди НЕ кешуються: статус змінюється постійно (видача,
       повернення, пеня), а помилка через застарілий статус коштує дорожче
       за один SQL-запит.

   TTL L1 завжди коротший за TTL L2 — перевіряє конструктор.
   ============================================================================= */

public sealed record CacheEntrySettings
{
    public CacheEntrySettings(
        TimeSpan l1Absolute,
        TimeSpan l2Absolute,
        TimeSpan? l1Sliding = null,
        CacheItemPriority priority = CacheItemPriority.Normal,
        long size = 1)
    {
        if (l1Absolute >= l2Absolute)
            throw new ArgumentException(
                $"L1 TTL ({l1Absolute}) має бути коротшим за L2 TTL ({l2Absolute})");

        if (l1Sliding is { } sliding && sliding > l1Absolute)
            throw new ArgumentException("Sliding expiration не може перевищувати absolute TTL L1");

        L1Absolute = l1Absolute;
        L2Absolute = l2Absolute;
        L1Sliding = l1Sliding;
        Priority = priority;
        Size = Math.Max(1, size);
    }

    public TimeSpan L1Absolute { get; }
    public TimeSpan L2Absolute { get; }
    public TimeSpan? L1Sliding { get; }
    public CacheItemPriority Priority { get; }
    public long Size { get; }
}

public static class CachePolicies
{
    /// <summary>Копія фільму: sliding 1 хв / стеля 2 хв у пам'яті, 10 хв у Redis.</summary>
    public static readonly CacheEntrySettings Movie = new(
        l1Absolute: TimeSpan.FromMinutes(2),
        l2Absolute: TimeSpan.FromMinutes(10),
        l1Sliding: TimeSpan.FromMinutes(1),
        priority: CacheItemPriority.High);

    /// <summary>Клієнт — персональні дані: лише короткий TTL.</summary>
    public static readonly CacheEntrySettings Customer = new(
        l1Absolute: TimeSpan.FromSeconds(30),
        l2Absolute: TimeSpan.FromMinutes(2),
        priority: CacheItemPriority.Low);
}

public static class CacheKeys
{
    public const string Prefix = "rentals:";

    public static string Movie(long id) => $"{Prefix}movie:{id}";

    public static string Customer(long id) => $"{Prefix}customer:{id}";
}
