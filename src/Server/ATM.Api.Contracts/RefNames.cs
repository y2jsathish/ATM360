namespace Atm360.Api.Contracts;

/// <summary>
/// Names for the ref.* tables, so the API speaks in names and clients never hard-code numbers. The values are the contract with the Phase 3 seed
/// data, and an integration test compares every map with the deployed ref tables.
/// </summary>
public static class RefNames
{
    public static readonly IReadOnlyDictionary<byte, string> VendorType = Map("Unknown", "DieboldNixdorf", "NCR", "Hyosung", "GRG", "OKI", "GenericXfs");
    public static readonly IReadOnlyDictionary<byte, string> DeviceState = Map("Unknown", "Online", "Offline", "PoweredOff", "NoDevice", "HardwareError", "UserError", "Busy", "FraudAttempt", "PotentialFraud");
    public static readonly IReadOnlyDictionary<byte, string> AlarmState = Map("Unknown", "Clear", "Raised", "Acknowledged", "Latched");
    public static readonly IReadOnlyDictionary<byte, string> CashState = Map("Unknown", "Ok", "Low", "Empty", "High", "Full", "Inoperative", "Missing", "NotConfigured", "Manipulated");
    public static readonly IReadOnlyDictionary<byte, string> HealthState = Map("Unknown", "Healthy", "Degraded", "Critical");
    public static readonly IReadOnlyDictionary<byte, string> ConnectivityState = Map("Unknown", "Connected", "Silent", "Disconnected");
    public static readonly IReadOnlyDictionary<byte, string> OperationalState = Map("Unknown", "InService", "Degraded", "OutOfService", "Maintenance");
    public static readonly IReadOnlyDictionary<byte, string> DeviceClass = new Dictionary<byte, string> { [1] = "CardReader", [2] = "CashDispenser", [3] = "CashRecycler", [4] = "ReceiptPrinter", [5] = "PINPad", [6] = "SIU", [7] = "Other", [8] = "CashAcceptor" };
    public static readonly IReadOnlyDictionary<byte, string> SeverityLevel = new Dictionary<byte, string> { [1] = "Info", [2] = "Warning", [3] = "Minor", [4] = "Major", [5] = "Critical" };
    public static readonly IReadOnlyDictionary<byte, string> AlertState = new Dictionary<byte, string> { [1] = "Open", [2] = "Acknowledged", [3] = "Suppressed", [4] = "Resolved", [5] = "Closed" };
    public static readonly IReadOnlyDictionary<byte, string> AlertAction = new Dictionary<byte, string>
    {
        [1] = "Raised", [2] = "OccurrenceAdded", [3] = "Escalated", [4] = "Acknowledged", [5] = "Suppressed", [6] = "Unsuppressed", [7] = "Resolved", [8] = "Closed", [9] = "AutoResolved", [10] = "Reopened", [11] = "Assigned", [12] = "Unassigned", [13] = "Commented",
    };

    public static readonly IReadOnlyDictionary<byte, string> CassetteType = new Dictionary<byte, string> { [0] = "Unknown", [1] = "Dispense", [2] = "Recycle", [3] = "Deposit", [4] = "Reject", [5] = "Retract", [6] = "Coin" };
    public static readonly IReadOnlyDictionary<byte, string> EventClass = Map("Unknown", "System", "Service", "Execute", "User", "Agent");
    public static readonly IReadOnlyDictionary<byte, string> SiteCriticality = Map("Standard", "High", "Critical");

    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<byte, string>> All = new Dictionary<string, IReadOnlyDictionary<byte, string>>
    {
        ["vendorType"] = VendorType, ["deviceState"] = DeviceState, ["alarmState"] = AlarmState, ["cashState"] = CashState,
        ["healthState"] = HealthState, ["connectivity"] = ConnectivityState, ["operational"] = OperationalState, ["deviceClass"] = DeviceClass,
        ["severity"] = SeverityLevel, ["alertState"] = AlertState, ["alertAction"] = AlertAction, ["eventClass"] = EventClass, ["siteCriticality"] = SiteCriticality, ["cassetteType"] = CassetteType,
    };

    public static string Name(this IReadOnlyDictionary<byte, string> map, byte value) =>
        map.TryGetValue(value, out var n) ? n : value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string? Name(this IReadOnlyDictionary<byte, string> map, byte? value) => value is null ? null : map.Name(value.Value);

    /// <summary>Accepts a name (any case) or a number.</summary>
    public static bool TryParse(this IReadOnlyDictionary<byte, string> map, string? text, out byte value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var (k, v) in map)
        {
            if (string.Equals(v, text, StringComparison.OrdinalIgnoreCase))
            {
                value = k;
                return true;
            }
        }

        return byte.TryParse(text, out value) && map.ContainsKey(value);
    }

    private static IReadOnlyDictionary<byte, string> Map(params string[] names) =>
        names.Select((n, i) => (n, i)).ToDictionary(x => (byte)x.i, x => x.n);
}
