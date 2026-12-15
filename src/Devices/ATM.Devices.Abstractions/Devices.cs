namespace Atm360.Devices;

/// <summary>Everything needed to find and name one device. Plain data; comes from configuration or the ATM inventory.</summary>
public sealed record DeviceDescriptor
{
    /// <summary>Stable id used in events and alerts (not the XFS service handle, which changes per session).</summary>
    public required string DeviceId { get; init; }

    /// <summary>The ATM this device belongs to (Phase 3 ATM natural key). Used to group devices into an ATM-level state; defaults to the device id when absent.</summary>
    public string? AtmId { get; init; }

    public required DeviceClass DeviceClass { get; init; }

    /// <summary>The XFS logical service name configured on the ATM (for example the CDM logical name).</summary>
    public required string LogicalName { get; init; }

    /// <summary>Recyclers only: the logical name of the cash-in (CIM) service, when the ATM exposes one.</summary>
    public string? CashInLogicalName { get; init; }

    /// <summary>Explicit vendor. When null the factory detects it from the service provider version text, falling back to GenericXfs.</summary>
    public VendorType? Vendor { get; init; }
}

public enum DeviceNotificationKind
{
    StatusChanged = 1,
    HardwareError,
    SoftwareError,
    UserError,
    VersionError,
    FraudAttempt,
    LockRequested,
    ApplicationDisconnected,
    MessageUndeliverable,
    ServiceEvent,
    UserEvent,
    ExecuteEvent,
    /// <summary>A system event id this version does not know. Still critical: unknown system events are never discarded.</summary>
    SystemEvent,
    /// <summary>The framework lost trust in the device link (hung call, dropped events). Not hardware, but monitoring must treat it as a loss of visibility.</summary>
    LinkDiagnostic,
}

/// <summary>A device event in vendor-neutral form. The raw XFS ids are kept so Phase 6 can refine per device class without re-reading the wire.</summary>
public sealed record DeviceNotification
{
    public required string DeviceId { get; init; }

    public required DeviceClass DeviceClass { get; init; }

    public required VendorType Vendor { get; init; }

    public required DeviceNotificationKind Kind { get; init; }

    public required uint RawEventId { get; init; }

    public required DateTimeOffset ObservedUtc { get; init; }

    public long Sequence { get; init; }

    public string? Detail { get; init; }

    /// <summary>Name of the decoded event (for example "Cim.CashUnitInfoChanged"), or null when no decoder understood the payload. The raw id is always in <see cref="RawEventId"/>.</summary>
    public string? EventName { get; init; }

    /// <summary>Decoded payload fields, or for an undecoded event the raw facts kept for audit (readable size, reason, short hex prefix). Null when there was no payload information at all.</summary>
    public IReadOnlyDictionary<string, string>? Fields { get; init; }

    /// <summary>True when a decoder understood the payload. False for an event that is delivered with its raw ids and facts only.</summary>
    public bool PayloadDecoded { get; init; }

    /// <summary>Timestamp written by the service provider, in ATM local time, unconverted. Null when the provider gave none.</summary>
    public DateTime? DeviceTimestampLocal { get; init; }

    /// <summary>True for kinds that must reach the alert engine even under load (mirrors the critical queue in XFS.Events).</summary>
    public bool IsCritical => Kind is not (DeviceNotificationKind.UserEvent or DeviceNotificationKind.ExecuteEvent);
}

/// <summary>Base contract of every monitored device. Read-only by design: there is no way to command hardware through these interfaces.</summary>
public interface IATMDevice : IAsyncDisposable
{
    DeviceDescriptor Descriptor { get; }

    DeviceClass DeviceClass { get; }

    VendorType Vendor { get; }

    /// <summary>Hot stream of translated device events. Subscribers are isolated from each other.</summary>
    IObservable<DeviceNotification> Notifications { get; }

    /// <summary>Reads and translates the current status.</summary>
    Task<DeviceStatusSnapshot> GetStatusAsync(CancellationToken cancellationToken = default);
}

/// <summary>Adds the strongly typed status. Same call as <see cref="IATMDevice.GetStatusAsync"/>, without the cast.</summary>
public interface IATMDevice<TStatus> : IATMDevice
    where TStatus : DeviceStatusSnapshot
{
    Task<TStatus> ReadStatusAsync(CancellationToken cancellationToken = default);
}

public interface ICardReader : IATMDevice<CardReaderStatus>;

public interface ICashDispenser : IATMDevice<CashDispenserStatus>
{
    Task<IReadOnlyList<CashUnitSnapshot>> GetCashUnitsAsync(CancellationToken cancellationToken = default);
}

public interface ICashRecycler : IATMDevice<CashRecyclerStatus>
{
    Task<IReadOnlyList<CashUnitSnapshot>> GetCashUnitsAsync(CancellationToken cancellationToken = default);
}

public interface ICashAcceptor : IATMDevice<CashAcceptorStatus>;

public interface IPrinter : IATMDevice<PrinterStatus>;

public interface IPINPad : IATMDevice<PinPadStatus>;

public interface ISIUDevice : IATMDevice<SiuStatus>;

/// <summary>
/// Receives every translated device notification together with the device it came from. Implemented by the event processing engine;
/// the monitoring engine forwards to all registered sinks. A sink must not block and must not throw.
/// </summary>
public interface IDeviceNotificationSink
{
    void OnNotification(DeviceDescriptor device, DeviceNotification notification);
}
