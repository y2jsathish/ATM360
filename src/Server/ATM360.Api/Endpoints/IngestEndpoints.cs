using System.Security.Claims;
using Atm360.Api.Contracts;
using Atm360.Api.Security;
using Atm360.Api.Services;
using Atm360.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

/// <summary>Category for log lines written by the heartbeat endpoint.</summary>
public sealed class HeartbeatLog;

public static class IngestEndpoints
{
    public const string TerminalClaim = "atm360_terminal";

    public static void MapIngestEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/ingest").WithTags("Agent ingest").RequireAuthorization(Policies.Agent).RequireRateLimiting("ingest");
        g.MapPost("/events", Events).WithName("IngestEvents");
        g.MapPost("/heartbeat", Heartbeat).WithName("IngestHeartbeat");
        g.MapHostIngestEndpoints();
        g.MapCashIngestEndpoints();
        g.MapCashAcceptorIngestEndpoints();
    }

    private static async Task<IResult> Events(IngestEventsRequest body, HttpContext http, EventIngestService svc, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var bad = Check(body.TerminalId, http.User);
        if (bad is not null)
        {
            return bad;
        }

        var max = o.Value.Ingest.MaxBatchSize;
        if (body.Events is null || body.Events.Count == 0 || body.Events.Count > max)
        {
            return ReadEndpoints.Problem(400, $"A batch must hold between 1 and {max} events.");
        }

        var outcome = await svc.IngestAsync(body.TerminalId, body.Events, ct);
        return outcome.Found ? TypedResults.Ok(outcome.Result) : ReadEndpoints.NotFound();
    }

    private static async Task<IResult> Heartbeat(HeartbeatRequest body, HttpContext http, Atm360DbContext db, IDashboardNotifier notifier, ILogger<HeartbeatLog> log, TimeProvider time, CancellationToken ct)
    {
        var bad = Check(body.TerminalId, http.User);
        if (bad is not null)
        {
            return bad;
        }

        var atm = await db.Atms.AsNoTracking().Where(a => a.TerminalId == body.TerminalId && a.IsActive).Select(a => new { a.AtmId, a.Region, a.Vendor.VendorType }).FirstOrDefaultAsync(ct);
        if (atm is null)
        {
            return ReadEndpoints.NotFound();
        }

        var id = atm.AtmId;
        if (body.Sequence < 0 || body.BufferedEventCount < 0 || body.UptimeSeconds < 0)
        {
            return ReadEndpoints.Problem(400, "Counters cannot be negative.");
        }

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"EXEC core.usp_UpsertHeartbeat @AtmId={id}, @AgentSequence={body.Sequence}, @SessionId={body.SessionId}, @AgentUptimeSeconds={body.UptimeSeconds}, @BufferedEventCount={body.BufferedEventCount}, @ClockOffsetMs={body.ClockOffsetMs}", ct);
        var now = time.GetUtcNow();
        try
        {
            await notifier.HeartbeatSeenAsync(body.TerminalId, atm.Region, atm.VendorType, new HeartbeatSeenDto(body.TerminalId, atm.Region, now, body.Sequence), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Pushing a heartbeat to dashboards failed; the heartbeat itself was stored.");
        }

        return TypedResults.Ok(new HeartbeatResult(now));
    }

    /// <summary>An agent may only write for the terminal its certificate names.</summary>
    private static IResult? Check(string? terminalId, ClaimsPrincipal user)
    {
        if (string.IsNullOrWhiteSpace(terminalId) || terminalId.Length > 32)
        {
            return ReadEndpoints.Problem(400, "TerminalId is required.");
        }

        return string.Equals(user.FindFirstValue(TerminalClaim), terminalId, StringComparison.OrdinalIgnoreCase)
            ? null
            : ReadEndpoints.Problem(403, "The certificate does not belong to this terminal.");
    }
}
