using Atm360.Api.Contracts;
using Atm360.Api.Security;
using Atm360.Server.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

/// <summary>
/// Fleet-wide read endpoints for the web portal: devices (G-09), events (G-04) and the quarantine list (G-06). All are additive, read-only and obey the caller's
/// region and vendor scope through <see cref="ScopeContext.VisibleAtmIds"/>, like every other read in this API.
/// </summary>
public static class FleetMonitoringEndpoints
{
    public static readonly string[] DeviceSorts = ["terminal", "vendor", "region", "device", "class", "state", "alarm", "observed", "alerts"];

    public static void MapFleetMonitoringEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/devices", ListDevices).WithName("ListFleetDevices").WithTags("Devices");
        api.MapGet("/events", ListEvents).WithName("ListFleetEvents").WithTags("Events");
        api.MapGet("/ingest/quarantine", ListQuarantine).WithName("ListQuarantinedEvents").WithTags("Ingest").RequireAuthorization(Policies.Supervisor);
    }

    private static ScopeContext Scope(HttpContext http, IOptions<ApiOptions> o) => ScopeContext.From(http.User, o.Value.Auth);

    /// <summary>
    /// Member-initialised on purpose: EF Core cannot filter or order over a projection built with a positional constructor (it cannot map constructor arguments back to members),
    /// which made /devices answer 500 on the lab.
    /// </summary>
    internal sealed class DeviceProjection
    {
        public int DeviceId { get; init; }
        public string TerminalId { get; init; } = "";
        public byte VendorType { get; init; }
        public string Region { get; init; } = "";
        public string? Branch { get; init; }
        public string? City { get; init; }
        public string LogicalName { get; init; } = "";
        public byte DeviceClass { get; init; }
        public byte? State { get; init; }
        public byte? Alarm { get; init; }
        public string? VendorDetail { get; init; }
        public int? RawXfsStatusCode { get; init; }
        public DateTime? ObservedUtc { get; init; }
        public DateTime? ReceivedUtc { get; init; }
        public int ActiveAlerts { get; init; }
        public byte? TopSeverity { get; init; }
    }

    /// <summary>
    /// The device grid query. Open alerts per device come from ONE grouped sub-query that is left-joined, not from correlated sub-queries inside the projection:
    /// the correlated form could not be translated by EF Core once the result was ordered (found on the lab, 500 on /devices).
    /// </summary>
    internal static IQueryable<DeviceProjection> DeviceQuery(Atm360DbContext db, IQueryable<int> visible)
    {
        var openAlerts = db.Alerts.AsNoTracking()
            .Where(a => a.DeviceId != null && a.State <= Ref.AlertState.Suppressed)
            .GroupBy(a => a.DeviceId!.Value)
            .Select(g => new { DeviceId = g.Key, Count = g.Count(), Top = g.Max(a => a.Severity) });
        return
            from d in db.Devices.AsNoTracking()
            where d.IsActive && visible.Contains(d.AtmId)
            join s in db.AtmCurrentStates.AsNoTracking() on d.AtmId equals s.AtmId
            join st in db.DeviceStatuses.AsNoTracking() on d.DeviceId equals st.DeviceId into sts
            from st in sts.DefaultIfEmpty()
            join oa in openAlerts on d.DeviceId equals oa.DeviceId into oas
            from oa in oas.DefaultIfEmpty()
            select new DeviceProjection
            {
                DeviceId = d.DeviceId, TerminalId = s.TerminalId, VendorType = s.VendorType, Region = s.Region, Branch = s.Branch, City = s.City,
                LogicalName = d.LogicalName, DeviceClass = d.DeviceClass,
                State = st == null ? null : st.State, Alarm = st == null ? null : st.Alarm, VendorDetail = st == null ? null : st.VendorDetail,
                RawXfsStatusCode = st == null ? null : st.RawXfsStatusCode, ObservedUtc = st == null ? null : st.ObservedUtc, ReceivedUtc = st == null ? null : st.ReceivedUtc,
                ActiveAlerts = (int?)oa.Count ?? 0, TopSeverity = (byte?)oa.Top,
            };
    }

    /// <summary>Every ordering ends in the same unique tie-break, so pages never overlap or skip rows while the data is unchanged.</summary>
    internal static IOrderedQueryable<DeviceProjection> OrderDevices(IQueryable<DeviceProjection> q, string field, bool desc)
    {
        var ordered = (field, desc) switch
        {
            ("vendor", false) => q.OrderBy(x => x.VendorType),
            ("vendor", true) => q.OrderByDescending(x => x.VendorType),
            ("region", false) => q.OrderBy(x => x.Region),
            ("region", true) => q.OrderByDescending(x => x.Region),
            ("device", false) => q.OrderBy(x => x.LogicalName),
            ("device", true) => q.OrderByDescending(x => x.LogicalName),
            ("class", false) => q.OrderBy(x => x.DeviceClass),
            ("class", true) => q.OrderByDescending(x => x.DeviceClass),
            ("state", false) => q.OrderBy(x => x.State),
            ("state", true) => q.OrderByDescending(x => x.State),
            ("alarm", false) => q.OrderBy(x => x.Alarm),
            ("alarm", true) => q.OrderByDescending(x => x.Alarm),
            ("observed", false) => q.OrderBy(x => x.ObservedUtc),
            ("observed", true) => q.OrderByDescending(x => x.ObservedUtc),
            ("alerts", false) => q.OrderBy(x => x.ActiveAlerts),
            ("alerts", true) => q.OrderByDescending(x => x.ActiveAlerts),
            (_, true) => q.OrderByDescending(x => x.TerminalId),
            _ => q.OrderBy(x => x.TerminalId),
        };
        return field == "terminal" ? ordered.ThenBy(x => x.LogicalName).ThenBy(x => x.DeviceId) : ordered.ThenBy(x => x.TerminalId).ThenBy(x => x.LogicalName).ThenBy(x => x.DeviceId);
    }

    private static async Task<IResult> ListDevices(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, CancellationToken ct,
        string? terminal = null, string? vendor = null, string? region = null, string? deviceClass = null, string? state = null, string? alarm = null,
        DateTimeOffset? observedFrom = null, DateTimeOffset? observedTo = null, string? search = null, string? sort = null, string? dir = null, int? page = null, int? pageSize = null)
    {
        if (!QueryRules.TryParseSort(sort, dir, DeviceSorts, "terminal", out var field, out var desc, out var sortError))
        {
            return ReadEndpoints.Problem(400, sortError!);
        }

        var q = DeviceQuery(db, Scope(http, o).VisibleAtmIds(db));

        if (!string.IsNullOrWhiteSpace(terminal))
        {
            var t = terminal.Trim();
            q = q.Where(x => x.TerminalId == t);
        }

        if (!string.IsNullOrWhiteSpace(region))
        {
            q = q.Where(x => x.Region == region);
        }

        if (vendor is not null)
        {
            if (!RefNames.VendorType.TryParse(vendor, out var v) && !ScopeContext.VendorNames.TryGetValue(vendor, out v))
            {
                return ReadEndpoints.Problem(400, "Unknown vendor.");
            }

            q = q.Where(x => x.VendorType == v);
        }

        if (deviceClass is not null)
        {
            if (!RefNames.DeviceClass.TryParse(deviceClass, out var c))
            {
                return ReadEndpoints.Problem(400, "Unknown device class.");
            }

            q = q.Where(x => x.DeviceClass == c);
        }

        if (state is not null)
        {
            if (!RefNames.DeviceState.TryParse(state, out var sv))
            {
                return ReadEndpoints.Problem(400, "Unknown device state.");
            }

            q = q.Where(x => x.State == sv);
        }

        if (alarm is not null)
        {
            if (!RefNames.AlarmState.TryParse(alarm, out var av))
            {
                return ReadEndpoints.Problem(400, "Unknown alarm state.");
            }

            q = q.Where(x => x.Alarm == av);
        }

        if (observedFrom is not null)
        {
            var f = observedFrom.Value.UtcDateTime;
            q = q.Where(x => x.ObservedUtc >= f);
        }

        if (observedTo is not null)
        {
            var t = observedTo.Value.UtcDateTime;
            q = q.Where(x => x.ObservedUtc < t);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            if (term.Length > 64)
            {
                return ReadEndpoints.Problem(400, "Search text is too long.");
            }

            q = q.Where(x => x.TerminalId.Contains(term) || x.LogicalName.Contains(term) || (x.Branch != null && x.Branch.Contains(term)) || (x.City != null && x.City.Contains(term)) || (x.VendorDetail != null && x.VendorDetail.Contains(term)));
        }

        // Every ordering ends in the same unique tie-break, so pages never overlap or skip rows while the data is unchanged.
        var ordered = OrderDevices(q, field, desc);

        var (p, size) = Mapping.Page(page, pageSize, o.Value.Paging);
        var total = await q.CountAsync(ct);
        var rows = await ordered.Skip((p - 1) * size).Take(size).ToListAsync(ct);
        var items = rows.Select(r => new DeviceRowDto(
            r.TerminalId, RefNames.VendorType.Name(r.VendorType), r.Region, r.Branch, r.City, r.LogicalName, RefNames.DeviceClass.Name(r.DeviceClass),
            RefNames.DeviceState.Name(r.State), RefNames.AlarmState.Name(r.Alarm), r.VendorDetail, r.RawXfsStatusCode, Mapping.Utc(r.ObservedUtc), Mapping.Utc(r.ReceivedUtc),
            r.ActiveAlerts, QueryRules.SeverityName(r.TopSeverity))).ToList();
        return TypedResults.Ok(new PagedResult<DeviceRowDto>(items, total, p, size));
    }

    private static async Task<IResult> ListEvents(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, TimeProvider time, CancellationToken ct,
        string? terminal = null, string? vendor = null, string? region = null, string? device = null, string? type = null, string? minSeverity = null, string? origin = null,
        DateTimeOffset? from = null, DateTimeOffset? to = null, int? limit = null, string? cursor = null)
    {
        var paging = o.Value.Paging;
        var now = time.GetUtcNow();
        var end = (to ?? now).UtcDateTime;
        var start = (from ?? (to ?? now).AddHours(-paging.DefaultEventWindowHours)).UtcDateTime;
        if (start >= end)
        {
            return ReadEndpoints.Problem(400, "'from' must be before 'to'.");
        }

        if (end - start > TimeSpan.FromDays(paging.MaxEventWindowDays))
        {
            return ReadEndpoints.Problem(400, $"The time window can be at most {paging.MaxEventWindowDays} days.");
        }

        if (!QueryRules.TryParseOrigin(origin, out var replayed))
        {
            return ReadEndpoints.Problem(400, "'origin' must be 'live', 'replayed' or 'all'.");
        }

        var visible = Scope(http, o).VisibleAtmIds(db);
        var atmFilter = db.AtmCurrentStates.AsNoTracking().Where(s => visible.Contains(s.AtmId));
        if (!string.IsNullOrWhiteSpace(terminal))
        {
            var t = terminal.Trim();
            atmFilter = atmFilter.Where(s => s.TerminalId == t);
        }

        if (!string.IsNullOrWhiteSpace(region))
        {
            atmFilter = atmFilter.Where(s => s.Region == region);
        }

        if (vendor is not null)
        {
            if (!RefNames.VendorType.TryParse(vendor, out var v) && !ScopeContext.VendorNames.TryGetValue(vendor, out v))
            {
                return ReadEndpoints.Problem(400, "Unknown vendor.");
            }

            atmFilter = atmFilter.Where(s => s.VendorType == v);
        }

        var atmIds = atmFilter.Select(s => s.AtmId);
        var q = db.Events.AsNoTracking().Where(e => e.OccurredUtc >= start && e.OccurredUtc < end && atmIds.Contains(e.AtmId));
        if (!string.IsNullOrWhiteSpace(device))
        {
            var dev = device.Trim();
            q = q.Where(e => e.DeviceId != null && db.Devices.Any(d => d.DeviceId == e.DeviceId && d.AtmId == e.AtmId && d.LogicalName == dev));
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            q = q.Where(e => e.EventType == type);
        }

        if (minSeverity is not null)
        {
            if (!RefNames.SeverityLevel.TryParse(minSeverity, out var sev))
            {
                return ReadEndpoints.Problem(400, "Unknown severity.");
            }

            q = q.Where(e => e.Severity >= sev);
        }

        if (replayed is { } r)
        {
            q = q.Where(e => e.Replayed == r);
        }

        if (cursor is not null)
        {
            if (!QueryRules.TryDecodeFleetCursor(cursor, out var cAt, out var cAtm, out var cSeq))
            {
                return ReadEndpoints.Problem(400, "The cursor is not valid.");
            }

            q = q.Where(e => e.OccurredUtc < cAt || (e.OccurredUtc == cAt && (e.AtmId < cAtm || (e.AtmId == cAtm && e.AgentSequence < cSeq))));
        }

        var take = Math.Clamp(limit ?? paging.DefaultPageSize, 1, paging.MaxPageSize);
        var rows = await q.OrderByDescending(e => e.OccurredUtc).ThenByDescending(e => e.AtmId).ThenByDescending(e => e.AgentSequence).Take(take + 1).ToListAsync(ct);
        var more = rows.Count > take;
        if (more)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var pageAtms = rows.Select(e => e.AtmId).Distinct().ToList();
        var terminals = await db.AtmCurrentStates.AsNoTracking().Where(s => pageAtms.Contains(s.AtmId)).Select(s => new { s.AtmId, s.TerminalId }).ToDictionaryAsync(x => x.AtmId, x => x.TerminalId, ct);
        var deviceIds = rows.Where(e => e.DeviceId != null).Select(e => e.DeviceId!.Value).Distinct().ToList();
        var devs = await db.Devices.AsNoTracking().Where(d => deviceIds.Contains(d.DeviceId)).Select(d => new { d.DeviceId, d.LogicalName, d.DeviceClass }).ToDictionaryAsync(d => d.DeviceId, ct);
        var items = rows.Select(e =>
        {
            var hasDev = e.DeviceId is { } id && devs.TryGetValue(id, out _);
            var d = hasDev ? devs[e.DeviceId!.Value] : null;
            return new EventDto(e.EventId, terminals.GetValueOrDefault(e.AtmId, string.Empty), d?.LogicalName, d is null ? null : RefNames.DeviceClass.Name(d.DeviceClass), RefNames.VendorType.Name(e.VendorType),
                RefNames.EventClass.Name(e.EventClass), e.EventType, RefNames.SeverityLevel.Name(e.Severity), RefNames.DeviceState.Name(e.DeviceState),
                Mapping.Utc(e.OccurredUtc), e.AgentSequence, e.Replayed, e.CorrelationKey, e.Attributes);
        }).ToList();
        var next = more && rows.Count > 0 ? QueryRules.EncodeFleetCursor(rows[^1].OccurredUtc, rows[^1].AtmId, rows[^1].AgentSequence) : null;
        return TypedResults.Ok(new CursorPage<EventDto>(items, next));
    }

    private static async Task<IResult> ListQuarantine(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, TimeProvider time, CancellationToken ct,
        string? reason = null, string? terminal = null, DateTimeOffset? from = null, DateTimeOffset? to = null, int? page = null, int? pageSize = null)
    {
        var scope = Scope(http, o);
        var visible = scope.VisibleAtmIds(db);
        var unrestricted = scope.All;

        // Rows with no ATM (an unknown terminal) belong to nobody's scope, so only an unrestricted caller sees them.
        var q = db.QuarantinedEvents.AsNoTracking().Where(x => x.AtmId == null ? unrestricted : visible.Contains(x.AtmId.Value));
        if (!string.IsNullOrWhiteSpace(terminal))
        {
            var t = terminal.Trim();
            q = q.Where(x => x.AtmId != null && db.Atms.Any(a => a.AtmId == x.AtmId && a.TerminalId == t));
        }

        if (from is not null)
        {
            var f = from.Value.UtcDateTime;
            q = q.Where(x => x.ReceivedUtc >= f);
        }

        if (to is not null)
        {
            var t = to.Value.UtcDateTime;
            q = q.Where(x => x.ReceivedUtc < t);
        }

        try
        {
            var counts = await q.GroupBy(x => x.ReasonCode).Select(g => new { Reason = g.Key, Count = g.Count() }).ToListAsync(ct);
            if (!string.IsNullOrWhiteSpace(reason))
            {
                var rc = reason.Trim();
                q = q.Where(x => x.ReasonCode == rc);
            }

            var (p, size) = Mapping.Page(page, pageSize, o.Value.Paging);
            var total = await q.CountAsync(ct);
            var rows = await q.OrderByDescending(x => x.ReceivedUtc).ThenByDescending(x => x.QuarantineId).Skip((p - 1) * size).Take(size).ToListAsync(ct);
            var atmIds = rows.Where(r => r.AtmId != null).Select(r => r.AtmId!.Value).Distinct().ToList();
            var terminals = await db.Atms.AsNoTracking().Where(a => atmIds.Contains(a.AtmId)).Select(a => new { a.AtmId, a.TerminalId }).ToDictionaryAsync(a => a.AtmId, a => a.TerminalId, ct);
            var items = rows.Select(r => new QuarantineItemDto(r.QuarantineId, r.AtmId is { } id ? terminals.GetValueOrDefault(id) : null, r.EventId, r.ReasonCode, r.Details,
                Mapping.Utc(r.ReceivedUtc), r.PayloadLength, "Quarantined")).ToList();
            var reasons = counts.OrderByDescending(c => c.Count).ThenBy(c => c.Reason, StringComparer.Ordinal).Select(c => new FleetCount(c.Reason, c.Count)).ToList();
            return TypedResults.Ok(new QuarantinePageDto(items, total, p, size, reasons));
        }
        catch (SqlException ex) when (ex.Number is 229 or 230 or 262)
        {
            // The documented atm360_api role has no SELECT on evt.QuarantinedEvents. Say so plainly instead of a 500; granting it is a database permission change that needs approval.
            return ReadEndpoints.Problem(503, "The API database login cannot read evt.QuarantinedEvents. Apply db/optional/Grant-QuarantineRead.sql after approval.");
        }
    }
}
