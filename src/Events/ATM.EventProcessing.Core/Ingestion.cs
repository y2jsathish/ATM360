using Atm360.Devices;
using Atm360.Monitoring;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static Atm360.EventProcessing.Kv;

namespace Atm360.EventProcessing;

/// <summary>Where events enter the pipeline. Never blocks and never throws; returns false when the event was not accepted.</summary>
public interface IEventSubmitter
{
    bool Submit(AtmEvent e);
}

/// <summary>Builds events with the identity, clock and sanitising rules in one place.</summary>
public sealed class AtmEventFactory(EventAttributeSanitizer sanitizer)
{
    public AtmEvent Create(
        string atmId,
        EventClass eventClass,
        string eventType,
        SeverityLevel severity,
        DateTimeOffset occurredUtc,
        string? deviceId = null,
        DeviceClass? deviceClass = null,
        VendorType vendor = VendorType.Unknown,
        uint? rawEventId = null,
        DeviceState? deviceState = null,
        DateTime? deviceTimeLocal = null,
        IEnumerable<KeyValuePair<string, string>>? attributes = null,
        string? correlationKey = null) => new()
        {
            EventId = Guid.CreateVersion7(),
            AtmId = atmId,
            DeviceId = deviceId,
            DeviceClass = deviceClass,
            Vendor = vendor,
            EventClass = eventClass,
            EventType = eventType.Length > 64 ? eventType[..64] : eventType,
            Severity = severity,
            OccurredUtc = occurredUtc,
            RawEventId = rawEventId,
            DeviceState = deviceState,
            DeviceTimeLocal = deviceTimeLocal,
            Attributes = sanitizer.Sanitize(attributes),
            CorrelationKey = correlationKey is { Length: > 64 } ? correlationKey[..64] : correlationKey,
        };
}

public readonly record struct Classification(EventClass EventClass, string EventType, SeverityLevel Severity);

/// <summary>
/// Maps a vendor-neutral device notification to class, type and severity. The default table follows Phase 5 and the XFS meaning of each
/// system event. Service, User and Execute event ids are class specific and unverified here, so they are classified by kind only and a
/// site can refine individual ids through <see cref="EventProcessingOptions.Catalog"/> after checking them against the lab headers.
/// </summary>
public sealed class EventClassifier(EventProcessingOptions options)
{
    public Classification Classify(DeviceNotification n)
    {
        var (cls, type, sev) = n.Kind switch
        {
            DeviceNotificationKind.StatusChanged => (EventClass.System, EventTypes.DeviceStatusChanged, SeverityLevel.Info),
            DeviceNotificationKind.HardwareError => (EventClass.System, EventTypes.HardwareError, SeverityLevel.Major),
            DeviceNotificationKind.SoftwareError => (EventClass.System, EventTypes.SoftwareError, SeverityLevel.Major),
            DeviceNotificationKind.UserError => (EventClass.System, EventTypes.UserError, SeverityLevel.Warning),
            DeviceNotificationKind.VersionError => (EventClass.System, EventTypes.VersionError, SeverityLevel.Minor),
            DeviceNotificationKind.FraudAttempt => (EventClass.System, EventTypes.FraudAttempt, SeverityLevel.Critical),
            DeviceNotificationKind.LockRequested => (EventClass.System, EventTypes.LockRequested, SeverityLevel.Info),
            DeviceNotificationKind.ApplicationDisconnected => (EventClass.System, EventTypes.ApplicationDisconnected, SeverityLevel.Major),
            DeviceNotificationKind.MessageUndeliverable => (EventClass.System, EventTypes.MessageUndeliverable, SeverityLevel.Minor),
            DeviceNotificationKind.SystemEvent => (EventClass.System, EventTypes.SystemEvent, SeverityLevel.Warning),
            DeviceNotificationKind.ServiceEvent => (EventClass.Service, EventTypes.ServiceEvent, SeverityLevel.Info),
            DeviceNotificationKind.UserEvent => (EventClass.User, EventTypes.UserEvent, SeverityLevel.Info),
            DeviceNotificationKind.ExecuteEvent => (EventClass.Execute, EventTypes.ExecuteEvent, SeverityLevel.Info),
            DeviceNotificationKind.LinkDiagnostic => (EventClass.Agent, EventTypes.LinkDiagnostic, SeverityLevel.Major),
            _ => (EventClass.Unknown, EventTypes.SystemEvent, SeverityLevel.Warning),
        };

        foreach (var entry in options.Catalog)
        {
            if (entry.EventClass == cls && entry.RawEventId == n.RawEventId && (entry.DeviceClass is null || entry.DeviceClass == n.DeviceClass))
            {
                return new Classification(cls, entry.EventType, entry.Severity ?? sev);
            }
        }

        return new Classification(cls, type, sev);
    }
}

/// <summary>
/// The bridge from Phase 4 and 5 notifications into the pipeline. It runs on the XFS dispatcher's thread, so it only classifies, sanitises,
/// and enqueues; everything else happens on the processor's thread. It must never throw back into the device layer.
/// </summary>
public sealed class EventIngestor(EventClassifier classifier, AtmEventFactory factory, IEventSubmitter submitter, EventProcessingMetrics metrics, ILogger<EventIngestor>? logger = null)
    : IDeviceNotificationSink
{
    public void OnNotification(DeviceDescriptor device, DeviceNotification notification)
    {
        try
        {
            var c = classifier.Classify(notification);
            var attrs = new List<KeyValuePair<string, string>>(2)
            {
                P("raw_event_id", notification.RawEventId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            };
            if (!string.IsNullOrEmpty(notification.Detail))
            {
                attrs.Add(P("detail", notification.Detail));
            }

            var e = factory.Create(
                device.AtmId ?? device.DeviceId,
                c.EventClass,
                c.EventType,
                c.Severity,
                notification.ObservedUtc,
                device.DeviceId,
                notification.DeviceClass,
                notification.Vendor,
                notification.RawEventId,
                deviceTimeLocal: notification.DeviceTimestampLocal,
                attributes: attrs);
            metrics.Received();
            submitter.Submit(e);
        }
        catch (Exception ex)
        {
            metrics.IngestFailed();
            logger?.LogError(ex, "Could not ingest a notification for device {DeviceId}.", device.DeviceId);
        }
    }
}

/// <summary>
/// Turns the monitoring engine's conclusions (conditions, link, health band, ATM state) into Agent events so the journal tells the whole
/// story in one ordered stream: what the device said, and what ATM360 concluded from it.
/// </summary>
public sealed class MonitoringEventSource(
    IDeviceStateReader devices,
    IAtmStateReader atms,
    AtmEventFactory factory,
    IEventSubmitter submitter,
    EventProcessingMetrics metrics,
    ILogger<MonitoringEventSource>? logger = null) : IHostedService, IDisposable
{
    private readonly List<IDisposable> _subscriptions = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Attach();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Attach()
    {
        if (_subscriptions.Count > 0)
        {
            return;
        }

        _subscriptions.Add(devices.Changes.Subscribe(new Obs<DeviceStateChange>(OnDeviceChange)));
        _subscriptions.Add(atms.Changes.Subscribe(new Obs<AtmStateChange>(OnAtmChange)));
    }

    public void Dispose()
    {
        foreach (var s in _subscriptions)
        {
            s.Dispose();
        }

        _subscriptions.Clear();
    }

    internal void OnDeviceChange(DeviceStateChange change)
    {
        try
        {
            foreach (var e in Map(change))
            {
                metrics.Received();
                submitter.Submit(e);
            }
        }
        catch (Exception ex)
        {
            metrics.IngestFailed();
            logger?.LogError(ex, "Could not map a device state change.");
        }
    }

    internal void OnAtmChange(AtmStateChange change)
    {
        try
        {
            if (change.Previous is not null && change.Previous.State == change.Current.State)
            {
                return;
            }

            var cur = change.Current;
            var severity = cur.State switch
            {
                OperationalState.OutOfService => SeverityLevel.Critical,
                OperationalState.Degraded => SeverityLevel.Warning,
                _ => SeverityLevel.Info,
            };
            var attrs = new List<KeyValuePair<string, string>>
            {
                P("previous", change.Previous?.State.ToString() ?? "None"),
                P("current", cur.State.ToString()),
                P("stale", cur.IsStale ? "true" : "false"),
            };
            if (cur.Reasons.Count > 0)
            {
                attrs.Add(P("reason", cur.Reasons[0].Code.ToString()));
                attrs.Add(P("detail", cur.Reasons[0].Detail));
            }

            metrics.Received();
            submitter.Submit(factory.Create(cur.AtmId, EventClass.Agent, EventTypes.AtmStateChanged, severity, cur.ComputedUtc, attributes: attrs));
        }
        catch (Exception ex)
        {
            metrics.IngestFailed();
            logger?.LogError(ex, "Could not map an ATM state change.");
        }
    }

    internal IEnumerable<AtmEvent> Map(DeviceStateChange change)
    {
        var cur = change.Current;
        var vendor = cur.Status?.Vendor ?? cur.Descriptor.Vendor ?? VendorType.Unknown;
        var state = cur.Status?.State;

        AtmEvent Make(string type, SeverityLevel sev, params KeyValuePair<string, string>[] attrs) =>
            factory.Create(cur.AtmId, EventClass.Agent, type, sev, change.AtUtc, cur.DeviceId, cur.DeviceClass, vendor, deviceState: state, attributes: attrs);

        if (change.Kinds.HasFlag(DeviceChangeKinds.Conditions))
        {
            foreach (var c in change.Raised)
            {
                var finding = cur.Findings.FirstOrDefault(f => f.Condition == c);
                yield return Make(
                    EventTypes.ConditionRaised,
                    finding?.Severity ?? SeverityLevel.Warning,
                    P("condition", c.ToString()),
                    P("detail", finding?.Detail ?? string.Empty));
            }

            foreach (var c in change.Cleared)
            {
                yield return Make(EventTypes.ConditionCleared, SeverityLevel.Info, P("condition", c.ToString()));
            }
        }

        // The device's own state (first reading, offline, back online, ...). Conditions alone say nothing about a healthy device, and the server fills
        // its per-device status only from events that carry a device and a state, so without this an idle ATM shows no device status at all.
        if (change.Kinds.HasFlag(DeviceChangeKinds.State) && state is { } deviceState)
        {
            yield return Make(
                EventTypes.DeviceStatusChanged,
                deviceState is DeviceState.Offline or DeviceState.PoweredOff or DeviceState.NoDevice or DeviceState.HardwareError ? SeverityLevel.Warning : SeverityLevel.Info,
                P("previous", change.Previous?.Status?.State.ToString() ?? "None"),
                P("current", deviceState.ToString()));
        }

        if (change.Kinds.HasFlag(DeviceChangeKinds.CashUnits))
        {
            foreach (var c in DeviceStateCache.CashUnitChanges(change.Previous, cur))
            {
                var u = c.Current ?? c.Previous!;
                var attrs = new List<KeyValuePair<string, string>>
                {
                    P("kind", c.Kind.ToString()),
                    P("cash_unit_id", c.CashUnitId),
                    P("service_class", u.ServiceClass),
                    P("logical_service", u.LogicalServiceName),
                    P("cause", c.InferredCause),
                    P("data_quality", u.DataQuality.ToString()),
                };
                if (u.Currency is not null)
                {
                    attrs.Add(P("currency", u.Currency));
                }

                if (u.Denomination is { } den)
                {
                    attrs.Add(P("denomination", den.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }

                if (u.LogicalNumber is { } logical)
                {
                    attrs.Add(P("logical_number", logical.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }

                if (u.PhysicalUnitId is not null)
                {
                    attrs.Add(P("physical_unit_id", u.PhysicalUnitId));
                }

                if (c.Counter?.NoteId is { } noteId)
                {
                    attrs.Add(P("note_id", noteId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }

                if (c.Previous?.NoteCount is { } before)
                {
                    attrs.Add(P("previous_count", before.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }

                if (c.Current?.NoteCount is { } after)
                {
                    attrs.Add(P("current_count", after.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }

                if (c.ObservedDelta is { } delta)
                {
                    attrs.Add(P("observed_delta", delta.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }

                yield return Make(EventTypes.CashUnitChanged, SeverityLevel.Info, [.. attrs]);
            }
        }

        if (change.Kinds.HasFlag(DeviceChangeKinds.Link) && change.Previous is not null)
        {
            var sev = cur.Link switch
            {
                DeviceLinkState.Unreachable or DeviceLinkState.Misconfigured => SeverityLevel.Major,
                DeviceLinkState.Recovering => SeverityLevel.Warning,
                _ => SeverityLevel.Info,
            };
            yield return Make(EventTypes.LinkChanged, sev, P("previous", change.Previous.Link.ToString()), P("current", cur.Link.ToString()), P("link", cur.Link.ToString()));
        }

        if (change.Kinds.HasFlag(DeviceChangeKinds.HealthBand) && change.Previous is not null)
        {
            var sev = cur.HealthState switch
            {
                HealthState.Critical => SeverityLevel.Major,
                HealthState.Degraded => SeverityLevel.Warning,
                _ => SeverityLevel.Info,
            };
            yield return Make(
                EventTypes.HealthBandChanged,
                sev,
                P("previous", change.Previous.HealthState.ToString()),
                P("current", cur.HealthState.ToString()),
                P("health", cur.Health?.ToString() ?? "unknown"));
        }
    }

    private sealed class Obs<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(T value) => onNext(value);
    }
}

internal static class Kv
{
    public static KeyValuePair<string, string> P(string k, string v) => new(k, v);
}
