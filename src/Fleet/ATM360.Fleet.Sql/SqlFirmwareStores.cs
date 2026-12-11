using Atm360.AssetManagement;
using Atm360.FirmwareManagement;
using Atm360.Inventory;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

/// <summary>Firmware catalogue in fleet.FirmwareImage (db/23_Firmware_Configuration.sql). Every replace is conditional on Revision. NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlFirmwareStore(string connectionString) : IFirmwareStore
{
    private const string Select = """
        SELECT ImageId, ImageUid, VendorType, ComponentClass, Manufacturer, ModelPattern, FirmwareVersion, Sha256, SizeBytes, StorageRef, ReleaseNotesRef, MinCurrentVersion, Status, StatusReason,
               CreatedBy, CreatedUtc, ApprovedBy, ApprovedUtc, Revision
        FROM fleet.FirmwareImage
        """;

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    public async Task<FirmwareImage?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await Read(c, $"{Select} WHERE ImageUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<FirmwareStoreOutcome> AddAsync(FirmwareImage i, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT fleet.FirmwareImage (ImageUid, VendorType, ComponentClass, Manufacturer, ModelPattern, FirmwareVersion, Sha256, SizeBytes, StorageRef, ReleaseNotesRef, MinCurrentVersion, Status, StatusReason, CreatedBy, CreatedUtc, ApprovedBy, ApprovedUtc, Revision)
            VALUES (@uid, @vendor, @class, @mf, @model, @ver, @sha, @size, @ref, @notes, @min, @status, @reason, @by, @created, @appr, @apprAt, @rev)
            """;
        Bind(cmd, i);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            return FirmwareStoreOutcome.Ok;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return FirmwareStoreOutcome.Duplicate;
        }
    }

    public async Task<FirmwareStoreOutcome> ReplaceAsync(FirmwareImage i, long expectedRevision, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE fleet.FirmwareImage SET Status = @status, StatusReason = @reason, ApprovedBy = @appr, ApprovedUtc = @apprAt, Revision = @rev
            WHERE ImageUid = @uid AND Revision = @expected
            """;
        Bind(cmd, i);
        cmd.Parameters.Add(new SqlParameter("@expected", expectedRevision));
        if (await cmd.ExecuteNonQueryAsync(ct) == 1)
        {
            return FirmwareStoreOutcome.Ok;
        }

        await using var q = c.CreateCommand();
        q.CommandText = "SELECT 1 FROM fleet.FirmwareImage WHERE ImageUid = @uid";
        q.Parameters.Add(new SqlParameter("@uid", i.Id));
        return await q.ExecuteScalarAsync(ct) is null ? FirmwareStoreOutcome.NotFound : FirmwareStoreOutcome.VersionConflict;
    }

    public async Task<IReadOnlyList<FirmwareImage>> ListAsync(FleetVendor? vendor, ComponentClass? cls, ReleaseStatus? status, CancellationToken ct)
    {
        var where = new List<string>();
        var ps = new List<SqlParameter>();
        if (vendor is { } v)
        {
            where.Add("VendorType = @v");
            ps.Add(new("@v", (byte)v));
        }

        if (cls is { } k)
        {
            where.Add("ComponentClass = @k");
            ps.Add(new("@k", (byte)k));
        }

        if (status is { } s)
        {
            where.Add("Status = @s");
            ps.Add(new("@s", (byte)s));
        }

        await using var c = await OpenAsync(ct);
        return await Read(c, $"{Select} {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : string.Empty)} ORDER BY ImageId", ps, ct);
    }

    private static object N(string? s) => s is null ? DBNull.Value : s;

    private static void Bind(SqlCommand cmd, FirmwareImage i) => cmd.Parameters.AddRange(
    [
        new("@uid", i.Id), new("@vendor", (byte)i.Vendor), new("@class", (byte)i.Class), new("@mf", N(i.Manufacturer)), new("@model", i.ModelPattern), new("@ver", i.FirmwareVersion), new("@sha", i.Sha256),
        new("@size", i.SizeBytes), new("@ref", i.StorageRef), new("@notes", N(i.ReleaseNotesRef)), new("@min", N(i.MinCurrentVersion)), new("@status", (byte)i.Status), new("@reason", N(i.StatusReason)),
        new("@by", i.CreatedBy), new("@created", i.CreatedUtc.UtcDateTime), new("@appr", N(i.ApprovedBy)), new("@apprAt", i.ApprovedUtc is null ? DBNull.Value : i.ApprovedUtc.Value.UtcDateTime), new("@rev", i.Revision),
    ]);

    private static DateTimeOffset U(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    private static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static async Task<List<FirmwareImage>> Read(SqlConnection c, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps.ToArray());
        var l = new List<FirmwareImage>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new FirmwareImage
            {
                Seq = r.GetInt32(0), Id = r.GetGuid(1), Vendor = (FleetVendor)r.GetByte(2), Class = (ComponentClass)r.GetByte(3), Manufacturer = S(r, 4), ModelPattern = r.GetString(5), FirmwareVersion = r.GetString(6),
                Sha256 = r.GetString(7), SizeBytes = r.GetInt64(8), StorageRef = r.GetString(9), ReleaseNotesRef = S(r, 10), MinCurrentVersion = S(r, 11), Status = (ReleaseStatus)r.GetByte(12), StatusReason = S(r, 13),
                CreatedBy = r.GetString(14), CreatedUtc = U(r.GetDateTime(15)), ApprovedBy = S(r, 16), ApprovedUtc = r.IsDBNull(17) ? null : U(r.GetDateTime(17)), Revision = r.GetInt64(18),
            });
        }

        return l;
    }
}

/// <summary>Baselines in fleet.ConfigBaseline and fleet.ConfigBaselineRule. Rules are written once with the baseline. NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlBaselineStore(string connectionString) : IBaselineStore
{
    private const string Select = "SELECT BaselineId, BaselineUid, Name, ScopeBank, ScopeRegion, ScopeVendor, ScopeModelPattern, Status, CreatedBy, CreatedUtc, ApprovedBy, ApprovedUtc, Revision FROM fleet.ConfigBaseline";

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static object N(string? s) => s is null ? DBNull.Value : s;

    private static DateTimeOffset U(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    private static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public async Task<ConfigBaseline?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await Read(c, $"{Select} WHERE BaselineUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<bool> AddAsync(ConfigBaseline b, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        try
        {
            await using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT fleet.ConfigBaseline (BaselineUid, Name, ScopeBank, ScopeRegion, ScopeVendor, ScopeModelPattern, Status, CreatedBy, CreatedUtc, Revision)
                VALUES (@uid, @name, @bank, @region, @vendor, @model, @status, @by, @created, @rev);
                SELECT CAST(SCOPE_IDENTITY() AS INT);
                """;
            cmd.Parameters.AddRange([new("@uid", b.Id), new("@name", b.Name), new("@bank", N(b.Scope.BankCode)), new("@region", N(b.Scope.RegionCode)),
                new("@vendor", b.Scope.Vendor is null ? DBNull.Value : (object)(byte)b.Scope.Vendor.Value), new("@model", N(b.Scope.ModelPattern)), new("@status", (byte)b.Status), new("@by", b.CreatedBy),
                new("@created", b.CreatedUtc.UtcDateTime), new("@rev", b.Revision)]);
            var id = (int)(await cmd.ExecuteScalarAsync(ct))!;
            var no = 0;
            foreach (var r in b.Rules)
            {
                await using var rc = c.CreateCommand();
                rc.Transaction = tx;
                rc.CommandText = "INSERT fleet.ConfigBaselineRule (BaselineId, RuleNo, Kind, Subject, Op, Expected, Severity) VALUES (@b, @n, @k, @s, @o, @e, @v)";
                rc.Parameters.AddRange([new("@b", id), new("@n", (short)++no), new("@k", (byte)r.Kind), new("@s", r.Subject), new("@o", (byte)r.Op), new("@e", r.Expected), new("@v", (byte)r.Severity)]);
                await rc.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return true;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            await tx.RollbackAsync(ct);
            return false;
        }
    }

    public async Task<bool> ReplaceAsync(ConfigBaseline b, long expectedRevision, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE fleet.ConfigBaseline SET Status = @status, ApprovedBy = @appr, ApprovedUtc = @apprAt, Revision = @rev WHERE BaselineUid = @uid AND Revision = @expected";
        cmd.Parameters.AddRange([new("@status", (byte)b.Status), new("@appr", N(b.ApprovedBy)), new("@apprAt", b.ApprovedUtc is null ? DBNull.Value : (object)b.ApprovedUtc.Value.UtcDateTime), new("@rev", b.Revision), new("@uid", b.Id), new("@expected", expectedRevision)]);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<IReadOnlyList<ConfigBaseline>> ListAsync(ReleaseStatus? status, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        var ps = new List<SqlParameter>();
        if (status is { } st)
        {
            ps.Add(new SqlParameter("@s", (byte)st));
        }

        return await Read(c, status is null ? $"{Select} ORDER BY Name" : $"{Select} WHERE Status = @s ORDER BY Name", ps, ct);
    }

    private static async Task<List<ConfigBaseline>> Read(SqlConnection c, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        var heads = new List<(int Id, ConfigBaseline B)>();
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = sql;
            cmd.Parameters.AddRange(ps.ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                heads.Add((r.GetInt32(0), new ConfigBaseline
                {
                    Id = r.GetGuid(1), Name = r.GetString(2), Scope = new BaselineScope(S(r, 3), S(r, 4), r.IsDBNull(5) ? null : (FleetVendor)r.GetByte(5), S(r, 6)), Rules = [], Status = (ReleaseStatus)r.GetByte(7),
                    CreatedBy = r.GetString(8), CreatedUtc = U(r.GetDateTime(9)), ApprovedBy = S(r, 10), ApprovedUtc = r.IsDBNull(11) ? null : U(r.GetDateTime(11)), Revision = r.GetInt64(12),
                }));
            }
        }

        var result = new List<ConfigBaseline>();
        foreach (var (id, b) in heads)
        {
            var rules = new List<BaselineRule>();
            await using var rc = c.CreateCommand();
            rc.CommandText = "SELECT Kind, Subject, Op, Expected, Severity FROM fleet.ConfigBaselineRule WHERE BaselineId = @b ORDER BY RuleNo";
            rc.Parameters.Add(new SqlParameter("@b", id));
            await using var rr = await rc.ExecuteReaderAsync(ct);
            while (await rr.ReadAsync(ct))
            {
                rules.Add(new BaselineRule((RuleKind)rr.GetByte(0), rr.GetString(1), (RuleOp)rr.GetByte(2), rr.GetString(3), (Severity)rr.GetByte(4)));
            }

            result.Add(b with { Rules = rules });
        }

        return result;
    }
}
