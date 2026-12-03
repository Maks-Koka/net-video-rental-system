namespace VideoRental.Platform.ServiceDefaults;

/// <summary>
/// Імена Meter-ів платформи, які експортує OpenTelemetry (<c>AddMeter</c>).
/// </summary>
/// <remarks>
/// Метрика, Meter якої не додано тут, у Dashboard НЕ з'явиться — навіть якщо
/// клас метрик створено й зареєстровано. Імена збігаються з константами
/// <c>MeterName</c> у класах метрик сервісів.
/// </remarks>
public static class PlatformMeters
{
    /// <summary>Метрики кешу (Лаб. 06): cache.hits, cache.misses, cache.hit_ratio ...</summary>
    public static readonly string[] Cache =
    [
        "Catalog.Cache",
        "Rentals.Cache",
        "Reviews.Cache",
        "Aggregator.Cache"
    ];

    /// <summary>
    /// Бізнес-метрики (Лаб. 07): Meter названо за сервісом — так метрику
    /// однозначно атрибутовано сервісу у фільтрі Dashboard.
    /// </summary>
    public static readonly string[] Business =
    [
        "Rentals.Api",
        "Catalog.Api",
        "Reviews.Api",
        "Aggregator.Api"
    ];

    /// <summary>
    /// Телеметрія resilience (Лаб. 07): resilience.polly.strategy.events (тег
    /// event.name: OnRetry, OnCircuitOpened ...), resilience.polly.strategy.attempt.duration,
    /// resilience.polly.pipeline.duration.
    /// </summary>
    public const string Polly = "Polly";
}
