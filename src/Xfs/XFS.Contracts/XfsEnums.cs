namespace Atm360.Xfs;

/// <summary>XFS service classes (WFS_SERVICE_CLASS_*). A logical service belongs to exactly one class.</summary>
public enum XfsServiceClass : ushort
{
    Unknown = 0,
    Ptr = 1,
    Idc = 2,
    Cdm = 3,
    Pin = 4,
    Chk = 5,
    Dep = 6,
    Ttu = 7,
    Siu = 8,
    Vdm = 9,
    Cam = 10,
    Alm = 11,
    Ceu = 12,
    Cim = 13,
    Crd = 14,
    Bcr = 15,
    Ipm = 16,
}

/// <summary>Event classes an application can register for (WFS_*_EVENTS).</summary>
[Flags]
public enum XfsEventClass : uint
{
    None = 0,
    Service = 0x0001,
    User = 0x0002,
    System = 0x0004,
    Execute = 0x0008,
    All = Service | User | System | Execute,
}

/// <summary>Life-cycle state of an <see cref="IXfsSession"/>.</summary>
public enum XfsSessionState
{
    Created = 0,
    Opening = 1,
    Open = 2,
    Faulted = 3,
    Closing = 4,
    Closed = 5,
}

/// <summary>Classification used by monitors to decide what to do about a failure (Phase 1, section 7.6).</summary>
public enum XfsErrorKind
{
    /// <summary>Retry later: timeouts, busy, connection lost.</summary>
    Transient = 0,

    /// <summary>The hardware reported a fault. A finding, not an application error.</summary>
    DeviceFault = 1,

    /// <summary>Wrong logical name, version, trace level or configuration.</summary>
    Configuration = 2,

    /// <summary>Invalid arguments, unsupported category or command, bad data. A bug or an unsupported device.</summary>
    Protocol = 3,

    /// <summary>The session or manager is unusable. Recycle the session.</summary>
    Fatal = 4,

    /// <summary>The request was cancelled by the caller.</summary>
    Cancelled = 5,
}
