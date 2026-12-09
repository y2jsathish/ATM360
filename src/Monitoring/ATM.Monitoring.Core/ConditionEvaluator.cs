using Atm360.Devices;

namespace Atm360.Monitoring;

/// <summary>
/// Turns a translated device status into the conditions monitoring reports (Phase 2, section 5.3 table). Pure: same status,
/// same findings, no clock, no state. Findings are distinct per condition (highest severity wins) and ordered worst first.
/// </summary>
public static class ConditionEvaluator
{
    public static IReadOnlyList<ConditionFinding> Evaluate(DeviceStatusSnapshot status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var findings = new Dictionary<MonitoredCondition, ConditionFinding>();

        void Add(MonitoredCondition condition, SeverityLevel severity, string detail)
        {
            if (!findings.TryGetValue(condition, out var existing) || severity > existing.Severity)
            {
                findings[condition] = new ConditionFinding(condition, severity, detail);
            }
        }

        switch (status.State)
        {
            case DeviceState.Online:
            case DeviceState.Busy:
                Add(MonitoredCondition.Online, SeverityLevel.Info, status.State == DeviceState.Busy ? "Online (busy)" : "Online");
                break;
            case DeviceState.Offline:
                Add(MonitoredCondition.Offline, SeverityLevel.Major, "Device reports offline");
                Add(MonitoredCondition.OutOfService, SeverityLevel.Major, "Device is offline");
                break;
            case DeviceState.PoweredOff:
                Add(MonitoredCondition.Offline, SeverityLevel.Major, "Device is powered off");
                Add(MonitoredCondition.OutOfService, SeverityLevel.Major, "Device is powered off");
                break;
            case DeviceState.NoDevice:
                Add(MonitoredCondition.Offline, SeverityLevel.Major, "Device not present");
                Add(MonitoredCondition.OutOfService, SeverityLevel.Major, "Device not present");
                break;
            case DeviceState.HardwareError:
                Add(MonitoredCondition.HardwareError, SeverityLevel.Major, "Device reports a hardware error");
                Add(MonitoredCondition.OutOfService, SeverityLevel.Major, "Device in hardware error");
                break;
            case DeviceState.UserError:
                Add(MonitoredCondition.Warning, SeverityLevel.Warning, "Device reports a user error");
                break;
            case DeviceState.FraudAttempt:
                Add(MonitoredCondition.FraudSuspected, SeverityLevel.Critical, "Device reports a fraud attempt");
                break;
            case DeviceState.PotentialFraud:
                Add(MonitoredCondition.FraudSuspected, SeverityLevel.Critical, "Device reports potential fraud");
                break;
            default:
                Add(MonitoredCondition.Warning, SeverityLevel.Warning, "Device state is unknown");
                break;
        }

        foreach (var signal in status.Signals)
        {
            switch (signal)
            {
                case DeviceSignal.MediaJam:
                    Add(MonitoredCondition.MechanicalError, SeverityLevel.Major, "Media jam");
                    break;
                case DeviceSignal.PaperJam:
                    Add(MonitoredCondition.MechanicalError, SeverityLevel.Major, "Paper jam");
                    break;
                case DeviceSignal.CashUnitFault:
                    Add(MonitoredCondition.MechanicalError, SeverityLevel.Major, "Cash unit or dispenser fault");
                    break;
                case DeviceSignal.CashLow:
                    Add(MonitoredCondition.CashLow, SeverityLevel.Minor, "A cash unit is low");
                    break;
                case DeviceSignal.CashEmpty:
                    Add(MonitoredCondition.CashEmpty, SeverityLevel.Major, "A cash unit is empty");
                    break;
                case DeviceSignal.PaperLow:
                    Add(MonitoredCondition.PaperLow, SeverityLevel.Warning, "Paper is low");
                    break;
                case DeviceSignal.PaperOut:
                    Add(MonitoredCondition.PaperOut, SeverityLevel.Minor, "Paper is out");
                    break;
                case DeviceSignal.Tamper:
                    Add(MonitoredCondition.Tamper, SeverityLevel.Critical, "Tamper detected");
                    break;
                case DeviceSignal.CabinetDoorOpen:
                    Add(MonitoredCondition.DoorOpen, SeverityLevel.Minor, "Cabinet or shield door open");
                    break;
                case DeviceSignal.SafeDoorOpen:
                    Add(MonitoredCondition.SafeOpen, SeverityLevel.Major, "Safe door open");
                    break;
                case DeviceSignal.FraudSuspected:
                    Add(MonitoredCondition.FraudSuspected, SeverityLevel.Critical, "Fraud suspected");
                    break;
                case DeviceSignal.VendorError:
                    Add(MonitoredCondition.HardwareError, SeverityLevel.Major, "Vendor extension reports an error");
                    break;
                case DeviceSignal.RetainBinFull:
                    Add(MonitoredCondition.Warning, SeverityLevel.Minor, "Card retain bin is full");
                    break;
                case DeviceSignal.RetainBinHigh:
                    Add(MonitoredCondition.Warning, SeverityLevel.Warning, "Card retain bin is nearly full");
                    break;
                case DeviceSignal.TonerOut:
                    Add(MonitoredCondition.Warning, SeverityLevel.Minor, "Toner or ink is out");
                    break;
                case DeviceSignal.TonerLow:
                    Add(MonitoredCondition.Warning, SeverityLevel.Warning, "Toner or ink is low");
                    break;
                case DeviceSignal.EncryptorNotReady:
                    Add(MonitoredCondition.Warning, SeverityLevel.Minor, "PIN encryptor is not ready");
                    break;
                case DeviceSignal.VendorWarning:
                    Add(MonitoredCondition.Warning, SeverityLevel.Warning, "Vendor extension reports a warning");
                    break;
                case DeviceSignal.UnrecognizedStatusCode:
                    Add(MonitoredCondition.Warning, SeverityLevel.Warning, "Device reported a status code this version does not recognise");
                    break;
                case DeviceSignal.CashDataUnavailable:
                    Add(MonitoredCondition.Warning, SeverityLevel.Minor, "Cash levels could not be read");
                    break;
            }
        }

        if (status is CashDispenserStatus dispenser && CashAnalysis.CanDispense(dispenser.Units, dispenser.UnitsReported) == false)
        {
            Add(MonitoredCondition.OutOfService, SeverityLevel.Major, "No denomination is available to dispense");
        }

        return [.. findings.Values.OrderByDescending(f => f.Severity).ThenBy(f => f.Condition)];
    }
}

internal static class CashAnalysis
{
    public static bool IsDispensing(CashUnitSnapshot u) => u.Type is CassetteType.Dispense or CassetteType.Recycle or CassetteType.Coin;

    public static bool IsUsable(CashState s) => s is CashState.Ok or CashState.Low or CashState.High or CashState.Full or CashState.Unknown;

    /// <summary>
    /// True when at least one denomination still has a usable unit, false when none has, null when it cannot be judged
    /// (cash list unavailable, or no dispensing units reported). Null never raises Out Of Service: absence of data is not a fault.
    /// </summary>
    public static bool? CanDispense(IReadOnlyList<CashUnitSnapshot> units, bool unitsReported)
    {
        if (!unitsReported)
        {
            return null;
        }

        var dispensing = units.Where(IsDispensing).ToList();
        if (dispensing.Count == 0)
        {
            return null;
        }

        return dispensing.Any(u => IsUsable(u.State));
    }
}
