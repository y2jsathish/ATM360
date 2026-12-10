using Atm360.Api.Live;
using Atm360.Api.Security;
using Atm360.Server.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Hubs;

/// <summary>
/// Live deltas for dashboards. Clients get a snapshot from the REST API and then join groups here. Joining is authorised against the caller's
/// scope on every call: a user can never receive an ATM, region or the whole fleet outside what the REST API would show them.
/// </summary>
[Authorize(Policy = Policies.Viewer, AuthenticationSchemes = Policies.UserScheme)]
public sealed class DashboardHub(Atm360DbContext db, IOptions<ApiOptions> options, ConnectionRegistry registry) : Hub
{
    public const string FleetGroup = LiveGroups.Fleet;

    public static string AtmGroup(string terminalId) => LiveGroups.Atm(terminalId);

    public static string RegionGroup(string region) => LiveGroups.Region(region);

    private ScopeContext Scope => ScopeContext.From(Context.User!, options.Value.Auth);

    public override Task OnConnectedAsync()
    {
        var o = options.Value.Auth;
        registry.Connected(Context.ConnectionId, Context.User?.FindFirst(o.UserNameClaim)?.Value ?? Context.User?.Identity?.Name ?? "unknown");
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        registry.Disconnected(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    private async Task JoinAsync(string group)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, group);
        registry.Joined(Context.ConnectionId, group);
    }

    /// <summary>Whole fleet. Only for callers whose scope is unrestricted.</summary>
    public async Task JoinFleet()
    {
        if (!LiveGroups.CanJoinFleet(Scope))
        {
            throw new HubException("The fleet group needs an unrestricted scope.");
        }

        await JoinAsync(FleetGroup);
    }

    /// <summary>One vendor across the regions the caller may see. A region-restricted caller joins the region and vendor group instead.</summary>
    public async Task JoinVendor(string vendor)
    {
        if (!ScopeContext.VendorNames.TryGetValue(vendor ?? string.Empty, out var vt) || !LiveGroups.CanJoinVendor(Scope, vt))
        {
            throw new HubException("That vendor group is outside your scope.");
        }

        await JoinAsync(LiveGroups.Vendor(vt));
    }

    public async Task JoinRegionVendor(string region, string vendor)
    {
        if (!ScopeContext.VendorNames.TryGetValue(vendor ?? string.Empty, out var vt) || string.IsNullOrWhiteSpace(region) || !LiveGroups.CanJoinRegionVendor(Scope, region, vt))
        {
            throw new HubException("That region and vendor are outside your scope.");
        }

        await JoinAsync(LiveGroups.RegionVendor(region, vt));
    }

    /// <summary>Alerts only: "fleet", "critical", "region:R", "vendor:V" or "region:R:vendor:V". The same scope rules as the groups above.</summary>
    public async Task JoinAlertChannel(string channel)
    {
        if (!LiveGroups.TryAlertChannel(Scope, channel, out var group))
        {
            throw new HubException("That alert channel is outside your scope.");
        }

        await JoinAsync(group);
    }

    public async Task JoinRegion(string region)
    {
        var scope = Scope;
        if (scope.IsVendorRestricted)
        {
            throw new HubException("A vendor-restricted scope cannot join a region group; join the region and vendor group or the ATMs individually.");
        }

        if (!LiveGroups.CanJoinRegion(scope, region))
        {
            throw new HubException("That region is outside your scope.");
        }

        await JoinAsync(RegionGroup(region));
    }

    public async Task JoinAtm(string terminalId)
    {
        var visible = await db.Atms.AsNoTracking().Where(a => a.IsActive && a.TerminalId == terminalId)
            .Select(a => new { a.Region, a.Vendor.VendorType }).FirstOrDefaultAsync(Context.ConnectionAborted);
        if (visible is null || !Scope.Allows(visible.Region, visible.VendorType))
        {
            throw new HubException("Unknown ATM."); // same answer for "does not exist" and "not yours"
        }

        await JoinAsync(AtmGroup(terminalId));
    }

    public async Task Leave(string group)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, group);
        registry.Left(Context.ConnectionId, group);
    }
}
