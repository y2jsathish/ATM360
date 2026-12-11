using Atm360.Api.Security;
using Atm360.OperationsAnalytics;
using Atm360.RemoteOperations;
using Atm360.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

/// <summary>
/// Operational analytics (Phase 17O). Read-only, Supervisor and above, and limited to the viewer's region and vendor scope. The inputs are read here and the numbers are computed by the pure
/// <see cref="OperationsAnalyticsCalculator"/>. Commands are the newest 5000 in the window; alerts and events are capped, and the report says so when a cap was hit.
/// </summary>
public static class OperationsAnalyticsEndpoints
{
    private const int Cap = 20_000;

    public static void MapOperationsAnalyticsEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/operations/analytics", Report).RequireAuthorization(Policies.Supervisor).WithTags("Remote operations").WithName("GetOperationsAnalytics");
    }

    private static async Task<IResult> Report(HttpContext h, ICommandStore commands, Atm360DbContext db, IOptions<ApiOptions> o, TimeProvider time, CancellationToken ct, int? days = null, int? top = null)
    {
        var d = Math.Clamp(days ?? 30, 1, 365);
        var now = time.GetUtcNow();
        var from = now.AddDays(-d);
        var who = OperationsEndpoints.Identity(h, o.Value.Auth);
        var notes = new List<string>();

        var cmds = (await commands.ListAsync(null, null, 5000, ct)).Where(c => c.CreatedUtc >= from && who.InScope(c.Region, c.Vendor)).ToList();
        if (cmds.Count >= 5000)
        {
            notes.Add("Only the newest 5000 commands were read; older ones in this window are not counted.");
        }

        var fromUtc = from.UtcDateTime;
        var alertRows = await db.Alerts.AsNoTracking().Where(a => a.FirstSeenUtc >= fromUtc)
            .Select(a => new { a.Atm.TerminalId, a.Atm.Region, Vendor = a.Atm.Vendor.VendorType, a.AlertType, a.FirstSeenUtc, a.ResolvedUtc })
            .OrderByDescending(a => a.FirstSeenUtc).Take(Cap).ToListAsync(ct);
        if (alertRows.Count >= Cap)
        {
            notes.Add($"Only the newest {Cap} alerts were read.");
        }

        var incidents = alertRows.Where(a => who.InScope(a.Region, (VendorFamily)a.Vendor))
            .Select(a => new IncidentSample(a.TerminalId, a.AlertType, new DateTimeOffset(DateTime.SpecifyKind(a.FirstSeenUtc, DateTimeKind.Utc)), a.ResolvedUtc is { } r ? new DateTimeOffset(DateTime.SpecifyKind(r, DateTimeKind.Utc)) : null)).ToList();

        var healRows = await (from e in db.Events.AsNoTracking()
                              where e.OccurredUtc >= fromUtc && e.EventType == "ConditionRaised" && e.Attributes != null && e.Attributes.Contains("SelfHealingAction")
                              join a in db.Atms.AsNoTracking() on e.AtmId equals a.AtmId
                              select new { a.TerminalId, a.Region, Vendor = a.Vendor.VendorType, e.Attributes, e.OccurredUtc }).OrderByDescending(e => e.OccurredUtc).Take(Cap).ToListAsync(ct);
        var healing = healRows.Where(e => who.InScope(e.Region, (VendorFamily)e.Vendor))
            .Select(e => HealingParser.TryParse(e.TerminalId, e.Attributes!, new DateTimeOffset(DateTime.SpecifyKind(e.OccurredUtc, DateTimeKind.Utc)))).OfType<HealingSample>().ToList();

        var crashRows = await (from e in db.Events.AsNoTracking()
                              where e.OccurredUtc >= fromUtc && e.EventType == "UncleanShutdownDetected"
                              join a in db.Atms.AsNoTracking() on e.AtmId equals a.AtmId
                              select new { a.TerminalId, a.Region, Vendor = a.Vendor.VendorType, e.OccurredUtc }).OrderByDescending(e => e.OccurredUtc).Take(Cap).ToListAsync(ct);
        var crashes = crashRows.Where(e => who.InScope(e.Region, (VendorFamily)e.Vendor))
            .Select(e => new AgentCrashSample(e.TerminalId, new DateTimeOffset(DateTime.SpecifyKind(e.OccurredUtc, DateTimeKind.Utc)))).ToList();

        var report = OperationsAnalyticsCalculator.Compute(new AnalyticsInput(from, now, cmds, incidents, healing, crashes, top ?? 10));
        return TypedResults.Ok(report with { Notes = [.. report.Notes, .. notes] });
    }
}
