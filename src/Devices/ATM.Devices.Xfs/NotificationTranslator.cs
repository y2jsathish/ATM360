using System.Collections.Immutable;
using Atm360.Xfs;
using Atm360.Xfs.Events;

namespace Atm360.Devices.Xfs;

/// <summary>Turns XFS events into vendor-neutral notifications. System event ids are standard across all classes and vendors.</summary>
public static class NotificationTranslator
{
    public static DeviceNotification Translate(XfsEvent e, DeviceDescriptor device, VendorType vendor)
    {
        var (kind, detail) = e switch
        {
            XfsSystemEvent s => (MapSystem(s.EventId), null),
            XfsServiceEvent => (DeviceNotificationKind.ServiceEvent, null),
            XfsUserEvent => (DeviceNotificationKind.UserEvent, null),
            XfsExecuteEvent => (DeviceNotificationKind.ExecuteEvent, null),
            XfsDiagnosticEvent d => (DeviceNotificationKind.LinkDiagnostic, $"{d.Kind}: {d.Detail}"),
            _ => (DeviceNotificationKind.SystemEvent, (string?)null),
        };

        // Class-event payloads (CIM today): keep the decoded fields, or the raw facts of an event nobody could decode. System events keep their existing shape.
        string? eventName = null;
        IReadOnlyDictionary<string, string>? fields = null;
        var decoded = false;
        if (e is not XfsSystemEvent && e.Payload is Atm360.Xfs.Events.Decoding.CanonicalPayload payload)
        {
            decoded = payload.Name != "Unknown";
            eventName = decoded ? payload.Name : null;
            fields = payload.Fields;
            detail ??= Summarise(decoded ? payload.Name : $"Undecoded.{e.ServiceClass}.{e.EventId}", payload.Fields);
        }

        return new DeviceNotification
        {
            DeviceId = device.DeviceId,
            DeviceClass = device.DeviceClass,
            Vendor = vendor,
            Kind = kind,
            RawEventId = e.EventId,
            ObservedUtc = e.ReceivedUtc,
            Sequence = e.Sequence,
            Detail = detail,
            EventName = eventName,
            Fields = fields,
            PayloadDecoded = decoded,
            DeviceTimestampLocal = e.DeviceTimestampLocal,
        };
    }

    /// <summary>A short, bounded text for the event journal. Raw byte prefixes stay in <see cref="DeviceNotification.Fields"/> and are not sent on.</summary>
    internal static string Summarise(string name, IReadOnlyDictionary<string, string> fields)
    {
        var text = new System.Text.StringBuilder(name);
        foreach (var (key, value) in fields.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (key.Contains("Hex", StringComparison.OrdinalIgnoreCase) || key is "eventId" or "hasBuffer")
            {
                continue;
            }

            text.Append(' ').Append(key).Append('=').Append(value);
        }

        return text.Length <= 180 ? text.ToString() : text.ToString(0, 180);
    }

    private static DeviceNotificationKind MapSystem(uint id) => id switch
    {
        XfsSystemEventIds.HardwareError => DeviceNotificationKind.HardwareError,
        XfsSystemEventIds.SoftwareError => DeviceNotificationKind.SoftwareError,
        XfsSystemEventIds.UserError => DeviceNotificationKind.UserError,
        XfsSystemEventIds.VersionError => DeviceNotificationKind.VersionError,
        XfsSystemEventIds.DeviceStatus => DeviceNotificationKind.StatusChanged,
        XfsSystemEventIds.ApplicationDisconnect => DeviceNotificationKind.ApplicationDisconnected,
        XfsSystemEventIds.UndeliverableMessage => DeviceNotificationKind.MessageUndeliverable,
        XfsSystemEventIds.LockRequested => DeviceNotificationKind.LockRequested,
        XfsSystemEventIds.FraudAttempt => DeviceNotificationKind.FraudAttempt,
        _ => DeviceNotificationKind.SystemEvent,
    };
}

/// <summary>Observer pattern: fan-out of one device's translated events to any number of isolated subscribers.</summary>
public sealed class DeviceNotificationSource : IObservable<DeviceNotification>, IDisposable
{
    private readonly DeviceDescriptor _device;
    private readonly VendorType _vendor;
    private readonly List<IDisposable> _upstream = [];
    private ImmutableArray<IObserver<DeviceNotification>> _observers = [];
    private int _disposed;

    public DeviceNotificationSource(DeviceDescriptor device, VendorType vendor, IXfsEventSource events, IEnumerable<ushort> serviceHandles)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(serviceHandles);
        _device = device;
        _vendor = vendor;
        foreach (var handle in serviceHandles.Distinct())
        {
            _upstream.Add(events.Subscribe(new XfsEventFilter { ServiceHandle = handle, IncludeDiagnostics = true }, OnEvent));
        }
    }

    public IDisposable Subscribe(IObserver<DeviceNotification> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ImmutableInterlocked.Update(ref _observers, static (arr, o) => arr.Add(o), observer);
        return new Subscription(this, observer);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var u in _upstream)
        {
            u.Dispose();
        }

        foreach (var o in ImmutableInterlocked.InterlockedExchange(ref _observers, ImmutableArray<IObserver<DeviceNotification>>.Empty))
        {
            TryComplete(o);
        }
    }

    private void OnEvent(XfsEvent e)
    {
        var notification = NotificationTranslator.Translate(e, _device, _vendor);
        foreach (var observer in _observers)
        {
            try
            {
                observer.OnNext(notification);
            }
            catch (Exception)
            {
                // A faulty subscriber must not affect the others or the dispatcher thread (Observer isolation rule).
            }
        }
    }

    private static void TryComplete(IObserver<DeviceNotification> observer)
    {
        try
        {
            observer.OnCompleted();
        }
        catch (Exception)
        {
            // Same isolation rule.
        }
    }

    private sealed class Subscription(DeviceNotificationSource owner, IObserver<DeviceNotification> observer) : IDisposable
    {
        public void Dispose() => ImmutableInterlocked.Update(ref owner._observers, static (arr, o) => arr.Remove(o), observer);
    }
}
