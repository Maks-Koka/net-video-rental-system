using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace VideoRental.Platform.ServiceDefaults;

/* =============================================================================
   gRPC-сервер у мікросервісах платформи (Лаб. 06, Частини 1.1 і 4.3).

   ПРОБЛЕМА HTTP/2. gRPC працює лише поверх HTTP/2. Платформа запускається з
   профілем http (без TLS), а без TLS Kestrel не може узгодити протокол через
   ALPN: endpoint Http1AndHttp2 у такому разі фактично обслуговує лише HTTP/1.1.

   РІШЕННЯ — окремий endpoint лише з HTTP/2 (h2c, prior knowledge):
     • AppHost додає кожному сервісу endpoint "grpc" і передає його порт у
       змінній GRPC_PORT (WithHttpEndpoint(name: "grpc", env: "GRPC_PORT"));
     • тут цей порт описується в конфігурації Kestrel з Protocols = Http2;
     • REST-адреси з ASPNETCORE_URLS теж переносяться в Kestrel:Endpoints
       (з Http1AndHttp2), бо явна секція Kestrel:Endpoints замінює
       ASPNETCORE_URLS, а не доповнює її.
   Поза Aspire (GRPC_PORT не задано) сервіс стартує як раніше — лише REST.

   Клієнт (Aggregator) звертається за адресою "http://_grpc.catalog-api":
   service discovery обирає саме іменований endpoint "grpc".
   ============================================================================= */

public static class GrpcServiceDefaults
{
    public const string GrpcPortVariable = "GRPC_PORT";

    /// <summary>
    /// Реєструє gRPC-сервер із серверним interceptor-ом логування і, якщо задано
    /// GRPC_PORT, окремий HTTP/2-endpoint Kestrel.
    /// </summary>
    public static TBuilder AddGrpcDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddGrpc(options =>
        {
            options.Interceptors.Add<GrpcLoggingInterceptor>();
            // деталі винятку клієнту — лише в розробці
            options.EnableDetailedErrors = builder.Environment.IsDevelopment();
            options.MaxReceiveMessageSize = 4 * 1024 * 1024;
        });

        ConfigureGrpcEndpoint(builder.Configuration);

        // Лаб. 07: стандартний gRPC Health Checking Protocol (grpc.health.v1).
        // Стан сервісу "" обчислюється з тих самих health checks ASP.NET Core,
        // що й /health/ready (тег "ready"); ендпоінт публікує Program.cs
        // сервісу через app.MapGrpcHealthChecksService().
        builder.Services.AddGrpcHealthChecks(o =>
        {
            o.Services.Map("", r => r.Tags.Contains(HealthEndpoints.Ready));
        });

        return builder;
    }

    private static void ConfigureGrpcEndpoint(IConfigurationManager configuration)
    {
        var grpcPort = configuration[GrpcPortVariable];
        if (string.IsNullOrWhiteSpace(grpcPort))
            return;

        var endpoints = new Dictionary<string, string?>();

        var urls = (configuration["ASPNETCORE_URLS"] ?? configuration["urls"] ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            // якщо оркестратор уже вніс gRPC-порт у ASPNETCORE_URLS — не дублюємо
            .Where(u => !u.EndsWith($":{grpcPort}", StringComparison.Ordinal)
                        && !u.EndsWith($":{grpcPort}/", StringComparison.Ordinal))
            .ToArray();

        for (var i = 0; i < urls.Length; i++)
        {
            endpoints[$"Kestrel:Endpoints:Rest{i}:Url"] = urls[i];
            // для HTTPS протокол HTTP/2 для gRPC узгоджується автоматично (ALPN)
            endpoints[$"Kestrel:Endpoints:Rest{i}:Protocols"] = "Http1AndHttp2";
        }

        endpoints["Kestrel:Endpoints:Grpc:Url"] = $"http://localhost:{grpcPort}";
        endpoints["Kestrel:Endpoints:Grpc:Protocols"] = "Http2";

        configuration.AddInMemoryCollection(endpoints);
    }
}
