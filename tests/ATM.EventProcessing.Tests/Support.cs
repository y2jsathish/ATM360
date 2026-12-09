using Atm360.Devices;
using Atm360.EventProcessing;
using Atm360.Monitoring;

namespace ATM.EventProcessing.Tests;

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class Harness : IDisposable
{
    public static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public EventProcessingOptions Options { get; } = new();

    public EventProcessingMetrics Metrics { get; } = new();

    public EventAttributeSanitizer Sanitizer { get; }

    public AtmEventFactory Factory { get; }

    public WindowDeduplicator Dedup { get; }

    public EventFilter Filter { get; }

    public CorrelationEngine Correlation { get; }

    public IEventJournal Journal { get; }

    public EventBus Bus { get; }

    public EventPipeline Pipeline { get; }

    public EventQueue Queue { get; }

    public ManualTime Time { get; } = new(T0);

    public EventProcessor Processor { get; }

    public List<AtmEvent> Published { get; } = [];

    public Harness(Action<EventProcessingOptions>? configure = null, Func<EventProcessingOptions, IEventJournal>? journal = null)
    {
        configure?.Invoke(Options);
        Sanitizer = new EventAttributeSanitizer(Options);
        Factory = new AtmEventFactory(Sanitizer);
        Dedup = new WindowDeduplicator(Options, Factory);
        Filter = new EventFilter(Options, Metrics);
        Correlation = CorrelationEngine.CreateDefault(Options, Factory, Metrics);
        Journal = journal?.Invoke(Options) ?? new InMemoryEventJournal(Options.InMemoryJournalCapacity);
        Bus = new EventBus(Metrics, Options, Journal);
        Pipeline = new EventPipeline(Dedup, Filter, Correlation, Journal, Bus, Metrics);
        Queue = new EventQueue(Options);
        Processor = new EventProcessor(Queue, Pipeline, Journal, Factory, Options, Metrics, Time);
        Bus.Subscribe(EventSubscriptionFilter.Any, Published.Add);
    }

    public AtmEvent Ev(
        string type = EventTypes.HardwareError,
        SeverityLevel sev = SeverityLevel.Major,
        double sec = 0,
        string atm = "ATM1",
        string? device = "CDM1",
        EventClass cls = EventClass.System,
        uint? raw = null,
        IEnumerable<KeyValuePair<string, string>>? attrs = null) =>
        Factory.Create(atm, cls, type, sev, T0.AddSeconds(sec), device, DeviceClass.CashDispenser, VendorType.NCR, raw, attributes: attrs);

    public void Dispose() => Journal.Dispose();
}

internal static class Dirs
{
    public static string Temp()
    {
        var d = Path.Combine(Path.GetTempPath(), "atm360-evt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }
}
