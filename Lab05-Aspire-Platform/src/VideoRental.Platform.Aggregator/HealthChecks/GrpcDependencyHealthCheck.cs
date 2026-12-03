using Grpc.Core;
using Grpc.Health.V1;
using Grpc.Net.ClientFactory;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace VideoRental.Platform.Aggregator.HealthChecks;

/* =============================================================================
   Перевірка gRPC-залежностей Aggregator (Лаб. 07, Частина 3.4).

   Кожен мікросервіс публікує стандартний gRPC Health Checking Protocol
   (grpc.health.v1.Health/Check — MapGrpcHealthChecksService). Aggregator
   викликає метод Check через типізований Health.HealthClient:

     • короткий дедлайн 2 с — недоступність має виявлятися швидко;
     • SERVING -> Healthy; інший статус або RpcException -> збій;
     • збій КРИТИЧНОЇ залежності (Каталог, Оренди) -> Unhealthy: без неї
       агрегація не має сенсу, Aggregator треба вивести з балансування;
       НЕКРИТИЧНОЇ (Відгуки) -> Degraded: відповіді будуть частковими, але
       Aggregator працює;
     • перевірка ідемпотентна й без побічних ефектів у сервісі.

   Health-клієнти — окремі іменовані gRPC-клієнти БЕЗ resilience-обробника:
   перевірка стану не повинна повторюватися й ховати збій за ретраями.
   ============================================================================= */

public sealed class GrpcDependencyHealthCheck(
    GrpcClientFactory clients,
    string clientName,
    string service,
    HealthStatus failureStatus,
    ILogger<GrpcDependencyHealthCheck> logger) : IHealthCheck
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var client = clients.CreateClient<Health.HealthClient>(clientName);

        try
        {
            var reply = await client.CheckAsync(new HealthCheckRequest(),
                deadline: DateTime.UtcNow.Add(Deadline), cancellationToken: ct);

            return reply.Status == HealthCheckResponse.Types.ServingStatus.Serving
                ? HealthCheckResult.Healthy($"{service} is serving")
                : new HealthCheckResult(failureStatus, $"{service} status: {reply.Status}");
        }
        catch (RpcException ex)
        {
            logger.LogWarning(ex, "{Service} gRPC health check failed with {GrpcStatus}", service, ex.StatusCode);
            return new HealthCheckResult(failureStatus, $"{service} is unavailable ({ex.StatusCode})", ex);
        }
    }
}

public static class AggregatorHealthChecks
{
    /// <summary>gRPC Health-клієнти й перевірки всіх трьох мікросервісів.</summary>
    public static IServiceCollection AddDownstreamHealthChecks(
        this IServiceCollection services, Func<string, string, Uri> address)
    {
        (string Name, string Key, string Default, HealthStatus Failure)[] deps =
        [
            ("catalog-api", "CatalogGrpc", "http://_grpc.catalog-api", HealthStatus.Unhealthy),
            ("rentals-api", "RentalsGrpc", "http://_grpc.rentals-api", HealthStatus.Unhealthy),
            ("reviews-api", "ReviewsGrpc", "http://_grpc.reviews-api", HealthStatus.Degraded)   // некритичний
        ];

        var checks = services.AddHealthChecks();

        foreach (var dep in deps)
        {
            var clientName = $"{dep.Name}-health";

            services.AddGrpcClient<Health.HealthClient>(clientName, o => o.Address = address(dep.Key, dep.Default))
                .RemoveAllResilienceHandlers();

            checks.Add(new HealthCheckRegistration(
                dep.Name,
                sp => new GrpcDependencyHealthCheck(
                    sp.GetRequiredService<GrpcClientFactory>(), clientName, dep.Name, dep.Failure,
                    sp.GetRequiredService<ILogger<GrpcDependencyHealthCheck>>()),
                dep.Failure,
                ["grpc", "downstream", "ready"],
                TimeSpan.FromSeconds(3)));
        }

        return services;
    }
}
