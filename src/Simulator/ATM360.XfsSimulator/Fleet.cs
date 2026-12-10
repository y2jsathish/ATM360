using System.Globalization;
using System.Text;
using System.Text.Json;
using Atm360.Devices;

namespace Atm360.XfsSimulator;

public sealed record FleetSpec
{
    public int Count { get; init; } = 100;

    public int Seed { get; init; } = 1;

    public string Prefix { get; init; } = "SIM";

    public IReadOnlyList<string> Regions { get; init; } = ["Dubai", "Abu Dhabi", "Sharjah", "Northern Emirates"];

    /// <summary>Share of ATMs per vendor. Weights, not percentages; they need not add up to 1.</summary>
    public IReadOnlyDictionary<VendorType, double> VendorMix { get; init; } = new Dictionary<VendorType, double>
    {
        [VendorType.DieboldNixdorf] = 1, [VendorType.NCR] = 1, [VendorType.Hyosung] = 1, [VendorType.GRG] = 1, [VendorType.OKI] = 1,
    };

    /// <summary>Share of ATMs that have a cash recycler instead of a cash-out dispenser.</summary>
    public double RecyclerShare { get; init; } = 0.3;

    /// <summary>Share of ATMs that also carry a barcode reader, a camera and a stand-alone deposit module (the devices ATM360 does not monitor).</summary>
    public double UnmonitoredDevicesShare { get; init; } = 0.2;
}

/// <summary>Builds a reproducible fleet: the same spec and seed always give the same ATMs, vendors, regions and devices.</summary>
public static class FleetGenerator
{
    public static IReadOnlyList<SimAtm> Generate(FleetSpec spec, ISimClock clock)
    {
        if (spec.Count is < 1 or > 100_000)
        {
            throw new ArgumentOutOfRangeException(nameof(spec), "Count must be between 1 and 100000.");
        }

        var rnd = new Random(spec.Seed);
        var vendors = spec.VendorMix.Where(kv => kv.Value > 0).OrderBy(kv => (int)kv.Key).ToList();
        var total = vendors.Sum(kv => kv.Value);
        var atms = new List<SimAtm>(spec.Count);
        for (var i = 1; i <= spec.Count; i++)
        {
            var pick = rnd.NextDouble() * total;
            var vendor = vendors[^1].Key;
            foreach (var (v, w) in vendors)
            {
                if (pick < w)
                {
                    vendor = v;
                    break;
                }

                pick -= w;
            }

            var region = spec.Regions[rnd.Next(spec.Regions.Count)];
            var recycler = rnd.NextDouble() < spec.RecyclerShare;
            var extras = rnd.NextDouble() < spec.UnmonitoredDevicesShare;
            var terminal = spec.Prefix + i.ToString("D5", CultureInfo.InvariantCulture);
            atms.Add(new SimAtm(terminal, region, vendor, Devices(recycler, extras), clock, spec.Seed));
        }

        return atms;
    }

    private static IEnumerable<SimDevice> Devices(bool recycler, bool extras)
    {
        yield return new SimDevice { DeviceId = "IDC1", Class = DeviceClass.CardReader };
        var cash = new SimDevice { DeviceId = recycler ? "CRS1" : "CDM1", Class = recycler ? DeviceClass.CashRecycler : DeviceClass.CashDispenser };
        var type = recycler ? CassetteType.Recycle : CassetteType.Dispense;
        int[] faces = recycler ? [50, 100, 200, 500] : [100, 200, 500];
        for (var n = 0; n < faces.Length; n++)
        {
            cash.Cassettes.Add(new SimCassette { Number = n + 1, Type = type, Currency = "AED", FaceValue = faces[n], Capacity = 2000, LowThreshold = 200, HighThreshold = 1800, Count = 1600 });
        }

        cash.Cassettes.Add(new SimCassette { Number = faces.Length + 1, Type = CassetteType.Reject, Currency = "AED", FaceValue = 0, Capacity = 500, LowThreshold = 0, HighThreshold = 450, Count = 10 });
        yield return cash;
        yield return new SimDevice { DeviceId = "PTR1", Class = DeviceClass.ReceiptPrinter };
        yield return new SimDevice { DeviceId = "PIN1", Class = DeviceClass.PinPad };
        yield return new SimDevice { DeviceId = "SIU1", Class = DeviceClass.Siu };
        if (extras)
        {
            yield return new SimDevice { DeviceId = "BCR1", Class = DeviceClass.Other, Kind = "BarcodeReader" };
            yield return new SimDevice { DeviceId = "CAM1", Class = DeviceClass.Other, Kind = "Camera" };
            yield return new SimDevice { DeviceId = "CIM1", Class = DeviceClass.Other, Kind = "Deposit" };
        }
    }
}

/// <summary>
/// SQL that registers a fleet in the ATM360 database so its agents can report. Set-based (one INSERT per table from JSON), re-runnable (existing terminals are
/// skipped) and free of credentials. Run it as a database administrator in a lab database only.
/// </summary>
public static class Provisioning
{
    public static string Script(IEnumerable<SimAtm> atms)
    {
        var list = atms.ToList();
        var atmJson = JsonSerializer.Serialize(list.Select(a => new { t = a.TerminalId, v = (int)a.Vendor, r = a.Region }));
        var devJson = JsonSerializer.Serialize(list.SelectMany(a => a.Devices.Where(d => d.Monitored).Select(d => new { t = a.TerminalId, c = (int)d.Class, n = d.DeviceId })));
        var sb = new StringBuilder();
        sb.AppendLine("-- ATM360 XFS simulator fleet provisioning. Lab databases only. Safe to re-run.");
        sb.AppendLine("SET NOCOUNT ON;");
        sb.Append("DECLARE @atms NVARCHAR(MAX) = N'").Append(Esc(atmJson)).AppendLine("';");
        sb.Append("DECLARE @devs NVARCHAR(MAX) = N'").Append(Esc(devJson)).AppendLine("';");
        sb.AppendLine("""
            INSERT core.ATM (TerminalId, VendorId, Model, Branch, City, Region, Operational, Connectivity, Country)
            SELECT j.t, v.VendorId, N'SimModel', N'Simulated ' + j.t, j.r, j.r, 0, 0, N'AE'
            FROM OPENJSON(@atms) WITH (t NVARCHAR(32) '$.t', v INT '$.v', r NVARCHAR(100) '$.r') j
            JOIN core.ATMVendor v ON v.VendorType = j.v
            WHERE NOT EXISTS (SELECT 1 FROM core.ATM a WHERE a.TerminalId = j.t);

            INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName, Manufacturer, Model)
            SELECT a.AtmId, j.c, j.n, N'Simulator', N'SimDevice'
            FROM OPENJSON(@devs) WITH (t NVARCHAR(32) '$.t', c INT '$.c', n NVARCHAR(64) '$.n') j
            JOIN core.ATM a ON a.TerminalId = j.t
            WHERE NOT EXISTS (SELECT 1 FROM core.ATMDevice d WHERE d.AtmId = a.AtmId AND d.DeviceClass = j.c AND d.LogicalName = j.n);

            SELECT COUNT(*) AS SimulatedAtms FROM core.ATM WHERE TerminalId IN (SELECT t FROM OPENJSON(@atms) WITH (t NVARCHAR(32) '$.t'));
            """);
        return sb.ToString();
    }

    /// <summary>Removes a simulated fleet again (matching the prefix). Refuses any other terminal id.</summary>
    public static string Cleanup(string prefix)
    {
        if (prefix.Length < 3 || !prefix.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("The prefix must be at least three letters or digits.", nameof(prefix));
        }

        return $"""
            -- Removes simulator ATMs whose terminal id starts with '{prefix}'. Lab databases only.
            DECLARE @ids TABLE (AtmId INT PRIMARY KEY);
            INSERT @ids SELECT AtmId FROM core.ATM WHERE TerminalId LIKE N'{prefix}%';
            SELECT COUNT(*) AS WillRemove FROM @ids;
            -- Child tables reference AtmId or DeviceId; delete from the leaves up. Extend this list if your database has more.
            DELETE FROM alr.Alerts WHERE AtmId IN (SELECT AtmId FROM @ids);
            DELETE FROM evt.HardwareEvents WHERE AtmId IN (SELECT AtmId FROM @ids);
            DELETE FROM core.CashCassette WHERE DeviceId IN (SELECT DeviceId FROM core.ATMDevice WHERE AtmId IN (SELECT AtmId FROM @ids));
            DELETE FROM core.DeviceStatus WHERE DeviceId IN (SELECT DeviceId FROM core.ATMDevice WHERE AtmId IN (SELECT AtmId FROM @ids));
            DELETE FROM core.ATMDevice WHERE AtmId IN (SELECT AtmId FROM @ids);
            DELETE FROM core.ATMHealth WHERE AtmId IN (SELECT AtmId FROM @ids);
            DELETE FROM core.Heartbeat WHERE AtmId IN (SELECT AtmId FROM @ids);
            DELETE FROM core.ATM WHERE AtmId IN (SELECT AtmId FROM @ids);
            """;
    }

    private static string Esc(string s) => s.Replace("'", "''", StringComparison.Ordinal);
}
