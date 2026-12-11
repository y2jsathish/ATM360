using Atm360.AssetManagement;
using Atm360.Compliance;
using Atm360.Provisioning;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

/// <summary>Compliance exceptions and snapshots in fleet.ComplianceException, fleet.ComplianceSnapshot and fleet.ComplianceSnapshotControl (db/27_Compliance_Vendors.sql). NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlComplianceStore(string connectionString) : IComplianceStore
{
    private const string ExceptionSelect = """
        SELECT x.ExceptionId, x.ExceptionUid, x.ControlId, x.AssetUid, x.BankCode, x.RegionCode, x.VendorType, x.Reason, x.ExpiresUtc, x.State, x.RequestedBy, x.CreatedUtc, x.DecidedBy, x.DecidedUtc, x.DecisionNote, x.Revision
        FROM fleet.ComplianceException x
        """;

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    public async Task<ComplianceException?> GetExceptionAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadExceptions(c, $"{ExceptionSelect} WHERE x.ExceptionUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<CaseStoreOutcome> AddExceptionAsync(ComplianceException e, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT fleet.ComplianceException (ExceptionUid, ControlId, AssetUid, BankCode, RegionCode, VendorType, Reason, ExpiresUtc, State, RequestedBy, CreatedUtc, Revision)
            VALUES (@uid, @control, @asset, @bank, @region, @vendor, @reason, @expires, @state, @by, @created, @rev)
            """;
        cmd.Parameters.AddRange([new("@uid", e.Id), new("@control", e.ControlId), new("@asset", e.AssetId), new("@bank", e.BankCode), new("@region", e.RegionCode),
            new("@vendor", e.Vendor is null ? DBNull.Value : (object)(byte)e.Vendor.Value), new("@reason", e.Reason), new("@expires", e.ExpiresUtc.UtcDateTime), new("@state", (byte)e.State),
            new("@by", e.RequestedBy), new("@created", e.CreatedUtc.UtcDateTime), new("@rev", e.Revision)]);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            return CaseStoreOutcome.Ok;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return CaseStoreOutcome.Duplicate;   // UX_fleet_CEx_Active: one pending or approved exception per asset and control
        }
    }

    public async Task<CaseStoreOutcome> ReplaceExceptionAsync(ComplianceException e, long expectedRevision, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE fleet.ComplianceException SET State = @state, DecidedBy = @by, DecidedUtc = @at, DecisionNote = @note, Revision = @rev WHERE ExceptionUid = @uid AND Revision = @expected";
        cmd.Parameters.AddRange([new("@state", (byte)e.State), new("@by", SqlHelpers.N(e.DecidedBy)), new("@at", SqlHelpers.D(e.DecidedUtc)), new("@note", SqlHelpers.N(e.DecisionNote)), new("@rev", e.Revision), new("@uid", e.Id), new("@expected", expectedRevision)]);
        if (await cmd.ExecuteNonQueryAsync(ct) == 1)
        {
            return CaseStoreOutcome.Ok;
        }

        await using var q = c.CreateCommand();
        q.CommandText = "SELECT 1 FROM fleet.ComplianceException WHERE ExceptionUid = @uid";
        q.Parameters.Add(new SqlParameter("@uid", e.Id));
        return await q.ExecuteScalarAsync(ct) is not null ? CaseStoreOutcome.VersionConflict : CaseStoreOutcome.NotFound;
    }

    public async Task<IReadOnlyList<ComplianceException>> ExceptionsAsync(ExceptionQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        var where = new List<string> { "x.ExceptionId > @after" };
        var ps = new List<SqlParameter> { new("@after", q.AfterSeq) };
        SqlHelpers.AddScope(where, ps, scope);
        if (q.BankCode is not null)
        {
            where.Add("x.BankCode = @bank");
            ps.Add(new("@bank", q.BankCode.ToUpperInvariant()));
        }

        if (q.State is { } s)
        {
            where.Add("x.State = @state");
            ps.Add(new("@state", (byte)s));
        }

        if (q.AssetId is { } a)
        {
            where.Add("x.AssetUid = @asset");
            ps.Add(new("@asset", a));
        }

        ps.Add(new("@limit", limit));
        await using var c = await OpenAsync(ct);
        return await ReadExceptions(c, $"{ExceptionSelect} WHERE {string.Join(" AND ", where)} ORDER BY x.ExceptionId OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", ps, ct);
    }

    public async Task<IReadOnlyList<ComplianceException>> ActiveExceptionsAsync(DateTimeOffset now, FleetScope scope, CancellationToken ct)
    {
        var where = new List<string> { "x.State = 2", "x.ExpiresUtc > @now" };
        var ps = new List<SqlParameter> { new("@now", now.UtcDateTime) };
        SqlHelpers.AddScope(where, ps, scope);
        await using var c = await OpenAsync(ct);
        return await ReadExceptions(c, $"{ExceptionSelect} WHERE {string.Join(" AND ", where)} ORDER BY x.ExceptionId", ps, ct);
    }

    public async Task SaveSnapshotAsync(ComplianceSnapshot s, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT fleet.ComplianceSnapshot (SnapshotUid, AtUtc, BankCode, AssetsChecked, Truncated, Score, TakenBy)
            OUTPUT INSERTED.SnapshotId
            VALUES (@uid, @at, @bank, @checked, @trunc, @score, @by)
            """;
        cmd.Parameters.AddRange([new("@uid", s.Id), new("@at", s.AtUtc.UtcDateTime), new("@bank", SqlHelpers.N(s.BankCode)), new("@checked", s.AssetsChecked), new("@trunc", s.Truncated),
            new("@score", s.Score is null ? DBNull.Value : (object)s.Score.Value), new("@by", s.TakenBy)]);
        var id = (long)(await cmd.ExecuteScalarAsync(ct))!;
        foreach (var k in s.Controls)
        {
            await using var ins = c.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT fleet.ComplianceSnapshotControl (SnapshotId, ControlId, Passed, Failed, Waived, Assessed) VALUES (@id, @control, @passed, @failed, @waived, @assessed)";
            ins.Parameters.AddRange([new("@id", id), new("@control", k.ControlId), new("@passed", k.Passed), new("@failed", k.Failed), new("@waived", k.Waived), new("@assessed", k.Assessed)]);
            await ins.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ComplianceSnapshot>> SnapshotsAsync(string? bank, int limit, FleetScope scope, CancellationToken ct)
    {
        var where = new List<string>();
        var ps = new List<SqlParameter>();
        if (bank is not null)
        {
            where.Add("s.BankCode = @bank");
            ps.Add(new("@bank", bank));
        }

        if (scope.Banks is { } banks)
        {
            if (banks.Count == 0)
            {
                where.Add("1 = 0");
            }
            else
            {
                var names = new List<string>();
                foreach (var b in banks)
                {
                    var n = $"@sb{names.Count}";
                    names.Add(n);
                    ps.Add(new SqlParameter(n, b.ToUpperInvariant()));
                }

                where.Add($"s.BankCode IN ({string.Join(", ", names)})");   // a whole-fleet snapshot (null bank) is hidden from a bank-limited scope
            }
        }

        ps.Add(new("@limit", limit));
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT s.SnapshotId, s.SnapshotUid, s.AtUtc, s.BankCode, s.AssetsChecked, s.Truncated, s.Score, s.TakenBy FROM fleet.ComplianceSnapshot s {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : string.Empty)} ORDER BY s.SnapshotId DESC OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY";
        cmd.Parameters.AddRange([.. ps]);
        var heads = new List<(long Id, Guid Uid, DateTimeOffset At, string? Bank, int Checked, bool Trunc, double? Score, string By)>();
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                heads.Add((r.GetInt64(0), r.GetGuid(1), SqlHelpers.U(r.GetDateTime(2)), SqlHelpers.S(r, 3), r.GetInt32(4), r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetDouble(6), r.GetString(7)));
            }
        }

        var list = new List<ComplianceSnapshot>(heads.Count);
        foreach (var h in heads)
        {
            await using var k = c.CreateCommand();
            k.CommandText = "SELECT ControlId, Passed, Failed, Waived, Assessed FROM fleet.ComplianceSnapshotControl WHERE SnapshotId = @id ORDER BY ControlId";
            k.Parameters.Add(new SqlParameter("@id", h.Id));
            var controls = new List<SnapshotControl>();
            await using var kr = await k.ExecuteReaderAsync(ct);
            while (await kr.ReadAsync(ct))
            {
                controls.Add(new SnapshotControl(kr.GetString(0), kr.GetInt32(1), kr.GetInt32(2), kr.GetInt32(3), kr.GetBoolean(4)));
            }

            list.Add(new ComplianceSnapshot(h.Uid, h.Id, h.At, h.Bank, h.Checked, h.Trunc, h.Score, h.By, controls));
        }

        return list;
    }

    private static async Task<IReadOnlyList<ComplianceException>> ReadExceptions(SqlConnection c, string sql, List<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange([.. ps]);
        var l = new List<ComplianceException>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new ComplianceException
            {
                Seq = r.GetInt64(0), Id = r.GetGuid(1), ControlId = r.GetString(2), AssetId = r.GetGuid(3), BankCode = r.GetString(4), RegionCode = r.GetString(5), Vendor = r.IsDBNull(6) ? null : (FleetVendor)r.GetByte(6),
                Reason = r.GetString(7), ExpiresUtc = SqlHelpers.U(r.GetDateTime(8)), State = (ExceptionState)r.GetByte(9), RequestedBy = r.GetString(10), CreatedUtc = SqlHelpers.U(r.GetDateTime(11)),
                DecidedBy = SqlHelpers.S(r, 12), DecidedUtc = SqlHelpers.UN(r, 13), DecisionNote = SqlHelpers.S(r, 14), Revision = r.GetInt64(15),
            });
        }

        return l;
    }
}

/// <summary>Vendor profiles, model lifecycle dates and support contracts (db/27_Compliance_Vendors.sql). NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlVendorStore(string connectionString) : IVendorStore
{
    private const string ModelSelect = "SELECT ModelId, ModelUid, VendorType, ModelPattern, EndOfSaleUtc, EndOfSupportUtc, Notes, UpdatedBy, UpdatedUtc, Revision FROM fleet.ModelLifecycle";

    private const string ContractSelect = "SELECT ContractId, ContractUid, VendorType, BankCode, ContractRef, Description, StartUtc, EndUtc, CreatedBy, CreatedUtc, CancelledBy, CancelledUtc, Revision FROM fleet.SupportContract";

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static bool IsDuplicate(SqlException ex) => ex.Number is 2601 or 2627;

    public async Task<IReadOnlyList<VendorProfile>> ProfilesAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT VendorType, DisplayName, SupportContact, SupportPhone, SupportUrl, EscalationNote, UpdatedBy, UpdatedUtc, Revision FROM fleet.VendorProfile ORDER BY VendorType";
        var l = new List<VendorProfile>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new VendorProfile((FleetVendor)r.GetByte(0), r.GetString(1), SqlHelpers.S(r, 2), SqlHelpers.S(r, 3), SqlHelpers.S(r, 4), SqlHelpers.S(r, 5), r.GetString(6), SqlHelpers.U(r.GetDateTime(7)), r.GetInt64(8)));
        }

        return l;
    }

    public async Task<CaseStoreOutcome> SaveProfileAsync(VendorProfile p, long expectedRevision, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        if (expectedRevision == 0)
        {
            cmd.CommandText = """
                INSERT fleet.VendorProfile (VendorType, DisplayName, SupportContact, SupportPhone, SupportUrl, EscalationNote, UpdatedBy, UpdatedUtc, Revision)
                VALUES (@v, @name, @contact, @phone, @url, @esc, @by, @at, @rev)
                """;
        }
        else
        {
            cmd.CommandText = """
                UPDATE fleet.VendorProfile SET DisplayName = @name, SupportContact = @contact, SupportPhone = @phone, SupportUrl = @url, EscalationNote = @esc, UpdatedBy = @by, UpdatedUtc = @at, Revision = @rev
                WHERE VendorType = @v AND Revision = @expected
                """;
            cmd.Parameters.Add(new SqlParameter("@expected", expectedRevision));
        }

        cmd.Parameters.AddRange([new("@v", (byte)p.Vendor), new("@name", p.DisplayName), new("@contact", SqlHelpers.N(p.SupportContact)), new("@phone", SqlHelpers.N(p.SupportPhone)), new("@url", SqlHelpers.N(p.SupportUrl)),
            new("@esc", SqlHelpers.N(p.EscalationNote)), new("@by", p.UpdatedBy), new("@at", p.UpdatedUtc.UtcDateTime), new("@rev", p.Revision)]);
        try
        {
            return await cmd.ExecuteNonQueryAsync(ct) == 1 ? CaseStoreOutcome.Ok : CaseStoreOutcome.VersionConflict;
        }
        catch (SqlException ex) when (expectedRevision == 0 && IsDuplicate(ex))
        {
            return CaseStoreOutcome.Duplicate;
        }
    }

    public async Task<IReadOnlyList<ModelLifecycle>> ModelsAsync(FleetVendor? vendor, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return vendor is { } v
            ? await ReadModels(c, $"{ModelSelect} WHERE VendorType = @v ORDER BY ModelId", [new("@v", (byte)v)], ct)
            : await ReadModels(c, $"{ModelSelect} ORDER BY ModelId", [], ct);
    }

    public async Task<ModelLifecycle?> GetModelAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadModels(c, $"{ModelSelect} WHERE ModelUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<ModelLifecycle?> FindModelAsync(FleetVendor vendor, string pattern, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadModels(c, $"{ModelSelect} WHERE VendorType = @v AND ModelPattern = @p", [new("@v", (byte)vendor), new("@p", pattern)], ct)).FirstOrDefault();
    }

    public async Task<CaseStoreOutcome> SaveModelAsync(ModelLifecycle m, long expectedRevision, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        if (expectedRevision == 0)
        {
            cmd.CommandText = """
                INSERT fleet.ModelLifecycle (ModelUid, VendorType, ModelPattern, EndOfSaleUtc, EndOfSupportUtc, Notes, UpdatedBy, UpdatedUtc, Revision)
                VALUES (@uid, @v, @pattern, @sale, @support, @notes, @by, @at, @rev)
                """;
        }
        else
        {
            cmd.CommandText = """
                UPDATE fleet.ModelLifecycle SET VendorType = @v, ModelPattern = @pattern, EndOfSaleUtc = @sale, EndOfSupportUtc = @support, Notes = @notes, UpdatedBy = @by, UpdatedUtc = @at, Revision = @rev
                WHERE ModelUid = @uid AND Revision = @expected
                """;
            cmd.Parameters.Add(new SqlParameter("@expected", expectedRevision));
        }

        cmd.Parameters.AddRange([new("@uid", m.Id), new("@v", (byte)m.Vendor), new("@pattern", m.ModelPattern), new("@sale", SqlHelpers.D(m.EndOfSaleUtc)), new("@support", SqlHelpers.D(m.EndOfSupportUtc)),
            new("@notes", SqlHelpers.N(m.Notes)), new("@by", m.UpdatedBy), new("@at", m.UpdatedUtc.UtcDateTime), new("@rev", m.Revision)]);
        try
        {
            if (await cmd.ExecuteNonQueryAsync(ct) == 1)
            {
                return CaseStoreOutcome.Ok;
            }
        }
        catch (SqlException ex) when (IsDuplicate(ex))
        {
            return CaseStoreOutcome.Duplicate;
        }

        await using var q = c.CreateCommand();
        q.CommandText = "SELECT 1 FROM fleet.ModelLifecycle WHERE ModelUid = @uid";
        q.Parameters.Add(new SqlParameter("@uid", m.Id));
        return await q.ExecuteScalarAsync(ct) is not null ? CaseStoreOutcome.VersionConflict : CaseStoreOutcome.NotFound;
    }

    public async Task<IReadOnlyList<SupportContract>> ContractsAsync(FleetVendor? vendor, string? bank, CancellationToken ct)
    {
        var where = new List<string>();
        var ps = new List<SqlParameter>();
        if (vendor is { } v)
        {
            where.Add("VendorType = @v");
            ps.Add(new("@v", (byte)v));
        }

        if (bank is not null)
        {
            where.Add("BankCode = @bank");
            ps.Add(new("@bank", bank));
        }

        await using var c = await OpenAsync(ct);
        return await ReadContracts(c, $"{ContractSelect} {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : string.Empty)} ORDER BY ContractId", ps, ct);
    }

    public async Task<SupportContract?> GetContractAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadContracts(c, $"{ContractSelect} WHERE ContractUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<CaseStoreOutcome> AddContractAsync(SupportContract s, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT fleet.SupportContract (ContractUid, VendorType, BankCode, ContractRef, Description, StartUtc, EndUtc, CreatedBy, CreatedUtc, Revision)
            VALUES (@uid, @v, @bank, @ref, @desc, @start, @end, @by, @created, @rev)
            """;
        cmd.Parameters.AddRange([new("@uid", s.Id), new("@v", (byte)s.Vendor), new("@bank", s.BankCode), new("@ref", s.ContractRef), new("@desc", SqlHelpers.N(s.Description)), new("@start", s.StartUtc.UtcDateTime),
            new("@end", s.EndUtc.UtcDateTime), new("@by", s.CreatedBy), new("@created", s.CreatedUtc.UtcDateTime), new("@rev", s.Revision)]);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            return CaseStoreOutcome.Ok;
        }
        catch (SqlException ex) when (IsDuplicate(ex))
        {
            return CaseStoreOutcome.Duplicate;
        }
    }

    public async Task<CaseStoreOutcome> ReplaceContractAsync(SupportContract s, long expectedRevision, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE fleet.SupportContract SET CancelledBy = @by, CancelledUtc = @at, Revision = @rev WHERE ContractUid = @uid AND Revision = @expected";
        cmd.Parameters.AddRange([new("@by", SqlHelpers.N(s.CancelledBy)), new("@at", SqlHelpers.D(s.CancelledUtc)), new("@rev", s.Revision), new("@uid", s.Id), new("@expected", expectedRevision)]);
        if (await cmd.ExecuteNonQueryAsync(ct) == 1)
        {
            return CaseStoreOutcome.Ok;
        }

        await using var q = c.CreateCommand();
        q.CommandText = "SELECT 1 FROM fleet.SupportContract WHERE ContractUid = @uid";
        q.Parameters.Add(new SqlParameter("@uid", s.Id));
        return await q.ExecuteScalarAsync(ct) is not null ? CaseStoreOutcome.VersionConflict : CaseStoreOutcome.NotFound;
    }

    private static async Task<IReadOnlyList<ModelLifecycle>> ReadModels(SqlConnection c, string sql, List<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange([.. ps]);
        var l = new List<ModelLifecycle>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new ModelLifecycle
            {
                Seq = r.GetInt64(0), Id = r.GetGuid(1), Vendor = (FleetVendor)r.GetByte(2), ModelPattern = r.GetString(3), EndOfSaleUtc = SqlHelpers.UN(r, 4), EndOfSupportUtc = SqlHelpers.UN(r, 5), Notes = SqlHelpers.S(r, 6),
                UpdatedBy = r.GetString(7), UpdatedUtc = SqlHelpers.U(r.GetDateTime(8)), Revision = r.GetInt64(9),
            });
        }

        return l;
    }

    private static async Task<IReadOnlyList<SupportContract>> ReadContracts(SqlConnection c, string sql, List<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange([.. ps]);
        var l = new List<SupportContract>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new SupportContract
            {
                Seq = r.GetInt64(0), Id = r.GetGuid(1), Vendor = (FleetVendor)r.GetByte(2), BankCode = r.GetString(3), ContractRef = r.GetString(4), Description = SqlHelpers.S(r, 5), StartUtc = SqlHelpers.U(r.GetDateTime(6)),
                EndUtc = SqlHelpers.U(r.GetDateTime(7)), CreatedBy = r.GetString(8), CreatedUtc = SqlHelpers.U(r.GetDateTime(9)), CancelledBy = SqlHelpers.S(r, 10), CancelledUtc = SqlHelpers.UN(r, 11), Revision = r.GetInt64(12),
            });
        }

        return l;
    }
}
