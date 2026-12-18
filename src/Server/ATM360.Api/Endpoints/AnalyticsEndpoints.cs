using System.Security.Claims;
using System.Text.Json;
using Atm360.Analytics;
using Atm360.Api.Contracts;
using Atm360.Api.Security;
using Atm360.Api.Services;
using Atm360.Server.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

/// <summary>
/// Phase 14. The agent reports cash levels; operators read forecasts and fleet analytics. Everything is computed when asked, from core.CashLevelHistory and
/// alr.Alerts, so there is nothing to keep in step and every number can be traced to rows. Fleet queries are capped and say when they were.
/// </summary>
public static class AnalyticsEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int HistoryDays = 28;
    private const int MaxFleetCassettes = 1000;
    private const int MaxAlertRows = 200_000;

    public static void MapCashIngestEndpoints(this IEndpointRouteBuilder ingest) => ingest.MapPost("/cash", IngestCash).WithName("IngestCashLevels");

    public static void MapAnalyticsReadEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/atms/{terminalId}/forecast", AtmForecast).WithName("GetAtmForecast").WithTags("Analytics");
        api.MapGet("/analytics/cash-outlook", CashOutlook).WithName("GetCashOutlook").WithTags("Analytics");
        api.MapGet("/analytics/reliability", Reliability).WithName("GetReliability").WithTags("Analytics");
        api.MapGet("/analytics/recurring-faults", RecurringFaults).WithName("GetRecurringFaults").WithTags("Analytics");
        api.MapGet("/analytics/fault-trend", FaultTrend).WithName("GetFaultTrend").WithTags("Analytics");
        api.MapGet("/fleet/trends", FleetTrends).WithName("GetFleetTrends").WithTags("Fleet");
        api.MapGet("/analytics/capacity", Capacity).WithName("GetCapacityPlan").WithTags("Analytics");
    }

    // ------------------------------------------------------------------------------------------------------------ ingest

    private static async Task<IResult> IngestCash(CashLevelReportRequest body, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, TimeProvider time, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.TerminalId) || body.TerminalId.Length > 32)
        {
            return ReadEndpoints.Problem(400, "TerminalId is required.");
        }

        if (!string.Equals(http.User.FindFirstValue(IngestEndpoints.TerminalClaim), body.TerminalId, StringComparison.OrdinalIgnoreCase))
        {
            return ReadEndpoints.Problem(403, "The certificate does not belong to this terminal.");
        }

        var now = time.GetUtcNow();
        var limits = o.Value.Ingest;
        if (body.ObservedUtc > now.AddMinutes(limits.MaxFutureMinutes) || body.ObservedUtc < now.AddDays(-limits.MaxEventAgeDays))
        {
            return ReadEndpoints.Problem(400, "ObservedUtc is outside the accepted window.");
        }

        var why = ValidateUnits(body.Units);
        if (why is not null)
        {
            return ReadEndpoints.Problem(400, why);
        }

        if (!CashProvenance.TryParse(body.Source, body.TerminalId, limits.CashTestSourceTerminals, out var source, out var sourceError))
        {
            return ReadEndpoints.Problem(400, sourceError!);
        }

        var id = await db.Atms.AsNoTracking().Where(a => a.TerminalId == body.TerminalId && a.IsActive).Select(a => (int?)a.AtmId).FirstOrDefaultAsync(ct);
        if (id is null)
        {
            return ReadEndpoints.NotFound();
        }

        var json = JsonSerializer.Serialize(body.Units.Select(u => new
        {
            u.DeviceClass, u.LogicalName, u.UnitNumber, u.CassetteType, u.Currency, FaceValue = (int)Math.Clamp(u.FaceValue, 0, int.MaxValue), u.Count, u.Capacity, u.LowThreshold, u.HighThreshold, u.CashState,
        }), Json);
        var accepted = new SqlParameter("@Accepted", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
        var skipped = new SqlParameter("@Skipped", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
        var ps = new object[]
        {
            new SqlParameter("@AtmId", id.Value),
            new SqlParameter("@ObservedUtc", System.Data.SqlDbType.DateTime2) { Value = body.ObservedUtc.UtcDateTime },
            new SqlParameter("@UnitsJson", System.Data.SqlDbType.NVarChar, -1) { Value = json },
            accepted,
            skipped,
        };
        try
        {
            // Without a source the call is exactly the one agents have always made, so it works on a database that does not have db/34_CashProvenance.sql.
            if (source == CashProvenance.Unknown)
            {
                await db.Database.ExecuteSqlRawAsync("EXEC core.usp_ReportCashLevels @AtmId, @ObservedUtc, @UnitsJson, @Accepted OUTPUT, @Skipped OUTPUT", ps, ct);
            }
            else
            {
                await db.Database.ExecuteSqlRawAsync("EXEC core.usp_ReportCashLevels @AtmId, @ObservedUtc, @UnitsJson, @Accepted OUTPUT, @Skipped OUTPUT, @Source", [.. ps, new SqlParameter("@Source", System.Data.SqlDbType.TinyInt) { Value = source }], ct);
            }
        }
        catch (Exception ex) when (source != CashProvenance.Unknown && CashProvenance.IsSchemaMissing(ex))
        {
            return ReadEndpoints.Problem(503, CashProvenance.SchemaMessage);
        }
        return TypedResults.Ok(new CashLevelReportResult((int)accepted.Value, (int)skipped.Value, now));
    }

    internal static string? ValidateUnits(List<CashUnitReportDto>? units)
    {
        if (units is null || units.Count == 0)
        {
            return "At least one cash unit is required.";
        }

        if (units.Count > 64)
        {
            return "More than 64 cash units.";
        }

        foreach (var u in units)
        {
            if (string.IsNullOrWhiteSpace(u.LogicalName) || u.LogicalName.Length > 64)
            {
                return "LogicalName is required and at most 64 characters.";
            }

            if (u.UnitNumber is < 0 or > short.MaxValue || u.Count is < 0 or > 10_000_000 || u.Capacity is < 1 or > 10_000_000 || u.LowThreshold is < 0 or > 10_000_000 || u.HighThreshold is < 0 or > 10_000_000)
            {
                return "A count, capacity, threshold or unit number is out of range.";
            }

            if (u.CassetteType is < 0 or > 6 || u.CashState is < 0 or > 9 || u.DeviceClass is < 1 or > 8 || u.FaceValue < 0)
            {
                return "A cassette type, cash state, device class or face value is out of range.";
            }

            if (u.Currency is not null && (u.Currency.Length != 3 || !u.Currency.All(c => c is >= 'A' and <= 'Z')))
            {
                return "Currency must be three capital letters.";
            }
        }

        if (units.GroupBy(u => (u.DeviceClass, u.LogicalName, u.UnitNumber)).Any(g => g.Count() > 1))
        {
            return "A cash unit is listed twice.";
        }

        return null;
    }

    // ------------------------------------------------------------------------------------------------------------ shared

    private sealed record HistRow(int CassetteId, DateTime ObservedUtc, int NoteCount, bool Replenished);

    /// <summary>One point per cassette per hour (the last in the hour) plus every replenishment, so a busy cassette's thousands of rows stay a few hundred.</summary>
    private static async Task<Dictionary<int, List<LevelSample>>> LoadSamples(Atm360DbContext db, IReadOnlyCollection<int> cassetteIds, DateTime since, CancellationToken ct)
    {
        var result = cassetteIds.ToDictionary(i => i, _ => new List<LevelSample>());
        if (cassetteIds.Count == 0)
        {
            return result;
        }

        var ids = JsonSerializer.Serialize(cassetteIds);
        var rows = await db.Database.SqlQuery<HistRow>($"""
            SELECT CassetteId, ObservedUtc, NoteCount, Replenished FROM
              (SELECT h.CassetteId, h.ObservedUtc, h.NoteCount, h.Replenished,
                      ROW_NUMBER() OVER (PARTITION BY h.CassetteId, DATEDIFF(HOUR, 0, h.ObservedUtc) ORDER BY h.ObservedUtc DESC) AS rn
               FROM core.CashLevelHistory h
               WHERE h.ObservedUtc >= {since} AND h.CassetteId IN (SELECT CAST(value AS INT) FROM OPENJSON({ids}))) x
            WHERE rn = 1 OR Replenished = 1
            ORDER BY CassetteId, ObservedUtc
            """).ToListAsync(ct);
        foreach (var r in rows)
        {
            result[r.CassetteId].Add(new LevelSample(Mapping.Utc(r.ObservedUtc), r.NoteCount, r.Replenished));
        }

        return result;
    }

    private static CapacityAdviceDto ToDto(CapacityAdvice a) => new(a.NotesPerDay, a.DemandPerDay, a.DaysOfCoverWhenFull, a.DaysOfCoverNow, a.NotesForTargetCover, a.NotesToLoad, a.Undersized, a.Advice);

    private static bool IsSelling(byte cassetteType) => cassetteType is 1 or 2;   // Dispense, Recycle

    // ------------------------------------------------------------------------------------------------------------ one ATM

    private static async Task<IResult> AtmForecast(string terminalId, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> api, IOptions<AnalyticsOptions> ao, TimeProvider time, CancellationToken ct)
    {
        var atm = await db.Atms.AsNoTracking().Include(a => a.Vendor).FirstOrDefaultAsync(a => a.TerminalId == terminalId && a.IsActive, ct);
        if (atm is null || !ScopeContext.From(http.User, api.Value.Auth).Allows(atm.Region, atm.Vendor.VendorType))
        {
            return ReadEndpoints.NotFound();
        }

        var o = ao.Value;
        var now = time.GetUtcNow();
        var cassettes = await (from c in db.Cassettes.AsNoTracking() join d in db.Devices.AsNoTracking() on c.DeviceId equals d.DeviceId where d.AtmId == atm.AtmId && d.IsActive select new { c, d.LogicalName }).ToListAsync(ct);
        var samples = await LoadSamples(db, [.. cassettes.Select(x => x.c.CassetteId)], now.UtcDateTime.AddDays(-HistoryDays), ct);
        var list = new List<CassetteForecastDto>();
        foreach (var x in cassettes.OrderBy(x => x.LogicalName, StringComparer.Ordinal).ThenBy(x => x.c.UnitNumber))
        {
            if (!IsSelling(x.c.CassetteType))
            {
                continue;   // reject, retract and deposit units are not forecast
            }

            var c = x.c;
            var f = CashForecaster.Forecast(samples[c.CassetteId], c.Capacity, c.LowThreshold, now, o);
            var advice = f.NotesPerHour is > 0 ? ToDto(CapacityPlanner.Advise(new CassetteDemand(c.CassetteId.ToString(), c.CurrencyCode, c.FaceValue ?? 0, c.Capacity, c.LowThreshold, c.NoteCount, f.NotesPerHour.Value), o)) : null;
            list.Add(new CassetteForecastDto(x.LogicalName, c.UnitNumber, c.CurrencyCode, c.FaceValue ?? 0, c.NoteCount, c.Capacity, c.LowThreshold, f.Status.ToString(), f.Confidence.ToString(), f.NotesPerHour, f.LowAt, f.EmptyAt, f.EarliestEmptyAt, f.LatestEmptyAt, f.SamplesUsed, f.WeekdayPatternApplied, f.Basis, advice));
        }

        var since = now.UtcDateTime.AddDays(-180);
        var alerts = await db.Alerts.AsNoTracking().Where(a => a.AtmId == atm.AtmId && (a.ResolvedUtc == null || a.ResolvedUtc >= since) && a.FirstSeenUtc >= since)
            .Select(a => new { a.AlertType, a.Severity, a.State, a.DeviceId, a.FirstSeenUtc, a.ResolvedUtc }).ToListAsync(ct);
        var faults = alerts.Select(a => ToFault(a.AlertType, a.Severity, a.State, a.DeviceId, a.FirstSeenUtc, a.ResolvedUtc)).ToList();
        var paper = PaperForecaster.Forecast(PaperForecaster.Cycles(faults.Where(f => f.Type is "PaperLow" or "PaperOut").Select(f => (f.Start, f.End))), now);
        var risk = FaultAnalysis.Risk(faults, now, o);
        return TypedResults.Ok(new AtmForecastDto(atm.TerminalId, now, list,
            new PaperForecastDto(paper.Status.ToString(), paper.Confidence.ToString(), paper.NextLowAt, paper.MedianDaysBetween, paper.Cycles, paper.Basis),
            new FailureRiskDto(risk.Score, risk.Band.ToString(), risk.Reasons)));
    }

    private static Fault ToFault(string type, byte severity, byte state, int? deviceId, DateTime first, DateTime? resolved) =>
        new(Mapping.Utc(first), state >= 4 && resolved is not null ? Mapping.Utc(resolved.Value) : null, severity, type, deviceId?.ToString());

    // ------------------------------------------------------------------------------------------------------------ fleet: cash

    private sealed record Row(int CassetteId, string TerminalId, string? Branch, string Region, string Device, short Unit, string? Currency, int? Face, int Capacity, int Low, int Count, decimal? Pct);

    private static async Task<(List<Row> Rows, bool Truncated)> FleetCassettes(Atm360DbContext db, ScopeContext scope, string? region, int limit, CancellationToken ct)
    {
        var visible = scope.VisibleAtmIds(db);
        var q = from c in db.Cassettes.AsNoTracking()
                join d in db.Devices.AsNoTracking() on c.DeviceId equals d.DeviceId
                join a in db.Atms.AsNoTracking() on d.AtmId equals a.AtmId
                where visible.Contains(a.AtmId) && d.IsActive && (c.CassetteType == 1 || c.CassetteType == 2) && (region == null || a.Region == region)
                orderby c.PercentFull, a.TerminalId, d.LogicalName, c.UnitNumber
                select new Row(c.CassetteId, a.TerminalId, a.Branch, a.Region, d.LogicalName, c.UnitNumber, c.CurrencyCode, c.FaceValue, c.Capacity, c.LowThreshold, c.NoteCount, c.PercentFull);
        var rows = await q.Take(limit + 1).ToListAsync(ct);
        return (rows.Take(limit).ToList(), rows.Count > limit);
    }

    private static async Task<IResult> CashOutlook(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> api, IOptions<AnalyticsOptions> ao, TimeProvider time, CancellationToken ct, int hours = 48, string? region = null, int limit = 500)
    {
        if (hours is < 1 or > 24 * 21 || limit is < 1 or > MaxFleetCassettes)
        {
            return ReadEndpoints.Problem(400, $"hours must be 1 to {24 * 21} and limit 1 to {MaxFleetCassettes}.");
        }

        var now = time.GetUtcNow();
        var (rows, truncated) = await FleetCassettes(db, ScopeContext.From(http.User, api.Value.Auth), region, limit, ct);
        var samples = await LoadSamples(db, [.. rows.Select(r => r.CassetteId)], now.UtcDateTime.AddDays(-HistoryDays), ct);
        var horizon = now.AddHours(hours);
        var items = new List<CashOutlookItemDto>();
        var without = 0;
        foreach (var r in rows)
        {
            var f = CashForecaster.Forecast(samples[r.CassetteId], r.Capacity, r.Low, now, ao.Value);
            if (f.Status is ForecastStatus.InsufficientData)
            {
                without++;
            }

            var soon = f.Status is ForecastStatus.AlreadyLow or ForecastStatus.AlreadyEmpty || (f.Status == ForecastStatus.Forecast && f.LowAt <= horizon);
            if (soon)
            {
                items.Add(new CashOutlookItemDto(r.TerminalId, r.Branch, r.Region, r.Device, r.Unit, r.Currency, r.Count, r.Low, f.Status.ToString(), f.Confidence.ToString(), f.LowAt, f.EmptyAt));
            }
        }

        var ordered = items.OrderBy(i => i.Status == nameof(ForecastStatus.AlreadyEmpty) ? 0 : i.Status == nameof(ForecastStatus.AlreadyLow) ? 1 : 2)
            .ThenBy(i => i.LowAt ?? DateTimeOffset.MinValue).ThenBy(i => i.TerminalId, StringComparer.Ordinal).ThenBy(i => i.Device, StringComparer.Ordinal).ThenBy(i => i.UnitNumber).ToList();
        return TypedResults.Ok(new CashOutlookDto(now, hours, rows.Count, without, truncated, ordered));
    }

    private static async Task<IResult> Capacity(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> api, IOptions<AnalyticsOptions> ao, TimeProvider time, CancellationToken ct, string? region = null, int limit = 500)
    {
        if (limit is < 1 or > MaxFleetCassettes)
        {
            return ReadEndpoints.Problem(400, $"limit must be 1 to {MaxFleetCassettes}.");
        }

        var o = ao.Value;
        var now = time.GetUtcNow();
        var (rows, _) = await FleetCassettes(db, ScopeContext.From(http.User, api.Value.Auth), region, limit, ct);
        var samples = await LoadSamples(db, [.. rows.Select(r => r.CassetteId)], now.UtcDateTime.AddDays(-HistoryDays), ct);
        var under = new List<CapacityItemDto>();
        var demand = new Dictionary<(string Region, string? Currency), (int N, double Notes, double Money, bool HasMoney)>();
        var without = 0;
        foreach (var r in rows)
        {
            var f = CashForecaster.Forecast(samples[r.CassetteId], r.Capacity, r.Low, now, o);
            if (f.NotesPerHour is null || f.Status == ForecastStatus.InsufficientData)
            {
                without++;
                continue;
            }

            var adv = CapacityPlanner.Advise(new CassetteDemand(r.CassetteId.ToString(), r.Currency, r.Face ?? 0, r.Capacity, r.Low, r.Count, f.NotesPerHour.Value), o);
            demand.TryGetValue((r.Region, r.Currency), out var d);
            demand[(r.Region, r.Currency)] = (d.N + 1, d.Notes + adv.NotesPerDay, d.Money + (adv.DemandPerDay ?? 0), d.HasMoney || adv.DemandPerDay is not null);
            if (adv.Undersized)
            {
                under.Add(new CapacityItemDto(r.TerminalId, r.Branch, r.Region, r.Device, r.Unit, r.Currency, r.Face ?? 0, r.Capacity, r.Count, ToDto(adv)));
            }
        }

        var groups = demand.OrderBy(k => k.Key.Region, StringComparer.Ordinal).ThenBy(k => k.Key.Currency, StringComparer.Ordinal)
            .Select(k => new CapacityGroupDto(k.Key.Region, k.Key.Currency, k.Value.N, Math.Round(k.Value.Notes, 0), k.Value.HasMoney ? Math.Round(k.Value.Money, 0) : null)).ToList();
        return TypedResults.Ok(new CapacityPlanDto(now, o.TargetCoverDays, rows.Count, without, groups, [.. under.OrderBy(u => u.Advice.DaysOfCoverWhenFull).ThenBy(u => u.TerminalId, StringComparer.Ordinal)]));
    }

    // ------------------------------------------------------------------------------------------------------------ fleet: faults

    private sealed record AlertRow(int AtmId, string TerminalId, string? Branch, string Region, byte Vendor, string Type, byte Severity, byte State, int? DeviceId, string? Device, DateTime First, DateTime? Resolved);

    private static IQueryable<AlertRow> AlertRows(Atm360DbContext db, ScopeContext scope, string? region, DateTime windowStart, DateTime windowEnd, bool startedInWindow = false)
    {
        var visible = scope.VisibleAtmIds(db);
        return from al in db.Alerts.AsNoTracking()
               join a in db.Atms.AsNoTracking() on al.AtmId equals a.AtmId
               join v in db.Vendors.AsNoTracking() on a.VendorId equals v.VendorId
               join d in db.Devices.AsNoTracking() on al.DeviceId equals d.DeviceId into dd
               from d in dd.DefaultIfEmpty()
               where visible.Contains(a.AtmId) && (region == null || a.Region == region) && al.FirstSeenUtc < windowEnd && (startedInWindow ? al.FirstSeenUtc >= windowStart : (al.ResolvedUtc == null || al.ResolvedUtc >= windowStart || al.State < 4))
               select new AlertRow(a.AtmId, a.TerminalId, a.Branch, a.Region, v.VendorType, al.AlertType, al.Severity, al.State, al.DeviceId, d.LogicalName, al.FirstSeenUtc, al.ResolvedUtc);
    }

    /// <summary>[from, to) in UTC. With neither given: the trailing <paramref name="days"/> ending now (the original behaviour). A window may not be empty, reversed, longer than 365 days or end in the future.</summary>
    internal static (DateTimeOffset From, DateTimeOffset To, string? Error) Window(DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset now, int days)
    {
        if (from is null && to is null)
        {
            return (now.AddDays(-days), now, null);
        }

        var end = to ?? now;
        var start = from ?? end.AddDays(-days);
        if (start >= end)
        {
            return (start, end, "'from' must be before 'to'.");
        }

        if (end - start > TimeSpan.FromDays(365))
        {
            return (start, end, "The period can be at most 365 days.");
        }

        return end > now.AddMinutes(5) ? (start, end, "'to' cannot be in the future.") : (start, end, null);
    }

    private static async Task<IResult> FleetTrends(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> api, TimeProvider time, CancellationToken ct,
        [Microsoft.AspNetCore.Mvc.FromQuery(Name = "from")] DateTimeOffset? fromQ = null, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "to")] DateTimeOffset? toQ = null, string? bucket = null, string? region = null, string? vendor = null)
    {
        if (!TrendCalculators.TryStep(bucket, out var step))
        {
            return ReadEndpoints.Problem(400, "bucket must be hour or day.");
        }

        var now = time.GetUtcNow();
        var window = Window(fromQ, toQ, now, step == TimeSpan.FromDays(1) ? 30 : 2);
        if (window.Error is not null)
        {
            return ReadEndpoints.Problem(400, window.Error);
        }

        var (from, to) = (window.From.UtcDateTime, window.To.UtcDateTime);
        if (TrendCalculators.PointCount(from, to, step) > TrendCalculators.MaxPoints)
        {
            return ReadEndpoints.Problem(400, $"That period needs more than {TrendCalculators.MaxPoints} points. Use bucket=day or a shorter period.");
        }

        byte? vendorType = null;
        if (vendor is not null)
        {
            if (!RefNames.VendorType.TryParse(vendor, out var vt) && !ScopeContext.VendorNames.TryGetValue(vendor, out vt))
            {
                return ReadEndpoints.Problem(400, "Unknown vendor.");
            }

            vendorType = vt;
        }

        var visible = ScopeContext.From(http.User, api.Value.Auth).VisibleAtmIds(db);
        var current = await db.AtmCurrentStates.AsNoTracking().Where(s => visible.Contains(s.AtmId) && (region == null || s.Region == region) && (vendorType == null || s.VendorType == vendorType))
            .Select(s => new { s.AtmId, s.Connectivity, s.StatusSinceUtc }).ToListAsync(ct);
        var ids = current.Select(c => c.AtmId).ToList();
        var history = await db.StatusHistory.AsNoTracking().Where(h => ids.Contains(h.AtmId) && h.ChangedUtc >= from && h.ChangedUtc < to)
            .OrderBy(h => h.ChangedUtc).Select(h => new { h.AtmId, h.ChangedUtc, h.PreviousConnectivity, h.Connectivity }).Take(MaxAlertRows + 1).ToListAsync(ct);
        if (history.Count > MaxAlertRows)
        {
            return ReadEndpoints.Problem(400, "Too many status changes in this period for one request. Narrow it by region or vendor, or shorten the period.");
        }

        var byAtm = history.GroupBy(h => h.AtmId).ToDictionary(g => g.Key, g => g.ToList());
        var timelines = current.Select(c =>
        {
            if (byAtm.TryGetValue(c.AtmId, out var ch))
            {
                // Before the first change in the window the ATM was in that change's previous state (set by an earlier change we did not load).
                return new ConnectivityTimeline(from, ch[0].PreviousConnectivity, [.. ch.Select(x => (x.ChangedUtc, x.Connectivity))]);
            }

            // No change in the window: it has been in its current state since StatusSinceUtc, and nothing is known before that.
            return new ConnectivityTimeline(c.StatusSinceUtc, c.Connectivity, []);
        }).ToList();
        var points = TrendCalculators.Connectivity(timelines, from, to, step)
            .Select(p => new FleetTrendPointDto(new DateTimeOffset(DateTime.SpecifyKind(p.At, DateTimeKind.Utc)), p.Connected, p.Silent, p.Disconnected, p.Unknown, p.NoHistory)).ToList();
        return TypedResults.Ok(new FleetTrendDto(window.From, window.To, step == TimeSpan.FromDays(1) ? "day" : "hour", timelines.Count, points,
            "Each point is the connectivity of every ATM at that instant, rebuilt from core.ATMStatusHistory. NoHistory counts ATMs whose state at that instant is not recorded; they are never counted as Connected. Sample instants are from, from + bucket, ... strictly before to."));
    }

    private static async Task<IResult> FaultTrend(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> api, TimeProvider time, CancellationToken ct,
        [Microsoft.AspNetCore.Mvc.FromQuery(Name = "from")] DateTimeOffset? fromQ = null, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "to")] DateTimeOffset? toQ = null, string? bucket = null, string? region = null, string? vendor = null)
    {
        if (!TrendCalculators.TryStep(bucket ?? "day", out var step))
        {
            return ReadEndpoints.Problem(400, "bucket must be hour or day.");
        }

        var now = time.GetUtcNow();
        var window = Window(fromQ, toQ, now, 30);
        if (window.Error is not null)
        {
            return ReadEndpoints.Problem(400, window.Error);
        }

        var (from, to) = (window.From.UtcDateTime, window.To.UtcDateTime);
        if (TrendCalculators.PointCount(from, to, step) > TrendCalculators.MaxPoints)
        {
            return ReadEndpoints.Problem(400, $"That period needs more than {TrendCalculators.MaxPoints} buckets. Use bucket=day or a shorter period.");
        }

        byte? vendorType = null;
        if (vendor is not null)
        {
            if (!RefNames.VendorType.TryParse(vendor, out var vt) && !ScopeContext.VendorNames.TryGetValue(vendor, out vt))
            {
                return ReadEndpoints.Problem(400, "Unknown vendor.");
            }

            vendorType = vt;
        }

        var visible = ScopeContext.From(http.User, api.Value.Auth).VisibleAtmIds(db);
        var atmIds = db.AtmCurrentStates.AsNoTracking().Where(s => visible.Contains(s.AtmId) && (region == null || s.Region == region) && (vendorType == null || s.VendorType == vendorType)).Select(s => s.AtmId);
        var rows = await db.Alerts.AsNoTracking().Where(a => a.FirstSeenUtc >= from && a.FirstSeenUtc < to && atmIds.Contains(a.AtmId))
            .Select(a => new { a.FirstSeenUtc, a.Severity, a.AlertType }).Take(MaxAlertRows + 1).ToListAsync(ct);
        if (rows.Count > MaxAlertRows)
        {
            return ReadEndpoints.Problem(400, "Too many alerts in this period for one request. Narrow it by region or vendor, or shorten the period.");
        }

        var buckets = rows.GroupBy(r => TrendCalculators.BucketStart(r.FirstSeenUtc, step, from)).ToDictionary(g => g.Key, g => g.ToList());
        var points = new List<FaultTrendPointDto>();
        for (var at = from; at < to; at += step)
        {
            var list = buckets.GetValueOrDefault(at) ?? [];
            points.Add(new FaultTrendPointDto(new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)), list.Count,
                [.. list.GroupBy(r => r.Severity).OrderByDescending(g => g.Key).Select(g => new FleetCount(RefNames.SeverityLevel.Name(g.Key), g.Count()))]));
        }

        var byType = rows.GroupBy(r => r.AlertType).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Take(20).Select(g => new FleetCount(g.Key, g.Count())).ToList();
        return TypedResults.Ok(new FaultTrendDto(window.From, window.To, step == TimeSpan.FromDays(1) ? "day" : "hour", rows.Count, points, byType,
            "Counts alerts by the time they were first raised (FirstSeenUtc), bucket start inclusive and end exclusive, UTC. Alerts are the fault records of this system; resolved alerts still count in the bucket they started in."));
    }

    private static async Task<IResult> Reliability(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> api, IOptions<AnalyticsOptions> ao, TimeProvider time, CancellationToken ct, int days = 30, string groupBy = "none", string? region = null, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "from")] DateTimeOffset? fromQ = null, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "to")] DateTimeOffset? toQ = null, string? vendor = null)
    {
        if (days is < 1 or > 365 || groupBy is not ("none" or "region" or "vendor" or "atm"))
        {
            return ReadEndpoints.Problem(400, "days must be 1 to 365 and groupBy none, region, vendor or atm.");
        }

        byte? vendorType = null;
        if (vendor is not null)
        {
            if (!RefNames.VendorType.TryParse(vendor, out var vt) && !ScopeContext.VendorNames.TryGetValue(vendor, out vt))
            {
                return ReadEndpoints.Problem(400, "Unknown vendor.");
            }

            vendorType = vt;
        }

        var o = ao.Value;
        var now = time.GetUtcNow();

        // Without from/to the window is the trailing 'days' ending now, exactly as before. With them the window is [from, to): from inclusive, to exclusive, UTC.
        var window = Window(fromQ, toQ, now, days);
        if (window.Error is not null)
        {
            return ReadEndpoints.Problem(400, window.Error);
        }

        var from = window.From;
        var to = window.To;
        var scope = ScopeContext.From(http.User, api.Value.Auth);
        var visible = scope.VisibleAtmIds(db);
        var atms = await (from a in db.Atms.AsNoTracking() join v in db.Vendors.AsNoTracking() on a.VendorId equals v.VendorId
                          where visible.Contains(a.AtmId) && (region == null || a.Region == region) && (vendorType == null || v.VendorType == vendorType) select new { a.AtmId, a.TerminalId, a.Region, v.VendorType }).ToListAsync(ct);
        var rows = await AlertRows(db, scope, region, from.UtcDateTime, to.UtcDateTime).Take(MaxAlertRows + 1).ToListAsync(ct);
        if (rows.Count > MaxAlertRows)
        {
            return ReadEndpoints.Problem(400, "Too many alerts in this period for one request. Narrow it by region or shorten the period.");
        }

        var perAtm = rows.GroupBy(r => r.AtmId).ToDictionary(g => g.Key, g => g.Select(r => ToFault(r.Type, r.Severity, r.State, r.DeviceId, r.First, r.Resolved)).ToList());
        var results = atms.Select(a => (Atm: a, R: ReliabilityCalculator.ForAsset(perAtm.GetValueOrDefault(a.AtmId) ?? [], from, to, o, now))).ToList();
        ReliabilityGroupDto Dto(string name, IReadOnlyCollection<AssetReliability> r)
        {
            var s = ReliabilityCalculator.Aggregate(r);
            return new ReliabilityGroupDto(name, s.Assets, s.Failures, s.OpenFailures, s.Availability, s.MtbfHours, s.MttrMinutes, s.MedianRepairMinutes, s.P90RepairMinutes, s.DowntimeMinutes);
        }

        var overall = ReliabilityCalculator.Aggregate([.. results.Select(x => x.R)]);
        var groups = groupBy switch
        {
            "region" => results.GroupBy(x => x.Atm.Region).Select(g => Dto(g.Key, [.. g.Select(x => x.R)])).OrderBy(g => g.Group, StringComparer.Ordinal).ToList(),
            "vendor" => results.GroupBy(x => x.Atm.VendorType).Select(g => Dto("vendor " + g.Key, [.. g.Select(x => x.R)])).OrderBy(g => g.Group, StringComparer.Ordinal).ToList(),
            "atm" => [.. results.Select(x => Dto(x.Atm.TerminalId, [x.R])).OrderBy(g => g.AvailabilityPercent ?? 100).ThenBy(g => g.Group, StringComparer.Ordinal).Take(100)],
            _ => new List<ReliabilityGroupDto>(),
        };
        var notes = overall.Notes + (groupBy == "atm" ? " Showing the 100 ATMs with the lowest availability." : string.Empty)
            + $" A failure is an alert of severity {o.FailureMinSeverity} or higher; downtime is the time under {string.Join(", ", o.OutageAlertTypes)} alerts, counted once when they overlap.";
        return TypedResults.Ok(new ReliabilityDto(from, to, groupBy, Dto("all", [.. results.Select(x => x.R)]), groups, notes.Trim()));
    }

    private static async Task<IResult> RecurringFaults(HttpContext http, Atm360DbContext db, IOptions<ApiOptions> api, IOptions<AnalyticsOptions> ao, TimeProvider time, CancellationToken ct, string? region = null, int limit = 100, int? days = null, int? min = null)
    {
        var o = ao.Value;
        var d = days ?? o.RecurringWindowDays;
        var m = min ?? o.RecurringMinCount;
        if (d is < 1 or > 365 || m is < 2 or > 1000 || limit is < 1 or > 1000)
        {
            return ReadEndpoints.Problem(400, "days must be 1 to 365, min 2 to 1000 and limit 1 to 1000.");
        }

        var now = time.GetUtcNow();
        var from = now.AddDays(-d);
        var rows = await AlertRows(db, ScopeContext.From(http.User, api.Value.Auth), region, from.UtcDateTime, now.UtcDateTime, startedInWindow: true).Take(MaxAlertRows + 1).ToListAsync(ct);
        if (rows.Count > MaxAlertRows)
        {
            return ReadEndpoints.Problem(400, "Too many alerts in this period for one request. Narrow it by region or shorten the period.");
        }

        var opts = new AnalyticsOptions { RecurringMinCount = m, RecurringWindowDays = d, FailureMinSeverity = o.FailureMinSeverity };
        var items = new List<RecurringFaultDto>();
        foreach (var g in rows.GroupBy(r => r.AtmId))
        {
            var first = g.First();
            var byDevice = g.GroupBy(r => r.DeviceId?.ToString() ?? string.Empty).ToDictionary(x => x.Key, x => x.First().Device, StringComparer.Ordinal);
            var faults = g.Select(r => ToFault(r.Type, r.Severity, r.State, r.DeviceId, r.First, r.Resolved)).ToList();
            foreach (var rec in FaultAnalysis.Recurring(faults, now, opts))
            {
                items.Add(new RecurringFaultDto(first.TerminalId, first.Branch, first.Region, rec.Type, rec.Device is null ? null : byDevice.GetValueOrDefault(rec.Device), rec.Count, rec.FirstAt, rec.LastAt, rec.MedianGapHours, rec.MeanRepairMinutes, rec.Trend.ToString()));
            }
        }

        var ordered = items.OrderByDescending(i => i.Trend == nameof(RecurrenceTrend.Accelerating)).ThenByDescending(i => i.Count).ThenBy(i => i.TerminalId, StringComparer.Ordinal).ThenBy(i => i.AlertType, StringComparer.Ordinal).ToList();
        return TypedResults.Ok(new RecurringFaultsDto(now, d, m, ordered.Count > limit, [.. ordered.Take(limit)]));
    }
}
