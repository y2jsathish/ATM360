using Atm360.AssetManagement;
using Atm360.FleetReporting;
using Atm360.Provisioning;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

/// <summary>Report schedules and run history in fleet.ReportSchedule and fleet.ReportRun (db/29_FleetReporting.sql). NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlReportStore(string connectionString) : IReportStore
{
    private const string ScheduleSelect = "SELECT ScheduleId, ScheduleUid, ReportId, Name, BankCode, RegionCode, VendorType, Format, EveryHours, Enabled, NextDueUtc, LastRunUtc, CreatedBy, CreatedUtc, Revision FROM fleet.ReportSchedule";

    private const string RunSelect = "SELECT RunId, RunUid, ScheduleUid, ReportId, BankCode, Format, AtUtc, RequestedBy, RowTotal, Chars, Truncated, Status, Error, {0} FROM fleet.ReportRun";

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    /// <summary>A record with no bank (every bank) is visible only to a scope that does not limit banks.</summary>
    private static void AddBankScope(List<string> where, List<SqlParameter> ps, FleetScope scope)
    {
        if (scope.Banks is not { } banks)
        {
            return;
        }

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

    public async Task<ReportSchedule?> GetScheduleAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadSchedules(c, $"{ScheduleSelect} WHERE ScheduleUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<CaseStoreOutcome> AddScheduleAsync(ReportSchedule s, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT fleet.ReportSchedule (ScheduleUid, ReportId, Name, BankCode, RegionCode, VendorType, Format, EveryHours, Enabled, NextDueUtc, CreatedBy, CreatedUtc, Revision)
            VALUES (@uid, @report, @name, @bank, @region, @vendor, @format, @every, @enabled, @next, @by, @created, @rev)
            """;
        cmd.Parameters.AddRange([new("@uid", s.Id), new("@report", s.ReportId), new("@name", s.Name), new("@bank", SqlHelpers.N(s.BankCode)), new("@region", SqlHelpers.N(s.RegionCode)),
            new("@vendor", s.Vendor is null ? DBNull.Value : (object)(byte)s.Vendor.Value), new("@format", (byte)s.Format), new("@every", s.EveryHours), new("@enabled", s.Enabled), new("@next", s.NextDueUtc.UtcDateTime),
            new("@by", s.CreatedBy), new("@created", s.CreatedUtc.UtcDateTime), new("@rev", s.Revision)]);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            return CaseStoreOutcome.Ok;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return CaseStoreOutcome.Duplicate;
        }
    }

    public async Task<CaseStoreOutcome> ReplaceScheduleAsync(ReportSchedule s, long expectedRevision, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE fleet.ReportSchedule SET Enabled = @enabled, NextDueUtc = @next, LastRunUtc = @last, Revision = @rev WHERE ScheduleUid = @uid AND Revision = @expected";
        cmd.Parameters.AddRange([new("@enabled", s.Enabled), new("@next", s.NextDueUtc.UtcDateTime), new("@last", SqlHelpers.D(s.LastRunUtc)), new("@rev", s.Revision), new("@uid", s.Id), new("@expected", expectedRevision)]);
        if (await cmd.ExecuteNonQueryAsync(ct) == 1)
        {
            return CaseStoreOutcome.Ok;
        }

        await using var q = c.CreateCommand();
        q.CommandText = "SELECT 1 FROM fleet.ReportSchedule WHERE ScheduleUid = @uid";
        q.Parameters.Add(new SqlParameter("@uid", s.Id));
        return await q.ExecuteScalarAsync(ct) is not null ? CaseStoreOutcome.VersionConflict : CaseStoreOutcome.NotFound;
    }

    public async Task<IReadOnlyList<ReportSchedule>> SchedulesAsync(ScheduleQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        var where = new List<string> { "ScheduleId > @after" };
        var ps = new List<SqlParameter> { new("@after", q.AfterSeq), new("@limit", limit) };
        AddBankScope(where, ps, scope);
        if (q.BankCode is not null)
        {
            where.Add("BankCode = @bank");
            ps.Add(new("@bank", q.BankCode.ToUpperInvariant()));
        }

        if (q.Enabled is { } e)
        {
            where.Add("Enabled = @enabled");
            ps.Add(new("@enabled", e));
        }

        await using var c = await OpenAsync(ct);
        return await ReadSchedules(c, $"{ScheduleSelect} WHERE {string.Join(" AND ", where)} ORDER BY ScheduleId OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", ps, ct);
    }

    public async Task<int> CountSchedulesAsync(string? bank, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM fleet.ReportSchedule WHERE (@bank IS NULL AND BankCode IS NULL) OR BankCode = @bank";
        cmd.Parameters.Add(new SqlParameter("@bank", SqlHelpers.N(bank)));
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<IReadOnlyList<ReportSchedule>> DueAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await ReadSchedules(c, $"{ScheduleSelect} WHERE Enabled = 1 AND NextDueUtc <= @now ORDER BY NextDueUtc OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", [new("@now", now.UtcDateTime), new("@limit", limit)], ct);
    }

    public async Task AddRunAsync(ReportRun r, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT fleet.ReportRun (RunUid, ScheduleUid, ReportId, BankCode, Format, AtUtc, RequestedBy, RowTotal, Chars, Truncated, Status, Error, Content)
            VALUES (@uid, @schedule, @report, @bank, @format, @at, @by, @rows, @chars, @trunc, @status, @error, @content)
            """;
        cmd.Parameters.AddRange([new("@uid", r.Id), new("@schedule", r.ScheduleId is null ? DBNull.Value : (object)r.ScheduleId.Value), new("@report", r.ReportId), new("@bank", SqlHelpers.N(r.BankCode)), new("@format", (byte)r.Format),
            new("@at", r.AtUtc.UtcDateTime), new("@by", r.RequestedBy), new("@rows", r.Rows), new("@chars", r.Chars), new("@trunc", r.Truncated), new("@status", (byte)r.Status), new("@error", SqlHelpers.N(r.Error)), new("@content", SqlHelpers.N(r.Content))]);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<ReportRun>> RunsAsync(RunQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        var where = new List<string> { "RunId > @after" };
        var ps = new List<SqlParameter> { new("@after", q.AfterSeq), new("@limit", limit) };
        AddBankScope(where, ps, scope);
        if (q.BankCode is not null)
        {
            where.Add("BankCode = @bank");
            ps.Add(new("@bank", q.BankCode.ToUpperInvariant()));
        }

        if (q.ScheduleId is { } sid)
        {
            where.Add("ScheduleUid = @schedule");
            ps.Add(new("@schedule", sid));
        }

        await using var c = await OpenAsync(ct);
        return await ReadRuns(c, $"{string.Format(System.Globalization.CultureInfo.InvariantCulture, RunSelect, "CAST(NULL AS NVARCHAR(MAX))")} WHERE {string.Join(" AND ", where)} ORDER BY RunId OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", ps, ct);
    }

    public async Task<ReportRun?> GetRunAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadRuns(c, $"{string.Format(System.Globalization.CultureInfo.InvariantCulture, RunSelect, "Content")} WHERE RunUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    private static async Task<IReadOnlyList<ReportSchedule>> ReadSchedules(SqlConnection c, string sql, List<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange([.. ps]);
        var l = new List<ReportSchedule>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new ReportSchedule
            {
                Seq = r.GetInt64(0), Id = r.GetGuid(1), ReportId = r.GetString(2), Name = r.GetString(3), BankCode = SqlHelpers.S(r, 4), RegionCode = SqlHelpers.S(r, 5), Vendor = r.IsDBNull(6) ? null : (FleetVendor)r.GetByte(6),
                Format = (ReportFormat)r.GetByte(7), EveryHours = r.GetInt32(8), Enabled = r.GetBoolean(9), NextDueUtc = SqlHelpers.U(r.GetDateTime(10)), LastRunUtc = SqlHelpers.UN(r, 11), CreatedBy = r.GetString(12),
                CreatedUtc = SqlHelpers.U(r.GetDateTime(13)), Revision = r.GetInt64(14),
            });
        }

        return l;
    }

    private static async Task<IReadOnlyList<ReportRun>> ReadRuns(SqlConnection c, string sql, List<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange([.. ps]);
        var l = new List<ReportRun>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new ReportRun
            {
                Seq = r.GetInt64(0), Id = r.GetGuid(1), ScheduleId = r.IsDBNull(2) ? null : r.GetGuid(2), ReportId = r.GetString(3), BankCode = SqlHelpers.S(r, 4), Format = (ReportFormat)r.GetByte(5), AtUtc = SqlHelpers.U(r.GetDateTime(6)),
                RequestedBy = r.GetString(7), Rows = r.GetInt32(8), Chars = r.GetInt32(9), Truncated = r.GetBoolean(10), Status = (RunStatus)r.GetByte(11), Error = SqlHelpers.S(r, 12), Content = SqlHelpers.S(r, 13),
            });
        }

        return l;
    }
}
