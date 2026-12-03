using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;              // UseOtlpExporter
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;    // ResourceBuilder.AddService
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace VideoRental.Platform.ServiceDefaults;

/// <summary>
/// Спільні налаштування всіх компонентів платформи: структуроване логування,
/// розподілене трасування, health checks, service discovery і стійкість
/// HTTP-клієнтів.
/// </summary>
/// <remarks>
/// Кожен мікросервіс, Gateway і Aggregator підключають цю відеопрокат одним
/// рядком — так логи й трасування скрізь однакові. Аналог
/// <c>eShop.ServiceDefaults</c>.
/// </remarks>
public static class ServiceDefaultsExtensions
{
    /// <summary>Підключає логування, трасування, health checks і service discovery.</summary>
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.ConfigureSerilog();
        builder.ConfigureOpenTelemetry();
        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddTransient<CorrelationIdHandler>();

        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            /* -----------------------------------------------------------------
               Standard Resilience Handler (Лаб. 07, Частина 1.1) — для ВСІХ
               HttpClient-ів, отже й для gRPC-клієнтів (їх створює та сама
               фабрика). П'ять стратегій від зовнішньої до внутрішньої:
               rate limiter -> загальний таймаут -> retry -> circuit breaker ->
               таймаут спроби. Обробник додається РІВНО ОДИН раз: клієнт, якому
               потрібні інші значення, спершу викликає RemoveAllResilienceHandlers()
               (див. Platform.Aggregator/Resilience) — інакше обробники нашаруються.

               Значення за замовчуванням (3 повтори від 2 с, бюджет 30 с) завеликі
               для платформи: запит до ЗУПИНЕНОГО сервісу тримав би клієнта
               десятки секунд, і Gateway віддав би 504 замість часткової відповіді.
               ----------------------------------------------------------------- */
            http.AddStandardResilienceHandler(options =>
            {
                options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(3);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(10);

                options.Retry.MaxRetryAttempts = 2;
                options.Retry.Delay = TimeSpan.FromMilliseconds(200);
                options.Retry.BackoffType = Polly.DelayBackoffType.Exponential;
                options.Retry.UseJitter = true;               // проти thundering herd
                // POST/PUT/DELETE не повторюються: повтор міг би, наприклад,
                // створити оренду двічі
                options.Retry.DisableForUnsafeHttpMethods();

                // вимога валідації: вікно спостереження >= 2 × AttemptTimeout
                options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(10);
            });

            // "https+http://orders-api" -> реальна адреса, яку дав Aspire
            http.AddServiceDiscovery();

            // наскрізний CorrelationId у вихідних викликах
            http.AddHttpMessageHandler<CorrelationIdHandler>();
        });

        return builder;
    }

    /// <summary>
    /// Structured logging через Serilog.
    /// </summary>
    /// <remarks>
    /// <b>Ключова деталь:</b> <c>writeToProviders: true</c>. Вкладка
    /// «Structured logs» в Aspire Dashboard отримує логи по протоколу OTLP,
    /// а не з консолі. Якщо Serilog пише лише у свої sink-и, у Dashboard
    /// їх не буде. Цей прапорець передає записи далі стандартним провайдерам
    /// логування — серед них провайдер OpenTelemetry, який налаштовує
    /// <see cref="ConfigureOpenTelemetry"/>.
    /// </remarks>
    public static TBuilder ConfigureSerilog<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        var serviceName = builder.Environment.ApplicationName;

        builder.Services.AddSerilog((services, cfg) =>
        {
            cfg.ReadFrom.Configuration(builder.Configuration)
               .MinimumLevel.Is(builder.Environment.IsDevelopment()
                   ? LogEventLevel.Debug
                   : LogEventLevel.Information)
               .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
               .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
               .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
               .Enrich.FromLogContext()
               .Enrich.WithProperty("ServiceName", serviceName)
               .Enrich.WithEnvironmentName()
               .Enrich.WithMachineName()
               .Enrich.WithThreadId()
               .WriteTo.Console(new CompactJsonFormatter());
        },
        writeToProviders: true);     // -> OpenTelemetry -> Structured logs у Dashboard

        return builder;
    }

    /// <summary>
    /// Розподілене трасування та метрики.
    /// </summary>
    /// <remarks>
    /// Інструментація SqlClient покриває одразу і Dapper (Лаб. 02), і EF Core
    /// (Лаб. 03) — обидва працюють через <c>Microsoft.Data.SqlClient</c>.
    /// Окреме джерело додано для драйвера MongoDB (Лаб. 04).
    /// </remarks>
    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.IncludeScopes = true;
        });

        // Лаб. 06: серверні gRPC-spans отримують атрибути rpc.system / rpc.service /
        // rpc.method / rpc.grpc.status_code (інструментація ASP.NET Core вміє це,
        // але вмикається окремим прапорцем)
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_DOTNET_EXPERIMENTAL_ASPNETCORE_ENABLE_GRPC_INSTRUMENTATION"] = "true"
        });

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(builder.Environment.ApplicationName))
            .WithMetrics(m => m
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                // Лаб. 06: власні метрики кешу кожного сервісу (cache.hits / cache.misses ...)
                .AddMeter(PlatformMeters.Cache)
                // Лаб. 07: бізнес-метрики сервісів і події resilience (Polly)
                .AddMeter(PlatformMeters.Business)
                .AddMeter(PlatformMeters.Polly)
                // Лаб. 08: публікація / споживання подій, глибина DLQ
                .AddMeter("Platform.Messaging")
                // межі кошиків гістограм тривалості бізнес-операцій (мс)
                .AddView(instrument => instrument.Name.EndsWith(".operation.duration")
                    ? new ExplicitBucketHistogramConfiguration
                    {
                        Boundaries = [1, 5, 10, 25, 50, 100, 250, 500, 1000, 2500, 5000]
                    }
                    : null))
            .WithTracing(t => t
                .AddSource(builder.Environment.ApplicationName)                 // власні spans
                .AddSource("Grpc.Net.Client")                                   // клієнтські gRPC-виклики
                .AddSource("Platform.Messaging")                                // Лаб. 08: publish / process через RabbitMQ
                .AddSource("MongoDB.Driver.Core.Extensions.DiagnosticSources")  // MongoDB (Лаб. 04)
                .AddAspNetCoreInstrumentation(o => o.Filter = ctx =>
                    // health-перевірки не засмічують трасування
                    !ctx.Request.Path.StartsWithSegments("/health")
                    && !ctx.Request.Path.StartsWithSegments("/alive"))
                .AddHttpClientInstrumentation()
                // Текст запиту (db.query.text) драйвер пише сам; значення
                // параметрів у трасування НЕ потрапляють — там персональні дані.
                .AddSqlClientInstrumentation());

        // адресу колектора задає Aspire через OTEL_EXPORTER_OTLP_ENDPOINT
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
            builder.Services.AddOpenTelemetry().UseOtlpExporter();

        return builder;
    }

    public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        // "self" — єдина перевірка liveness: процес відповідає. Жодних
        // зовнішніх залежностей, інакше недоступна БД перезапускала б сервіс.
        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy("process is running"),
                [HealthEndpoints.Live]);

        return builder;
    }

    /// <summary>
    /// Конвеєр: CorrelationId і логування HTTP-запитів.
    /// Викликається одразу після <c>builder.Build()</c>.
    /// </summary>
    public static WebApplication UseServiceDefaults(this WebApplication app)
    {
        app.UseMiddleware<CorrelationIdMiddleware>();

        app.UseSerilogRequestLogging(options =>
            options.EnrichDiagnosticContext = (diagnostic, http) =>
            {
                diagnostic.Set("CorrelationId",
                    http.Request.Headers[ServiceDefaults.CorrelationId.HeaderName].ToString());
                diagnostic.Set("ClientIp",
                    http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            });

        return app;
    }

    /// <summary>
    /// Health-ендпоінти платформи (Лаб. 07): <c>/health/live</c>,
    /// <c>/health/ready</c>, <c>/health/startup</c>, <c>/health</c> і <c>/alive</c>.
    /// </summary>
    /// <remarks>
    /// Власні <c>MapGet("/health")</c> мікросервісів Лаб. 02–04 замінено
    /// зареєстрованими health checks (SQL Server, MongoDB, Redis, gRPC), тому
    /// маршрут <c>/health</c> тепер один — тут. Ендпоінти доступні в усіх
    /// середовищах, бо їх опитують оркестратор і балансувальник.
    /// </remarks>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        app.MapHealthEndpoints();
        return app;
    }
}
