using Atm360.Xfs;

namespace Atm360.Devices.Xfs;

/// <summary>Collects derived signals while a translator runs; unknown codes always leave a trace instead of defaulting to "fine".</summary>
internal sealed class SignalSink
{
    private readonly List<DeviceSignal> _signals = [];

    public IReadOnlyList<DeviceSignal> Signals => _signals;

    public void Add(DeviceSignal signal)
    {
        if (!_signals.Contains(signal))
        {
            _signals.Add(signal);
        }
    }

    public T Unrecognized<T>(T fallback)
    {
        Add(DeviceSignal.UnrecognizedStatusCode);
        return fallback;
    }
}

internal static class StatusMapping
{
    public static DeviceState DeviceState(ushort raw, SignalSink sink)
    {
        switch (raw)
        {
            case XfsDeviceCodes.Online: return Devices.DeviceState.Online;
            case XfsDeviceCodes.Offline: return Devices.DeviceState.Offline;
            case XfsDeviceCodes.PowerOff: return Devices.DeviceState.PoweredOff;
            case XfsDeviceCodes.NoDevice: return Devices.DeviceState.NoDevice;
            case XfsDeviceCodes.HardwareError: return Devices.DeviceState.HardwareError;
            case XfsDeviceCodes.UserError: return Devices.DeviceState.UserError;
            case XfsDeviceCodes.Busy: return Devices.DeviceState.Busy;
            case XfsDeviceCodes.FraudAttempt:
                sink.Add(DeviceSignal.FraudSuspected);
                return Devices.DeviceState.FraudAttempt;
            case XfsDeviceCodes.PotentialFraud:
                sink.Add(DeviceSignal.FraudSuspected);
                return Devices.DeviceState.PotentialFraud;
            default: return sink.Unrecognized(Devices.DeviceState.Unknown);
        }
    }

    /// <summary>Parses lpszExtra ("key=value" entries). Entries without '=' are kept with an empty value; later duplicates win.</summary>
    public static Dictionary<string, string> ParseExtras(IEnumerable<string> entries)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var i = entry.IndexOf('=', StringComparison.Ordinal);
            if (i < 0)
            {
                result[entry.Trim()] = string.Empty;
            }
            else
            {
                result[entry[..i].Trim()] = entry[(i + 1)..].Trim();
            }
        }

        return result;
    }

    public static DoorState CdmDoor(ushort raw, SignalSink sink) => raw switch
    {
        XfsCdmCodes.DoorNotSupported => DoorState.NotAvailable,
        XfsCdmCodes.DoorOpen => DoorState.Open,
        XfsCdmCodes.DoorClosed => DoorState.Closed,
        XfsCdmCodes.DoorUnknown => DoorState.Unknown,
        _ => sink.Unrecognized(DoorState.Unknown),
    };

    public static DoorState CimDoor(ushort raw, SignalSink sink) => raw switch
    {
        XfsCimCodes.DoorNotSupported => DoorState.NotAvailable,
        XfsCimCodes.DoorOpen => DoorState.Open,
        XfsCimCodes.DoorClosed => DoorState.Closed,
        XfsCimCodes.DoorUnknown => DoorState.Unknown,
        _ => sink.Unrecognized(DoorState.Unknown),
    };

    public static DoorState SiuDoor(ushort raw, SignalSink sink) => raw switch
    {
        XfsSiuCodes.DoorNotAvailable => DoorState.NotAvailable,
        XfsSiuCodes.DoorClosed => DoorState.Closed,
        XfsSiuCodes.DoorOpen => DoorState.Open,
        XfsSiuCodes.DoorLocked => DoorState.Locked,
        XfsSiuCodes.DoorBolted => DoorState.Bolted,
        XfsSiuCodes.DoorTampered => DoorState.Tampered,
        _ => sink.Unrecognized(DoorState.Unknown),
    };

    public static SensorState SiuSensor(ushort raw, SignalSink sink) => raw switch
    {
        XfsSiuCodes.SensorNotAvailable => SensorState.NotAvailable,
        XfsSiuCodes.SensorActive => SensorState.Active,
        XfsSiuCodes.SensorClear => SensorState.Clear,
        _ => sink.Unrecognized(SensorState.Unknown),
    };

    public static ModuleState CdmDispenser(ushort raw, SignalSink sink) => raw switch
    {
        XfsCdmCodes.DispOk => ModuleState.Ok,
        XfsCdmCodes.DispUnitState => ModuleState.NeedsAttention,
        XfsCdmCodes.DispUnitError => ModuleState.Fault,
        XfsCdmCodes.DispUnitStopped => ModuleState.Stopped,
        XfsCdmCodes.DispUnitUnknown => ModuleState.Unknown,
        _ => sink.Unrecognized(ModuleState.Unknown),
    };

    public static ModuleState CimAcceptor(ushort raw, SignalSink sink) => raw switch
    {
        XfsCimCodes.AccOk => ModuleState.Ok,
        XfsCimCodes.AccUnitState => ModuleState.NeedsAttention,
        XfsCimCodes.AccUnitStopped => ModuleState.Stopped,
        XfsCimCodes.AccUnitUnknown => ModuleState.Unknown,
        _ => sink.Unrecognized(ModuleState.Unknown),
    };

    public static CashState CashUnitStatus(ushort raw, SignalSink sink) => raw switch
    {
        XfsCdmCodes.UnitOk => CashState.Ok,
        XfsCdmCodes.UnitFull => CashState.Full,
        XfsCdmCodes.UnitHigh => CashState.High,
        XfsCdmCodes.UnitLow => CashState.Low,
        XfsCdmCodes.UnitEmpty => CashState.Empty,
        XfsCdmCodes.UnitInoperative => CashState.Inoperative,
        XfsCdmCodes.UnitMissing => CashState.Missing,
        XfsCdmCodes.UnitNoValue => CashState.Unknown,
        XfsCdmCodes.UnitNoReference => CashState.Unknown,
        XfsCdmCodes.UnitManipulated => CashState.Manipulated,
        _ => sink.Unrecognized(CashState.Unknown),
    };

    public static CassetteType CashUnitType(ushort raw) => raw switch
    {
        XfsCdmCodes.TypeBillCassette => CassetteType.Dispense,
        XfsCdmCodes.TypeCoinCylinder or XfsCdmCodes.TypeCoinDispenser => CassetteType.Coin,
        XfsCdmCodes.TypeRejectCassette => CassetteType.Reject,
        XfsCdmCodes.TypeRetractCassette => CassetteType.Retract,
        XfsCdmCodes.TypeRecycling => CassetteType.Recycle,
        _ => CassetteType.Unknown,
    };

    public static MediaState IdcMedia(ushort raw, SignalSink sink) => raw switch
    {
        XfsIdcCodes.MediaPresent => MediaState.Present,
        XfsIdcCodes.MediaNotPresent => MediaState.NotPresent,
        XfsIdcCodes.MediaJammed => MediaState.Jammed,
        XfsIdcCodes.MediaNotSupported => MediaState.NotSupported,
        XfsIdcCodes.MediaUnknown => MediaState.Unknown,
        XfsIdcCodes.MediaEntering => MediaState.Entering,
        XfsIdcCodes.MediaLatched => MediaState.Latched,
        _ => sink.Unrecognized(MediaState.Unknown),
    };

    /// <summary>
    /// Diebold Nixdorf ProBase dip card reader (DN200V, SPI 3.00), observed on the real machine with a card put in and taken out:
    /// the media word is 1 with no card and 2 with a card in the slot, and the retain bin word is a constant 2 on a reader that has
    /// no retain bin. Only those two values are overridden. The code DN uses for a real jam has not been observed, so it is not mapped.
    /// </summary>
    public static MediaState IdcMediaDn(ushort raw, SignalSink sink) => raw == 2 ? MediaState.Present : IdcMedia(raw, sink);

    public static RetainBinState RetainBinDn(ushort raw, SignalSink sink) => raw == 2 ? RetainBinState.NotSupported : RetainBin(raw, sink);

    public static MediaState PtrMedia(ushort raw, SignalSink sink) => raw switch
    {
        XfsPtrCodes.MediaPresent => MediaState.Present,
        XfsPtrCodes.MediaNotPresent => MediaState.NotPresent,
        XfsPtrCodes.MediaJammed => MediaState.Jammed,
        XfsPtrCodes.MediaNotSupported => MediaState.NotSupported,
        XfsPtrCodes.MediaUnknown => MediaState.Unknown,
        XfsPtrCodes.MediaEntering => MediaState.Entering,
        _ => sink.Unrecognized(MediaState.Unknown),
    };

    public static RetainBinState RetainBin(ushort raw, SignalSink sink) => raw switch
    {
        XfsIdcCodes.RetainOk => RetainBinState.Ok,
        XfsIdcCodes.RetainNotSupported => RetainBinState.NotSupported,
        XfsIdcCodes.RetainFull => RetainBinState.Full,
        XfsIdcCodes.RetainHigh => RetainBinState.High,
        XfsIdcCodes.RetainMissing => RetainBinState.Missing,
        _ => sink.Unrecognized(RetainBinState.Unknown),
    };

    public static PaperState Paper(ushort raw, SignalSink sink) => raw switch
    {
        XfsPtrCodes.SupplyFull => PaperState.Ok,
        XfsPtrCodes.SupplyLow => PaperState.Low,
        XfsPtrCodes.SupplyOut => PaperState.Out,
        XfsPtrCodes.SupplyNotSupported => PaperState.NotSupported,
        XfsPtrCodes.SupplyUnknown => PaperState.Unknown,
        XfsPtrCodes.SupplyJammed => PaperState.Jammed,
        _ => sink.Unrecognized(PaperState.Unknown),
    };

    public static TonerState Toner(ushort raw, SignalSink sink) => raw switch
    {
        XfsPtrCodes.SupplyFull => TonerState.Ok,
        XfsPtrCodes.SupplyLow => TonerState.Low,
        XfsPtrCodes.SupplyOut => TonerState.Out,
        XfsPtrCodes.SupplyNotSupported => TonerState.NotSupported,
        XfsPtrCodes.SupplyUnknown => TonerState.Unknown,
        _ => sink.Unrecognized(TonerState.Unknown),
    };

    public static EncryptorState Encryptor(ushort raw, SignalSink sink) => raw switch
    {
        XfsPinCodes.EncReady => EncryptorState.Ready,
        XfsPinCodes.EncNotReady => EncryptorState.NotReady,
        XfsPinCodes.EncNotInitialized => EncryptorState.NotInitialized,
        XfsPinCodes.EncBusy => EncryptorState.Busy,
        XfsPinCodes.EncUndefined => EncryptorState.Undefined,
        _ => sink.Unrecognized(EncryptorState.Unknown),
    };
}
