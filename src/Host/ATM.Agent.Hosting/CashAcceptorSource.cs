using Atm360.Agent.Transport;
using Atm360.Api.Contracts;
using Atm360.Devices;
using Atm360.Monitoring;
using Microsoft.Extensions.Options;

namespace Atm360.Agent;

/// <summary>
/// Offers the cash units of every cash-in module (CIM) the agent monitors, taken from the status the agent already reads. Nothing is read from the device here and no
/// command is sent. A module whose units were not read in this status, a stale status, a unit that failed decoding and a duplicate logical number are left out: the
/// server then keeps its last known values and nothing is reported as empty because it was unknown. Counts are never converted to a money value.
/// </summary>
public sealed class CashAcceptorSource(IDeviceStateReader devices, IOptions<TransportOptions> options, TimeProvider time) : ICashAcceptorSource
{
    private const int MaxUnits = 64;
    private readonly object _gate = new();
    private DateTimeOffset _lastDelivered = DateTimeOffset.MinValue;
    private DateTimeOffset _lastOffered = DateTimeOffset.MinValue;

    public CashAcceptorReport? NextReport(DateTimeOffset now)
    {
        if (!options.Value.PublishCashAcceptorUnits)
        {
            return null;
        }

        lock (_gate)
        {
            var interval = options.Value.CashReportInterval;
            if (now - _lastDelivered < interval || now - _lastOffered < TimeSpan.FromSeconds(Math.Min(30, interval.TotalSeconds)))
            {
                return null;
            }
        }

        var units = Collect(devices.GetAll());
        if (units.Count == 0)
        {
            return null;
        }

        lock (_gate)
        {
            _lastOffered = now;
        }

        return new CashAcceptorReport(now, units, options.Value.SendCashSource ? "Live" : null);
    }

    public void Delivered(CashAcceptorReport report)
    {
        lock (_gate)
        {
            _lastDelivered = time.GetUtcNow();
        }
    }

    internal static List<CashAcceptorUnitDto> Collect(IEnumerable<DeviceStateEntry> entries)
    {
        var list = new List<CashAcceptorUnitDto>();
        var seen = new HashSet<(string, int)>();
        foreach (var e in entries)
        {
            if (e.IsStale || e.DeviceClass != DeviceClass.CashAcceptor || e.Status is not CashAcceptorStatus { CashUnitsReported: true } status)
            {
                continue;
            }

            foreach (var u in status.Units)
            {
                if (!u.Decoded || u.LogicalNumber is < 0 or > short.MaxValue || list.Count >= MaxUnits || !seen.Add((e.DeviceId, u.LogicalNumber)))
                {
                    continue;
                }

                list.Add(new CashAcceptorUnitDto(
                    e.DeviceId,
                    u.LogicalNumber,
                    u.PhysicalUnitId is { Length: > 0 and <= 32 } pid ? pid : null,
                    UnitTypeName(u.UnitType),
                    u.Currency is { Length: 3 } c && c.All(ch => ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z') ? c.ToUpperInvariant() : null,
                    u.Denomination is >= 1 and <= 1_000_000 ? (int)u.Denomination.Value : null,
                    u.NoteCount is >= 0 and <= 10_000_000 ? u.NoteCount : null,
                    null,   // a CIM reports no capacity: the server stores null and shows n/a
                    u.Minimum is >= 0 and <= 10_000_000 ? u.Minimum : null,
                    (int)u.Status));
            }
        }

        return list;
    }

    /// <summary>The server's vocabulary (CashIn, Recycle, Retract, Reject, Cassette, Unknown). A type it has no word for is Unknown, not a guess.</summary>
    internal static string UnitTypeName(CassetteType type) => type switch
    {
        CassetteType.Deposit => "CashIn",
        CassetteType.Recycle => "Recycle",
        CassetteType.Retract => "Retract",
        CassetteType.Reject => "Reject",
        CassetteType.Dispense => "Cassette",
        _ => "Unknown",
    };
}
