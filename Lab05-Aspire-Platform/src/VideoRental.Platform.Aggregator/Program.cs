using System.Reflection;
using System.Text.Json.Serialization;
using VideoRental.Catalog.Grpc;
using VideoRental.Platform.Aggregator.Caching;
using VideoRental.Platform.Aggregator.Clients;
using VideoRental.Platform.Aggregator.HealthChecks;
using VideoRental.Platform.Aggregator.Metrics;
using VideoRental.Platform.Aggregator.Resilience;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using VideoRental.Rentals.Grpc;
using VideoRental.Reviews.Grpc;
using VideoRental.Platform.Aggregator.Services;
using VideoRental.Platform.ServiceDefaults;

/* =============================================================================
   Aggregator Service (Частина 6) — композиція даних кількох мікросервісів.

   Жодної власної бази: Агрегатор лише опитує сервіси по HTTP і складає з
   їхніх відповідей одну, зручну для клієнта. Тому в нього немає ні
   репозиторіїв, ні міграцій — лише типізовані клієнти й сервіс агрегації.
   ============================================================================= */

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

/* -----------------------------------------------------------------------------
   Typed HttpClients (Частина 6.1).

   "https+http://rentals-api" — це НЕ адреса, а логічне ім'я ресурсу з AppHost:
     • схема https+http = «HTTPS, якщо сервіс його має, інакше HTTP»;
     • реальний хост і порт підставляє service discovery, увімкнений у
       ServiceDefaults через ConfigureHttpClientDefaults;
     • CorrelationId у вихідні запити додає CorrelationIdHandler — теж із
       ServiceDefaults, тому тут про нього згадувати не потрібно;
     • повтори, таймаути й circuit breaker дає AddStandardResilienceHandler.

   Фолбек на localhost у appsettings.json дозволяє запустити Агрегатор
   і без Aspire — для цього читається секція Services.
   ----------------------------------------------------------------------------- */
// Порожнє значення в конфігурації — це теж "не задано": у appsettings.json
// ключі секції Services лежать порожніми, і new Uri("") кинув би виняток
// при створенні клієнта, тобто вже під час обробки запиту.
Uri Address(string key, string logicalName)
{
    var configured = builder.Configuration[$"Services:{key}"];
    return new Uri(string.IsNullOrWhiteSpace(configured) ? logicalName : configured);
}

/* -----------------------------------------------------------------------------
   Лаб. 06: транспорт до мікросервісів — gRPC (за замовчуванням) або HTTP.

   Aggregator:Transport = Grpc | Http. HTTP-клієнти Лаб. 05 лишилися, щоб
   порівняти тривалість агрегації на обох транспортах на одних і тих самих
   даних (див. README, розділ «HTTP vs gRPC»).

   gRPC-клієнти реєструються через AddGrpcClient — ту саму фабрику HttpClient,
   тому налаштування ServiceDefaults (ConfigureHttpClientDefaults) діють і для
   них: service discovery ("http://_grpc.catalog-api" -> іменований endpoint
   "grpc" ресурсу catalog-api), resilience і CorrelationIdHandler, який кладе
   X-Correlation-Id у метадані КОЖНОГО gRPC-виклику. Канал HTTP/2 фабрика
   тримає й перевикористовує сама — паралельні виклики мультиплексуються.
   ----------------------------------------------------------------------------- */
var transport = builder.Configuration["Aggregator:Transport"] ?? "Grpc";

if (transport.Equals("Http", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddHttpClient<IRentalsClient, RentalsClient>(client =>
        client.BaseAddress = Address("Rentals", "https+http://rentals-api"))
        .WithPolicy(ResiliencePolicies.Rentals);       // Лаб. 07: власна політика замість стандартної

    builder.Services.AddHttpClient<ICatalogClient, CatalogClient>(client =>
        client.BaseAddress = Address("Catalog", "https+http://catalog-api"))
        .WithPolicy(ResiliencePolicies.Catalog);

    builder.Services.AddHttpClient<IReviewsClient, ReviewsClient>(client =>
        client.BaseAddress = Address("Reviews", "https+http://reviews-api"))
        .WithPolicy(ResiliencePolicies.Reviews);
}
else
{
    builder.Services.AddGrpcClient<RentalsService.RentalsServiceClient>(o =>
        o.Address = Address("RentalsGrpc", "http://_grpc.rentals-api"))
        .WithGrpcPolicy(ResiliencePolicies.Rentals);   // Лаб. 07: retry за gRPC-статусами

    builder.Services.AddGrpcClient<CatalogService.CatalogServiceClient>(o =>
        o.Address = Address("CatalogGrpc", "http://_grpc.catalog-api"))
        .WithGrpcPolicy(ResiliencePolicies.Catalog);

    builder.Services.AddGrpcClient<ReviewsService.ReviewsServiceClient>(o =>
        o.Address = Address("ReviewsGrpc", "http://_grpc.reviews-api"))
        .WithGrpcPolicy(ResiliencePolicies.Reviews);

    builder.Services.AddScoped<IRentalsClient, GrpcRentalsClient>();
    builder.Services.AddScoped<ICatalogClient, GrpcCatalogClient>();
    builder.Services.AddScoped<IReviewsClient, GrpcReviewsClient>();
}

/* -----------------------------------------------------------------------------
   Лаб. 06: кешування агрегованих відповідей у Redis (TTL 30 с).
   Без Redis (запуск поза AppHost) — пам'ять процесу як IDistributedCache.
   ----------------------------------------------------------------------------- */
var redisConnection = builder.Configuration.GetConnectionString("redis");
if (!string.IsNullOrWhiteSpace(redisConnection))
{
    // Лаб. 07: короткі таймаути Redis — недоступний кеш не повинен тримати
    // запит секундами; власний health check нижче (Degraded) замість
    // вбудованого (Unhealthy)
    builder.AddRedisDistributedCache("redis",
        settings => settings.DisableHealthChecks = true,
        options =>
        {
            options.ConnectTimeout = 2000;
            options.SyncTimeout = 1000;
            options.AsyncTimeout = 1000;
            options.AbortOnConnectFail = false;
        });

    builder.Services.AddHealthChecks().AddRedis(
        redisConnection, name: "redis-cache",
        failureStatus: HealthStatus.Degraded,          // кеш необов'язковий
        tags: ["cache", "redis", "ready"],
        timeout: TimeSpan.FromSeconds(3));
}
else
{
    builder.Services.AddDistributedMemoryCache();
}

builder.Services.AddSingleton<AggregatorCacheMetrics>();
builder.Services.AddSingleton<AggregatorMetrics>();       // Лаб. 07: бізнес-метрики
builder.Services.AddScoped<AggregationService>();
builder.Services.AddScoped<CachedAggregationService>();
builder.Services.AddScoped<IAggregationService>(sp => new MeasuredAggregationService(
    sp.GetRequiredService<CachedAggregationService>(), sp.GetRequiredService<AggregatorMetrics>()));

/* -----------------------------------------------------------------------------
   Лаб. 07: health checks gRPC-залежностей (grpc.health.v1, дедлайн 2 с).
   Каталог і Оренди — Unhealthy (критичні), Відгуки — Degraded.
   ----------------------------------------------------------------------------- */
builder.Services.AddDownstreamHealthChecks(Address);

/* -----------------------------------------------------------------------------
   Web/API. JSON — camelCase (за замовчуванням у ASP.NET Core), null-поля
   не серіалізуються: у частковій відповіді відсутні блоки просто зникають,
   а не засмічують її значеннями null.
   ----------------------------------------------------------------------------- */
builder.Services.AddControllers();

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);

builder.Services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(o =>
    o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);

builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = ctx =>
    {
        ctx.ProblemDetails.Extensions["traceId"] = ctx.HttpContext.TraceIdentifier;
        ctx.ProblemDetails.Extensions["service"] = "VideoRental.Platform.Aggregator";
        ctx.ProblemDetails.Extensions["correlationId"] =
            ctx.HttpContext.Request.Headers[CorrelationId.HeaderName].ToString();
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "Video Rental Platform Aggregator",
        Version = "v1",
        Description = """
            Сервіс-агрегатор платформи «Система управління відеопрокатом».

            Реалізує Aggregator Pattern: паралельно (Task.WhenAll) опитує
            Сервіс оренд (Лаб. 02), Каталог (Лаб. 03) і Сервіс відгуків
            (Лаб. 04) та повертає одну консолідовану відповідь.

            Часткові відмови: недоступність одного сервісу не призводить до
            помилки 500 — відповідь містить зібрані дані, а причина потрапляє
            в масив warnings. Блок meta показує тривалість кожного виклику
            та виграш від паралельності.
            """
    });

    var xml = Path.Combine(AppContext.BaseDirectory,
        $"{Assembly.GetExecutingAssembly().GetName().Name}.xml");
    if (File.Exists(xml))
        options.IncludeXmlComments(xml, includeControllerXmlComments: true);
});

var app = builder.Build();

// CorrelationId + логування запитів (ті самі, що в усіх компонентах платформи)
app.UseServiceDefaults();

app.UseExceptionHandler();
app.UseStatusCodePages();

app.UseSwagger();
app.UseSwaggerUI(o =>
{
    o.SwaggerEndpoint("/swagger/v1/swagger.json", "Video Rental Platform Aggregator v1");
    o.DocumentTitle = "Video Rental Platform Aggregator";
});

app.MapControllers();
app.MapDefaultEndpoints();

app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

app.Run();

/// <summary>Потрібен для інтеграційних тестів через <c>WebApplicationFactory</c>.</summary>
public partial class Program { }
