using Atm360.Api.Contracts;
using Atm360.Api.Security;
using Atm360.Api.Services;
using Atm360.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public static class AlertEndpoints
{
    public static void MapAlertEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/alerts").WithTags("Alerts");
        g.MapGet("/", List).WithName("ListAlerts");
        g.MapGet("/{alertId:guid}", Get).WithName("GetAlert");
        g.MapPost("/{alertId:guid}/acknowledge", (Guid alertId, AcknowledgeRequest? body, HttpContext h, AlertService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Run(AlertCommandKind.Acknowledge, new AlertCommand(AlertCommandKind.Acknowledge, body?.Note, IfMatch: IfMatch(h)), alertId, h, s, o, ct))
            .RequireAuthorization(Policies.Operator).WithName("AcknowledgeAlert");
        g.MapPost("/{alertId:guid}/suppress", (Guid alertId, SuppressRequest body, HttpContext h, AlertService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Run(AlertCommandKind.Suppress, new AlertCommand(AlertCommandKind.Suppress, Reason: body.Reason, Until: body.Until, IfMatch: IfMatch(h)), alertId, h, s, o, ct))
            .RequireAuthorization(Policies.Supervisor).WithName("SuppressAlert");
        g.MapPost("/{alertId:guid}/unsuppress", (Guid alertId, HttpContext h, AlertService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Run(AlertCommandKind.Unsuppress, new AlertCommand(AlertCommandKind.Unsuppress, IfMatch: IfMatch(h)), alertId, h, s, o, ct))
            .RequireAuthorization(Policies.Supervisor).WithName("UnsuppressAlert");
        g.MapPost("/{alertId:guid}/resolve", (Guid alertId, ResolveRequest body, HttpContext h, AlertService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Run(AlertCommandKind.Resolve, new AlertCommand(AlertCommandKind.Resolve, Reason: body.Reason, IfMatch: IfMatch(h)), alertId, h, s, o, ct))
            .RequireAuthorization(Policies.Operator).WithName("ResolveAlert");
        g.MapPost("/{alertId:guid}/reopen", (Guid alertId, ReopenRequest? body, HttpContext h, AlertService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Run(AlertCommandKind.Reopen, new AlertCommand(AlertCommandKind.Reopen, body?.Note, IfMatch: IfMatch(h)), alertId, h, s, o, ct))
            .RequireAuthorization(Policies.Supervisor).WithName("ReopenAlert");
    }

    private static string? IfMatch(HttpContext h) => h.Request.Headers.IfMatch.FirstOrDefault();

    private static async Task<IResult> List(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, CancellationToken ct,
        string? state = null, string? minSeverity = null, string? terminalId = null, string? region = null, int? page = null, int? pageSize = null)
    {
        var visible = ScopeContext.From(http.User, o.Value.Auth).VisibleAtmIds(db);
        var q = db.Alerts.AsNoTracking().Where(a => visible.Contains(a.AtmId));
        if (state is null || state.Equals("Live", StringComparison.OrdinalIgnoreCase))
        {
            q = q.Where(a => a.State <= Ref.AlertState.Suppressed);
        }
        else if (!state.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            if (!RefNames.AlertState.TryParse(state, out var s))
            {
                return ReadEndpoints.Problem(400, "Unknown alert state. Use Live, All, Open, Acknowledged, Suppressed, Resolved or Closed.");
            }

            q = q.Where(a => a.State == s);
        }

        if (minSeverity is not null)
        {
            if (!RefNames.SeverityLevel.TryParse(minSeverity, out var sev))
            {
                return ReadEndpoints.Problem(400, "Unknown severity.");
            }

            q = q.Where(a => a.Severity >= sev);
        }

        if (!string.IsNullOrWhiteSpace(terminalId))
        {
            q = q.Where(a => a.Atm.TerminalId == terminalId);
        }

        if (!string.IsNullOrWhiteSpace(region))
        {
            q = q.Where(a => a.Atm.Region == region);
        }

        var (p, size) = Mapping.Page(page, pageSize, o.Value.Paging);
        var total = await q.CountAsync(ct);
        var rows = await q.Include(a => a.Atm).Include(a => a.Device)
            .OrderByDescending(a => a.Severity).ThenByDescending(a => a.LastSeenUtc).ThenBy(a => a.AlertId)
            .Skip((p - 1) * size).Take(size).ToListAsync(ct);
        return TypedResults.Ok(new PagedResult<AlertDto>(rows.Select(AlertMapper.ToDto).ToList(), total, p, size));
    }

    private static async Task<IResult> Get(Guid alertId, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var a = await db.Alerts.AsNoTracking().Include(x => x.Atm).ThenInclude(x => x.Vendor).Include(x => x.Device).Include(x => x.History)
            .FirstOrDefaultAsync(x => x.AlertUid == alertId, ct);
        if (a is null || !ScopeContext.From(http.User, o.Value.Auth).Allows(a.Atm.Region, a.Atm.Vendor.VendorType))
        {
            return ReadEndpoints.NotFound();
        }

        var dto = AlertMapper.ToDto(a);
        http.Response.Headers.ETag = $"\"{dto.ETag}\"";
        return TypedResults.Ok(new AlertDetailDto(dto, a.History.OrderBy(h => h.AtUtc).ThenBy(h => h.HistoryId)
            .Select(h => new AlertHistoryDto(Mapping.Utc(h.AtUtc), RefNames.AlertAction.Name(h.Action), h.Actor, RefNames.AlertState.Name(h.FromState), RefNames.AlertState.Name(h.ToState), h.Notes)).ToList()));
    }

    private static async Task<IResult> Run(AlertCommandKind kind, AlertCommand cmd, Guid alertId, HttpContext http, AlertService svc, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var scope = ScopeContext.From(http.User, o.Value.Auth);
        var correlation = Guid.TryParse(http.Request.Headers["X-Correlation-Id"].FirstOrDefault(), out var c) ? c : Guid.NewGuid();
        var r = await svc.ExecuteAsync(alertId, cmd, http.User.ActorName(o.Value.Auth), scope, http.Connection.RemoteIpAddress?.ToString(), correlation, ct);
        http.Response.Headers["X-Correlation-Id"] = correlation.ToString();
        switch (r.Status)
        {
            case CommandStatus.Ok:
                http.Response.Headers.ETag = $"\"{r.Alert!.ETag}\"";
                return TypedResults.Ok(r.Alert);
            case CommandStatus.NotFound:
                return ReadEndpoints.NotFound();
            case CommandStatus.Invalid:
                return ReadEndpoints.Problem(400, r.Error ?? "Invalid request.");
            case CommandStatus.PreconditionFailed:
                if (r.Alert is not null)
                {
                    http.Response.Headers.ETag = $"\"{r.Alert.ETag}\"";
                }

                return ReadEndpoints.Problem(412, r.Error ?? "Precondition failed.");
            default:
                return ReadEndpoints.Problem(409, r.Error ?? "Conflict.");
        }
    }
}
