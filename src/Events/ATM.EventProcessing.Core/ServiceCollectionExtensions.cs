using Atm360.Devices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atm360.EventProcessing;

public static class EventProcessingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the event engine. Needs <c>AddAtm360Monitoring</c> (the ingestor is registered as an <see cref="IDeviceNotificationSink"/>, which
    /// the monitoring service picks up, and the monitoring source reads the state cache). Call it before <c>AddAtm360Monitoring</c> so the engine
    /// starts first and sees the initial device registrations. The journal is in memory unless
    /// <see cref="EventProcessingOptions.JournalDirectory"/> is set, in which case it is the durable file journal.
    /// </summary>
    public static IServiceCollection AddAtm360EventProcessing(this IServiceCollection services, Action<EventProcessingOptions>? configure = null)
    {
        var options = new EventProcessingOptions();
        configure?.Invoke(options);

        services.TryAddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<EventProcessingMetrics>();
        services.TryAddSingleton<EventAttributeSanitizer>();
        services.TryAddSingleton<AtmEventFactory>();
        services.TryAddSingleton<EventClassifier>();
        services.TryAddSingleton<EventQueue>();
        services.TryAddSingleton<IEventSubmitter>(sp => sp.GetRequiredService<EventQueue>());
        services.TryAddSingleton<WindowDeduplicator>();
        services.TryAddSingleton<EventFilter>();
        services.TryAddSingleton(sp => CorrelationEngine.CreateDefault(
            sp.GetRequiredService<EventProcessingOptions>(), sp.GetRequiredService<AtmEventFactory>(), sp.GetRequiredService<EventProcessingMetrics>()));
        services.TryAddSingleton<IEventJournal>(sp => options.JournalDirectory is null
            ? new InMemoryEventJournal(options.InMemoryJournalCapacity)
            : new FileEventJournal(options, sp.GetRequiredService<TimeProvider>(), sp.GetService<ILogger<FileEventJournal>>()));
        services.TryAddSingleton<EventBus>();
        services.TryAddSingleton<IEventBus>(sp => sp.GetRequiredService<EventBus>());
        services.TryAddSingleton<IEventReplayService, EventReplayService>();
        services.TryAddSingleton<EventPipeline>();
        services.TryAddSingleton<EventIngestor>();
        services.AddSingleton<IDeviceNotificationSink>(sp => sp.GetRequiredService<EventIngestor>());
        services.TryAddSingleton<EventProcessor>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<EventProcessor>());
        services.AddSingleton<IHostedService, MonitoringEventSource>();
        return services;
    }
}
