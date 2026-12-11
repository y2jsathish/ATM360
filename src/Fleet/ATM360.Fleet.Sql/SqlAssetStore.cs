using System.Data;
using Atm360.AssetManagement;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

/// <summary>
/// Assets in fleet.Asset (db/21_AssetRepository.sql). The record and its history rows are written in one transaction; every replace is conditional on
/// <c>Revision</c>. Bank, region and site are stored as ids and exposed as codes. NOT VERIFIED against a SQL Server instance in the build environment.
/// </summary>
public sealed class SqlAssetStore(string connectionString) : IAssetStore
{
    private const string Select = """
        SELECT a.AssetId, a.AssetUid, b.BankCode, r.RegionCode, s.SiteCode, a.AssetTag, a.VendorType, a.Model, a.SerialNumber, a.TerminalId, a.AtmId, a.State, a.Ownership,
               a.PurchaseOrder, a.ReceivedUtc, a.CommissionedUtc, a.WarrantyEndUtc, a.LeaseEndUtc, a.ServiceProvider, a.Notes, a.CreatedUtc, a.CreatedBy, a.ModifiedUtc, a.Revision
        FROM fleet.Asset a
        JOIN fleet.Bank b ON b.BankId = a.BankId
        JOIN fleet.Region r ON r.RegionId = a.RegionId
        LEFT JOIN fleet.Site s ON s.SiteId = a.SiteId
        """;

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    public async Task<Asset?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await Read(c, null, $"{Select} WHERE a.AssetUid = @id", [new SqlParameter("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<Asset?> FindByTerminalAsync(string terminalId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await Read(c, null, $"{Select} WHERE a.TerminalId = @t AND a.State NOT IN (9, 11)", [new SqlParameter("@t", terminalId)], ct)).FirstOrDefault();
    }

    public async Task<StoreOutcome> AddAsync(Asset a, AssetStateChange firstState, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        try
        {
            var bankId = await Lookup(c, tx, "SELECT BankId FROM fleet.Bank WHERE BankCode = @c AND IsActive = 1", a.BankCode, ct);
            var regionId = bankId is null ? null : await Lookup(c, tx, "SELECT RegionId FROM fleet.Region WHERE BankId = @b AND RegionCode = @c AND IsActive = 1", a.RegionCode, ct, bankId);
            if (bankId is null || regionId is null)
            {
                await tx.RollbackAsync(ct);
                return StoreOutcome.UnknownLocation;
            }

            var siteId = a.SiteCode is null ? null : await Lookup(c, tx, "SELECT SiteId FROM fleet.Site WHERE BankId = @b AND SiteCode = @c AND IsActive = 1", a.SiteCode, ct, bankId);
            await using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT fleet.Asset (AssetUid, BankId, RegionId, SiteId, AssetTag, VendorType, Model, SerialNumber, TerminalId, AtmId, State, Ownership, PurchaseOrder, ReceivedUtc,
                                    CommissionedUtc, WarrantyEndUtc, LeaseEndUtc, ServiceProvider, Notes, CreatedUtc, CreatedBy, ModifiedUtc, Revision)
                VALUES (@uid, @bank, @region, @site, @tag, @vendor, @model, @serial, @term, @atm, @state, @own, @po, @recv, @comm, @warr, @lease, @prov, @notes, @created, @by, @modified, @rev);
                SELECT CAST(SCOPE_IDENTITY() AS INT);
                """;
            Bind(cmd, a, bankId.Value, regionId.Value, siteId);
            var assetId = (int)(await cmd.ExecuteScalarAsync(ct))!;
            await InsertState(c, tx, assetId, firstState, ct);
            await tx.CommitAsync(ct);
            return StoreOutcome.Ok;
        }
        catch (SqlException ex) when (Duplicate(ex) is { } d)
        {
            await tx.RollbackAsync(ct);
            return d;
        }
    }

    public async Task<StoreOutcome> ReplaceAsync(Asset a, long expectedVersion, AssetStateChange? state, IReadOnlyList<AssetFieldChange> fields, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        try
        {
            var bankId = await Lookup(c, tx, "SELECT BankId FROM fleet.Bank WHERE BankCode = @c", a.BankCode, ct);
            var regionId = bankId is null ? null : await Lookup(c, tx, "SELECT RegionId FROM fleet.Region WHERE BankId = @b AND RegionCode = @c", a.RegionCode, ct, bankId);
            if (bankId is null || regionId is null)
            {
                await tx.RollbackAsync(ct);
                return StoreOutcome.UnknownLocation;
            }

            var siteId = a.SiteCode is null ? null : await Lookup(c, tx, "SELECT SiteId FROM fleet.Site WHERE BankId = @b AND SiteCode = @c", a.SiteCode, ct, bankId);
            await using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE fleet.Asset SET RegionId = @region, SiteId = @site, Model = @model, TerminalId = @term, AtmId = @atm, State = @state, Ownership = @own, PurchaseOrder = @po,
                       ReceivedUtc = @recv, CommissionedUtc = @comm, WarrantyEndUtc = @warr, LeaseEndUtc = @lease, ServiceProvider = @prov, Notes = @notes, ModifiedUtc = @modified, Revision = @rev
                OUTPUT inserted.AssetId
                WHERE AssetUid = @uid AND Revision = @expected
                """;
            Bind(cmd, a, bankId.Value, regionId.Value, siteId);
            cmd.Parameters.Add(new SqlParameter("@expected", expectedVersion));
            var assetId = (int?)await cmd.ExecuteScalarAsync(ct);
            if (assetId is null)
            {
                await using var exists = c.CreateCommand();
                exists.Transaction = tx;
                exists.CommandText = "SELECT 1 FROM fleet.Asset WHERE AssetUid = @uid";
                exists.Parameters.Add(new SqlParameter("@uid", a.Id));
                var found = await exists.ExecuteScalarAsync(ct) is not null;
                await tx.RollbackAsync(ct);
                return found ? StoreOutcome.VersionConflict : StoreOutcome.NotFound;
            }

            if (state is not null)
            {
                await InsertState(c, tx, assetId.Value, state, ct);
            }

            foreach (var f in fields)
            {
                await using var fc = c.CreateCommand();
                fc.Transaction = tx;
                fc.CommandText = "INSERT fleet.AssetChange (AssetId, ChangedUtc, ChangedBy, FieldName, OldValue, NewValue) VALUES (@a, @at, @by, @f, @o, @n)";
                fc.Parameters.AddRange([new("@a", assetId.Value), new("@at", f.AtUtc.UtcDateTime), new("@by", f.ChangedBy), new("@f", f.Field), new("@o", N(f.OldValue)), new("@n", N(f.NewValue))]);
                await fc.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return StoreOutcome.Ok;
        }
        catch (SqlException ex) when (Duplicate(ex) is { } d)
        {
            await tx.RollbackAsync(ct);
            return d;
        }
    }

    public async Task<IReadOnlyList<Asset>> QueryAsync(AssetQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        var where = new List<string> { "a.AssetId > @after" };
        var ps = new List<SqlParameter> { new("@after", q.AfterSeq) };
        AddIn(where, ps, "b.BankCode", "sb", scope.Banks);
        AddIn(where, ps, "r.RegionCode", "sr", scope.Regions);
        if (scope.Vendors is { } vs)
        {
            AddIn(where, ps, "a.VendorType", "sv", vs.Select(v => ((byte)v).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet(), numeric: true);
        }

        if (q.BankCode is not null)
        {
            where.Add("b.BankCode = @bank");
            ps.Add(new("@bank", q.BankCode));
        }

        if (q.RegionCode is not null)
        {
            where.Add("r.RegionCode = @region");
            ps.Add(new("@region", q.RegionCode));
        }

        if (q.Vendor is { } v)
        {
            where.Add("a.VendorType = @vendor");
            ps.Add(new("@vendor", (byte)v));
        }

        if (q.State is { } st)
        {
            where.Add("a.State = @state");
            ps.Add(new("@state", (byte)st));
        }

        if (!string.IsNullOrWhiteSpace(q.Text))
        {
            where.Add("(a.AssetTag LIKE @text ESCAPE '\\' OR a.SerialNumber LIKE @text ESCAPE '\\' OR a.Model LIKE @text ESCAPE '\\' OR a.TerminalId LIKE @text ESCAPE '\\')");
            ps.Add(new("@text", "%" + q.Text.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[") + "%"));
        }

        await using var c = await OpenAsync(ct);
        return await Read(c, null, $"{Select} WHERE {string.Join(" AND ", where)} ORDER BY a.AssetId OFFSET 0 ROWS FETCH NEXT {Math.Clamp(limit, 1, 5001)} ROWS ONLY", ps, ct);
    }

    public async Task<IReadOnlyList<AssetStateChange>> StateHistoryAsync(Guid assetId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT h.FromState, h.ToState, h.ChangedUtc, h.RequestedBy, h.ApprovedBy, h.Reason, h.ChangeRef
            FROM fleet.AssetStateHistory h JOIN fleet.Asset a ON a.AssetId = h.AssetId WHERE a.AssetUid = @id ORDER BY h.HistoryId
            """;
        cmd.Parameters.Add(new SqlParameter("@id", assetId));
        var list = new List<AssetStateChange>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new AssetStateChange(assetId, r.IsDBNull(0) ? null : (AssetState)r.GetByte(0), (AssetState)r.GetByte(1), U(r.GetDateTime(2)), r.GetString(3), S(r, 4), S(r, 5), S(r, 6)));
        }

        return list;
    }

    public async Task<IReadOnlyList<AssetFieldChange>> FieldHistoryAsync(Guid assetId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT h.ChangedUtc, h.ChangedBy, h.FieldName, h.OldValue, h.NewValue
            FROM fleet.AssetChange h JOIN fleet.Asset a ON a.AssetId = h.AssetId WHERE a.AssetUid = @id ORDER BY h.ChangeId
            """;
        cmd.Parameters.Add(new SqlParameter("@id", assetId));
        var list = new List<AssetFieldChange>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new AssetFieldChange(assetId, U(r.GetDateTime(0)), r.GetString(1), r.GetString(2), S(r, 3), S(r, 4)));
        }

        return list;
    }

    // ---- helpers

    private static void AddIn(List<string> where, List<SqlParameter> ps, string column, string prefix, IReadOnlySet<string>? values, bool numeric = false)
    {
        if (values is null)
        {
            return;
        }

        if (values.Count == 0)
        {
            where.Add("1 = 0");   // an empty scope sees nothing
            return;
        }

        var names = new List<string>();
        foreach (var v in values)
        {
            var n = $"@{prefix}{names.Count}";
            names.Add(n);
            ps.Add(numeric ? new SqlParameter(n, byte.Parse(v, System.Globalization.CultureInfo.InvariantCulture)) : new SqlParameter(n, v));
        }

        where.Add($"{column} IN ({string.Join(", ", names)})");
    }

    private static void Bind(SqlCommand cmd, Asset a, int bankId, int regionId, int? siteId)
    {
        cmd.Parameters.AddRange(
        [
            new("@uid", a.Id), new("@bank", bankId), new("@region", regionId), new("@site", siteId is null ? DBNull.Value : (object)siteId.Value), new("@tag", a.AssetTag), new("@vendor", (byte)a.Vendor),
            new("@model", a.Model), new("@serial", a.SerialNumber), new("@term", N(a.TerminalId)), new("@atm", a.AtmId is null ? DBNull.Value : (object)a.AtmId.Value), new("@state", (byte)a.State),
            new("@own", (byte)a.Ownership), new("@po", N(a.PurchaseOrder)), new("@recv", N(a.ReceivedUtc)), new("@comm", N(a.CommissionedUtc)), new("@warr", N(a.WarrantyEndUtc)),
            new("@lease", N(a.LeaseEndUtc)), new("@prov", N(a.ServiceProvider)), new("@notes", N(a.Notes)), new("@created", a.CreatedUtc.UtcDateTime), new("@by", a.CreatedBy),
            new("@modified", a.ModifiedUtc.UtcDateTime), new("@rev", a.Version),
        ]);
    }

    private static async Task InsertState(SqlConnection c, SqlTransaction tx, int assetId, AssetStateChange s, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT fleet.AssetStateHistory (AssetId, FromState, ToState, ChangedUtc, RequestedBy, ApprovedBy, Reason, ChangeRef)
            VALUES (@a, @from, @to, @at, @by, @appr, @reason, @ref)
            """;
        cmd.Parameters.AddRange([new("@a", assetId), new("@from", s.From is null ? DBNull.Value : (object)(byte)s.From.Value), new("@to", (byte)s.To), new("@at", s.AtUtc.UtcDateTime), new("@by", s.RequestedBy),
            new("@appr", N(s.ApprovedBy)), new("@reason", N(s.Reason)), new("@ref", N(s.ChangeRef))]);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int?> Lookup(SqlConnection c, SqlTransaction tx, string sql, string code, CancellationToken ct, int? parent = null)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.Add(new SqlParameter("@c", code));
        if (parent is not null)
        {
            cmd.Parameters.Add(new SqlParameter("@b", parent.Value));
        }

        var o = await cmd.ExecuteScalarAsync(ct);
        return o is int i ? i : null;
    }

    private static StoreOutcome? Duplicate(SqlException ex)
    {
        if (ex.Number is not (2601 or 2627))
        {
            return null;
        }

        return ex.Message switch
        {
            var m when m.Contains("UQ_fleet_Asset_VendorSerial", StringComparison.Ordinal) => StoreOutcome.DuplicateSerial,
            var m when m.Contains("UQ_fleet_Asset_Tag", StringComparison.Ordinal) => StoreOutcome.DuplicateTag,
            var m when m.Contains("UQ_fleet_Asset_Atm", StringComparison.Ordinal) || m.Contains("UQ_fleet_Asset_Terminal", StringComparison.Ordinal) => StoreOutcome.DuplicateTerminalLink,
            _ => null,
        };
    }

    private static async Task<List<Asset>> Read(SqlConnection c, SqlTransaction? tx, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps.ToArray());
        var list = new List<Asset>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new Asset
            {
                Seq = r.GetInt32(0),
                Id = r.GetGuid(1),
                BankCode = r.GetString(2),
                RegionCode = r.GetString(3),
                SiteCode = S(r, 4),
                AssetTag = r.GetString(5),
                Vendor = (FleetVendor)r.GetByte(6),
                Model = r.GetString(7),
                SerialNumber = r.GetString(8),
                TerminalId = S(r, 9),
                AtmId = r.IsDBNull(10) ? null : r.GetInt32(10),
                State = (AssetState)r.GetByte(11),
                Ownership = (OwnershipType)r.GetByte(12),
                PurchaseOrder = S(r, 13),
                ReceivedUtc = D(r, 14),
                CommissionedUtc = D(r, 15),
                WarrantyEndUtc = D(r, 16),
                LeaseEndUtc = D(r, 17),
                ServiceProvider = S(r, 18),
                Notes = S(r, 19),
                CreatedUtc = U(r.GetDateTime(20)),
                CreatedBy = r.GetString(21),
                ModifiedUtc = U(r.GetDateTime(22)),
                Version = r.GetInt64(23),
            });
        }

        return list;
    }

    private static DateTimeOffset U(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    private static DateTimeOffset? D(SqlDataReader r, int i) => r.IsDBNull(i) ? null : U(r.GetDateTime(i));

    private static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static object N(string? s) => s is null ? DBNull.Value : s;

    private static object N(DateTimeOffset? d) => d is null ? DBNull.Value : d.Value.UtcDateTime;
}
