using Atm360.Api.Contracts;
using Atm360.Api.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Atm360.Api.Services;

/// <summary>Pushes changes to dashboards. Failures never affect the commit that caused them.</summary>
public interface IDashboardNotifier
{
    Task AlertChangedAsync(string terminalId, string region, byte vendorType, AlertDto alert, CancellationToken ct);

    Task EventsAcceptedAsync(string terminalId, string region, byte vendorType, IReadOnlyList<EventDto> events, CancellationToken ct);

    Task AtmStatusChangedAsync(string terminalId, string region, byte vendorType, AtmStatusChangedDto change, CancellationToken ct);
}

public sealed class NullDashboardNotifier : IDashboardNotifier
{
    public Task AlertChangedAsync(string terminalId, string region, byte vendorType, AlertDto alert, CancellationToken ct) => Task.CompletedTask;

    public Task EventsAcceptedAsync(string terminalId, string region, byte vendorType, IReadOnlyList<EventDto> events, CancellationToken ct) => Task.CompletedTask;

    public Task AtmStatusChangedAsync(string terminalId, string region, byte vendorType, AtmStatusChangedDto change, CancellationToken ct) => Task.CompletedTask;
}

public sealed class HubDashboardNotifier(IHubContext<DashboardHub> hub) : IDashboardNotifier
{
    public Task AlertChangedAsync(string terminalId, string region, byte vendorType, AlertDto alert, CancellationToken ct) =>
        Task.WhenAll(Targets(terminalId, region).Select(g => hub.Clients.Group(g).SendAsync("AlertChanged", alert, ct)));

    public Task EventsAcceptedAsync(string terminalId, string region, byte vendorType, IReadOnlyList<EventDto> events, CancellationToken ct) =>
        events.Count == 0 ? Task.CompletedTask : Task.WhenAll(Targets(terminalId, region).Select(g => hub.Clients.Group(g).SendAsync("EventsAccepted", events, ct)));

    public Task AtmStatusChangedAsync(string terminalId, string region, byte vendorType, AtmStatusChangedDto change, CancellationToken ct) =>
        Task.WhenAll(Targets(terminalId, region).Select(g => hub.Clients.Group(g).SendAsync("AtmStatusChanged", change, ct)));

    // Region groups carry no vendor filter, so only users without a vendor restriction may join them (see DashboardHub). Vendor-restricted users join per ATM.
    private static IEnumerable<string> Targets(string terminalId, string region) =>
        [DashboardHub.AtmGroup(terminalId), DashboardHub.RegionGroup(region), DashboardHub.FleetGroup];
}
