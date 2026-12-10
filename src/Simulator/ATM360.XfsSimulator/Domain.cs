using Atm360.Devices;
using Atm360.Monitoring;

namespace Atm360.XfsSimulator;

/// <summary>Every fault the simulator can inject. Each maps to the conditions a real agent raises for it (see <see cref="FaultEffects"/>).</summary>
public enum SimFault
{
    CashLow,
    CashEmpty,
    CassetteRemoved,
    PrinterPaperLow,
    PrinterPaperOut,
    PrinterJam,
    CardJam,
    SafeDoorOpen,
    CabinetDoorOpen,
    UpsPowerFailure,
    PowerLoss,
    HighTemperature,
    Tamper,
    XfsManagerUnavailable,
    NetworkFailure,
}

public sealed record FaultEffect(SimFault Fault, DeviceClass? Target, DeviceSignal? Signal, DeviceState? DeviceState, string Detail, FaultScope Scope);

public enum FaultScope
{
    Device,
    AllDevices,
    Host,
    Network,
}

/// <summary>
/// What each fault does to a device: the status signal the XFS translators would raise and, for hard faults, the device state the service provider would report.
/// The conditions and severities are NOT chosen here: they come from the agent's own <c>ConditionEvaluator</c>, so the simulator cannot disagree with the agent.
/// </summary>
public static class FaultEffects
{
    private static readonly Dictionary<SimFault, FaultEffect> Table = new()
    {
        [SimFault.CashLow] = new(SimFault.CashLow, DeviceClass.CashDispenser, DeviceSignal.CashLow, null, "A cassette is at or below its low threshold", FaultScope.Device),
        [SimFault.CashEmpty] = new(SimFault.CashEmpty, DeviceClass.CashDispenser, DeviceSignal.CashEmpty, null, "A cassette is empty", FaultScope.Device),
        [SimFault.CassetteRemoved] = new(SimFault.CassetteRemoved, DeviceClass.CashDispenser, DeviceSignal.CashUnitFault, null, "A cassette is missing", FaultScope.Device),
        [SimFault.PrinterPaperLow] = new(SimFault.PrinterPaperLow, DeviceClass.ReceiptPrinter, DeviceSignal.PaperLow, null, "Paper supply low", FaultScope.Device),
        [SimFault.PrinterPaperOut] = new(SimFault.PrinterPaperOut, DeviceClass.ReceiptPrinter, DeviceSignal.PaperOut, null, "Paper supply out", FaultScope.Device),
        [SimFault.PrinterJam] = new(SimFault.PrinterJam, DeviceClass.ReceiptPrinter, DeviceSignal.PaperJam, null, "Paper jam", FaultScope.Device),
        [SimFault.CardJam] = new(SimFault.CardJam, DeviceClass.CardReader, DeviceSignal.MediaJam, null, "Card jammed in the reader", FaultScope.Device),
        [SimFault.SafeDoorOpen] = new(SimFault.SafeDoorOpen, DeviceClass.Siu, DeviceSignal.SafeDoorOpen, null, "Safe door open", FaultScope.Device),
        [SimFault.CabinetDoorOpen] = new(SimFault.CabinetDoorOpen, DeviceClass.Siu, DeviceSignal.CabinetDoorOpen, null, "Cabinet door open", FaultScope.Device),
        [SimFault.UpsPowerFailure] = new(SimFault.UpsPowerFailure, DeviceClass.Siu, DeviceSignal.VendorWarning, null, "Mains power lost, running on UPS battery", FaultScope.Device),
        [SimFault.HighTemperature] = new(SimFault.HighTemperature, DeviceClass.Siu, DeviceSignal.VendorWarning, null, "Heat sensor active", FaultScope.Device),
        [SimFault.Tamper] = new(SimFault.Tamper, DeviceClass.Siu, DeviceSignal.Tamper, null, "Tamper sensor active", FaultScope.Device),
        [SimFault.XfsManagerUnavailable] = new(SimFault.XfsManagerUnavailable, null, null, null, "XFS manager unavailable", FaultScope.AllDevices),
        [SimFault.PowerLoss] = new(SimFault.PowerLoss, null, null, null, "ATM powered off: UPS exhausted", FaultScope.Host),
        [SimFault.NetworkFailure] = new(SimFault.NetworkFailure, null, null, null, "Network link to the server is down", FaultScope.Network),
    };

    public static FaultEffect For(SimFault f) => Table[f];
}

public sealed class SimCassette
{
    public required int Number { get; init; }

    public required CassetteType Type { get; init; }

    public required string Currency { get; init; }

    public required int FaceValue { get; init; }

    public required int Capacity { get; init; }

    public required int LowThreshold { get; init; }

    public required int HighThreshold { get; init; }

    public int Count { get; set; }

    public bool Removed { get; set; }

    public CashState State => Removed ? CashState.Missing
        : Count <= 0 ? CashState.Empty
        : Count <= LowThreshold ? CashState.Low
        : Count >= Capacity ? CashState.Full
        : Count >= HighThreshold ? CashState.High
        : CashState.Ok;
}

/// <summary>One simulated device. State is changed only through <see cref="SimAtm"/> so every change produces the events a real agent would send.</summary>
public sealed class SimDevice
{
    public required string DeviceId { get; init; }

    public required DeviceClass Class { get; init; }

    /// <summary>Barcode reader, camera and stand-alone deposit have no DeviceClass of their own in ATM360; they are present, unmonitored, and reported as Other.</summary>
    public string Kind { get; init; } = string.Empty;

    public DeviceState State { get; set; } = DeviceState.Online;

    public DeviceLinkState Link { get; set; } = DeviceLinkState.Connected;

    /// <summary>Active faults on this device, by fault. The set of conditions is derived from these, so clearing one fault never clears another's condition.</summary>
    public HashSet<SimFault> Faults { get; } = [];

    public List<SimCassette> Cassettes { get; } = [];

    public bool Monitored => string.IsNullOrEmpty(Kind);
}
