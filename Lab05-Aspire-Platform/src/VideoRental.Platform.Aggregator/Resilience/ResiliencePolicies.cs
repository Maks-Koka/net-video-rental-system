using Grpc.Core;
using Grpc.Net.Client.Configuration;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace VideoRental.Platform.Aggregator.Resilience;

/* =============================================================================
   Політики стійкості клієнтів Aggregator (Лаб. 07, Частини 1.2–1.6).

   Стандартний обробник з ServiceDefaults діє для всіх HttpClient-ів. Тут для
   КОЖНОГО клієнта Aggregator він замінюється власним — спершу
   RemoveAllResilienceHandlers(), потім AddStandardResilienceHandler(...), щоб
   обробники не нашаровувались.

   Чому значення різні — критичність сервісу для агрегації:

   | Клієнт       | Роль у відповіді              | Retry          | Таймаут спроби / загальний | Circuit breaker                    |
   |--------------|-------------------------------|----------------|-----------------------------|------------------------------------|
   | catalog-api  | КРИТИЧНИЙ: без фільмів картка | 5, від 100 мс  | 3 с / 20 с                  | 30 % збоїв, ≥10 запитів, 30 с, 15 с|
   |              | оренди/фільму не має сенсу    | експоненц.+jitter|                           | — чутливий: швидко дає відновитися |
   | rentals-api  | КРИТИЧНИЙ: корінь агрегації   | 3, від 100 мс  | 3 с / 15 с                  | 50 %, ≥10, 30 с, 15 с              |
   |              | оренди (без неї — 404)        |                |                             |                                    |
   | reviews-api  | НЕКРИТИЧНИЙ: без відгуків     | 1, 100 мс      | 2 с / 5 с                   | 70 %, ≥10, 20 с, 10 с              |
   |              | відповідь просто часткова     |                |                             | — толерантний, швидко здається     |

   • MinimumThroughput = 10 замість 100: на навчальному стенді мало трафіку,
     зі 100 запитів у вікні запобіжник не спрацював би ніколи.
   • SamplingDuration ≥ 2 × AttemptTimeout — вимога валідації опцій.
   • TotalRequestTimeout ≥ AttemptTimeout × (повтори + 1) + затримки — інакше
     повтори не встигнуть виконатися.
   • Повтори лише для ідемпотентних операцій: DisableForUnsafeHttpMethods().
     Aggregator лише ЧИТАЄ, але правило закладено на майбутнє.

   gRPC. Помилки gRPC (Unavailable, DeadlineExceeded) приходять як статус у
   ТРЕЙЛЕРАХ відповіді з HTTP 200, тому HTTP-обробник їх не бачить і не
   повторює. Для них — вбудована retry-політика gRPC-каналу (ServiceConfig).
   HTTP-рівень для gRPC-клієнтів лишає таймаути й circuit breaker (мережеві
   збої), а HTTP-повтори вимикає (gRPC-виклики — це POST): інакше повтор на
   двох рівнях перемножив би кількість спроб.
   ============================================================================= */

public sealed record ClientPolicy(
    string Service,
    bool Critical,
    int MaxRetryAttempts,
    TimeSpan RetryDelay,
    TimeSpan AttemptTimeout,
    TimeSpan TotalTimeout,
    double FailureRatio,
    int MinimumThroughput,
    TimeSpan SamplingDuration,
    TimeSpan BreakDuration);

public static class ResiliencePolicies
{
    public static readonly ClientPolicy Catalog = new(
        "catalog-api", Critical: true,
        MaxRetryAttempts: 5, RetryDelay: TimeSpan.FromMilliseconds(100),
        AttemptTimeout: TimeSpan.FromSeconds(3), TotalTimeout: TimeSpan.FromSeconds(20),
        FailureRatio: 0.3, MinimumThroughput: 10,
        SamplingDuration: TimeSpan.FromSeconds(30), BreakDuration: TimeSpan.FromSeconds(15));

    public static readonly ClientPolicy Rentals = new(
        "rentals-api", Critical: true,
        MaxRetryAttempts: 3, RetryDelay: TimeSpan.FromMilliseconds(100),
        AttemptTimeout: TimeSpan.FromSeconds(3), TotalTimeout: TimeSpan.FromSeconds(15),
        FailureRatio: 0.5, MinimumThroughput: 10,
        SamplingDuration: TimeSpan.FromSeconds(30), BreakDuration: TimeSpan.FromSeconds(15));

    public static readonly ClientPolicy Reviews = new(
        "reviews-api", Critical: false,
        MaxRetryAttempts: 1, RetryDelay: TimeSpan.FromMilliseconds(100),
        AttemptTimeout: TimeSpan.FromSeconds(2), TotalTimeout: TimeSpan.FromSeconds(5),
        FailureRatio: 0.7, MinimumThroughput: 10,
        SamplingDuration: TimeSpan.FromSeconds(20), BreakDuration: TimeSpan.FromSeconds(10));

    /// <summary>Власна політика для типізованого HttpClient (замість стандартної).</summary>
    public static IHttpClientBuilder WithPolicy(this IHttpClientBuilder builder, ClientPolicy policy) =>
        builder.WithStandardPolicy(policy, disableRetries: false);

    /// <summary>
    /// Політика для gRPC-клієнта: retry за gRPC-статусами в ServiceConfig каналу,
    /// на HTTP-рівні — лише таймаути й circuit breaker.
    /// </summary>
    public static IHttpClientBuilder WithGrpcPolicy(this IHttpClientBuilder builder, ClientPolicy policy)
    {
        builder.WithStandardPolicy(policy, disableRetries: true);

        return builder.ConfigureChannel(channel => channel.ServiceConfig = new ServiceConfig
        {
            MethodConfigs =
            {
                new MethodConfig
                {
                    Names = { MethodName.Default },          // усі методи сервісу
                    RetryPolicy = new RetryPolicy
                    {
                        // MaxAttempts включає першу спробу: 5 повторів = 6, але
                        // gRPC обмежує значення п'ятьма — тому min(…, 5)
                        MaxAttempts = Math.Min(policy.MaxRetryAttempts + 1, 5),
                        InitialBackoff = policy.RetryDelay * 2,
                        MaxBackoff = TimeSpan.FromSeconds(2),
                        BackoffMultiplier = 2,
                        // повторюємо лише ТИМЧАСОВІ збої. DeadlineExceeded не
                        // повторюється: дедлайн виклику вже вичерпано
                        RetryableStatusCodes = { StatusCode.Unavailable, StatusCode.ResourceExhausted }
                    }
                }
            }
        });
    }

    private static IHttpClientBuilder WithStandardPolicy(
        this IHttpClientBuilder builder, ClientPolicy policy, bool disableRetries)
    {
        builder.RemoveAllResilienceHandlers();               // без нашарування обробників

        builder.AddStandardResilienceHandler().Configure((o, sp) =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>()
                .CreateLogger($"VideoRental.Platform.Aggregator.Resilience.{policy.Service}");

            // --- retry ---
            o.Retry.MaxRetryAttempts = disableRetries ? 1 : policy.MaxRetryAttempts;
            o.Retry.Delay = policy.RetryDelay;
            o.Retry.BackoffType = DelayBackoffType.Exponential;
            o.Retry.UseJitter = true;
            o.Retry.DisableForUnsafeHttpMethods();           // gRPC = POST -> без HTTP-повторів
            o.Retry.OnRetry = args =>
            {
                logger.LogWarning(
                    "Retry {Attempt} to {Service} after {Delay} ms: {Reason}",
                    args.AttemptNumber + 1, policy.Service, args.RetryDelay.TotalMilliseconds,
                    args.Outcome.Exception?.Message ?? $"HTTP {(int?)args.Outcome.Result?.StatusCode}");
                return ValueTask.CompletedTask;
            };

            // --- таймаути ---
            o.AttemptTimeout.Timeout = policy.AttemptTimeout;
            o.TotalRequestTimeout.Timeout = policy.TotalTimeout;

            // --- circuit breaker ---
            o.CircuitBreaker.FailureRatio = policy.FailureRatio;
            o.CircuitBreaker.MinimumThroughput = policy.MinimumThroughput;
            o.CircuitBreaker.SamplingDuration = policy.SamplingDuration;
            o.CircuitBreaker.BreakDuration = policy.BreakDuration;

            o.CircuitBreaker.OnOpened = args =>
            {
                logger.LogError(
                    "Circuit to {Service} OPENED for {BreakDuration} s ({Critical}): calls are rejected without waiting",
                    policy.Service, args.BreakDuration.TotalSeconds, policy.Critical ? "critical" : "non-critical");
                return ValueTask.CompletedTask;
            };
            o.CircuitBreaker.OnHalfOpened = _ =>
            {
                logger.LogWarning("Circuit to {Service} HALF-OPEN: probing with a trial request", policy.Service);
                return ValueTask.CompletedTask;
            };
            o.CircuitBreaker.OnClosed = _ =>
            {
                logger.LogInformation("Circuit to {Service} CLOSED: service recovered", policy.Service);
                return ValueTask.CompletedTask;
            };
        });

        return builder;
    }
}
