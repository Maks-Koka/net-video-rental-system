using VideoRental.Catalog.Bll.Abstractions;
using VideoRental.Catalog.Bll.Dtos;

namespace VideoRental.Catalog.Bll.Caching;

/* =============================================================================
   Довідникові дані Каталогу: жанри й режисери (Лаб. 06, Частина 2.2).

   Типовий кандидат для кешування: читаються на кожній сторінці каталогу,
   змінюються вкрай рідко. Тому — absolute expiration і довгий TTL
   (CachePolicies.Reference), а при зміні — негайна інвалідація.
   ============================================================================= */

/// <summary>Кешований сервіс жанрів (лише читання — запису жанрів API не має).</summary>
public sealed class CachedGenreService(IGenreService inner, ITwoLevelCache cache) : IGenreService
{
    public async Task<IReadOnlyList<GenreDto>> GetAllAsync(CancellationToken ct = default) =>
        (await cache.GetOrCreateAsync<IReadOnlyList<GenreDto>>(
            CacheKeys.GenresAll,
            async token => await inner.GetAllAsync(token),
            CachePolicies.Reference,
            ct))!;

    /// <summary>
    /// Статистика жанрів залежить від фільмів, тому інвалідується
    /// CachedMovieService при створенні/видаленні фільму й призначенні жанру.
    /// </summary>
    public async Task<IReadOnlyList<GenreStatsDto>> GetStatsAsync(CancellationToken ct = default) =>
        (await cache.GetOrCreateAsync<IReadOnlyList<GenreStatsDto>>(
            CacheKeys.GenreStats,
            async token => await inner.GetStatsAsync(token),
            CachePolicies.List,
            ct))!;

    /// <summary>Запит за довільним періодом — параметр <c>since</c> робить ключі
    /// практично унікальними, тож кешувати його немає сенсу.</summary>
    public Task<IReadOnlyList<MovieListItemDto>> GetRecentlyAddedAsync(
        string genreName, DateTime since, CancellationToken ct = default) =>
        inner.GetRecentlyAddedAsync(genreName, since, ct);
}

/// <summary>Кешований сервіс режисерів.</summary>
public sealed class CachedDirectorService(IDirectorService inner, ITwoLevelCache cache) : IDirectorService
{
    public async Task<IReadOnlyList<DirectorDto>> GetAllAsync(CancellationToken ct = default) =>
        (await cache.GetOrCreateAsync<IReadOnlyList<DirectorDto>>(
            CacheKeys.DirectorsAll,
            async token => await inner.GetAllAsync(token),
            CachePolicies.Reference,
            ct))!;

    public Task<DirectorWithMoviesDto> GetByIdAsync(int id, bool includeMovies, CancellationToken ct = default) =>
        inner.GetByIdAsync(id, includeMovies, ct);

    public async Task<DirectorDto> CreateAsync(CreateDirectorDto input, CancellationToken ct = default)
    {
        var created = await inner.CreateAsync(input, ct);
        await cache.InvalidateAsync("DirectorCreated", ct, CacheKeys.DirectorsAll);
        return created;
    }

    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        await inner.DeleteAsync(id, ct);
        await cache.InvalidateAsync("DirectorDeleted", ct, CacheKeys.DirectorsAll);
    }
}
