using Atm360.Api.Contracts;
using Atm360.Api.Hubs;
using Atm360.Api.Live;
using Microsoft.AspNetCore.SignalR;

namespace Atm360.Api.Services;

/// <summary>Pushes changes to dashboards. Failures never affect the commit that caused them.</summary>
public interface IDashboardNotifier
{
    Task AlertChangedAsync(string terminalId, string region, byte vendorType, AlertDto alert, CancellationToken ct);

    Task EventsAcceptedAsync(string terminalId, string region, byte vendorType, IReadOnlyList<EventDto> events, CancellationToken ct);

    Task AtmStatusChangedAsync(string terminalId, string region, byte vendorType, AtmStatusChangedDto change, CancellationToken ct);

    /// <summary>A remote operations command was created or changed state (Phase 17J). Implementations that do not push simply ignore it.</summary>
    Task CommandChangedAsync(string terminalId, string region, byte vendorType, CommandDto command, CancellationToken ct) => Task.CompletedTask;

    /// <summary>An agent heartbeat was accepted. Additive: implementations that do not push ignore it.</summary>
    Task HeartbeatSeenAsync(string terminalId, string region, byte vendorType, HeartbeatSeenDto heartbeat, CancellationToken ct) => Task.CompletedTask;

    /// <summary>The server-side health scorer stored a different score or state for an ATM.</summary>
    Task HealthChangedAsync(string terminalId, string region, byte vendorType, HealthChangedDto change, CancellationToken ct) => Task.CompletedTask;
}

public sealed class NullDashboardNotifier : IDashboardNotifier
{
    public Task AlertChangedAsync(string terminalId, string region, byte vendorType, AlertDto alert, CancellationToken ct) => Task.CompletedTask;

    public Task EventsAcceptedAsync(string terminalId, string region, byte vendorType, IReadOnlyList<EventDto> events, CancellationToken ct) => Task.CompletedTask;

    public Task AtmStatusChangedAsync(string terminalId, string region, byte vendorType, AtmStatusChangedDto change, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Sends to the clients this process (or, with a Redis or Azure backplane, the whole cluster) holds. The groups are decided in <see cref="LiveGroups"/>.</summary>
public interface IHubDelivery
{
    Task SendAsync(IReadOnlyList<string> groups, string method, object payload, CancellationToken ct);
}

public sealed class HubDelivery(IHubContext<DashboardHub> hub) : IHubDelivery
{
    public Task SendAsync(IReadOnlyList<string> groups, string method, object payload, CancellationToken ct) =>
        groups.Count == 0 ? Task.CompletedTask : hub.Clients.Groups(groups).SendAsync(method, payload, ct);
}

/// <summary>
/// The default notifier: deliver through the hub. With no backplane that reaches this process's clients only; with Redis or Azure SignalR it reaches every
/// node's clients, including from the agent site, which holds no hub of its own.
/// </summary>
public sealed class HubDashboardNotifier(IHubDelivery delivery) : IDashboardNotifier
{
    public Task AlertChangedAsync(string terminalId, string region, byte vendorType, AlertDto alert, CancellationToken ct) =>
        delivery.SendAsync(LiveGroups.ForAlert(terminalId, region, vendorType, string.Equals(alert.Severity, "Critical", StringComparison.Ordinal)), LiveMethods.AlertChanged, alert, ct);

    public Task CommandChangedAsync(string terminalId, string region, byte vendorType, CommandDto command, CancellationToken ct) =>
        delivery.SendAsync(LiveGroups.ForAlert(terminalId, region, vendorType, false), LiveMethods.CommandChanged, command, ct);

    public Task HeartbeatSeenAsync(string terminalId, string region, byte vendorType, HeartbeatSeenDto heartbeat, CancellationToken ct) =>
        delivery.SendAsync(LiveGroups.ForEvent(terminalId, region, vendorType), LiveMethods.HeartbeatSeen, heartbeat, ct);

    public Task HealthChangedAsync(string terminalId, string region, byte vendorType, HealthChangedDto change, CancellationToken ct) =>
        delivery.SendAsync(LiveGroups.ForEvent(terminalId, region, vendorType), LiveMethods.HealthChanged, change, ct);

    public Task EventsAcceptedAsync(string terminalId, string region, byte vendorType, IReadOnlyList<EventDto> events, CancellationToken ct) =>
        events.Count == 0 ? Task.CompletedTask : delivery.SendAsync(LiveGroups.ForEvent(terminalId, region, vendorType), LiveMethods.EventsAccepted, events, ct);

    public Task AtmStatusChangedAsync(string terminalId, string region, byte vendorType, AtmStatusChangedDto change, CancellationToken ct) =>
        delivery.SendAsync(LiveGroups.ForEvent(terminalId, region, vendorType), LiveMethods.AtmStatusChanged, change, ct);
}

public static class LiveMethods
{
    public const string AlertChanged = "AlertChanged";
    public const string EventsAccepted = "EventsAccepted";
    public const string AtmStatusChanged = "AtmStatusChanged";
    public const string CommandChanged = "CommandChanged";
    public const string HeartbeatSeen = "HeartbeatSeen";
    public const string HealthChanged = "HealthChanged";
}
