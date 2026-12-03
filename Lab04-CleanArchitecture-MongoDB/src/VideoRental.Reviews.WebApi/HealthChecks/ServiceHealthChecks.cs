using Microsoft.Extensions.Diagnostics.HealthChecks;
using VideoRental.Reviews.Infrastructure.Persistence;
namespace VideoRental.Reviews.WebApi.HealthChecks;

/* =============================================================================
   Health checks сервісу (Лаб. 07, Частина 3).

   Теги визначають, у який ендпоінт потрапляє перевірка (ServiceDefaults):
     /health/live    — лише "self" (процес живий; БД сюди НЕ входить, інакше
                       недоступна БД перезапускала б контейнер);
     /health/ready   — БД (Unhealthy при збої) і Redis (Degraded: кеш
                       необов'язковий, сервіс працює напряму з БД);
     /health/startup — БД: сервіс стартував, коли сховище досяжне.
   Таймаути короткі (5 с / 3 с) — перевірка не повинна висіти.
   ============================================================================= */

public static class ServiceHealthChecks
{
    public static WebApplicationBuilder AddServiceHealthChecks(this WebApplicationBuilder builder)
    {
        var checks = builder.Services.AddHealthChecks();

        checks.AddMongoDb(
            sp => sp.GetRequiredService<MongoDbContext>().Database.Client,
            sp => sp.GetRequiredService<MongoDbContext>().Database.DatabaseNamespace.DatabaseName,
            name: "reviews-db",
            tags: ["database", "mongodb", "ready", "startup"],
            timeout: TimeSpan.FromSeconds(5));

        var redis = builder.Configuration.GetConnectionString("redis");
        if (!string.IsNullOrWhiteSpace(redis))
        {
            checks.AddRedis(redis, name: "redis-cache",
                failureStatus: HealthStatus.Degraded,
                tags: ["cache", "redis", "ready"],
                timeout: TimeSpan.FromSeconds(3));
        }

        return builder;
    }

    /// <summary>
    /// L2-кеш у Redis з короткими таймаутами: недоступний Redis не тримає запит
    /// секундами. Вбудований health check Aspire (Unhealthy) вимкнено — замість
    /// нього власний "redis-cache" зі статусом Degraded.
    /// </summary>
    public static WebApplicationBuilder AddResilientRedisCache(this WebApplicationBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("redis")))
            return builder;

        builder.AddRedisDistributedCache("redis",
            settings => settings.DisableHealthChecks = true,
            options =>
            {
                options.ConnectTimeout = 2000;
                options.SyncTimeout = 1000;
                options.AsyncTimeout = 1000;
                options.AbortOnConnectFail = false;
            });

        return builder;
    }
}
