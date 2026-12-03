using VideoRental.Platform.ServiceDefaults.Metrics;
using VideoRental.Rentals.Bll.Abstractions;

namespace VideoRental.Rentals.Api.Metrics;

/* =============================================================================
   Бізнес-gauge Сервісу оренд (Лаб. 07): rentals.overdue — кількість
   прострочених оренд. Callback ObservableGauge НЕ ходить у БД (його викликає
   експортер метрик): значення раз на 30 с оновлює фоновий сервіс, а gauge
   лише читає останній знімок.
   ============================================================================= */

public sealed class OverdueRentalsGauge : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<OverdueRentalsGauge> _logger;
    private long _overdue;

    public OverdueRentalsGauge(BusinessMetrics metrics, IServiceScopeFactory scopes, ILogger<OverdueRentalsGauge> logger)
    {
        _scopes = scopes;
        _logger = logger;
        metrics.Meter.CreateObservableGauge("rentals.overdue", () => Interlocked.Read(ref _overdue),
            "{rental}", "Rentals that are past their due date");
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var rentals = scope.ServiceProvider.GetRequiredService<IRentalService>();
                Interlocked.Exchange(ref _overdue, (await rentals.GetOverdueAsync(ct)).Count);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to refresh rentals.overdue gauge");
            }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }
}
