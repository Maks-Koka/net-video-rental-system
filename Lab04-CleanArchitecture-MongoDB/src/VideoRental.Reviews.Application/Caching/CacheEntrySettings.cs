using Microsoft.Extensions.Caching.Memory;

namespace VideoRental.Reviews.Application.Caching;

/* =============================================================================
   Політики й ключі кешу Сервісу відгуків (Лаб. 06, Частина 2.2).

   Read-heavy операції:
     • рейтинги фільмів (aggregation pipeline $group по всій колекції —
       найдорожчий запит сервісу)       reviews:ratings:all
     • відгук з коментарями            reviews:review:{id}
     • сторінки списку відгуків         reviews:list:v{ver}:{фільтри}

   Будь-яка команда запису інвалідує рейтинги та збільшує версію списків
   (CacheInvalidationBehavior), зміна конкретного відгуку — ще й його ключ.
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
    /// <summary>Рейтинги: 1 хв у пам'яті, 5 хв у Redis (інвалідуються при кожному записі).</summary>
    public static readonly CacheEntrySettings Ratings = new(
        l1Absolute: TimeSpan.FromMinutes(1),
        l2Absolute: TimeSpan.FromMinutes(5),
        priority: CacheItemPriority.High,
        size: 5);

    /// <summary>Окремий відгук: sliding 1 хв / стеля 2 хв, 10 хв у Redis.</summary>
    public static readonly CacheEntrySettings Review = new(
        l1Absolute: TimeSpan.FromMinutes(2),
        l2Absolute: TimeSpan.FromMinutes(10),
        l1Sliding: TimeSpan.FromMinutes(1));

    /// <summary>Сторінка списку: 30 с у пам'яті, 2 хв у Redis; ключ з версією.</summary>
    public static readonly CacheEntrySettings List = new(
        l1Absolute: TimeSpan.FromSeconds(30),
        l2Absolute: TimeSpan.FromMinutes(2),
        priority: CacheItemPriority.Low,
        size: 2);
}

public static class CacheKeys
{
    public const string Prefix = "reviews:";

    public const string RatingsAll = Prefix + "ratings:all";

    public const string ListVersion = Prefix + "list:version";

    public static string Review(string id) => $"{Prefix}review:{id}";

    public static string List(long version, long? movieId, int? minRating, int page, int pageSize) =>
        $"{Prefix}list:v{version}:movie:{movieId?.ToString() ?? "all"}:min:{minRating?.ToString() ?? "any"}:p{page}:s{pageSize}";
}
