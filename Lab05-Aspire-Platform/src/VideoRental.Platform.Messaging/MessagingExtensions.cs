using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using VideoRental.Platform.Messaging.Consuming;
using VideoRental.Platform.Messaging.Publishing;

namespace VideoRental.Platform.Messaging;

public static class MessagingExtensions
{
    /// <summary>Ім'я ресурсу RabbitMQ в AppHost (рядок підключення ConnectionStrings:messaging).</summary>
    public const string ConnectionName = "messaging";

    /// <summary>
    /// Підключення до RabbitMQ через Aspire.RabbitMQ.Client: singleton IConnection,
    /// health check "RabbitMQ.Client" (потрапляє в /health/ready з тегом ready) і
    /// телеметрія клієнта. Плюс publisher і метрики обміну подіями.
    /// </summary>
    public static IHostApplicationBuilder AddPlatformMessaging(this IHostApplicationBuilder builder)
    {
        builder.AddRabbitMQClient(ConnectionName,
            configureConnectionFactory: f =>
            {
                f.ClientProvidedName = builder.Environment.ApplicationName;
                f.AutomaticRecoveryEnabled = true;       // перепідключення після рестарту брокера
                f.TopologyRecoveryEnabled = true;        // і відновлення consumer-ів
            });

        // health check Aspire-інтеграції — у readiness: без брокера сервіс не
        // може ні публікувати, ні споживати події
        builder.Services.Configure<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckServiceOptions>(o =>
        {
            foreach (var r in o.Registrations.Where(r => r.Name.Contains("RabbitMQ", StringComparison.OrdinalIgnoreCase)))
            {
                r.Tags.Add("ready");
                r.Tags.Add("messaging");
            }
        });

        builder.Services.AddSingleton<MessagingMetrics>();
        builder.Services.AddSingleton<IEventPublisher, RabbitMqEventPublisher>();
        return builder;
    }

    /// <summary>Споживач черги як hosted service (BackgroundService) з обробниками подій.</summary>
    public static IServiceCollection AddEventConsumer(
        this IServiceCollection services, string queue, IReadOnlyCollection<string> bindingKeys,
        Action<EventConsumerOptions> configure)
    {
        var options = new EventConsumerOptions { Queue = queue, BindingKeys = bindingKeys };
        configure(options);

        foreach (var handler in options.HandlerTypes.Distinct())
            services.AddScoped(handler);

        services.AddSingleton<IHostedService>(sp => new EventConsumer(
            sp.GetRequiredService<IConnection>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            options,
            sp.GetRequiredService<MessagingMetrics>(),
            sp.GetRequiredService<ILogger<EventConsumer>>()));

        return services;
    }
}
