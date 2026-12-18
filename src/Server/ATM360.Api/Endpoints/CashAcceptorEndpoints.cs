using System.Security.Claims;
using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Api.Security;
using Atm360.Api.Services;
using Atm360.Server.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

/// <summary>
/// Phase S7. Cash-in module (CIM) cash-unit snapshots. Ingest is bound to the terminal named by the agent's certificate; reads obey the user's region and vendor scope.
/// Values the agent did not read are stored as null. Nothing here moves, counts or values money: it records what a unit holds and its reported status.
/// </summary>
public static class CashAcceptorEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] UnitTypes = ["CashIn", "Recycle", "Retract", "Reject", "Cassette", "Unknown"];

    public static void MapCashAcceptorIngestEndpoints(this IEndpointRouteBuilder ingest) => ingest.MapPost("/cash-units", IngestSnapshot).WithName("IngestCashAcceptorUnits");

    public static void MapCashAcceptorReadEndpoints(this IEndpointRouteBuilder api) =>
        api.MapGet("/atms/{terminalId}/cash-units", GetUnits).WithName("GetAtmCashAcceptorUnits").WithTags("Cash");

    private static async Task<IResult> IngestSnapshot(CashAcceptorSnapshotRequest body, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, TimeProvider time, CancellationToken ct)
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

        var why = Validate(body.Units);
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
            u.LogicalName, u.LogicalUnitNumber, u.PhysicalUnitId, UnitType = u.UnitType ?? "Unknown", u.Currency, u.Denomination, u.Count, u.Capacity, u.LowThreshold, u.CashState,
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
            if (source == CashProvenance.Unknown)
            {
                await db.Database.ExecuteSqlRawAsync("EXEC core.usp_ReportCashAcceptorUnits @AtmId, @ObservedUtc, @UnitsJson, @Accepted OUTPUT, @Skipped OUTPUT", ps, ct);
            }
            else
            {
                await db.Database.ExecuteSqlRawAsync("EXEC core.usp_ReportCashAcceptorUnits @AtmId, @ObservedUtc, @UnitsJson, @Accepted OUTPUT, @Skipped OUTPUT, @Source", [.. ps, new SqlParameter("@Source", System.Data.SqlDbType.TinyInt) { Value = source }], ct);
            }
        }
        catch (Exception ex) when (source != CashProvenance.Unknown && CashProvenance.IsSchemaMissing(ex))
        {
            return ReadEndpoints.Problem(503, CashProvenance.SchemaMessage);
        }
        return TypedResults.Ok(new CashAcceptorSnapshotResult((int)accepted.Value, (int)skipped.Value, now));
    }

    internal static string? Validate(List<CashAcceptorUnitDto>? units)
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

            if (u.LogicalUnitNumber is < 0 or > short.MaxValue)
            {
                return "LogicalUnitNumber is out of range.";
            }

            if (u.PhysicalUnitId is { Length: > 32 })
            {
                return "PhysicalUnitId is longer than 32 characters.";
            }

            if (u.UnitType is not null && !UnitTypes.Contains(u.UnitType, StringComparer.Ordinal))
            {
                return $"UnitType must be one of {string.Join(", ", UnitTypes)}.";
            }

            if (u.Count is < 0 or > 10_000_000 || u.Capacity is < 1 or > 10_000_000 || u.LowThreshold is < 0 or > 10_000_000 || u.Denomination is < 1 or > 1_000_000)
            {
                return "A count, capacity, threshold or denomination is out of range.";
            }

            if (u.CashState is < 0 or > 9)
            {
                return "CashState is out of range.";
            }

            if (u.Currency is not null && (u.Currency.Length != 3 || !u.Currency.All(c => c is >= 'A' and <= 'Z')))
            {
                return "Currency must be three capital letters.";
            }
        }

        return units.GroupBy(u => (u.LogicalName, u.LogicalUnitNumber)).Any(g => g.Count() > 1) ? "A cash unit is listed twice." : null;
    }

    private sealed record UnitSource(string Device, short LogicalUnitNumber, byte Source, int AtmId);

    private sealed record Row(string Device, short LogicalUnitNumber, string? PhysicalUnitId, string UnitType, string? CurrencyCode, int? Denomination, int? NoteCount, int? Capacity, int? LowThreshold,
        double? PercentFull, byte CashState, DateTime ObservedUtc);

    private static async Task<IResult> GetUnits(string terminalId, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> api, CancellationToken ct)
    {
        var atm = await db.Atms.AsNoTracking().Include(a => a.Vendor).FirstOrDefaultAsync(a => a.TerminalId == terminalId && a.IsActive, ct);
        if (atm is null || !ScopeContext.From(http.User, api.Value.Auth).Allows(atm.Region, atm.Vendor.VendorType))
        {
            return ReadEndpoints.NotFound();
        }

        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT d.LogicalName AS Device, u.LogicalUnitNumber, u.PhysicalUnitId, u.UnitType, u.CurrencyCode, u.Denomination, u.NoteCount, u.Capacity, u.LowThreshold,
                   CAST(u.PercentFull AS FLOAT) AS PercentFull, u.CashState, u.ObservedUtc
            FROM core.CashAcceptorUnit u JOIN core.ATMDevice d ON d.DeviceId = u.DeviceId
            WHERE d.AtmId = {atm.AtmId} AND d.IsActive = 1
            ORDER BY d.LogicalName, u.LogicalUnitNumber
            """).ToListAsync(ct);
        Dictionary<(string, int), byte> sources = [];
        try
        {
            sources = (await db.Database.SqlQuery<UnitSource>($"SELECT d.LogicalName AS Device, u.LogicalUnitNumber, u.Source, d.AtmId FROM core.CashAcceptorUnit u JOIN core.ATMDevice d ON d.DeviceId = u.DeviceId")
                .Where(x => x.AtmId == atm.AtmId).ToListAsync(ct)).ToDictionary(x => (x.Device, (int)x.LogicalUnitNumber), x => x.Source);
        }
        catch (Exception ex) when (CashProvenance.IsSchemaMissing(ex))
        {
            // db/34_CashProvenance.sql not applied: the units are still returned, with no source statement.
        }

        return TypedResults.Ok(rows.Select(r => new CashAcceptorUnitView(r.Device, r.LogicalUnitNumber, r.PhysicalUnitId, r.UnitType, r.CurrencyCode, r.Denomination, r.NoteCount, r.Capacity,
            r.LowThreshold, r.PercentFull is { } p ? (decimal)Math.Round(p, 1) : null, RefNames.CashState.Name(r.CashState), new DateTimeOffset(DateTime.SpecifyKind(r.ObservedUtc, DateTimeKind.Utc)),
            sources.TryGetValue((r.Device, r.LogicalUnitNumber), out var src) ? CashProvenance.Name(src) : null)).ToList());
    }
}
