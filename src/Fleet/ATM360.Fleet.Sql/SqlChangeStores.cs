using Atm360.AssetManagement;
using Atm360.FirmwareManagement;
using Atm360.Provisioning;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

internal static class SqlHelpers
{
    internal static object N(string? s) => s is null ? DBNull.Value : s;

    internal static object D(DateTimeOffset? d) => d is null ? DBNull.Value : d.Value.UtcDateTime;

    internal static DateTimeOffset U(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    internal static DateTimeOffset? UN(SqlDataReader r, int i) => r.IsDBNull(i) ? null : U(r.GetDateTime(i));

    internal static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    internal static async Task InsertEventAsync(SqlConnection c, SqlTransaction tx, RecordEvent ev, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT fleet.ChangeReleaseEvent (RecordUid, AtUtc, Actor, Action, Detail) VALUES (@r, @at, @actor, @action, @detail)";
        cmd.Parameters.AddRange([new("@r", ev.RecordId), new("@at", ev.AtUtc.UtcDateTime), new("@actor", ev.Actor), new("@action", ev.Action), new("@detail", N(ev.Detail))]);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<IReadOnlyList<RecordEvent>> EventsAsync(SqlConnection c, Guid id, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT AtUtc, Actor, Action, Detail FROM fleet.ChangeReleaseEvent WHERE RecordUid = @id ORDER BY EventId";
        cmd.Parameters.Add(new SqlParameter("@id", id));
        var l = new List<RecordEvent>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new RecordEvent(id, U(r.GetDateTime(0)), r.GetString(1), r.GetString(2), S(r, 3)));
        }

        return l;
    }

    /// <summary>Scope for a record with a bank, optional region and optional vendor. A missing region or vendor is visible only to a scope that does not limit that dimension (same rule as <see cref="ScopeRules"/>).</summary>
    internal static void AddScope(List<string> where, List<SqlParameter> ps, FleetScope scope, string bank = "x.BankCode", string region = "x.RegionCode", string vendor = "x.VendorType")
    {
        if (scope.Banks is { } banks)
        {
            AddIn(where, ps, bank, "sb", banks.Select(b => b.ToUpperInvariant()).ToHashSet());
        }

        if (scope.Regions is { } regions)
        {
            AddIn(where, ps, region, "sr", regions);   // a null region never matches IN, so it is hidden
        }

        if (scope.Vendors is { } vendors)
        {
            if (vendors.Count == 0)
            {
                where.Add("1 = 0");
            }
            else
            {
                var names = new List<string>();
                foreach (var v in vendors)
                {
                    var n = $"@sv{names.Count}";
                    names.Add(n);
                    ps.Add(new SqlParameter(n, (byte)v));
                }

                where.Add($"{vendor} IN ({string.Join(", ", names)})");
            }
        }
    }

    private static void AddIn(List<string> where, List<SqlParameter> ps, string column, string prefix, IReadOnlySet<string> values)
    {
        if (values.Count == 0)
        {
            where.Add("1 = 0");
            return;
        }

        var names = new List<string>();
        foreach (var v in values)
        {
            var n = $"@{prefix}{names.Count}";
            names.Add(n);
            ps.Add(new SqlParameter(n, v));
        }

        where.Add($"{column} IN ({string.Join(", ", names)})");
    }
}

/// <summary>Change requests and freeze windows in fleet.ChangeRequest and fleet.FreezeWindow (db/26_Release_Change.sql). NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlChangeStore(string connectionString) : IChangeStore
{
    private const string ChangeSelect = """
        SELECT x.ChangeId, x.ChangeUid, x.Title, x.Description, x.Type, x.Risk, x.BankCode, x.RegionCode, x.VendorType, x.PlannedStartUtc, x.PlannedEndUtc, x.State, x.RequestedBy, x.CreatedUtc,
               x.SubmittedUtc, x.DecidedBy, x.DecidedUtc, x.DecisionNote, x.OverridesFreeze, x.ClosedBy, x.ClosedUtc, x.CloseNote, x.Revision
        FROM fleet.ChangeRequest x
        """;

    private const string FreezeSelect = "SELECT FreezeId, FreezeUid, Name, BankCode, RegionCode, StartUtc, EndUtc, Reason, CreatedBy, CreatedUtc, CancelledBy, CancelledUtc, Revision FROM fleet.FreezeWindow";

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    public async Task<ChangeRequest?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadChanges(c, $"{ChangeSelect} WHERE x.ChangeUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<CaseStoreOutcome> AddAsync(ChangeRequest x, RecordEvent first, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT fleet.ChangeRequest (ChangeUid, Title, Description, Type, Risk, BankCode, RegionCode, VendorType, PlannedStartUtc, PlannedEndUtc, State, RequestedBy, CreatedUtc, Revision)
            VALUES (@uid, @title, @desc, @type, @risk, @bank, @region, @vendor, @start, @end, @state, @by, @created, @rev)
            """;
        cmd.Parameters.AddRange([new("@uid", x.Id), new("@title", x.Title), new("@desc", SqlHelpers.N(x.Description)), new("@type", (byte)x.Type), new("@risk", (byte)x.Risk), new("@bank", x.BankCode),
            new("@region", SqlHelpers.N(x.RegionCode)), new("@vendor", x.Vendor is null ? DBNull.Value : (object)(byte)x.Vendor.Value), new("@start", x.PlannedStartUtc.UtcDateTime), new("@end", x.PlannedEndUtc.UtcDateTime),
            new("@state", (byte)x.State), new("@by", x.RequestedBy), new("@created", x.CreatedUtc.UtcDateTime), new("@rev", x.Revision)]);
        await cmd.ExecuteNonQueryAsync(ct);
        await SqlHelpers.InsertEventAsync(c, tx, first, ct);
        await tx.CommitAsync(ct);
        return CaseStoreOutcome.Ok;
    }

    public async Task<CaseStoreOutcome> ReplaceAsync(ChangeRequest x, long expectedRevision, RecordEvent ev, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE fleet.ChangeRequest SET State = @state, SubmittedUtc = @sub, DecidedBy = @by, DecidedUtc = @at, DecisionNote = @note, OverridesFreeze = @ov, ClosedBy = @cby, ClosedUtc = @cat, CloseNote = @cnote, Revision = @rev
            WHERE ChangeUid = @uid AND Revision = @expected
            """;
        cmd.Parameters.AddRange([new("@state", (byte)x.State), new("@sub", SqlHelpers.D(x.SubmittedUtc)), new("@by", SqlHelpers.N(x.DecidedBy)), new("@at", SqlHelpers.D(x.DecidedUtc)), new("@note", SqlHelpers.N(x.DecisionNote)),
            new("@ov", x.OverridesFreeze), new("@cby", SqlHelpers.N(x.ClosedBy)), new("@cat", SqlHelpers.D(x.ClosedUtc)), new("@cnote", SqlHelpers.N(x.CloseNote)), new("@rev", x.Revision), new("@uid", x.Id), new("@expected", expectedRevision)]);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1)
        {
            await using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = "SELECT 1 FROM fleet.ChangeRequest WHERE ChangeUid = @uid";
            q.Parameters.Add(new SqlParameter("@uid", x.Id));
            var exists = await q.ExecuteScalarAsync(ct) is not null;
            await tx.RollbackAsync(ct);
            return exists ? CaseStoreOutcome.VersionConflict : CaseStoreOutcome.NotFound;
        }

        await SqlHelpers.InsertEventAsync(c, tx, ev, ct);
        await tx.CommitAsync(ct);
        return CaseStoreOutcome.Ok;
    }

    public async Task<IReadOnlyList<ChangeRequest>> QueryAsync(ChangeQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        var where = new List<string> { "x.ChangeId > @after" };
        var ps = new List<SqlParameter> { new("@after", q.AfterSeq) };
        SqlHelpers.AddScope(where, ps, scope);
        if (q.BankCode is not null)
        {
            where.Add("x.BankCode = @bank");
            ps.Add(new("@bank", q.BankCode.ToUpperInvariant()));
        }

        if (q.RegionCode is not null)
        {
            where.Add("x.RegionCode = @region");
            ps.Add(new("@region", q.RegionCode));
        }

        if (q.State is { } s)
        {
            where.Add("x.State = @state");
            ps.Add(new("@state", (byte)s));
        }

        if (q.Type is { } t)
        {
            where.Add("x.Type = @type");
            ps.Add(new("@type", (byte)t));
        }

        ps.Add(new("@limit", limit));
        await using var c = await OpenAsync(ct);
        return await ReadChanges(c, $"{ChangeSelect} WHERE {string.Join(" AND ", where)} ORDER BY x.ChangeId OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", ps, ct);
    }

    public async Task<IReadOnlyList<RecordEvent>> EventsAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await SqlHelpers.EventsAsync(c, id, ct);
    }

    public async Task<FreezeWindow?> GetFreezeAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadFreezes(c, $"{FreezeSelect} WHERE FreezeUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<CaseStoreOutcome> AddFreezeAsync(FreezeWindow w, RecordEvent first, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT fleet.FreezeWindow (FreezeUid, Name, BankCode, RegionCode, StartUtc, EndUtc, Reason, CreatedBy, CreatedUtc, Revision)
            VALUES (@uid, @name, @bank, @region, @start, @end, @reason, @by, @created, @rev)
            """;
        cmd.Parameters.AddRange([new("@uid", w.Id), new("@name", w.Name), new("@bank", SqlHelpers.N(w.BankCode)), new("@region", SqlHelpers.N(w.RegionCode)), new("@start", w.StartUtc.UtcDateTime), new("@end", w.EndUtc.UtcDateTime),
            new("@reason", w.Reason), new("@by", w.CreatedBy), new("@created", w.CreatedUtc.UtcDateTime), new("@rev", w.Revision)]);
        await cmd.ExecuteNonQueryAsync(ct);
        await SqlHelpers.InsertEventAsync(c, tx, first, ct);
        await tx.CommitAsync(ct);
        return CaseStoreOutcome.Ok;
    }

    public async Task<CaseStoreOutcome> ReplaceFreezeAsync(FreezeWindow w, long expectedRevision, RecordEvent ev, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE fleet.FreezeWindow SET CancelledBy = @by, CancelledUtc = @at, Revision = @rev WHERE FreezeUid = @uid AND Revision = @expected";
        cmd.Parameters.AddRange([new("@by", SqlHelpers.N(w.CancelledBy)), new("@at", SqlHelpers.D(w.CancelledUtc)), new("@rev", w.Revision), new("@uid", w.Id), new("@expected", expectedRevision)]);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1)
        {
            await using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = "SELECT 1 FROM fleet.FreezeWindow WHERE FreezeUid = @uid";
            q.Parameters.Add(new SqlParameter("@uid", w.Id));
            var exists = await q.ExecuteScalarAsync(ct) is not null;
            await tx.RollbackAsync(ct);
            return exists ? CaseStoreOutcome.VersionConflict : CaseStoreOutcome.NotFound;
        }

        await SqlHelpers.InsertEventAsync(c, tx, ev, ct);
        await tx.CommitAsync(ct);
        return CaseStoreOutcome.Ok;
    }

    public async Task<IReadOnlyList<FreezeWindow>> FreezesAsync(DateTimeOffset from, int limit, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await ReadFreezes(c, $"{FreezeSelect} WHERE CancelledBy IS NULL AND EndUtc > @from ORDER BY StartUtc OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", [new("@from", from.UtcDateTime), new("@limit", limit)], ct);
    }

    private static async Task<List<ChangeRequest>> ReadChanges(SqlConnection c, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps.ToArray());
        var l = new List<ChangeRequest>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new ChangeRequest
            {
                Seq = r.GetInt64(0), Id = r.GetGuid(1), Title = r.GetString(2), Description = SqlHelpers.S(r, 3), Type = (ChangeType)r.GetByte(4), Risk = (ChangeRisk)r.GetByte(5), BankCode = r.GetString(6),
                RegionCode = SqlHelpers.S(r, 7), Vendor = r.IsDBNull(8) ? null : (FleetVendor)r.GetByte(8), PlannedStartUtc = SqlHelpers.U(r.GetDateTime(9)), PlannedEndUtc = SqlHelpers.U(r.GetDateTime(10)),
                State = (ChangeState)r.GetByte(11), RequestedBy = r.GetString(12), CreatedUtc = SqlHelpers.U(r.GetDateTime(13)), SubmittedUtc = SqlHelpers.UN(r, 14), DecidedBy = SqlHelpers.S(r, 15),
                DecidedUtc = SqlHelpers.UN(r, 16), DecisionNote = SqlHelpers.S(r, 17), OverridesFreeze = r.GetBoolean(18), ClosedBy = SqlHelpers.S(r, 19), ClosedUtc = SqlHelpers.UN(r, 20),
                CloseNote = SqlHelpers.S(r, 21), Revision = r.GetInt64(22),
            });
        }

        return l;
    }

    private static async Task<List<FreezeWindow>> ReadFreezes(SqlConnection c, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps.ToArray());
        var l = new List<FreezeWindow>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new FreezeWindow
            {
                Seq = r.GetInt64(0), Id = r.GetGuid(1), Name = r.GetString(2), BankCode = SqlHelpers.S(r, 3), RegionCode = SqlHelpers.S(r, 4), StartUtc = SqlHelpers.U(r.GetDateTime(5)), EndUtc = SqlHelpers.U(r.GetDateTime(6)),
                Reason = r.GetString(7), CreatedBy = r.GetString(8), CreatedUtc = SqlHelpers.U(r.GetDateTime(9)), CancelledBy = SqlHelpers.S(r, 10), CancelledUtc = SqlHelpers.UN(r, 11), Revision = r.GetInt64(12),
            });
        }

        return l;
    }
}

/// <summary>Release plans in fleet.Release, ReleaseItem and ReleaseRing. Every write is one transaction and conditional on Revision. NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlReleaseStore(string connectionString) : IReleaseStore
{
    private const string Select = """
        SELECT x.ReleaseId, x.ReleaseUid, x.Name, x.Version, x.Description, x.BankCode, x.RegionCode, x.VendorType, x.ChangeUid, x.State, x.CreatedBy, x.CreatedUtc, x.ApprovedBy, x.ApprovedUtc, x.CloseNote, x.Revision
        FROM fleet.Release x
        """;

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    public async Task<Release?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await Read(c, $"{Select} WHERE x.ReleaseUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<CaseStoreOutcome> AddAsync(Release r, RecordEvent first, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        try
        {
            await using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT fleet.Release (ReleaseUid, Name, Version, Description, BankCode, RegionCode, VendorType, ChangeUid, State, CreatedBy, CreatedUtc, Revision)
                VALUES (@uid, @name, @ver, @desc, @bank, @region, @vendor, @change, @state, @by, @created, @rev);
                SELECT CAST(SCOPE_IDENTITY() AS BIGINT);
                """;
            cmd.Parameters.AddRange([new("@uid", r.Id), new("@name", r.Name), new("@ver", r.Version), new("@desc", SqlHelpers.N(r.Description)), new("@bank", r.BankCode), new("@region", SqlHelpers.N(r.RegionCode)),
                new("@vendor", r.Vendor is null ? DBNull.Value : (object)(byte)r.Vendor.Value), new("@change", r.ChangeId), new("@state", (byte)r.State), new("@by", r.CreatedBy), new("@created", r.CreatedUtc.UtcDateTime), new("@rev", r.Revision)]);
            var id = (long)(await cmd.ExecuteScalarAsync(ct))!;
            var no = 0;
            foreach (var i in r.Items)
            {
                await using var ic = c.CreateCommand();
                ic.Transaction = tx;
                ic.CommandText = "INSERT fleet.ReleaseItem (ReleaseId, ItemNo, Kind, Reference, Description) VALUES (@r, @n, @k, @ref, @d)";
                ic.Parameters.AddRange([new("@r", id), new("@n", (short)++no), new("@k", (byte)i.Kind), new("@ref", i.Reference), new("@d", i.Description)]);
                await ic.ExecuteNonQueryAsync(ct);
            }

            foreach (var g in r.Rings)
            {
                await using var rc = c.CreateCommand();
                rc.Transaction = tx;
                rc.CommandText = "INSERT fleet.ReleaseRing (ReleaseId, RingNo, Name, SoakHours, State) VALUES (@r, @n, @name, @soak, @state)";
                rc.Parameters.AddRange([new("@r", id), new("@n", (short)g.No), new("@name", g.Name), new("@soak", g.SoakHours), new("@state", (byte)g.State)]);
                await rc.ExecuteNonQueryAsync(ct);
            }

            await SqlHelpers.InsertEventAsync(c, tx, first, ct);
            await tx.CommitAsync(ct);
            return CaseStoreOutcome.Ok;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            await tx.RollbackAsync(ct);
            return CaseStoreOutcome.Duplicate;
        }
    }

    public async Task<CaseStoreOutcome> ReplaceAsync(Release r, long expectedRevision, RecordEvent ev, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE fleet.Release SET State = @state, ApprovedBy = @by, ApprovedUtc = @at, CloseNote = @note, Revision = @rev
            OUTPUT inserted.ReleaseId
            WHERE ReleaseUid = @uid AND Revision = @expected
            """;
        cmd.Parameters.AddRange([new("@state", (byte)r.State), new("@by", SqlHelpers.N(r.ApprovedBy)), new("@at", SqlHelpers.D(r.ApprovedUtc)), new("@note", SqlHelpers.N(r.CloseNote)), new("@rev", r.Revision), new("@uid", r.Id), new("@expected", expectedRevision)]);
        var scalar = await cmd.ExecuteScalarAsync(ct);
        if (scalar is null)
        {
            await using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = "SELECT 1 FROM fleet.Release WHERE ReleaseUid = @uid";
            q.Parameters.Add(new SqlParameter("@uid", r.Id));
            var exists = await q.ExecuteScalarAsync(ct) is not null;
            await tx.RollbackAsync(ct);
            return exists ? CaseStoreOutcome.VersionConflict : CaseStoreOutcome.NotFound;
        }

        var id = (long)scalar;
        foreach (var g in r.Rings)
        {
            await using var rc = c.CreateCommand();
            rc.Transaction = tx;
            rc.CommandText = "UPDATE fleet.ReleaseRing SET State = @state, StartedBy = @by, StartedUtc = @sat, DoneUtc = @dat, Note = @note WHERE ReleaseId = @r AND RingNo = @n";
            rc.Parameters.AddRange([new("@state", (byte)g.State), new("@by", SqlHelpers.N(g.StartedBy)), new("@sat", SqlHelpers.D(g.StartedUtc)), new("@dat", SqlHelpers.D(g.DoneUtc)), new("@note", SqlHelpers.N(g.Note)), new("@r", id), new("@n", (short)g.No)]);
            await rc.ExecuteNonQueryAsync(ct);
        }

        await SqlHelpers.InsertEventAsync(c, tx, ev, ct);
        await tx.CommitAsync(ct);
        return CaseStoreOutcome.Ok;
    }

    public async Task<IReadOnlyList<Release>> QueryAsync(ReleaseQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        var where = new List<string> { "x.ReleaseId > @after" };
        var ps = new List<SqlParameter> { new("@after", q.AfterSeq) };
        SqlHelpers.AddScope(where, ps, scope);
        if (q.BankCode is not null)
        {
            where.Add("x.BankCode = @bank");
            ps.Add(new("@bank", q.BankCode.ToUpperInvariant()));
        }

        if (q.RegionCode is not null)
        {
            where.Add("x.RegionCode = @region");
            ps.Add(new("@region", q.RegionCode));
        }

        if (q.State is { } s)
        {
            where.Add("x.State = @state");
            ps.Add(new("@state", (byte)s));
        }

        ps.Add(new("@limit", limit));
        await using var c = await OpenAsync(ct);
        return await Read(c, $"{Select} WHERE {string.Join(" AND ", where)} ORDER BY x.ReleaseId OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", ps, ct);
    }

    public async Task<IReadOnlyList<RecordEvent>> EventsAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await SqlHelpers.EventsAsync(c, id, ct);
    }

    private static async Task<List<Release>> Read(SqlConnection c, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        var rows = new List<(long Id, Release Release)>();
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = sql;
            cmd.Parameters.AddRange(ps.ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                rows.Add((r.GetInt64(0), new Release
                {
                    Seq = r.GetInt64(0), Id = r.GetGuid(1), Name = r.GetString(2), Version = r.GetString(3), Description = SqlHelpers.S(r, 4), BankCode = r.GetString(5), RegionCode = SqlHelpers.S(r, 6),
                    Vendor = r.IsDBNull(7) ? null : (FleetVendor)r.GetByte(7), ChangeId = r.GetGuid(8), State = (ReleaseState)r.GetByte(9), CreatedBy = r.GetString(10), CreatedUtc = SqlHelpers.U(r.GetDateTime(11)),
                    ApprovedBy = SqlHelpers.S(r, 12), ApprovedUtc = SqlHelpers.UN(r, 13), CloseNote = SqlHelpers.S(r, 14), Revision = r.GetInt64(15), Items = [], Rings = [],
                }));
            }
        }

        var result = new List<Release>();
        foreach (var (id, rel) in rows)
        {
            var items = new List<ReleaseItem>();
            await using (var ic = c.CreateCommand())
            {
                ic.CommandText = "SELECT Kind, Reference, Description FROM fleet.ReleaseItem WHERE ReleaseId = @r ORDER BY ItemNo";
                ic.Parameters.Add(new SqlParameter("@r", id));
                await using var r = await ic.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    items.Add(new ReleaseItem((ReleaseItemKind)r.GetByte(0), r.GetString(1), r.GetString(2)));
                }
            }

            var rings = new List<ReleaseRing>();
            await using (var rc = c.CreateCommand())
            {
                rc.CommandText = "SELECT RingNo, Name, SoakHours, State, StartedBy, StartedUtc, DoneUtc, Note FROM fleet.ReleaseRing WHERE ReleaseId = @r ORDER BY RingNo";
                rc.Parameters.Add(new SqlParameter("@r", id));
                await using var r = await rc.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    rings.Add(new ReleaseRing(r.GetInt16(0), r.GetString(1), r.GetInt32(2), (RingState)r.GetByte(3), SqlHelpers.S(r, 4), SqlHelpers.UN(r, 5), SqlHelpers.UN(r, 6), SqlHelpers.S(r, 7)));
                }
            }

            result.Add(rel with { Items = items, Rings = rings });
        }

        return result;
    }
}

/// <summary>Accepts a firmware item only if the catalogue has that image and it is Approved, and a baseline item only if the baseline is Approved. The reference is the item's id.</summary>
public sealed class CatalogueItemVerifier(FirmwareCatalogue? firmware, BaselineService? baselines) : IReleaseItemVerifier
{
    public async Task<string?> VerifyAsync(ReleaseItem item, CancellationToken ct)
    {
        if (item.Kind == ReleaseItemKind.Other)
        {
            return null;
        }

        if (!Guid.TryParse(item.Reference, out var id))
        {
            return "The reference must be the id of the catalogue entry.";
        }

        if (item.Kind == ReleaseItemKind.Firmware)
        {
            if (firmware is null)
            {
                return "The firmware catalogue is not enabled.";
            }

            var f = await firmware.GetAsync(id, ct);
            return f is null ? "No such firmware image." : f.Status == ReleaseStatus.Approved ? null : $"The firmware image is {f.Status}, not Approved.";
        }

        if (baselines is null)
        {
            return "Baselines are not enabled.";
        }

        var b = await baselines.GetAsync(id, ct);
        return b is null ? "No such baseline." : b.Status == ReleaseStatus.Approved ? null : $"The baseline is {b.Status}, not Approved.";
    }
}
