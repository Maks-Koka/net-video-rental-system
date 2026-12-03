using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace VideoRental.Catalog.Api.HealthChecks;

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

        var sql = builder.Configuration.GetConnectionString("CatalogDb")
            ?? throw new InvalidOperationException("Connection string CatalogDb is missing");
        checks.AddSqlServer(sql, name: "catalog-db",
            tags: ["database", "sql", "ready", "startup"],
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
