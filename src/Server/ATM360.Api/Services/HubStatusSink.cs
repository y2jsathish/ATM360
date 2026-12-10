using Atm360.Api.Contracts;
using Atm360.StatusProjection;

namespace Atm360.Api.Services;

/// <summary>Pushes committed status transitions to the dashboard groups of the ATM, its region and the fleet, the same targets as alerts and events.</summary>
public sealed class HubStatusSink(IDashboardNotifier notifier) : IStatusChangeSink
{
    public async Task PublishAsync(IReadOnlyList<AtmStatusChange> changes, CancellationToken ct)
    {
        foreach (var c in changes)
        {
            var dto = new AtmStatusChangedDto(
                c.TerminalId,
                c.Region,
                RefNames.ConnectivityState.Name((byte)c.Previous.Connectivity),
                RefNames.ConnectivityState.Name((byte)c.Current.Connectivity),
                RefNames.OperationalState.Name((byte)c.Previous.Operational),
                RefNames.OperationalState.Name((byte)c.Current.Operational),
                c.Current.Reason,
                c.HealthState is { } h ? RefNames.HealthState.Name(h) : null,
                new DateTimeOffset(c.AtUtc, TimeSpan.Zero));
            await notifier.AtmStatusChangedAsync(c.TerminalId, c.Region, c.VendorType, dto, ct);
        }
    }
}
