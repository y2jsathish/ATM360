using Atm360.Api.Contracts;
using Atm360.Api.Security;
using Atm360.Api.Services;
using Atm360.Server.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public static class ReadEndpoints
{
    public static void MapReadEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/reference", () => TypedResults.Ok(new ReferenceDto(RefNames.All))).WithName("GetReference").WithTags("Reference");

        api.MapGet("/fleet/summary", FleetSummary).WithName("GetFleetSummary").WithTags("Fleet");
        api.MapGet("/fleet/cash-attention", CashAttention).WithName("GetCashAttention").WithTags("Fleet");

        api.MapGet("/live/presence", GetPresence).WithName("GetLivePresence").WithTags("Live").RequireAuthorization(Policies.Supervisor);

        var atms = api.MapGroup("/atms").WithTags("ATMs");
        atms.MapGet("/", ListAtms).WithName("ListAtms");
        atms.MapGet("/{terminalId}", GetAtm).WithName("GetAtm");
        atms.MapGet("/{terminalId}/events", GetEvents).WithName("GetAtmEvents");
        atms.MapGet("/{terminalId}/health-history", GetHealthHistory).WithName("GetAtmHealthHistory");
        atms.MapGet("/{terminalId}/status-history", GetStatusHistory).WithName("GetAtmStatusHistory");
        atms.MapGet("/{terminalId}/cash-history", GetCashHistory).WithName("GetAtmCashHistory");
    }

    public static readonly string[] AtmSorts = ["terminal", "vendor", "region", "connectivity", "health", "operational", "heartbeat"];

    private static ScopeContext Scope(HttpContext http, IOptions<ApiOptions> o) => ScopeContext.From(http.User, o.Value.Auth);

    private static async Task<FleetSummaryDto> FleetSummary(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, IMemoryCache cache, TimeProvider time, CancellationToken ct)
    {
        var scope = Scope(http, o);
        var ttl = o.Value.FleetSummaryCacheSeconds;
        var key = "fleet:" + scope.Signature;
        if (ttl > 0 && cache.TryGetValue(key, out FleetSummaryDto? hit) && hit is not null)
        {
            return hit;
        }

        var visible = scope.VisibleAtmIds(db);
        var states = await db.AtmCurrentStates.AsNoTracking().Where(s => visible.Contains(s.AtmId))
            .Select(s => new { s.Operational, s.Connectivity, s.HealthState, s.Region, s.VendorType, s.InMaintenance }).ToListAsync(ct);
        var alerts = await db.Alerts.AsNoTracking().Where(a => a.State <= Ref.AlertState.Suppressed && visible.Contains(a.AtmId))
            .GroupBy(a => a.Severity).Select(g => new { Severity = g.Key, Count = g.Count() }).ToListAsync(ct);

        static List<FleetCount> Count<T>(IEnumerable<T> src, Func<T, string> name) =>
            src.GroupBy(name).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new FleetCount(g.Key, g.Count())).ToList();

        var dto = new FleetSummaryDto(
            states.Count,
            Count(states, s => RefNames.OperationalState.Name(s.Operational)),
            Count(states, s => RefNames.ConnectivityState.Name(s.Connectivity)),
            Count(states, s => RefNames.HealthState.Name(s.HealthState) ?? "Unknown"),
            Count(states, s => s.Region),
            Count(states, s => RefNames.VendorType.Name(s.VendorType)),
            alerts.Sum(a => a.Count),
            alerts.Where(a => a.Severity == Ref.Severity.Critical).Sum(a => a.Count),
            states.Count(s => s.InMaintenance),
            time.GetUtcNow(),
            alerts.OrderByDescending(a => a.Severity).Select(a => new FleetCount(RefNames.SeverityLevel.Name(a.Severity), a.Count)).ToList());
        if (ttl > 0)
        {
            cache.Set(key, dto, TimeSpan.FromSeconds(ttl));
        }

        return dto;
    }

    private static async Task<IReadOnlyList<CashAttentionDto>> CashAttention(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, ILogger<Atm360DbContext> log, CancellationToken ct)
    {
        var visible = Scope(http, o).VisibleAtmIds(db);
        var rows = await db.CashAttention.AsNoTracking().Where(r => visible.Contains(r.AtmId))
            .OrderBy(r => r.CashState).ThenBy(r => r.PercentFull).ThenBy(r => r.TerminalId).Take(500).ToListAsync(ct);
        var sources = await CashProvenance.CassetteSourcesAsync(db, rows.Select(r => r.CassetteId).ToList(), log, ct);
        return rows.Select(r => new CashAttentionDto(r.TerminalId, r.Region, r.LogicalName, r.UnitNumber, RefNames.CassetteType.Name(r.CassetteType), r.CurrencyCode, r.FaceValue,
            r.NoteCount, r.Capacity, r.PercentFull, RefNames.CashState.Name(r.CashState), r.DataQualityFlag, Mapping.Utc(r.ObservedUtc),
            sources.TryGetValue(r.CassetteId, out var src) ? CashProvenance.Name(src) : null)).ToList();
    }

    private static async Task<IResult> ListAtms(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, CancellationToken ct,
        string? region = null, string? vendor = null, string? operational = null, string? connectivity = null, string? health = null, string? search = null,
        int? page = null, int? pageSize = null, string? sort = null, string? dir = null, string? include = null)
    {
        if (!QueryRules.TryParseSort(sort, dir, AtmSorts, "terminal", out var sortField, out var sortDesc, out var sortError))
        {
            return Problem(400, sortError!);
        }

        var q = db.AtmCurrentStates.AsNoTracking().Where(s => Scope(http, o).VisibleAtmIds(db).Contains(s.AtmId));
        if (!string.IsNullOrWhiteSpace(region))
        {
            q = q.Where(s => s.Region == region);
        }

        if (vendor is not null)
        {
            if (!RefNames.VendorType.TryParse(vendor, out var v) && !ScopeContext.VendorNames.TryGetValue(vendor, out v))
            {
                return Problem(400, "Unknown vendor.");
            }

            q = q.Where(s => s.VendorType == v);
        }

        if (operational is not null)
        {
            if (!RefNames.OperationalState.TryParse(operational, out var v))
            {
                return Problem(400, "Unknown operational state.");
            }

            q = q.Where(s => s.Operational == v);
        }

        if (connectivity is not null)
        {
            if (!RefNames.ConnectivityState.TryParse(connectivity, out var v))
            {
                return Problem(400, "Unknown connectivity state.");
            }

            q = q.Where(s => s.Connectivity == v);
        }

        if (health is not null)
        {
            if (!RefNames.HealthState.TryParse(health, out var v))
            {
                return Problem(400, "Unknown health state.");
            }

            q = q.Where(s => s.HealthState == v);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            if (term.Length > 64)
            {
                return Problem(400, "Search text is too long.");
            }

            q = q.Where(s => s.TerminalId.Contains(term) || (s.Branch != null && s.Branch.Contains(term)) || (s.City != null && s.City.Contains(term)));
        }

        var (p, size) = Mapping.Page(page, pageSize, o.Value.Paging);
        var total = await q.CountAsync(ct);
        // The sort runs in SQL over the whole filtered set, never over the loaded page. TerminalId is the unique tie-break, so pages are stable.
        IOrderedQueryable<AtmCurrentState> ordered = (sortField, sortDesc) switch
        {
            ("vendor", false) => q.OrderBy(s => s.VendorName),
            ("vendor", true) => q.OrderByDescending(s => s.VendorName),
            ("region", false) => q.OrderBy(s => s.Region),
            ("region", true) => q.OrderByDescending(s => s.Region),
            ("connectivity", false) => q.OrderBy(s => s.Connectivity),
            ("connectivity", true) => q.OrderByDescending(s => s.Connectivity),
            ("health", false) => q.OrderBy(s => s.OverallScore),
            ("health", true) => q.OrderByDescending(s => s.OverallScore),
            ("operational", false) => q.OrderBy(s => s.Operational),
            ("operational", true) => q.OrderByDescending(s => s.Operational),
            ("heartbeat", false) => q.OrderBy(s => s.LastSeenUtc),
            ("heartbeat", true) => q.OrderByDescending(s => s.LastSeenUtc),
            (_, true) => q.OrderByDescending(s => s.TerminalId),
            _ => q.OrderBy(s => s.TerminalId),
        };
        var rows = await (sortField == "terminal" ? ordered : ordered.ThenBy(s => s.TerminalId)).Skip((p - 1) * size).Take(size).ToListAsync(ct);
        var ids = rows.Select(r => r.AtmId).ToList();
        var openAlerts = await db.Alerts.AsNoTracking().Where(a => ids.Contains(a.AtmId) && a.State <= Ref.AlertState.Suppressed)
            .GroupBy(a => a.AtmId).Select(g => new { AtmId = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.AtmId, x => x.Count, ct);

        // The last event time needs a scan of the event table for the page's ATMs, so it is opt-in (include=activity) and bounded to the default event window.
        Dictionary<int, DateTime>? lastEvent = null;
        if (string.Equals(include, "activity", StringComparison.OrdinalIgnoreCase) && rows.Count > 0)
        {
            var since = DateTime.UtcNow.AddHours(-o.Value.Paging.DefaultEventWindowHours);
            lastEvent = await db.Events.AsNoTracking().Where(e => e.OccurredUtc >= since && ids.Contains(e.AtmId))
                .GroupBy(e => e.AtmId).Select(g => new { AtmId = g.Key, Last = g.Max(e => e.OccurredUtc) }).ToDictionaryAsync(x => x.AtmId, x => x.Last, ct);
        }

        var items = rows.Select(r => Mapping.ToSummary(r) with
        {
            ActiveAlerts = openAlerts.GetValueOrDefault(r.AtmId, 0),
            LastEventUtc = lastEvent is not null && lastEvent.TryGetValue(r.AtmId, out var le) ? Mapping.Utc(le) : null,
        }).ToList();
        return TypedResults.Ok(new PagedResult<AtmSummaryDto>(items, total, p, size));
    }

    private static async Task<IResult> GetAtm(string terminalId, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var atm = await db.Atms.AsNoTracking().AsSplitQuery()
            .Include(a => a.Vendor).Include(a => a.Health).Include(a => a.Heartbeat)
            .Include(a => a.Devices.Where(d => d.IsActive)).ThenInclude(d => d.Status)
            .Include(a => a.Devices).ThenInclude(d => d.Cassettes)
            .FirstOrDefaultAsync(a => a.TerminalId == terminalId && a.IsActive, ct);
        if (atm is null || !Scope(http, o).Allows(atm.Region, atm.Vendor.VendorType))
        {
            return NotFound();
        }

        var summary = new AtmSummaryDto(atm.TerminalId, RefNames.VendorType.Name(atm.Vendor.VendorType), atm.Model, atm.Branch, atm.City, atm.Region,
            RefNames.SiteCriticality.Name(atm.SiteCriticality), RefNames.ConnectivityState.Name(atm.Connectivity), RefNames.OperationalState.Name(atm.Operational),
            Mapping.Utc(atm.StatusSinceUtc), atm.MaintenanceStartUtc is not null && (atm.MaintenanceEndUtc is null || atm.MaintenanceEndUtc > DateTime.UtcNow),
            atm.Health?.OverallScore, atm.Health is null ? null : RefNames.HealthState.Name(atm.Health.HealthState), Mapping.Utc(atm.Heartbeat?.LastSeenUtc),
            atm.Heartbeat?.BufferedEventCount);
        return TypedResults.Ok(new AtmDetailDto(summary, atm.Country, atm.Latitude, atm.Longitude, atm.OperatingSystem, atm.XfsVersion, atm.AgentVersion, atm.StatusReason,
            atm.Health is null ? null : Mapping.ToDto(atm.Health), atm.Devices.Where(d => d.IsActive).OrderBy(d => d.LogicalName).Select(Mapping.ToDto).ToList(),
            Mapping.Utc(atm.MaintenanceStartUtc), Mapping.Utc(atm.MaintenanceEndUtc), atm.MaintenanceReason));
    }

    private static async Task<IResult> GetEvents(string terminalId, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, TimeProvider time, CancellationToken ct,
        DateTimeOffset? from = null, DateTimeOffset? to = null, string? minSeverity = null, string? type = null, int? limit = null, string? cursor = null)
    {
        var atm = await db.Atms.AsNoTracking().Include(a => a.Vendor).Include(a => a.Devices).FirstOrDefaultAsync(a => a.TerminalId == terminalId && a.IsActive, ct);
        if (atm is null || !Scope(http, o).Allows(atm.Region, atm.Vendor.VendorType))
        {
            return NotFound();
        }

        var paging = o.Value.Paging;
        var now = time.GetUtcNow();
        var end = (to ?? now).UtcDateTime;
        var start = (from ?? (to ?? now).AddHours(-paging.DefaultEventWindowHours)).UtcDateTime;
        if (start >= end)
        {
            return Problem(400, "'from' must be before 'to'.");
        }

        if (end - start > TimeSpan.FromDays(paging.MaxEventWindowDays))
        {
            return Problem(400, $"The time window can be at most {paging.MaxEventWindowDays} days.");
        }

        var q = db.Events.AsNoTracking().Where(e => e.AtmId == atm.AtmId && e.OccurredUtc >= start && e.OccurredUtc < end);
        if (minSeverity is not null)
        {
            if (!RefNames.SeverityLevel.TryParse(minSeverity, out var sev))
            {
                return Problem(400, "Unknown severity.");
            }

            q = q.Where(e => e.Severity >= sev);
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            q = q.Where(e => e.EventType == type);
        }

        if (cursor is not null)
        {
            if (!Mapping.TryDecodeCursor(cursor, out var cAt, out var cSeq))
            {
                return Problem(400, "The cursor is not valid.");
            }

            q = q.Where(e => e.OccurredUtc < cAt || (e.OccurredUtc == cAt && e.AgentSequence < cSeq));
        }

        var take = Math.Clamp(limit ?? paging.DefaultPageSize, 1, paging.MaxPageSize);
        var rows = await q.OrderByDescending(e => e.OccurredUtc).ThenByDescending(e => e.AgentSequence).Take(take + 1).ToListAsync(ct);
        var more = rows.Count > take;
        if (more)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var devs = atm.Devices.ToDictionary(d => d.DeviceId);
        var items = rows.Select(e =>
        {
            devs.TryGetValue(e.DeviceId ?? -1, out var d);
            return new EventDto(e.EventId, atm.TerminalId, d?.LogicalName, d is null ? null : RefNames.DeviceClass.Name(d.DeviceClass), RefNames.VendorType.Name(e.VendorType),
                RefNames.EventClass.Name(e.EventClass), e.EventType, RefNames.SeverityLevel.Name(e.Severity), RefNames.DeviceState.Name(e.DeviceState),
                Mapping.Utc(e.OccurredUtc), e.AgentSequence, e.Replayed, e.CorrelationKey, e.Attributes);
        }).ToList();
        var next = more && rows.Count > 0 ? Mapping.EncodeCursor(rows[^1].OccurredUtc, rows[^1].AgentSequence) : null;
        return TypedResults.Ok(new CursorPage<EventDto>(items, next));
    }

    private static async Task<IResult> GetHealthHistory(string terminalId, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, TimeProvider time, CancellationToken ct,
        DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        var atm = await db.Atms.AsNoTracking().Include(a => a.Vendor).FirstOrDefaultAsync(a => a.TerminalId == terminalId && a.IsActive, ct);
        if (atm is null || !Scope(http, o).Allows(atm.Region, atm.Vendor.VendorType))
        {
            return NotFound();
        }

        var (start, end, error) = Window(from, to, time, o.Value.Paging, TimeSpan.FromDays(7));
        if (error is not null)
        {
            return Problem(400, error);
        }

        var rows = await db.HealthHistory.AsNoTracking().Where(h => h.AtmId == atm.AtmId && h.CalculatedUtc >= start && h.CalculatedUtc < end)
            .OrderBy(h => h.CalculatedUtc).Take(5000).ToListAsync(ct);
        return TypedResults.Ok(rows.Select(h => new HealthPointDto(Mapping.Utc(h.CalculatedUtc), h.OverallScore, RefNames.HealthState.Name(h.HealthState))).ToList());
    }

    /// <summary>Who is connected to the live feed, per node. Rows older than two minutes are ignored, so a crashed node disappears by itself.</summary>
    private static async Task<IResult> GetPresence(Atm360DbContext db, IOptions<Atm360.Api.Live.LiveOptions> live, TimeProvider time, CancellationToken ct)
    {
        var cutoff = time.GetUtcNow().UtcDateTime - live.Value.Presence.StaleAfter;
        var rows = await db.DashboardSessions.AsNoTracking().Where(s => s.LastSeenUtc >= cutoff).ToListAsync(ct);
        var nodes = rows.GroupBy(r => r.NodeName).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new NodePresenceDto(g.Key, g.Count(), g.Select(x => x.UserName).Distinct(StringComparer.OrdinalIgnoreCase).Count(), Mapping.Utc(g.Min(x => x.ConnectedUtc)), Mapping.Utc(g.Max(x => x.LastSeenUtc)))).ToList();
        var users = rows.Select(r => r.UserName).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        return TypedResults.Ok(new PresenceDto(rows.Count, users.Count, nodes, users));
    }

    private static async Task<IResult> GetStatusHistory(string terminalId, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, TimeProvider time, CancellationToken ct,
        DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        var atm = await db.Atms.AsNoTracking().Include(a => a.Vendor).FirstOrDefaultAsync(a => a.TerminalId == terminalId && a.IsActive, ct);
        if (atm is null || !Scope(http, o).Allows(atm.Region, atm.Vendor.VendorType))
        {
            return NotFound();
        }

        var (start, end, error) = Window(from, to, time, o.Value.Paging, TimeSpan.FromDays(7));
        if (error is not null)
        {
            return Problem(400, error);
        }

        var rows = await db.StatusHistory.AsNoTracking().Where(h => h.AtmId == atm.AtmId && h.ChangedUtc >= start && h.ChangedUtc < end)
            .OrderByDescending(h => h.ChangedUtc).ThenByDescending(h => h.HistoryId).Take(1000).ToListAsync(ct);
        return TypedResults.Ok(rows.Select(h => new StatusChangeDto(Mapping.Utc(h.ChangedUtc), RefNames.ConnectivityState.Name(h.PreviousConnectivity), RefNames.ConnectivityState.Name(h.Connectivity),
            RefNames.OperationalState.Name(h.PreviousOperational), RefNames.OperationalState.Name(h.Operational), h.Reason)).ToList());
    }

    private static async Task<IResult> GetCashHistory(string terminalId, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, TimeProvider time, ILogger<Atm360DbContext> log, CancellationToken ct,
        DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        var atm = await db.Atms.AsNoTracking().Include(a => a.Vendor).FirstOrDefaultAsync(a => a.TerminalId == terminalId && a.IsActive, ct);
        if (atm is null || !Scope(http, o).Allows(atm.Region, atm.Vendor.VendorType))
        {
            return NotFound();
        }

        var (start, end, error) = Window(from, to, time, o.Value.Paging, TimeSpan.FromDays(7));
        if (error is not null)
        {
            return Problem(400, error);
        }

        var rows = await db.CashHistory.AsNoTracking().Where(h => h.AtmId == atm.AtmId && h.ObservedUtc >= start && h.ObservedUtc < end)
            .OrderBy(h => h.ObservedUtc).Take(5000).ToListAsync(ct);
        var hist = await CashProvenance.HistorySourcesAsync(db, atm.AtmId, start, end, log, ct);
        return TypedResults.Ok(rows.Select(h => new CashPointDto(Mapping.Utc(h.ObservedUtc), h.CassetteId, h.NoteCount, h.Capacity, RefNames.CashState.Name(h.CashState), h.Replenished,
            hist.TryGetValue((h.CassetteId, h.ObservedUtc), out var src) ? CashProvenance.Name(src) : null)).ToList());
    }

    private static (DateTime Start, DateTime End, string? Error) Window(DateTimeOffset? from, DateTimeOffset? to, TimeProvider time, PagingOptions p, TimeSpan defaultSpan)
    {
        var now = time.GetUtcNow();
        var end = (to ?? now).UtcDateTime;
        var start = (from ?? (to ?? now) - defaultSpan).UtcDateTime;
        if (start >= end)
        {
            return (start, end, "'from' must be before 'to'.");
        }

        return end - start > TimeSpan.FromDays(p.MaxEventWindowDays) ? (start, end, $"The time window can be at most {p.MaxEventWindowDays} days.") : (start, end, null);
    }

    internal static IResult NotFound() => Problem(404, "Not found.");

    internal static IResult Problem(int status, string detail) => TypedResults.Problem(detail: detail, statusCode: status);
}
