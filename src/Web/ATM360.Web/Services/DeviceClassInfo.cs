namespace Atm360.Web.Services;

/// <summary>Maps the API's vendor-neutral device class names to the CEN/XFS class codes operators know. Add a row to support another class; nothing else changes.</summary>
public static class DeviceClassInfo
{
    private static readonly Dictionary<string, (string Xfs, string Title)> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CardReader"] = ("IDC", "Card reader"),
        ["CashDispenser"] = ("CDM", "Cash dispenser"),
        ["CashRecycler"] = ("CDM", "Cash recycler"),
        ["CashAcceptor"] = ("CIM", "Cash acceptor"),
        ["ReceiptPrinter"] = ("PTR", "Receipt printer"),
        ["SIU"] = ("SIU", "Sensors and indicators"),
        ["PINPad"] = ("PIN", "PIN pad"),
        ["Other"] = ("OTH", "Other"),
    };

    public static string Xfs(string? cls) => cls is not null && Map.TryGetValue(cls, out var m) ? m.Xfs : "?";

    public static string Title(string? cls) => cls is not null && Map.TryGetValue(cls, out var m) ? m.Title : cls ?? "Unknown";

    /// <summary>The five classes of the DN200V lab terminal, in display order. Used only to flag a class the API has not reported.</summary>
    public static readonly string[] Dn200vExpected = ["IDC", "CDM", "CIM", "PTR", "SIU"];

    /// <summary>
    /// Plain-language condition. An Online state is not proof of "no alarms", so the alarm is always stated separately and an unreported state is "Unknown", never "OK".
    /// </summary>
    public static string Condition(string state, string alarm, DateTimeOffset observed, DateTimeOffset now, TimeSpan stale)
    {
        if (now - observed > stale)
        {
            return $"Last report is old ({(now - observed).TotalMinutes:0} min). Condition unknown.";
        }

        return (state, alarm) switch
        {
            ("Online", "Clear") => "Online, alarm clear at last report",
            ("Online", "Unknown") => "Online, alarm state not reported",
            ("Online", _) => $"Online with alarm {alarm}",
            ("Unknown", _) => "Unknown",
            _ => $"{state}, alarm {alarm}",
        };
    }
}
