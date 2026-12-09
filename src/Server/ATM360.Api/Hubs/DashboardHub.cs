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
public sealed class DashboardHub(Atm360DbContext db, IOptions<ApiOptions> options) : Hub
{
    public const string FleetGroup = "fleet";

    public static string AtmGroup(string terminalId) => "atm:" + terminalId.ToUpperInvariant();

    public static string RegionGroup(string region) => "region:" + region.ToUpperInvariant();

    private ScopeContext Scope => ScopeContext.From(Context.User!, options.Value.Auth);

    /// <summary>Whole fleet. Only for callers whose scope is unrestricted.</summary>
    public async Task JoinFleet()
    {
        if (!Scope.All)
        {
            throw new HubException("The fleet group needs an unrestricted scope.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, FleetGroup);
    }

    public async Task JoinRegion(string region)
    {
        var scope = Scope;
        if (scope.IsVendorRestricted)
        {
            throw new HubException("A vendor-restricted scope cannot join a region group; join the ATMs individually.");
        }

        if (!scope.All && !scope.Regions.Contains(region))
        {
            throw new HubException("That region is outside your scope.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, RegionGroup(region));
    }

    public async Task JoinAtm(string terminalId)
    {
        var visible = await db.Atms.AsNoTracking().Where(a => a.IsActive && a.TerminalId == terminalId)
            .Select(a => new { a.Region, a.Vendor.VendorType }).FirstOrDefaultAsync(Context.ConnectionAborted);
        if (visible is null || !Scope.Allows(visible.Region, visible.VendorType))
        {
            throw new HubException("Unknown ATM."); // same answer for "does not exist" and "not yours"
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, AtmGroup(terminalId));
    }

    public Task Leave(string group) => Groups.RemoveFromGroupAsync(Context.ConnectionId, group);
}
