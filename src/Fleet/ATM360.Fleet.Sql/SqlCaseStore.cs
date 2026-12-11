using Atm360.AssetManagement;
using Atm360.Provisioning;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

/// <summary>Provisioning and decommissioning cases in fleet.WorkflowCase, WorkflowStep and WorkflowEvent (db/25_Provisioning.sql). Every write is one transaction and conditional on Revision. NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlCaseStore(string connectionString) : ICaseStore
{
    private const string Select = """
        SELECT c.CaseId, c.CaseUid, c.Kind, c.AssetUid, c.BankCode, c.RegionCode, c.VendorType, c.TerminalId, c.State, c.Reason, c.OpenedBy, c.OpenedUtc, c.ApprovedBy, c.ApprovedUtc,
               c.CompletedBy, c.CompletedUtc, c.DisposedBy, c.DisposedUtc, c.CancelReason, c.Revision
        FROM fleet.WorkflowCase c
        """;

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static object N(string? s) => s is null ? DBNull.Value : s;

    private static object D(DateTimeOffset? d) => d is null ? DBNull.Value : d.Value.UtcDateTime;

    private static DateTimeOffset U(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    private static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static DateTimeOffset? UN(SqlDataReader r, int i) => r.IsDBNull(i) ? null : U(r.GetDateTime(i));

    public async Task<WorkflowCase?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadCases(c, $"{Select} WHERE c.CaseUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<WorkflowCase?> ActiveForAssetAsync(Guid assetId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadCases(c, $"{Select} WHERE c.AssetUid = @a AND c.State IN (1, 2)", [new("@a", assetId)], ct)).FirstOrDefault();
    }

    public async Task<CaseStoreOutcome> AddAsync(WorkflowCase w, CaseEvent first, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        try
        {
            await using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT fleet.WorkflowCase (CaseUid, Kind, AssetUid, BankCode, RegionCode, VendorType, TerminalId, State, Reason, OpenedBy, OpenedUtc, Revision)
                VALUES (@uid, @kind, @asset, @bank, @region, @vendor, @terminal, @state, @reason, @by, @opened, @rev);
                SELECT CAST(SCOPE_IDENTITY() AS BIGINT);
                """;
            cmd.Parameters.AddRange([new("@uid", w.Id), new("@kind", (byte)w.Kind), new("@asset", w.AssetId), new("@bank", w.BankCode), new("@region", w.RegionCode),
                new("@vendor", w.Vendor is null ? DBNull.Value : (object)(byte)w.Vendor.Value), new("@terminal", N(w.TerminalId)), new("@state", (byte)w.State), new("@reason", w.Reason),
                new("@by", w.OpenedBy), new("@opened", w.OpenedUtc.UtcDateTime), new("@rev", w.Revision)]);
            var caseId = (long)(await cmd.ExecuteScalarAsync(ct))!;
            var no = 0;
            foreach (var s in w.Steps)
            {
                await using var sc = c.CreateCommand();
                sc.Transaction = tx;
                sc.CommandText = "INSERT fleet.WorkflowStep (CaseId, StepNo, StepKey, Title) VALUES (@c, @n, @k, @t)";
                sc.Parameters.AddRange([new("@c", caseId), new("@n", (short)++no), new("@k", s.Key), new("@t", s.Title)]);
                await sc.ExecuteNonQueryAsync(ct);
            }

            await InsertEventAsync(c, tx, caseId, first, ct);
            await tx.CommitAsync(ct);
            return CaseStoreOutcome.Ok;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            await tx.RollbackAsync(ct);
            return CaseStoreOutcome.Duplicate;
        }
    }

    public async Task<CaseStoreOutcome> ReplaceAsync(WorkflowCase w, long expectedRevision, CaseEvent ev, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE fleet.WorkflowCase SET State = @state, ApprovedBy = @appr, ApprovedUtc = @apprAt, CompletedBy = @comp, CompletedUtc = @compAt, DisposedBy = @disp, DisposedUtc = @dispAt,
                   CancelReason = @cancel, Revision = @rev
            OUTPUT inserted.CaseId
            WHERE CaseUid = @uid AND Revision = @expected
            """;
        cmd.Parameters.AddRange([new("@state", (byte)w.State), new("@appr", N(w.ApprovedBy)), new("@apprAt", D(w.ApprovedUtc)), new("@comp", N(w.CompletedBy)), new("@compAt", D(w.CompletedUtc)),
            new("@disp", N(w.DisposedBy)), new("@dispAt", D(w.DisposedUtc)), new("@cancel", N(w.CancelReason)), new("@rev", w.Revision), new("@uid", w.Id), new("@expected", expectedRevision)]);
        var scalar = await cmd.ExecuteScalarAsync(ct);
        if (scalar is null)
        {
            await using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = "SELECT 1 FROM fleet.WorkflowCase WHERE CaseUid = @uid";
            q.Parameters.Add(new SqlParameter("@uid", w.Id));
            var exists = await q.ExecuteScalarAsync(ct) is not null;
            await tx.RollbackAsync(ct);
            return exists ? CaseStoreOutcome.VersionConflict : CaseStoreOutcome.NotFound;
        }

        var caseId = (long)scalar;
        var no = 0;
        foreach (var s in w.Steps)
        {
            no++;
            await using var sc = c.CreateCommand();
            sc.Transaction = tx;
            sc.CommandText = "UPDATE fleet.WorkflowStep SET DoneBy = @by, DoneUtc = @at, Note = @note WHERE CaseId = @c AND StepNo = @n AND StepKey = @k";
            sc.Parameters.AddRange([new("@by", N(s.DoneBy)), new("@at", D(s.DoneUtc)), new("@note", N(s.Note)), new("@c", caseId), new("@n", (short)no), new("@k", s.Key)]);
            await sc.ExecuteNonQueryAsync(ct);
        }

        await InsertEventAsync(c, tx, caseId, ev, ct);
        await tx.CommitAsync(ct);
        return CaseStoreOutcome.Ok;
    }

    private static async Task InsertEventAsync(SqlConnection c, SqlTransaction tx, long caseId, CaseEvent ev, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT fleet.WorkflowEvent (CaseId, AtUtc, Actor, Action, Detail) VALUES (@c, @at, @actor, @action, @detail)";
        cmd.Parameters.AddRange([new("@c", caseId), new("@at", ev.AtUtc.UtcDateTime), new("@actor", ev.Actor), new("@action", ev.Action), new("@detail", N(ev.Detail))]);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<WorkflowCase>> QueryAsync(CaseQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        var where = new List<string> { "c.CaseId > @after" };
        var ps = new List<SqlParameter> { new("@after", q.AfterSeq) };
        AddIn(where, ps, "c.BankCode", "sb", scope.Banks?.Select(b => b.ToUpperInvariant()).ToHashSet());
        AddIn(where, ps, "c.RegionCode", "sr", scope.Regions);
        if (scope.Vendors is { } vs)
        {
            if (vs.Count == 0)
            {
                where.Add("1 = 0");
            }
            else
            {
                var names = new List<string>();
                foreach (var v in vs)
                {
                    var n = $"@sv{names.Count}";
                    names.Add(n);
                    ps.Add(new SqlParameter(n, (byte)v));
                }

                where.Add($"ISNULL(c.VendorType, 0) IN ({string.Join(", ", names)})");
            }
        }

        if (q.BankCode is not null)
        {
            where.Add("c.BankCode = @bank");
            ps.Add(new("@bank", q.BankCode.ToUpperInvariant()));
        }

        if (q.RegionCode is not null)
        {
            where.Add("c.RegionCode = @region");
            ps.Add(new("@region", q.RegionCode));
        }

        if (q.Kind is { } k)
        {
            where.Add("c.Kind = @kind");
            ps.Add(new("@kind", (byte)k));
        }

        if (q.State is { } s)
        {
            where.Add("c.State = @state");
            ps.Add(new("@state", (byte)s));
        }

        if (q.AssetId is { } a)
        {
            where.Add("c.AssetUid = @asset");
            ps.Add(new("@asset", a));
        }

        ps.Add(new("@limit", limit));
        await using var c = await OpenAsync(ct);
        return await ReadCases(c, $"{Select} WHERE {string.Join(" AND ", where)} ORDER BY c.CaseId OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", ps, ct);
    }

    private static void AddIn(List<string> where, List<SqlParameter> ps, string column, string prefix, IReadOnlySet<string>? values)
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
            ps.Add(new SqlParameter(n, v));
        }

        where.Add($"{column} IN ({string.Join(", ", names)})");
    }

    public async Task<IReadOnlyList<CaseEvent>> EventsAsync(Guid caseId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT e.AtUtc, e.Actor, e.Action, e.Detail FROM fleet.WorkflowEvent e JOIN fleet.WorkflowCase w ON w.CaseId = e.CaseId WHERE w.CaseUid = @id ORDER BY e.EventId";
        cmd.Parameters.Add(new SqlParameter("@id", caseId));
        var l = new List<CaseEvent>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new CaseEvent(caseId, U(r.GetDateTime(0)), r.GetString(1), r.GetString(2), S(r, 3)));
        }

        return l;
    }

    private static async Task<List<WorkflowCase>> ReadCases(SqlConnection c, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        var rows = new List<(long CaseId, WorkflowCase Case)>();
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = sql;
            cmd.Parameters.AddRange(ps.ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                rows.Add((r.GetInt64(0), new WorkflowCase
                {
                    Seq = r.GetInt64(0), Id = r.GetGuid(1), Kind = (CaseKind)r.GetByte(2), AssetId = r.GetGuid(3), BankCode = r.GetString(4), RegionCode = r.GetString(5), Vendor = r.IsDBNull(6) ? null : (FleetVendor)r.GetByte(6),
                    TerminalId = S(r, 7), State = (CaseState)r.GetByte(8), Reason = r.GetString(9), OpenedBy = r.GetString(10), OpenedUtc = U(r.GetDateTime(11)), ApprovedBy = S(r, 12), ApprovedUtc = UN(r, 13),
                    CompletedBy = S(r, 14), CompletedUtc = UN(r, 15), DisposedBy = S(r, 16), DisposedUtc = UN(r, 17), CancelReason = S(r, 18), Revision = r.GetInt64(19), Steps = [],
                }));
            }
        }

        // Steps for the cases just read (a second query, after the reader is closed).
        var result = new List<WorkflowCase>();
        foreach (var (caseId, wc) in rows)
        {
            await using var sc = c.CreateCommand();
            sc.CommandText = "SELECT StepKey, Title, DoneBy, DoneUtc, Note FROM fleet.WorkflowStep WHERE CaseId = @c ORDER BY StepNo";
            sc.Parameters.Add(new SqlParameter("@c", caseId));
            var steps = new List<CaseStep>();
            await using var r = await sc.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                steps.Add(new CaseStep(r.GetString(0), r.GetString(1), S(r, 2), UN(r, 3), S(r, 4)));
            }

            result.Add(wc with { Steps = steps });
        }

        return result;
    }
}
