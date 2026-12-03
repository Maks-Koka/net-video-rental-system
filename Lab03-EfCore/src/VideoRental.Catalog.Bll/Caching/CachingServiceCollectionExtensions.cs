using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VideoRental.Catalog.Bll.Abstractions;
using VideoRental.Catalog.Bll.Services;

namespace VideoRental.Catalog.Bll.Caching;

/* =============================================================================
   Реєстрація кешування Каталогу (Лаб. 06, Частини 2.1 і 3.1).

   IMemoryCache (L1):
     • SizeLimit = 10 000 «одиниць»: кожен запис ОБОВ'ЯЗКОВО має Size, інакше
       MemoryCache кине виняток — так кеш не з'їсть усю пам'ять процесу;
     • CompactionPercentage = 0.2: при досягненні ліміту витісняється 20 %
       записів — спершу з низьким пріоритетом (списки), потім звичайні;
       довідники (NeverRemove) лишаються;
     • TrackStatistics — для gauge-метрик і health check.

   IDistributedCache (L2) реєструє Program.cs через Aspire-інтеграцію
   builder.AddRedisDistributedCache("redis"). Якщо Redis не налаштовано
   (сервіс запущено окремо, без AppHost) — кеш працює лише як L1.

   Декоратори: IMovieService -> CachedMovieService(MovieService) тощо.
   ============================================================================= */

public static class CachingServiceCollectionExtensions
{
    public static IServiceCollection AddCatalogCaching(this IServiceCollection services, bool enableWarmup = true)
    {
        services.AddMemoryCache(o =>
        {
            o.SizeLimit = 10_000;
            o.CompactionPercentage = 0.2;
            o.ExpirationScanFrequency = TimeSpan.FromSeconds(30);
            o.TrackStatistics = true;
        });

        services.AddSingleton<CacheMetrics>();

        services.AddSingleton<ITwoLevelCache>(sp => new TwoLevelCache(
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<CacheMetrics>(),
            sp.GetRequiredService<ILogger<TwoLevelCache>>(),
            sp.GetService<IDistributedCache>()));

        // декоратори над сервісами Лаб. 03
        services.AddScoped<MovieService>();
        services.AddScoped<IMovieService>(sp =>
            new CachedMovieService(sp.GetRequiredService<MovieService>(), sp.GetRequiredService<ITwoLevelCache>()));

        services.AddScoped<GenreService>();
        services.AddScoped<IGenreService>(sp =>
            new CachedGenreService(sp.GetRequiredService<GenreService>(), sp.GetRequiredService<ITwoLevelCache>()));

        services.AddScoped<DirectorService>();
        services.AddScoped<IDirectorService>(sp =>
            new CachedDirectorService(sp.GetRequiredService<DirectorService>(), sp.GetRequiredService<ITwoLevelCache>()));

        if (enableWarmup)
            services.AddHostedService<CacheWarmupService>();

        return services;
    }
}
