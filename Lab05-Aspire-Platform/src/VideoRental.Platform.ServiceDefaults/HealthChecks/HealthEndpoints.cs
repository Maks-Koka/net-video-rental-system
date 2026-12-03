using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace VideoRental.Platform.ServiceDefaults;

/* =============================================================================
   Liveness / readiness / startup (Лаб. 07, Частини 3.5–3.6).

     /health/live    — процес живий. Лише перевірка "self" з тегом "live",
                       жодних зовнішніх залежностей, відповідає за < 100 мс.
                       Збій -> оркестратор ПЕРЕЗАПУСКАЄ процес.
     /health/ready   — сервіс готовий приймати трафік: усі перевірки з тегом
                       "ready" (БД, Redis, gRPC-залежності). Збій -> сервіс
                       тимчасово ВИКЛЮЧАЄТЬСЯ з балансування, але не
                       перезапускається.
     /health/startup — сервіс завершив старт (міграції, сідінг): тег "startup"
                       плюс "live".
     /health         — усі перевірки разом (для людини та Aspire Dashboard).
     /alive          — сумісність із шаблоном ServiceDefaults (= /health/live).

   Відповіді /health і /health/ready — JSON з деталями КОЖНОЇ перевірки
   (статус, тривалість, опис, помилка, дані). Degraded віддається з кодом 200:
   сервіс працює (наприклад, без Redis), а Unhealthy — 503.

   Ендпоінти публікуються в УСІХ середовищах, а не лише в Development: їх
   опитують оркестратор (Kubernetes, Лаб. 10) і балансувальник. Тому деталі
   не містять рядків підключення чи стеків — лише повідомлення винятку.
   ============================================================================= */

public static class HealthEndpoints
{
    public const string Live = "live";
    public const string Ready = "ready";
    public const string Startup = "startup";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly Dictionary<HealthStatus, int> StatusCodes = new()
    {
        [HealthStatus.Healthy] = Microsoft.AspNetCore.Http.StatusCodes.Status200OK,
        [HealthStatus.Degraded] = Microsoft.AspNetCore.Http.StatusCodes.Status200OK,
        [HealthStatus.Unhealthy] = Microsoft.AspNetCore.Http.StatusCodes.Status503ServiceUnavailable
    };

    public static WebApplication MapHealthEndpoints(this WebApplication app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(Live),
            ResultStatusCodes = StatusCodes
        });

        app.MapHealthChecks("/alive", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(Live),
            ResultStatusCodes = StatusCodes
        });

        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(Ready),
            ResponseWriter = WriteJsonResponse,
            ResultStatusCodes = StatusCodes
        });

        app.MapHealthChecks("/health/startup", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(Startup) || r.Tags.Contains(Live),
            ResponseWriter = WriteJsonResponse,
            ResultStatusCodes = StatusCodes
        });

        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResponseWriter = WriteJsonResponse,
            ResultStatusCodes = StatusCodes
        });

        return app;
    }

    /// <summary>JSON з деталями кожної перевірки.</summary>
    public static Task WriteJsonResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";

        var body = new
        {
            status = report.Status.ToString(),
            service = AppDomain.CurrentDomain.FriendlyName,
            totalDurationMs = Math.Round(report.TotalDuration.TotalMilliseconds, 1),
            checks = report.Entries.Select(e => new
            {
                name = e.Key,
                status = e.Value.Status.ToString(),
                durationMs = Math.Round(e.Value.Duration.TotalMilliseconds, 1),
                description = e.Value.Description,
                error = e.Value.Exception?.Message,
                tags = e.Value.Tags,
                data = e.Value.Data.Count == 0 ? null : e.Value.Data
            })
        };

        return context.Response.WriteAsync(JsonSerializer.Serialize(body, Json));
    }
}
