using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VideoRental.Catalog.Bll.Abstractions;
using VideoRental.Catalog.Dal.Specifications;

namespace VideoRental.Catalog.Bll.Caching;

/* =============================================================================
   Прогрівання кешу (Лаб. 06, Частина 3.4).

   Довідники й перша сторінка каталогу потрібні майже кожному клієнтові,
   тому завантажуються в кеш ОДРАЗУ після старту, а потім оновлюються
   періодично — до того, як сплине їхній TTL у Redis.

   Сервіси BLL — scoped (DbContext на запит), тому для кожного прогону
   створюється окремий scope.
   ============================================================================= */

public sealed class CacheWarmupService(
    IServiceScopeFactory scopes,
    ILogger<CacheWarmupService> logger) : BackgroundService
{
    private static readonly TimeSpan Period = TimeSpan.FromMinutes(4);   // < L1 TTL довідників + запас

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // даємо застосунку завершити старт (міграції, сідінг)
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

        using var timer = new PeriodicTimer(Period);
        do
        {
            await WarmUpAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task WarmUpAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var scope = scopes.CreateScope();
            var genres = scope.ServiceProvider.GetRequiredService<IGenreService>();
            var directors = scope.ServiceProvider.GetRequiredService<IDirectorService>();
            var movies = scope.ServiceProvider.GetRequiredService<IMovieService>();

            // кешовані сервіси самі покладуть дані в L1 і L2, якщо їх там немає
            await genres.GetAllAsync(ct);
            await directors.GetAllAsync(ct);
            await genres.GetStatsAsync(ct);
            var firstPage = await movies.GetListAsync(new MovieQuery(), ct);

            logger.LogInformation(
                "Cache warm-up completed in {Elapsed} ms: genres, directors, first page ({Movies} movies)",
                sw.ElapsedMilliseconds, firstPage.Items.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // прогрівання — оптимізація, а не обов'язкова умова роботи
            logger.LogWarning(ex, "Cache warm-up failed after {Elapsed} ms", sw.ElapsedMilliseconds);
        }
    }
}
