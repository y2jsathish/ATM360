using System.Security.Claims;
using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Api.Security;
using Atm360.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

/// <summary>Phase 13: the agent reports the state of the computer inside the ATM; operators read it per ATM and as version counts across the fleet.</summary>
public static class HostEndpoints
{
    internal const int MaxSnapshotBytes = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static void MapHostIngestEndpoints(this IEndpointRouteBuilder ingest) =>
        ingest.MapPost("/host", Ingest).WithName("IngestHostSnapshot");

    public static void MapHostReadEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/atms/{terminalId}/host", GetHost).WithName("GetAtmHost").WithTags("ATMs");
        api.MapGet("/inventory/versions", Versions).WithName("GetVersionInventory").WithTags("Fleet");
    }

    private static async Task<IResult> Ingest(HostSnapshotRequest body, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, TimeProvider time, CancellationToken ct)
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
        var why = Validate(body.Snapshot, now, o.Value.Ingest);
        if (why is not null)
        {
            return ReadEndpoints.Problem(400, why);
        }

        var id = await db.Atms.AsNoTracking().Where(a => a.TerminalId == body.TerminalId && a.IsActive).Select(a => (int?)a.AtmId).FirstOrDefaultAsync(ct);
        if (id is null)
        {
            return ReadEndpoints.NotFound();
        }

        var s = body.Snapshot;
        var json = JsonSerializer.Serialize(s, Json);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxSnapshotBytes)
        {
            return ReadEndpoints.Problem(400, "The snapshot is larger than 64 KB.");
        }

        var fixedDisks = s.Disks?.Where(d => d.Kind == "Fixed" && d.TotalMb > 0).ToList();
        var stored = new SqlParameter("@Stored", System.Data.SqlDbType.Bit) { Direction = System.Data.ParameterDirection.Output };
        object P(object? v) => v ?? DBNull.Value;
        var ps = new object[]
        {
            new SqlParameter("@AtmId", id.Value),
            new SqlParameter("@CapturedUtc", System.Data.SqlDbType.DateTime2) { Value = s.CapturedUtc.UtcDateTime },
            new SqlParameter("@CpuPercent", System.Data.SqlDbType.TinyInt) { Value = P(s.Cpu is null ? null : (byte)Math.Round(s.Cpu.Percent)) },
            new SqlParameter("@MemoryAvailPercent", System.Data.SqlDbType.TinyInt) { Value = P(s.Memory is { TotalMb: > 0 } m ? (byte)Math.Round(m.AvailableMb * 100.0 / m.TotalMb) : null) },
            new SqlParameter("@MinDiskFreePercent", System.Data.SqlDbType.TinyInt) { Value = P(fixedDisks is { Count: > 0 } ? (byte)Math.Round(fixedDisks.Min(d => d.FreeMb * 100.0 / d.TotalMb)) : null) },
            new SqlParameter("@NetworkAdaptersUp", System.Data.SqlDbType.SmallInt) { Value = P(s.Network is null ? null : (short)s.Network.Adapters.Count(a => a.Up)) },
            new SqlParameter("@PendingReboot", System.Data.SqlDbType.Bit) { Value = P(s.Os?.PendingReboot) },
            new SqlParameter("@BiosVendor", System.Data.SqlDbType.NVarChar, 100) { Value = P(s.Bios?.Vendor) },
            new SqlParameter("@BiosVersion", System.Data.SqlDbType.NVarChar, 100) { Value = P(s.Bios?.Version) },
            new SqlParameter("@XfsManagerVersion", System.Data.SqlDbType.NVarChar, 50) { Value = P(s.XfsManager?.Version) },
            new SqlParameter("@AmtVersion", System.Data.SqlDbType.NVarChar, 50) { Value = P(s.Amt?.FirmwareVersion) },
            new SqlParameter("@AmtProvisioning", System.Data.SqlDbType.VarChar, 20) { Value = P(s.Amt?.Provisioning) },
            new SqlParameter("@OsName", System.Data.SqlDbType.NVarChar, 100) { Value = P(s.Os is null ? null : OsLabel(s.Os)) },
            new SqlParameter("@SnapshotJson", System.Data.SqlDbType.NVarChar, -1) { Value = json },
            stored,
        };
        await db.Database.ExecuteSqlRawAsync(
            "EXEC core.usp_UpsertHostTelemetry @AtmId, @CapturedUtc, @CpuPercent, @MemoryAvailPercent, @MinDiskFreePercent, @NetworkAdaptersUp, @PendingReboot, @BiosVendor, @BiosVersion, @XfsManagerVersion, @AmtVersion, @AmtProvisioning, @OsName, @SnapshotJson, @Stored OUTPUT", ps, ct);
        return TypedResults.Ok(new HostSnapshotResult(stored.Value is true, now));
    }

    /// <summary>The name and version the dashboard and the health score use, at most 100 characters.</summary>
    internal static string OsLabel(OsDto os)
    {
        var label = string.IsNullOrWhiteSpace(os.Version) ? os.Name.Trim() : $"{os.Name.Trim()} {os.Version.Trim()}";
        return label.Length <= 100 ? label : label[..100];
    }

    /// <summary>Returns the reason a snapshot is refused, or null. Ranges are checked here so one broken agent cannot store nonsense.</summary>
    internal static string? Validate(HostSnapshotDto? s, DateTimeOffset now, IngestOptions limits)
    {
        if (s is null)
        {
            return "A snapshot is required.";
        }

        if (s.CapturedUtc > now.AddMinutes(limits.MaxFutureMinutes) || s.CapturedUtc < now.AddDays(-limits.MaxEventAgeDays))
        {
            return "CapturedUtc is outside the accepted window.";
        }

        if (s.Cpu is { } c && (double.IsNaN(c.Percent) || c.Percent is < 0 or > 100 || c.LogicalCores is < 1 or > 4096))
        {
            return "Cpu is out of range.";
        }

        if (s.Memory is { } m && (m.TotalMb < 0 || m.AvailableMb < 0 || m.AvailableMb > m.TotalMb))
        {
            return "Memory is out of range.";
        }

        if (s.Disks is { } d && (d.Count > 64 || d.Any(x => string.IsNullOrWhiteSpace(x.Name) || x.Name.Length > 64 || x.TotalMb < 0 || x.FreeMb < 0 || x.FreeMb > x.TotalMb)))
        {
            return "Disks are out of range.";
        }

        if (s.Network is { } n && (n.Adapters is null || n.Adapters.Count > 64))
        {
            return "Network is out of range.";
        }

        if ((s.Services?.Count ?? 0) > 200 || (s.Applications?.Count ?? 0) > 100 || (s.Firmware?.Count ?? 0) > 100 || s.ActiveConditions.Count > 50 || s.Unavailable.Count > 50)
        {
            return "A list is longer than allowed.";
        }

        var longest = new[] { s.Bios?.Vendor, s.Bios?.Version, s.Bios?.ReleaseDate, s.Bios?.SystemManufacturer, s.Bios?.SystemProduct, s.XfsManager?.Version, s.XfsManager?.Path, s.Amt?.FirmwareVersion, s.Os?.Name, s.Os?.Version, s.Os?.Build }
            .Concat(s.Firmware?.SelectMany(f => new[] { f.Component, f.Version }) ?? [])
            .Concat(s.Services?.SelectMany(f => new[] { f.Name, f.State, f.StartType }) ?? [])
            .Concat(s.Applications?.Select(f => f.Name) ?? [])
            .Max(x => x?.Length ?? 0);
        if (longest > 200)
        {
            return "A text value is longer than 200 characters.";
        }

        if (s.Amt?.Provisioning is { } p && p is not ("Provisioned" or "NotProvisioned" or "Unknown"))
        {
            return "Amt.Provisioning must be Provisioned, NotProvisioned or Unknown.";
        }

        return null;
    }

    private static async Task<IResult> GetHost(string terminalId, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var atm = await db.Atms.AsNoTracking().Include(a => a.Vendor).FirstOrDefaultAsync(a => a.TerminalId == terminalId && a.IsActive, ct);
        if (atm is null || !ScopeContext.From(http.User, o.Value.Auth).Allows(atm.Region, atm.Vendor.VendorType))
        {
            return ReadEndpoints.NotFound();
        }

        var row = await db.HostTelemetries.AsNoTracking().FirstOrDefaultAsync(h => h.AtmId == atm.AtmId, ct);
        if (row is null)
        {
            return ReadEndpoints.NotFound();   // this ATM has not reported yet; that is not the same as "healthy"
        }

        var snap = JsonSerializer.Deserialize<HostSnapshotDto>(row.SnapshotJson, Json) ?? new HostSnapshotDto();
        return TypedResults.Ok(new HostDto(atm.TerminalId, Mapping.Utc(row.CapturedUtc), Mapping.Utc(row.ReceivedUtc), snap));
    }

    private static readonly Dictionary<string, string> Kinds = new(StringComparer.OrdinalIgnoreCase) { ["bios"] = "bios", ["amt"] = "amt", ["xfs-manager"] = "xfs", ["os"] = "os", ["agent"] = "agent" };

    private static async Task<IResult> Versions(string kind, HttpContext http, Atm360DbContext db, IOptions<ApiOptions> o, CancellationToken ct, string? region = null)
    {
        if (!Kinds.TryGetValue(kind ?? string.Empty, out var k))
        {
            return ReadEndpoints.Problem(400, "kind must be bios, amt, xfs-manager, os or agent.");
        }

        var visible = ScopeContext.From(http.User, o.Value.Auth).VisibleAtmIds(db);
        var atms = db.Atms.AsNoTracking().Where(a => visible.Contains(a.AtmId));
        if (!string.IsNullOrWhiteSpace(region))
        {
            atms = atms.Where(a => a.Region == region);
        }

        var rows = await atms.GroupJoin(db.HostTelemetries.AsNoTracking(), a => a.AtmId, h => h.AtmId, (a, h) => new { a.TerminalId, a.AgentVersion, Host = h.FirstOrDefault() }).ToListAsync(ct);
        var picks = rows.Select(r => (r.TerminalId, Key: k switch
        {
            "bios" => r.Host is null || r.Host.BiosVersion is null ? ((string?, string?)?)null : (r.Host.BiosVendor, r.Host.BiosVersion),
            "amt" => r.Host?.AmtVersion is null ? null : ("Intel AMT", r.Host.AmtVersion),
            "xfs" => r.Host?.XfsManagerVersion is null ? null : ("XFS manager", r.Host.XfsManagerVersion),
            "os" => r.Host?.OsName is null ? null : (null, r.Host.OsName),
            _ => r.AgentVersion is null ? null : ("ATM360 agent", r.AgentVersion),
        })).ToList();
        var groups = picks.Where(p => p.Key is not null).GroupBy(p => p.Key!.Value)
            .Select(g => new VersionCountDto(g.Key.Item1, g.Key.Item2, g.Count(), g.Select(x => x.TerminalId).OrderBy(x => x, StringComparer.Ordinal).Take(5).ToList()))
            .OrderByDescending(v => v.AtmCount).ThenBy(v => v.Vendor, StringComparer.Ordinal).ThenBy(v => v.Version, StringComparer.Ordinal).ToList();
        return TypedResults.Ok(new VersionInventoryDto(k, groups.Sum(g => g.AtmCount), picks.Count(p => p.Key is null), groups));
    }
}
