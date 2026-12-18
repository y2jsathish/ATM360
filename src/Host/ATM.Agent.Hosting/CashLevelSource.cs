using Atm360.Agent.Transport;
using Atm360.Api.Contracts;
using Atm360.Devices;
using Atm360.Monitoring;
using Microsoft.Extensions.Options;

namespace Atm360.Agent;

/// <summary>
/// Offers the cash units of every dispenser and recycler the agent monitors. A device whose cash units could not be read, or whose status is stale, is left
/// out: the server then keeps its last known level instead of being told "empty". Reports are offered every <see cref="TransportOptions.CashReportInterval"/>
/// and again until delivered.
/// </summary>
public sealed class CashLevelSource(IDeviceStateReader devices, IOptions<TransportOptions> options, TimeProvider time) : ICashLevelSource
{
    private readonly object _gate = new();
    private DateTimeOffset _lastDelivered = DateTimeOffset.MinValue;
    private DateTimeOffset _lastOffered = DateTimeOffset.MinValue;

    public CashLevelReport? NextReport(DateTimeOffset now)
    {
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

        return new CashLevelReport(now, units, options.Value.SendCashSource ? "Live" : null);
    }

    public void Delivered(CashLevelReport report)
    {
        lock (_gate)
        {
            _lastDelivered = time.GetUtcNow();
        }
    }

    internal static List<CashUnitReportDto> Collect(IEnumerable<DeviceStateEntry> entries)
    {
        var list = new List<CashUnitReportDto>();
        foreach (var e in entries)
        {
            if (e.IsStale || e.Status is not CashDispenserStatus { UnitsReported: true } status || e.DeviceClass is not (DeviceClass.CashDispenser or DeviceClass.CashRecycler))
            {
                continue;
            }

            foreach (var u in status.Units)
            {
                if (u.Maximum <= 0 || u.Count < 0 || u.State == CashState.NotConfigured)
                {
                    continue;   // no capacity means no meaningful level
                }

                list.Add(new CashUnitReportDto(
                    (int)e.DeviceClass, e.DeviceId, u.Number, (int)u.Type, u.Currency is { Length: 3 } c ? c.ToUpperInvariant() : null, u.Denomination, u.Count, u.Maximum,
                    Math.Clamp(u.Minimum, 0, Math.Max(0, u.Maximum - 1)), u.Maximum, (int)u.State));
            }
        }

        return list;
    }
}
