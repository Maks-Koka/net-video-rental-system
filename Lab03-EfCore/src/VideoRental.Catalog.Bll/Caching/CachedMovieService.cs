using VideoRental.Catalog.Bll.Abstractions;
using VideoRental.Catalog.Bll.Dtos;
using VideoRental.Catalog.Dal.Specifications;

namespace VideoRental.Catalog.Bll.Caching;

/* =============================================================================
   Кешування сервісу фільмів — ДЕКОРАТОР над MovieService з Лаб. 03
   (Лаб. 06, Частини 2.2–2.3, 4.4).

   Бізнес-логіка лишається незмінною й протестованою (76 unit-тестів Лаб. 03),
   а кешування додається навколо неї. REST-контролер і gRPC-сервіс отримують
   той самий IMovieService, тому кеш працює для ОБОХ протоколів без
   дублювання коду.

   Read-heavy операції (cache-aside):
     • картка фільму             catalog:movie:{id}
     • сторінки списку           catalog:movies:list:v{ver}:{hash}
     • «немає в наявності», топ жанру — теж списки з версією

   Інвалідація — СИНХРОННО, одразу після успішного запису і ДО відповіді
   клієнту: наступний GET гарантовано не отримає застарілих даних.
     • зміна фільму     -> catalog:movie:{id} + версія списків
     • новий/видалений  -> версія списків + статистика жанрів
   ============================================================================= */

public sealed class CachedMovieService(IMovieService inner, ITwoLevelCache cache) : IMovieService
{
    // ----------------------------------------------------------- читання ---

    public async Task<MovieDto> GetByIdAsync(long id, CancellationToken ct = default) =>
        (await cache.GetOrCreateAsync(
            CacheKeys.Movie(id),
            async token => await inner.GetByIdAsync(id, token),   // 404 -> виняток, не кешується
            CachePolicies.Movie,
            ct))!;

    public async Task<PagedResult<MovieListItemDto>> GetListAsync(MovieQuery query, CancellationToken ct = default)
    {
        var version = await cache.GetVersionAsync(CacheKeys.MovieListVersion, ct);

        return (await cache.GetOrCreateAsync(
            CacheKeys.MovieList(version, query),
            async token => await inner.GetListAsync(query, token),
            CachePolicies.List.WithSize(Math.Max(1, query.SafePageSize / 10)),
            ct))!;
    }

    public async Task<IReadOnlyList<MovieListItemDto>> GetOutOfStockAsync(CancellationToken ct = default)
    {
        var version = await cache.GetVersionAsync(CacheKeys.MovieListVersion, ct);

        return (await cache.GetOrCreateAsync<IReadOnlyList<MovieListItemDto>>(
            CacheKeys.OutOfStock(version),
            async token => await inner.GetOutOfStockAsync(token),
            CachePolicies.List,
            ct))!;
    }

    public async Task<IReadOnlyList<MovieListItemDto>> GetTopByGenreSlugAsync(
        string slug, int take, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return await inner.GetTopByGenreSlugAsync(slug, take, ct);   // валідація в BLL

        var version = await cache.GetVersionAsync(CacheKeys.MovieListVersion, ct);
        var normalized = slug.Trim().ToLowerInvariant();
        var safeTake = Math.Clamp(take, 1, 50);

        return (await cache.GetOrCreateAsync<IReadOnlyList<MovieListItemDto>>(
            CacheKeys.TopByGenre(version, normalized, safeTake),
            async token => await inner.GetTopByGenreSlugAsync(normalized, safeTake, token),
            CachePolicies.List,
            ct))!;
    }

    // ------------------------------------------------------------- запис ---

    public async Task<MovieDto> CreateAsync(CreateMovieDto input, CancellationToken ct = default)
    {
        var created = await inner.CreateAsync(input, ct);

        await cache.BumpVersionAsync(CacheKeys.MovieListVersion, "MovieCreated", ct);
        await cache.InvalidateAsync("MovieCreated", ct, CacheKeys.GenreStats);

        return created;
    }

    public Task<MovieDto> UpdateAsync(long id, UpdateMovieDto input, CancellationToken ct = default) =>
        WriteAsync(id, "MovieUpdated", () => inner.UpdateAsync(id, input, ct), ct);

    public Task<MovieDto> RemoveStockAsync(long id, ChangeStockDto input, CancellationToken ct = default) =>
        WriteAsync(id, "StockRemoved", () => inner.RemoveStockAsync(id, input, ct), ct);

    public Task<MovieDto> AddStockAsync(long id, ChangeStockDto input, CancellationToken ct = default) =>
        WriteAsync(id, "StockAdded", () => inner.AddStockAsync(id, input, ct), ct);

    public Task<MovieDto> AddDiscAsync(long id, AddDiscDto input, CancellationToken ct = default) =>
        WriteAsync(id, "DiscAdded", () => inner.AddDiscAsync(id, input, ct), ct);

    public async Task<MovieDto> AssignGenreAsync(long id, AssignGenreDto input, CancellationToken ct = default)
    {
        var result = await WriteAsync(id, "GenreAssigned", () => inner.AssignGenreAsync(id, input, ct), ct);
        await cache.InvalidateAsync("GenreAssigned", ct, CacheKeys.GenreStats);
        return result;
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await inner.DeleteAsync(id, ct);

        await cache.InvalidateAsync("MovieDeleted", ct, CacheKeys.Movie(id), CacheKeys.GenreStats);
        await cache.BumpVersionAsync(CacheKeys.MovieListVersion, "MovieDeleted", ct);
    }

    /// <summary>
    /// Запис + інвалідація картки та всіх списків, у які фільм входить.
    /// </summary>
    /// <remarks>
    /// Якщо запис кинув виняток (404, 409), кеш НЕ чіпається — дані не змінились.
    /// </remarks>
    private async Task<MovieDto> WriteAsync(
        long id, string reason, Func<Task<MovieDto>> write, CancellationToken ct)
    {
        var result = await write();

        await cache.InvalidateAsync(reason, ct, CacheKeys.Movie(id));
        await cache.BumpVersionAsync(CacheKeys.MovieListVersion, reason, ct);

        return result;
    }
}
