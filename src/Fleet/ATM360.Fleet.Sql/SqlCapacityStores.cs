using Atm360.AssetManagement;
using Atm360.CapacityPlanning;
using Atm360.Provisioning;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

/// <summary>Reads the status the Status Projection stored in core.ATM. It only selects, and never contacts a terminal. NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlFleetStatusSource(string connectionString) : IFleetStatusSource
{
    public async Task<IReadOnlyList<TerminalStatus>> StatusesAsync(CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT TerminalId, Connectivity, Operational, StatusSinceUtc FROM core.ATM WHERE IsActive = 1";
        var l = new List<TerminalStatus>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new TerminalStatus(r.GetString(0), (LiveConnectivity)r.GetByte(1), (LiveOperational)r.GetByte(2), SqlHelpers.U(r.GetDateTime(3))));
        }

        return l;
    }
}

/// <summary>Health snapshots and refresh plans in fleet.HealthSnapshot and fleet.RefreshPlan (db/28_FleetHealth_Capacity.sql). NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlCapacityStore(string connectionString) : ICapacityStore
{
    private const string PlanSelect = "SELECT PlanId, PlanUid, BankCode, PlanYear, PlanQuarter, Units, Note, UpdatedBy, UpdatedUtc, Revision FROM fleet.RefreshPlan";

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static void AddBankScope(List<string> where, List<SqlParameter> ps, FleetScope scope, string? bank)
    {
        if (bank is not null)
        {
            where.Add("BankCode = @bank");
            ps.Add(new("@bank", bank));
        }

        if (scope.Banks is { } banks)
        {
            if (banks.Count == 0)
            {
                where.Add("1 = 0");
                return;
            }

            var names = new List<string>();
            foreach (var b in banks)
            {
                var n = $"@sb{names.Count}";
                names.Add(n);
                ps.Add(new SqlParameter(n, b.ToUpperInvariant()));
            }

            where.Add($"BankCode IN ({string.Join(", ", names)})");
        }
    }

    public async Task SaveSnapshotAsync(HealthSnapshot s, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT fleet.HealthSnapshot (SnapshotUid, AtUtc, BankCode, Truncated, Assets, InService, Degraded, OutOfService, Disconnected, Silent, Maintenance, Unknown, NoStatus, Unlinked, Availability, TakenBy)
            VALUES (@uid, @at, @bank, @trunc, @assets, @ins, @deg, @oos, @dis, @sil, @mnt, @unk, @nos, @unl, @avail, @by)
            """;
        var k = s.Counts;
        cmd.Parameters.AddRange([new("@uid", s.Id), new("@at", s.AtUtc.UtcDateTime), new("@bank", s.BankCode), new("@trunc", s.Truncated), new("@assets", k.Assets), new("@ins", k.InService), new("@deg", k.Degraded),
            new("@oos", k.OutOfService), new("@dis", k.Disconnected), new("@sil", k.Silent), new("@mnt", k.Maintenance), new("@unk", k.Unknown), new("@nos", k.NoStatus), new("@unl", k.Unlinked),
            new("@avail", k.Availability is null ? DBNull.Value : (object)k.Availability.Value), new("@by", s.TakenBy)]);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<HealthSnapshot>> SnapshotsAsync(string? bank, int limit, FleetScope scope, CancellationToken ct)
    {
        var where = new List<string>();
        var ps = new List<SqlParameter>();
        AddBankScope(where, ps, scope, bank);
        ps.Add(new("@limit", limit));
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT SnapshotId, SnapshotUid, AtUtc, BankCode, Truncated, Assets, InService, Degraded, OutOfService, Disconnected, Silent, Maintenance, Unknown, NoStatus, Unlinked, Availability, TakenBy FROM fleet.HealthSnapshot {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : string.Empty)} ORDER BY SnapshotId DESC OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY";
        cmd.Parameters.AddRange([.. ps]);
        var l = new List<HealthSnapshot>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var counts = new HealthCounts(r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10), r.GetInt32(11), r.GetInt32(12), r.GetInt32(13), r.GetInt32(14), r.IsDBNull(15) ? null : r.GetDouble(15));
            l.Add(new HealthSnapshot(r.GetGuid(1), r.GetInt64(0), SqlHelpers.U(r.GetDateTime(2)), r.GetString(3), r.GetBoolean(4), counts, r.GetString(16)));
        }

        return l;
    }

    public async Task<IReadOnlyList<RefreshPlan>> PlansAsync(string? bank, FleetScope scope, CancellationToken ct)
    {
        var where = new List<string>();
        var ps = new List<SqlParameter>();
        AddBankScope(where, ps, scope, bank);
        await using var c = await OpenAsync(ct);
        return await ReadPlans(c, $"{PlanSelect} {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : string.Empty)} ORDER BY BankCode, PlanYear, PlanQuarter", ps, ct);
    }

    public async Task<RefreshPlan?> GetPlanAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadPlans(c, $"{PlanSelect} WHERE PlanUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<CaseStoreOutcome> SavePlanAsync(RefreshPlan p, long expectedRevision, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        if (expectedRevision == 0)
        {
            cmd.CommandText = """
                INSERT fleet.RefreshPlan (PlanUid, BankCode, PlanYear, PlanQuarter, Units, Note, UpdatedBy, UpdatedUtc, Revision)
                VALUES (@uid, @bank, @year, @quarter, @units, @note, @by, @at, @rev)
                """;
        }
        else
        {
            cmd.CommandText = "UPDATE fleet.RefreshPlan SET Units = @units, Note = @note, UpdatedBy = @by, UpdatedUtc = @at, Revision = @rev WHERE PlanUid = @uid AND Revision = @expected";
            cmd.Parameters.Add(new SqlParameter("@expected", expectedRevision));
        }

        cmd.Parameters.AddRange([new("@uid", p.Id), new("@bank", p.BankCode), new("@year", (short)p.Year), new("@quarter", (byte)p.Quarter), new("@units", p.Units), new("@note", SqlHelpers.N(p.Note)),
            new("@by", p.UpdatedBy), new("@at", p.UpdatedUtc.UtcDateTime), new("@rev", p.Revision)]);
        try
        {
            if (await cmd.ExecuteNonQueryAsync(ct) == 1)
            {
                return CaseStoreOutcome.Ok;
            }
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return CaseStoreOutcome.Duplicate;
        }

        await using var q = c.CreateCommand();
        q.CommandText = "SELECT 1 FROM fleet.RefreshPlan WHERE PlanUid = @uid";
        q.Parameters.Add(new SqlParameter("@uid", p.Id));
        return await q.ExecuteScalarAsync(ct) is not null ? CaseStoreOutcome.VersionConflict : CaseStoreOutcome.NotFound;
    }

    private static async Task<IReadOnlyList<RefreshPlan>> ReadPlans(SqlConnection c, string sql, List<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange([.. ps]);
        var l = new List<RefreshPlan>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new RefreshPlan
            {
                Seq = r.GetInt64(0), Id = r.GetGuid(1), BankCode = r.GetString(2), Year = r.GetInt16(3), Quarter = r.GetByte(4), Units = r.GetInt32(5), Note = SqlHelpers.S(r, 6), UpdatedBy = r.GetString(7),
                UpdatedUtc = SqlHelpers.U(r.GetDateTime(8)), Revision = r.GetInt64(9),
            });
        }

        return l;
    }
}
