using System.Diagnostics;
using System.Diagnostics.Metrics;
using VideoRental.Platform.Aggregator.Dtos;
using VideoRental.Platform.Aggregator.Services;

namespace VideoRental.Platform.Aggregator.Metrics;

/* =============================================================================
   Бізнес-метрики Aggregator (Лаб. 07, Частина 2). Meter "Aggregator.Api".

     aggregator.requests            Counter   {request}  теги: aggregation (rental|movie),
                                                         result (full|partial|not_found|failed),
                                                         source (live|cache)
     aggregator.operation.duration  Histogram ms         теги: aggregation, status (success|failure)
     aggregator.partial_responses   Counter   {response} тег: service — хто «випав» з відповіді
     aggregator.in_flight           ObservableGauge {request} — агрегацій, що виконуються зараз

   Кардинальність низька: id оренд і фільмів тегами НЕ є.
   ============================================================================= */

public sealed class AggregatorMetrics
{
    public const string MeterName = "Aggregator.Api";

    private readonly Counter<long> _requests;
    private readonly Counter<long> _partial;
    private readonly Histogram<double> _duration;
    private long _inFlight;

    public AggregatorMetrics(IMeterFactory factory)
    {
        var meter = factory.Create(MeterName);

        _requests = meter.CreateCounter<long>("aggregator.requests", "{request}", "Aggregation requests by result");
        _partial = meter.CreateCounter<long>("aggregator.partial_responses", "{response}",
            "Partial responses by unavailable service");
        _duration = meter.CreateHistogram<double>("aggregator.operation.duration", "ms",
            "Duration of aggregation operations");

        meter.CreateObservableGauge("aggregator.in_flight", () => Interlocked.Read(ref _inFlight),
            "{request}", "Aggregations currently in progress");
    }

    public IDisposable Track() => new InFlight(this);

    public void Completed(string aggregation, string result, bool fromCache, IReadOnlyList<string> warnings)
    {
        _requests.Add(1,
            new KeyValuePair<string, object?>("aggregation", aggregation),
            new KeyValuePair<string, object?>("result", result),
            new KeyValuePair<string, object?>("source", fromCache ? "cache" : "live"));

        foreach (var w in warnings)
            _partial.Add(1, new KeyValuePair<string, object?>("service", w.Split(':', ' ')[0]));
    }

    public void RecordDuration(string aggregation, bool success, double ms) =>
        _duration.Record(ms,
            new KeyValuePair<string, object?>("aggregation", aggregation),
            new KeyValuePair<string, object?>("status", success ? "success" : "failure"));

    private sealed class InFlight : IDisposable
    {
        private readonly AggregatorMetrics _m;
        public InFlight(AggregatorMetrics m) { _m = m; Interlocked.Increment(ref m._inFlight); }
        public void Dispose() => Interlocked.Decrement(ref _m._inFlight);
    }
}

/// <summary>Декоратор, що міряє КОЖНУ агрегацію — і успішну, і невдалу.</summary>
public sealed class MeasuredAggregationService(IAggregationService inner, AggregatorMetrics metrics) : IAggregationService
{
    public Task<FullRentalDto?> GetFullRentalAsync(long rentalId, CancellationToken ct) =>
        MeasureAsync("rental", () => inner.GetFullRentalAsync(rentalId, ct), r => (r.Warnings, r.Meta.FromCache));

    public Task<MovieCardDto?> GetMovieCardAsync(long movieId, CancellationToken ct) =>
        MeasureAsync("movie", () => inner.GetMovieCardAsync(movieId, ct), r => (r.Warnings, r.Meta.FromCache));

    private async Task<T?> MeasureAsync<T>(
        string aggregation, Func<Task<T?>> call, Func<T, (IReadOnlyList<string>, bool)> describe) where T : class
    {
        using var _ = metrics.Track();
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await call();
            metrics.RecordDuration(aggregation, success: true, sw.Elapsed.TotalMilliseconds);

            if (result is null)
            {
                metrics.Completed(aggregation, "not_found", false, []);
            }
            else
            {
                var (warnings, fromCache) = describe(result);
                metrics.Completed(aggregation, warnings.Count == 0 ? "full" : "partial", fromCache, warnings);
            }

            return result;
        }
        catch
        {
            // тривалість записується і для невдалих виконань
            metrics.RecordDuration(aggregation, success: false, sw.Elapsed.TotalMilliseconds);
            metrics.Completed(aggregation, "failed", false, []);
            throw;
        }
    }
}
