using System.Reflection;
using FluentValidation;
using VideoRental.Catalog.Api.Grpc;
using VideoRental.Catalog.Api.HealthChecks;
using VideoRental.Catalog.Api.Infrastructure;
using VideoRental.Catalog.Bll.Caching;
using VideoRental.Catalog.Bll.Mapping;
using VideoRental.Catalog.Bll.Validators;
using VideoRental.Catalog.Dal;
using VideoRental.Catalog.Dal.Abstractions;
using VideoRental.Platform.ServiceDefaults;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Events;

var builder = WebApplication.CreateBuilder(args);

/* =============================================================================
   1. Конфігурація. Рядок підключення можна перевизначити змінною оточення:
        ConnectionStrings__CatalogDb=Server=...;Database=VideoRentalCatalogDb;...
   ============================================================================= */
var connectionString = builder.Configuration.GetConnectionString("CatalogDb")
    ?? throw new InvalidOperationException("Connection string 'CatalogDb' is missing");

/* =============================================================================
   2. Платформні налаштування (Лаб. 05).

   Один рядок замінює власну конфігурацію логування: ServiceDefaults дає
   Serilog зі структурованими логами, OpenTelemetry (трасування вхідних
   запитів, вихідних HTTP-викликів і звернень до БД), health checks,
   service discovery і стійкі HttpClient-и — однаково в усіх компонентах
   платформи.

   Поза платформою сервіс працює так само: рівні й sink-и логування
   по-старому читаються з appsettings.json.
   ============================================================================= */
builder.AddServiceDefaults();

/* =============================================================================
   3. EF Core: DbContext + Unit of Work.
   ============================================================================= */
builder.Services.AddDbContext<CatalogDbContext>(options =>
{
    options.UseSqlServer(connectionString, sql =>
    {
        sql.MigrationsAssembly(typeof(CatalogDbContext).Assembly.FullName);
        sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(5),
                                 errorNumbersToAdd: null);
    });

    if (builder.Environment.IsDevelopment())
    {
        // показувати значення параметрів у логах SQL — лише в розробці
        options.EnableSensitiveDataLogging();
        options.EnableDetailedErrors();
    }
});

builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();

/* =============================================================================
   4. Бізнес-логіка, мапінг і валідація.
      AutoMapper 15.0+ потребує ключа безкоштовної Community-ліцензії
      (automapper.io); без нього застосунок працює, але пише в лог
      повідомлення про відсутню ліцензію.
   ============================================================================= */
builder.Services.AddAutoMapper(cfg =>
{
    cfg.LicenseKey = builder.Configuration["AutoMapper:LicenseKey"];
    cfg.AddProfile<CatalogProfile>();
});

/* =============================================================================
   4а. Кешування (Лаб. 06).

   L2 — Redis через Aspire-інтеграцію: AddRedisDistributedCache("redis")
   реєструє IDistributedCache, сам бере рядок підключення ConnectionStrings:redis
   (його передає AppHost через WithReference(redis)) і додає повторні
   підключення, health check і трасування Redis. Ім'я "redis" збігається з
   іменем ресурсу в AppHost.

   Поза платформою (рядка підключення немає) Redis не реєструється, і кеш
   працює лише як L1 — сервіс від цього не ламається.

   L1 + декоратори IMovieService / IGenreService / IDirectorService —
   AddCatalogCaching (Catalog.Bll/Caching).
   ============================================================================= */
if (!string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("redis")))
    builder.AddRedisDistributedCache("redis");

builder.Services.AddCatalogCaching(
    enableWarmup: builder.Configuration.GetValue("Caching:WarmupOnStartup", true));

builder.Services.AddHealthChecks()
    .AddCheck<CacheStatisticsHealthCheck>("catalog-cache", tags: ["cache"]);

/* =============================================================================
   4б. gRPC-API (Лаб. 06): AddGrpc + серверний interceptor логування +
       окремий HTTP/2-endpoint (ServiceDefaults).
   ============================================================================= */
builder.AddGrpcDefaults();

// Валідатори реєструються через FluentValidation.DependencyInjectionExtensions
// і викликаються ЯВНО в контролерах: автоматична валідація через
// FluentValidation.AspNetCore застаріла й більше не підтримується.
builder.Services.AddValidatorsFromAssemblyContaining<CreateMovieDtoValidator>();

/* =============================================================================
   5. Web/API: контролери, ProblemDetails, глобальний обробник винятків.
   ============================================================================= */
builder.Services.AddControllers();

builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = ctx =>
    {
        ctx.ProblemDetails.Extensions["traceId"] = ctx.HttpContext.TraceIdentifier;
        ctx.ProblemDetails.Extensions["service"] = "VideoRental.Catalog.Api";
    });

builder.Services.AddExceptionHandler<DomainExceptionHandler>();

/* =============================================================================
   6. OpenAPI / Swagger.
   ============================================================================= */
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "Video Rental Catalog API",
        Version = "v1",
        Description = """
            Мікросервіс «Каталог фільмів» системи управління відеопрокатом.
            Тришарова архітектура на Entity Framework Core (Code-First):
            Fluent API, міграції, ідемпотентний сідінг, Repository / Unit of Work,
            Specification pattern (Ardalis), пагінація та фільтрація на рівні БД.

            Три способи завантаження пов'язаних даних:
              • Eager Loading   — GET /api/movies/{id}            (один SQL-запит)
              • Explicit Loading— GET /api/directors/{id}?includeMovies=true (два запити)
              • LINQ через M:N  — GET /api/genres/{name}/recent-movies

            Помилки — у форматі ProblemDetails (RFC 9457):
            404 — ресурс відсутній, 409 — порушення інваріанту сутності або
            конфлікт унікальності, 400 — валідація (ValidationProblemDetails).
            """
    });

    var xml = Path.Combine(AppContext.BaseDirectory,
        $"{Assembly.GetExecutingAssembly().GetName().Name}.xml");
    if (File.Exists(xml))
        options.IncludeXmlComments(xml, includeControllerXmlComments: true);
});

var app = builder.Build();

/* =============================================================================
   7. Міграції та ідемпотентний сідінг.
      Сідінг сумісний із CI/CD: його можна вимкнути в production
      (Database:SeedOnStartup = false).
   ============================================================================= */
if (app.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    logger.LogInformation("Застосовую міграції EF Core...");
    await db.Database.MigrateAsync();

    if (!app.Environment.IsProduction()
        && app.Configuration.GetValue("Database:SeedOnStartup", true))
    {
        await DbInitializer.SeedAsync(db, logger);
    }
}

/* =============================================================================
   8. Конвеєр обробки запитів.
   ============================================================================= */
app.UseExceptionHandler();
// CorrelationId + логування запитів (ServiceDefaults): наскрізний
// ідентифікатор потрапляє в LogContext, у заголовок відповіді та у вихідні
// HTTP-виклики — так один запит видно в логах усіх сервісів ланцюжка
app.UseServiceDefaults();

app.UseSwagger();
app.UseSwaggerUI(o =>
{
    o.SwaggerEndpoint("/swagger/v1/swagger.json", "Video Rental Catalog API v1");
    o.DocumentTitle = "Video Rental Catalog API";
});

app.MapControllers();

// gRPC-контракт Protos/catalog.proto (Лаб. 06)
app.MapGrpcService<CatalogGrpcService>();

// /alive (живучість) і /health/ready (усі перевірки) від ServiceDefaults.
// Власний /health нижче лишається: він перевіряє саме базу цього сервісу,
// а двічі зареєстрований однаковий маршрут дав би AmbiguousMatchException.
app.MapDefaultEndpoints("/health/ready");

app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

app.MapGet("/health", async (CatalogDbContext db, CancellationToken ct) =>
{
    var canConnect = await db.Database.CanConnectAsync(ct);
    return canConnect
        ? Results.Ok(new { status = "Healthy", service = "VideoRental.Catalog.Api" })
        : Results.Problem("Database is unreachable", statusCode: StatusCodes.Status503ServiceUnavailable);
})
.WithName("Health")
.WithTags("Diagnostics");

try
{
    Log.Information("Starting VideoRental.Catalog.Api");
    app.Run();
}
finally
{
    Log.CloseAndFlush();
}

/// <summary>Потрібен для інтеграційних тестів через <c>WebApplicationFactory</c>.</summary>
public partial class Program { }
