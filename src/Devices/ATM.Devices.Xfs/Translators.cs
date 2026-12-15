using Atm360.Xfs;

namespace Atm360.Devices.Xfs;

/// <summary>Reads and interprets the vendor extension list that follows the standard status fields.</summary>
internal static class ExtrasReader
{
    public static (IReadOnlyDictionary<string, string> Extras, IReadOnlyList<DeviceSignal> Signals) Read(
        nint buffer, XfsServiceClass serviceClass, TranslationContext ctx)
    {
        Dictionary<string, string>? extras = null;
        if (ctx.Layout.ExtraPointerOffset.TryGetValue(serviceClass, out var offset) && offset is { } o)
        {
            var pointer = XfsResultView.ReadPointer(buffer + o);
            if (pointer != 0)
            {
                try
                {
                    extras = StatusMapping.ParseExtras(XfsResultView.ReadMultiString(pointer));
                }
                catch (InvalidDataException)
                {
                    extras = null;
                }
            }
        }

        extras ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return (extras, ctx.Extras.Interpret(extras).Signals);
    }

    public static void Merge(SignalSink sink, IReadOnlyList<DeviceSignal> signals)
    {
        foreach (var s in signals)
        {
            sink.Add(s);
        }
    }
}

internal static class TranslatorCommon
{
    public static nint RequireBuffer(in XfsResultView view, string what)
    {
        if (view.Buffer == 0)
        {
            throw new XfsProtocolException($"The {what} result carried no payload.", view.ResultCode, what, view.ServiceHandle);
        }

        return view.Buffer;
    }
}

public static class CardReaderTranslator
{
    public static CardReaderStatus Translate(scoped in XfsResultView view, TranslationContext ctx)
    {
        var buffer = TranslatorCommon.RequireBuffer(view, "IDC status");
        var r = new PayloadReader(buffer);
        var sink = new SignalSink();
        var raw = r.U16();
        var state = StatusMapping.DeviceState(raw, sink);
        var vendorCodes = ctx.Capabilities.CardReaderUsesVendorMediaCodes;
        var media = vendorCodes ? StatusMapping.IdcMediaDn(r.U16(), sink) : StatusMapping.IdcMedia(r.U16(), sink);
        var retain = vendorCodes ? StatusMapping.RetainBinDn(r.U16(), sink) : StatusMapping.RetainBin(r.U16(), sink);
        r.U16(); // fwSecurity: reported by vendors inconsistently; not used for monitoring
        var cards = r.U16();

        if (media == MediaState.Jammed)
        {
            sink.Add(DeviceSignal.MediaJam);
        }

        if (retain == RetainBinState.High)
        {
            sink.Add(DeviceSignal.RetainBinHigh);
        }

        if (retain == RetainBinState.Full)
        {
            sink.Add(DeviceSignal.RetainBinFull);
        }

        var (extras, extraSignals) = ExtrasReader.Read(buffer, XfsServiceClass.Idc, ctx);
        ExtrasReader.Merge(sink, extraSignals);

        return new CardReaderStatus
        {
            DeviceClass = DeviceClass.CardReader,
            State = state,
            RawDeviceCode = raw,
            Vendor = ctx.Vendor,
            ObservedUtc = ctx.Time.GetUtcNow(),
            DeviceTimestampLocal = view.TimestampLocal,
            Media = media,
            RetainBin = retain,
            RetainedCards = cards,
            Signals = sink.Signals,
            VendorExtras = extras,
        };
    }
}

public static class CdmTranslator
{
    public static CashDispenserStatus TranslateStatus(scoped in XfsResultView view, TranslationContext ctx)
    {
        var buffer = TranslatorCommon.RequireBuffer(view, "CDM status");
        var r = new PayloadReader(buffer);
        var sink = new SignalSink();
        var raw = r.U16();
        var state = StatusMapping.DeviceState(raw, sink);
        var safeDoor = StatusMapping.CdmDoor(r.U16(), sink);
        var dispenser = StatusMapping.CdmDispenser(r.U16(), sink);

        if (safeDoor == DoorState.Open)
        {
            sink.Add(DeviceSignal.SafeDoorOpen);
        }

        if (dispenser == ModuleState.Fault)
        {
            sink.Add(DeviceSignal.CashUnitFault);
        }

        var (extras, extraSignals) = ExtrasReader.Read(buffer, XfsServiceClass.Cdm, ctx);
        ExtrasReader.Merge(sink, extraSignals);

        return new CashDispenserStatus
        {
            DeviceClass = DeviceClass.CashDispenser,
            State = state,
            RawDeviceCode = raw,
            Vendor = ctx.Vendor,
            ObservedUtc = ctx.Time.GetUtcNow(),
            DeviceTimestampLocal = view.TimestampLocal,
            SafeDoor = safeDoor,
            Dispenser = dispenser,
            Signals = sink.Signals,
            VendorExtras = extras,
        };
    }

    public static IReadOnlyList<CashUnitSnapshot> TranslateUnits(scoped in XfsResultView view, TranslationContext ctx)
    {
        var buffer = TranslatorCommon.RequireBuffer(view, "CDM cash unit info");
        var header = new PayloadReader(buffer);
        header.U16(); // usTellerID
        int count = header.U16();
        var list = header.Ptr();

        if (count > ctx.Layout.MaxCashUnits)
        {
            throw new XfsProtocolException(
                $"CDM cash unit info reported {count} units; the limit is {ctx.Layout.MaxCashUnits}. The payload is treated as corrupt.",
                view.ResultCode, "CDM cash unit info", view.ServiceHandle);
        }

        if (count == 0 || list == 0)
        {
            return [];
        }

        var units = new List<CashUnitSnapshot>(count);
        for (var i = 0; i < count; i++)
        {
            var unitPointer = XfsResultView.ReadPointer(list + (i * nint.Size));
            if (unitPointer == 0)
            {
                break;
            }

            units.Add(TranslateUnit(unitPointer, ctx));
        }

        return units;
    }

    private static CashUnitSnapshot TranslateUnit(nint pointer, TranslationContext ctx)
    {
        var sink = new SignalSink();
        var r = new PayloadReader(pointer);
        var number = r.U16();
        var type = StatusMapping.CashUnitType(r.U16());
        var name = PayloadReader.ReadString(r.Ptr());
        var unitId = r.FixedAscii(5);
        var currency = r.FixedAscii(3);
        var values = r.U32();
        var initial = r.U32();
        var count = r.U32();
        var rejects = r.U32();
        var minimum = r.U32();
        var maximum = r.U32();
        r.U32(); // bAppLock
        var vendorState = StatusMapping.CashUnitStatus(r.U16(), sink);

        var dispensing = type is CassetteType.Dispense or CassetteType.Recycle or CassetteType.Coin;
        var derived = dispensing ? Derive(Clamp(count), Clamp(minimum), Clamp(maximum), ctx.Policy) : vendorState;
        var effective = vendorState == CashState.Unknown
            ? derived
            : CashStateRanking.Severity(vendorState) <= CashStateRanking.Severity(derived) ? vendorState : derived;

        return new CashUnitSnapshot
        {
            Number = number,
            Name = name,
            UnitId = unitId.Length == 0 ? null : unitId,
            Type = type,
            Currency = currency.Length == 0 ? null : currency,
            Denomination = values,
            Count = Clamp(count),
            InitialCount = Clamp(initial),
            RejectCount = Clamp(rejects),
            Minimum = Clamp(minimum),
            Maximum = Clamp(maximum),
            VendorState = vendorState,
            DerivedState = derived,
            State = effective,
            StatesDisagree = dispensing && vendorState == CashState.Ok && derived is CashState.Low or CashState.Empty,
        };
    }

    /// <summary>Counts and thresholds to a state (Phase 2, section 6.2). Only meaningful for units that dispense.</summary>
    internal static CashState Derive(int count, int minimum, int maximum, TranslationPolicy policy)
    {
        if (count <= 0)
        {
            return CashState.Empty;
        }

        if (minimum > 0)
        {
            return count <= minimum ? CashState.Low : CashState.Ok;
        }

        if (maximum > 0 && 100.0 * count / maximum <= policy.FallbackLowCashPercent)
        {
            return CashState.Low;
        }

        return CashState.Ok;
    }

    /// <summary>Adds the unit list and the signals it implies.</summary>
    public static CashDispenserStatus WithUnits(CashDispenserStatus status, IReadOnlyList<CashUnitSnapshot> units)
    {
        var sink = new SignalSink();
        foreach (var s in status.Signals)
        {
            sink.Add(s);
        }

        foreach (var u in units.Where(u => u.Type is CassetteType.Dispense or CassetteType.Recycle or CassetteType.Coin))
        {
            switch (u.State)
            {
                case CashState.Empty:
                    sink.Add(DeviceSignal.CashEmpty);
                    break;
                case CashState.Low:
                    sink.Add(DeviceSignal.CashLow);
                    break;
                case CashState.Inoperative or CashState.Missing or CashState.Manipulated:
                    sink.Add(DeviceSignal.CashUnitFault);
                    break;
            }
        }

        return status with { Units = units, UnitsReported = true, Signals = sink.Signals };
    }

    /// <summary>The cash unit list could not be read: say so explicitly instead of leaving an empty list that looks like "no cash problems".</summary>
    public static CashDispenserStatus WithUnitsUnavailable(CashDispenserStatus status)
    {
        var sink = new SignalSink();
        foreach (var s in status.Signals)
        {
            sink.Add(s);
        }

        sink.Add(DeviceSignal.CashDataUnavailable);
        return status with { UnitsReported = false, Signals = sink.Signals };
    }

    private static int Clamp(uint v) => v > int.MaxValue ? int.MaxValue : (int)v;
}

public static class CimTranslator
{
    /// <summary>The part of the cash-in module status a recycler needs.</summary>
    public sealed record CimPart(DeviceState State, ModuleState Acceptor, DoorState SafeDoor, IReadOnlyList<DeviceSignal> Signals);

    public static CimPart Translate(scoped in XfsResultView view, TranslationContext ctx)
    {
        var buffer = TranslatorCommon.RequireBuffer(view, "CIM status");
        var r = new PayloadReader(buffer);
        var sink = new SignalSink();
        var state = StatusMapping.DeviceState(r.U16(), sink);
        var door = StatusMapping.CimDoor(r.U16(), sink);
        var acceptor = StatusMapping.CimAcceptor(r.U16(), sink);

        if (door == DoorState.Open)
        {
            sink.Add(DeviceSignal.SafeDoorOpen);
        }

        var (_, extraSignals) = ExtrasReader.Read(buffer, XfsServiceClass.Cim, ctx);
        ExtrasReader.Merge(sink, extraSignals);
        return new CimPart(state, acceptor, door, sink.Signals);
    }

    /// <summary>The CIM status of a cash-in module monitored on its own (no CDM involved).</summary>
    public static CashAcceptorStatus TranslateStatus(scoped in XfsResultView view, TranslationContext ctx)
    {
        var buffer = TranslatorCommon.RequireBuffer(view, "CIM status");
        var rawState = new PayloadReader(buffer).U16();
        var part = Translate(view, ctx);
        var (extras, _) = ExtrasReader.Read(buffer, XfsServiceClass.Cim, ctx);
        return new CashAcceptorStatus
        {
            DeviceClass = DeviceClass.CashAcceptor,
            State = part.State,
            RawDeviceCode = rawState,
            Vendor = ctx.Vendor,
            ObservedUtc = ctx.Time.GetUtcNow(),
            DeviceTimestampLocal = view.TimestampLocal,
            Acceptor = part.Acceptor,
            SafeDoor = part.SafeDoor,
            CashUnitsReported = false,
            Signals = part.Signals,
            VendorExtras = extras,
        };
    }

    /// <summary>Combines the dispense side (CDM) with the optional accept side (CIM) into one recycler status.</summary>
    public static CashRecyclerStatus Compose(CashDispenserStatus cdm, CimPart? cim)
    {
        var sink = new SignalSink();
        foreach (var s in cdm.Signals)
        {
            sink.Add(s);
        }

        if (cim is not null)
        {
            foreach (var s in cim.Signals)
            {
                sink.Add(s);
            }
        }

        return new CashRecyclerStatus
        {
            DeviceClass = DeviceClass.CashRecycler,
            State = cim is null ? cdm.State : DeviceStateRanking.Worst(cdm.State, cim.State),
            RawDeviceCode = cdm.RawDeviceCode,
            Vendor = cdm.Vendor,
            ObservedUtc = cdm.ObservedUtc,
            DeviceTimestampLocal = cdm.DeviceTimestampLocal,
            SafeDoor = cdm.SafeDoor,
            Dispenser = cdm.Dispenser,
            Units = cdm.Units,
            UnitsReported = cdm.UnitsReported,
            Acceptor = cim?.Acceptor ?? ModuleState.Unknown,
            AcceptorSafeDoor = cim?.SafeDoor ?? DoorState.Unknown,
            AcceptorReported = cim is not null,
            Signals = sink.Signals,
            VendorExtras = cdm.VendorExtras,
        };
    }
}

public static class PrinterTranslator
{
    public static PrinterStatus Translate(scoped in XfsResultView view, TranslationContext ctx)
    {
        var buffer = TranslatorCommon.RequireBuffer(view, "PTR status");
        var r = new PayloadReader(buffer);
        var sink = new SignalSink();
        var raw = r.U16();
        var state = StatusMapping.DeviceState(raw, sink);
        var media = StatusMapping.PtrMedia(r.U16(), sink);
        var supplies = r.U16Array(XfsPtrLayout.SupplySize);
        var toner = StatusMapping.Toner(r.U16(), sink);

        var sources = supplies.Select((code, i) => new PaperSource(i, StatusMapping.Paper(code, sink))).ToList();
        var paper = AggregatePaper(sources);

        if (media == MediaState.Jammed)
        {
            sink.Add(DeviceSignal.MediaJam);
        }

        switch (paper)
        {
            case PaperState.Out:
                sink.Add(DeviceSignal.PaperOut);
                break;
            case PaperState.Low:
                sink.Add(DeviceSignal.PaperLow);
                break;
            case PaperState.Jammed:
                sink.Add(DeviceSignal.PaperJam);
                break;
        }

        if (toner == TonerState.Low)
        {
            sink.Add(DeviceSignal.TonerLow);
        }

        if (toner == TonerState.Out)
        {
            sink.Add(DeviceSignal.TonerOut);
        }

        var (extras, extraSignals) = ExtrasReader.Read(buffer, XfsServiceClass.Ptr, ctx);
        ExtrasReader.Merge(sink, extraSignals);

        return new PrinterStatus
        {
            DeviceClass = DeviceClass.ReceiptPrinter,
            State = state,
            RawDeviceCode = raw,
            Vendor = ctx.Vendor,
            ObservedUtc = ctx.Time.GetUtcNow(),
            DeviceTimestampLocal = view.TimestampLocal,
            Media = media,
            Paper = paper,
            PaperSources = sources.Where(s => s.State != PaperState.NotSupported).ToList(),
            Toner = toner,
            Signals = sink.Signals,
            VendorExtras = extras,
        };
    }

    /// <summary>
    /// Out only when every supported source is out (the printer can still print from another source otherwise);
    /// Jammed wins over Low; Low when any supported source is low or out; Unknown when nothing definite is reported.
    /// </summary>
    internal static PaperState AggregatePaper(IReadOnlyList<PaperSource> sources)
    {
        var supported = sources.Where(s => s.State != PaperState.NotSupported).ToList();
        if (supported.Count == 0)
        {
            return PaperState.NotSupported;
        }

        if (supported.Any(s => s.State == PaperState.Jammed))
        {
            return PaperState.Jammed;
        }

        if (supported.All(s => s.State == PaperState.Out))
        {
            return PaperState.Out;
        }

        if (supported.Any(s => s.State is PaperState.Low or PaperState.Out))
        {
            return PaperState.Low;
        }

        return supported.Any(s => s.State == PaperState.Ok) ? PaperState.Ok : PaperState.Unknown;
    }
}

public static class PinPadTranslator
{
    public static PinPadStatus Translate(scoped in XfsResultView view, TranslationContext ctx)
    {
        var buffer = TranslatorCommon.RequireBuffer(view, "PIN status");
        var r = new PayloadReader(buffer);
        var sink = new SignalSink();
        var raw = r.U16();
        var state = StatusMapping.DeviceState(raw, sink);
        var encryptor = StatusMapping.Encryptor(r.U16(), sink);

        if (encryptor is EncryptorState.NotReady or EncryptorState.NotInitialized)
        {
            sink.Add(DeviceSignal.EncryptorNotReady);
        }

        var (extras, extraSignals) = ExtrasReader.Read(buffer, XfsServiceClass.Pin, ctx);
        ExtrasReader.Merge(sink, extraSignals);

        return new PinPadStatus
        {
            DeviceClass = DeviceClass.PinPad,
            State = state,
            RawDeviceCode = raw,
            Vendor = ctx.Vendor,
            ObservedUtc = ctx.Time.GetUtcNow(),
            DeviceTimestampLocal = view.TimestampLocal,
            Encryptor = encryptor,
            Signals = sink.Signals,
            VendorExtras = extras,
        };
    }
}

public static class SiuTranslator
{
    public static SiuStatus Translate(scoped in XfsResultView view, TranslationContext ctx)
    {
        var buffer = TranslatorCommon.RequireBuffer(view, "SIU status");
        var r = new PayloadReader(buffer);
        var sink = new SignalSink();
        var raw = r.U16();
        var state = StatusMapping.DeviceState(raw, sink);
        var doorCodes = r.U16Array(XfsSiuLayout.DoorsSize);
        r.Skip(XfsSiuLayout.IndicatorsSize * 2);
        var auxCodes = r.U16Array(XfsSiuLayout.AuxiliariesSize);

        var doors = new List<DoorReading>();
        AddDoor(doors, DoorType.Cabinet, XfsSiuLayout.DoorCabinet, doorCodes, sink);
        AddDoor(doors, DoorType.Safe, XfsSiuLayout.DoorSafe, doorCodes, sink);
        AddDoor(doors, DoorType.VandalShield, XfsSiuLayout.DoorVandalShield, doorCodes, sink);

        var sensors = new List<SensorReading>();
        AddSensor(sensors, SensorType.OperatorSwitch, XfsSiuLayout.AuxOperatorSwitch, auxCodes, sink, raiseOnActive: null);
        if (!ctx.Capabilities.SiuAuxTamperIsReliable)
        {
            // DN200V (export 154228): this word is Active while the safe door is closed and Clear while it is open, so it is a
            // door-closed contact, not a tamper alarm. It is still reported, as an unclassified sensor, and raises no signal.
            AddSensor(sensors, SensorType.Other, XfsSiuLayout.AuxTamper, auxCodes, sink, raiseOnActive: null);
        }
        else
        {
            AddSensor(sensors, SensorType.Tamper, XfsSiuLayout.AuxTamper, auxCodes, sink, DeviceSignal.Tamper);
        }

        AddSensor(sensors, SensorType.InternalTamper, XfsSiuLayout.AuxInternalTamper, auxCodes, sink, DeviceSignal.Tamper);
        AddSensor(sensors, SensorType.Seismic, XfsSiuLayout.AuxSeismic, auxCodes, sink, raiseOnActive: null);

        foreach (var door in doors)
        {
            if (door.State == DoorState.Open)
            {
                sink.Add(door.Type == DoorType.Safe ? DeviceSignal.SafeDoorOpen : DeviceSignal.CabinetDoorOpen);
            }

            if (door.State == DoorState.Tampered)
            {
                sink.Add(DeviceSignal.Tamper);
            }
        }

        var (extras, extraSignals) = ExtrasReader.Read(buffer, XfsServiceClass.Siu, ctx);
        ExtrasReader.Merge(sink, extraSignals);

        return new SiuStatus
        {
            DeviceClass = DeviceClass.Siu,
            State = state,
            RawDeviceCode = raw,
            Vendor = ctx.Vendor,
            ObservedUtc = ctx.Time.GetUtcNow(),
            DeviceTimestampLocal = view.TimestampLocal,
            Doors = doors,
            Sensors = sensors,
            Signals = sink.Signals,
            VendorExtras = extras,
        };
    }

    private static void AddDoor(List<DoorReading> doors, DoorType type, int index, ushort[] codes, SignalSink sink)
    {
        var state = StatusMapping.SiuDoor(codes[index], sink);
        if (state != DoorState.NotAvailable)
        {
            doors.Add(new DoorReading(type, state));
        }
    }

    private static void AddSensor(List<SensorReading> sensors, SensorType type, int index, ushort[] codes, SignalSink sink, DeviceSignal? raiseOnActive)
    {
        var state = StatusMapping.SiuSensor(codes[index], sink);
        if (state == SensorState.NotAvailable)
        {
            return;
        }

        sensors.Add(new SensorReading(type, state));
        if (state == SensorState.Active && raiseOnActive is { } signal)
        {
            sink.Add(signal);
        }
    }
}
