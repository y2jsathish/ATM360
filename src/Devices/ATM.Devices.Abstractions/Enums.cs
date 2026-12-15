namespace Atm360.Devices;

/// <summary>What the hardware reports (Phase 2, section 5.1). Operational conclusions such as Out Of Service are derived later, never stored here.</summary>
public enum DeviceState
{
    Unknown = 0,
    Online,
    Offline,
    PoweredOff,
    NoDevice,
    HardwareError,
    UserError,
    Busy,
    FraudAttempt,
    PotentialFraud,
}

public enum CashState
{
    Unknown = 0,
    Ok,
    Low,
    Empty,
    High,
    Full,
    Inoperative,
    Missing,
    NotConfigured,
    Manipulated,
}

public enum VendorType
{
    Unknown = 0,
    DieboldNixdorf,
    NCR,
    Hyosung,
    GRG,
    OKI,
    GenericXfs,
}

public enum DeviceClass
{
    CardReader = 1,
    CashDispenser,
    CashRecycler,
    ReceiptPrinter,
    PinPad,
    Siu,
    Other,

    /// <summary>A cash-in module (CIM service) monitored on its own, as opposed to the accept half of a <see cref="CashRecycler"/>. Appended last so the numbers of the other classes do not move.</summary>
    CashAcceptor,
}

public enum CassetteType
{
    Unknown = 0,
    Dispense,
    Recycle,
    Deposit,
    Reject,
    Retract,
    Coin,
}

public enum MediaState
{
    Unknown = 0,
    Present,
    NotPresent,
    Jammed,
    Entering,
    Latched,
    NotSupported,
}

public enum PaperState
{
    Unknown = 0,
    Ok,
    Low,
    Out,
    Jammed,
    NotSupported,
}

public enum TonerState
{
    Unknown = 0,
    Ok,
    Low,
    Out,
    NotSupported,
}

public enum RetainBinState
{
    Unknown = 0,
    Ok,
    High,
    Full,
    Missing,
    NotSupported,
}

public enum DoorState
{
    Unknown = 0,
    NotAvailable,
    Closed,
    Open,
    Locked,
    Bolted,
    Tampered,
}

public enum DoorType
{
    Cabinet,
    Safe,
    VandalShield,
    Other,
}

public enum SensorType
{
    OperatorSwitch,
    Tamper,
    InternalTamper,
    Seismic,
    Heat,
    Proximity,
    Other,
}

/// <summary>Reading of a binary sensor. <c>Unknown</c> is deliberate: an unexpected code must never silently read as "clear".</summary>
public enum SensorState
{
    Unknown = 0,
    NotAvailable,
    Active,
    Clear,
}

public enum EncryptorState
{
    Unknown = 0,
    Ready,
    NotReady,
    NotInitialized,
    Busy,
    Undefined,
}

/// <summary>Condition of a group of cash units as the module itself concludes it (dispenser or acceptor side).</summary>
public enum ModuleState
{
    Unknown = 0,
    Ok,
    NeedsAttention,
    Fault,
    Stopped,
    NotSupported,
}

/// <summary>Conditions derived from a status that monitoring cares about. The mapping from raw codes to signals lives in the translators, once.</summary>
public enum DeviceSignal
{
    CashLow = 1,
    CashEmpty,
    CashUnitFault,
    PaperLow,
    PaperOut,
    PaperJam,
    TonerLow,
    TonerOut,
    MediaJam,
    RetainBinHigh,
    RetainBinFull,
    CabinetDoorOpen,
    SafeDoorOpen,
    Tamper,
    EncryptorNotReady,
    FraudSuspected,
    VendorWarning,
    VendorError,
    UnrecognizedStatusCode,
    CashDataUnavailable,
}
