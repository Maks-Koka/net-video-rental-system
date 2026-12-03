using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace VideoRental.Platform.ServiceDefaults.Metrics;

/* =============================================================================
   Бізнес-метрики REST-операцій мікросервісу (Лаб. 07, Частина 2).

   Кожен сервіс має ВЛАСНИЙ Meter ("Rentals.Api", "Catalog.Api", "Reviews.Api"),
   а цей клас дає однаковий набір інструментів:

     <prefix>.operation.duration  Histogram ms  теги: operation (Controller.Action),
                                                 status (success|failure)
     <prefix>.operations          Counter       теги: operation, status_code
     <prefix>.entities.created    Counter       тег: entity — успішні POST з 201 Created
     <prefix>.in_flight           ObservableGauge — операцій, що виконуються зараз

   Тривалість записується і для невдалих виконань (виняток або код >= 400).
   Кардинальність низька: id сутностей тегами не є, operation — скінченний
   набір дій контролерів.
   ============================================================================= */

public sealed class BusinessMetrics
{
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _operations;
    private readonly Counter<long> _created;
    private long _inFlight;

    public Meter Meter { get; }

    public BusinessMetrics(IMeterFactory factory, string meterName, string prefix)
    {
        Meter = factory.Create(meterName);

        _duration = Meter.CreateHistogram<double>($"{prefix}.operation.duration", "ms",
            "Duration of business operations");
        _operations = Meter.CreateCounter<long>($"{prefix}.operations", "{operation}",
            "Business operations by result");
        _created = Meter.CreateCounter<long>($"{prefix}.entities.created", "{entity}",
            "Entities created");
        Meter.CreateObservableGauge($"{prefix}.in_flight", () => Interlocked.Read(ref _inFlight),
            "{operation}", "Operations currently in progress");
    }

    internal void Started() => Interlocked.Increment(ref _inFlight);

    internal void Finished(string operation, string entity, string method, int statusCode, double ms)
    {
        Interlocked.Decrement(ref _inFlight);
        var success = statusCode < 400;

        _duration.Record(ms,
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("status", success ? "success" : "failure"));
        _operations.Add(1,
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("status_code", statusCode));

        if (method == HttpMethods.Post && statusCode == StatusCodes.Status201Created)
            _created.Add(1, new KeyValuePair<string, object?>("entity", entity));
    }
}

/// <summary>Глобальний MVC-фільтр: міряє кожну дію контролера.</summary>
internal sealed class BusinessMetricsFilter(BusinessMetrics metrics) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        var entity = action?.ControllerName ?? "unknown";
        var operation = action is null ? "unknown" : $"{action.ControllerName}.{action.ActionName}";

        metrics.Started();
        var sw = Stopwatch.StartNew();
        var status = StatusCodes.Status500InternalServerError;
        try
        {
            var executed = await next();
            status = executed.Exception is not null && !executed.ExceptionHandled
                ? StatusCodes.Status500InternalServerError
                : executed.Result switch
                {
                    IStatusCodeActionResult { StatusCode: { } code } => code,
                    _ => context.HttpContext.Response.StatusCode
                };
        }
        finally
        {
            metrics.Finished(operation, entity, context.HttpContext.Request.Method, status,
                sw.Elapsed.TotalMilliseconds);
        }
    }
}

public static class BusinessMetricsExtensions
{
    /// <summary>Реєструє бізнес-метрики сервісу (Singleton через IMeterFactory) і фільтр.</summary>
    public static IServiceCollection AddBusinessMetrics(this IServiceCollection services, string meterName, string prefix)
    {
        services.AddSingleton(sp => new BusinessMetrics(sp.GetRequiredService<IMeterFactory>(), meterName, prefix));
        services.AddScoped<BusinessMetricsFilter>();
        services.Configure<MvcOptions>(o => o.Filters.AddService<BusinessMetricsFilter>());
        return services;
    }
}
