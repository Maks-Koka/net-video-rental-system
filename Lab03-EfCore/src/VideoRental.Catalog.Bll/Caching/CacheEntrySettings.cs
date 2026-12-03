using Microsoft.Extensions.Caching.Memory;

namespace VideoRental.Catalog.Bll.Caching;

/* =============================================================================
   Політики кешування (Лаб. 06, Частини 2.2 і 3.3).

   ПРАВИЛО ДВОХ РІВНІВ: TTL рівня L1 (пам'ять процесу) ЗАВЖДИ коротший за TTL
   рівня L2 (Redis). Інакше застаріле значення в пам'яті одного екземпляра
   «переживе» оновлення, яке інший екземпляр уже записав у Redis.
   Конструктор перевіряє це правило — помилкову політику не вдасться створити.

   Вибір TTL за типом даних:
     • картка фільму   — читається постійно, змінюється рідко (ціна, залишок)
                          -> sliding у L1 (гаряча картка живе довше) +
                             absolute-стеля, щоб навіть «гаряча» картка
                             колись перечиталась із БД;
     • довідники        — жанри й режисери змінюються вкрай рідко
                          -> лише absolute, довгий TTL;
     • списки/сторінки  — залежать від багатьох рядків і інвалідуються
                          версією -> короткий TTL;
     • залишок дисків   — змінюється при кожній оренді, тому в картці
                          фільму L2 TTL лише 10 хв, а запис інвалідує ключ одразу.
   ============================================================================= */

/// <summary>Налаштування одного запису для обох рівнів кешу.</summary>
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

    /// <summary>Абсолютний час життя в пам'яті (стеля навіть для «гарячих» записів).</summary>
    public TimeSpan L1Absolute { get; }

    /// <summary>Абсолютний час життя в Redis.</summary>
    public TimeSpan L2Absolute { get; }

    /// <summary>Ковзний час життя в пам'яті: запис, який читають, живе довше.</summary>
    public TimeSpan? L1Sliding { get; }

    /// <summary>Пріоритет при витісненні з пам'яті, коли досягнуто SizeLimit.</summary>
    public CacheItemPriority Priority { get; }

    /// <summary>«Вага» запису в одиницях SizeLimit (список важчий за картку).</summary>
    public long Size { get; }

    public CacheEntrySettings WithSize(long size) =>
        new(L1Absolute, L2Absolute, L1Sliding, Priority, size);
}

/// <summary>Готові політики для типів даних Каталогу.</summary>
public static class CachePolicies
{
    /// <summary>Картка фільму: sliding 1 хв / стеля 2 хв у пам'яті, 10 хв у Redis.</summary>
    public static readonly CacheEntrySettings Movie = new(
        l1Absolute: TimeSpan.FromMinutes(2),
        l2Absolute: TimeSpan.FromMinutes(10),
        l1Sliding: TimeSpan.FromMinutes(1),
        priority: CacheItemPriority.High);

    /// <summary>Довідники (жанри, режисери): 5 хв у пам'яті, 1 год у Redis.</summary>
    public static readonly CacheEntrySettings Reference = new(
        l1Absolute: TimeSpan.FromMinutes(5),
        l2Absolute: TimeSpan.FromHours(1),
        priority: CacheItemPriority.NeverRemove);

    /// <summary>Сторінки списків: 30 с у пам'яті, 2 хв у Redis; ключ містить версію.</summary>
    public static readonly CacheEntrySettings List = new(
        l1Absolute: TimeSpan.FromSeconds(30),
        l2Absolute: TimeSpan.FromMinutes(2),
        priority: CacheItemPriority.Low);
}
