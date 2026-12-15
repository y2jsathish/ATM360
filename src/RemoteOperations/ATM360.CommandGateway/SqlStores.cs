using System.Data;
using System.Text.Json;
using Atm360.RemoteOperations;
using Microsoft.Data.SqlClient;

namespace Atm360.CommandGateway;

/// <summary>
/// Commands in ops.Command and ops.CommandApproval (db/18_RemoteOperations.sql). Every update is conditional on the version, so two nodes cannot both move
/// one command. NOT VERIFIED against a SQL Server instance in this repository's build environment: run the SQL-backed tests with ATM360_TEST_SQL set before use.
/// </summary>
public sealed class SqlCommandStore(string connectionString) : ICommandStore
{
    private const string Columns = """
        c.CommandId, c.CorrelationId, c.RequestedBy, c.IdempotencyKey, c.RequestHash, c.AtmId, c.TerminalId, c.Region, c.VendorType, c.CommandType, c.RiskLevel,
        c.ParametersJson, c.Reason, c.ChangeTicket, c.CreatedUtc, c.ExpiresUtc, c.State, c.StateChangedUtc, c.ApprovalsRequired, c.EmergencyOverride, c.OverrideBy,
        c.OverrideReason, c.DeliveryAttempts, c.NextDeliveryUtc, c.LeaseUntilUtc, c.ExecutionStartedUtc, c.Result, c.Error, c.Version
        """;

    private static DateTimeOffset U(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    private static DateTimeOffset? U(object o) => o is DBNull ? null : U((DateTime)o);

    private static string? S(object o) => o is DBNull ? null : (string)o;

    private static DateTime D(DateTimeOffset d) => d.UtcDateTime;

    private static object N(DateTimeOffset? d) => d is null ? DBNull.Value : d.Value.UtcDateTime;

    private static object N(string? s) => s is null ? DBNull.Value : s;

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    public async Task<CommandRecord?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await Query(c, $"SELECT {Columns} FROM ops.Command c WHERE c.CommandId = @id", [new SqlParameter("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<CommandRecord?> FindByIdempotencyAsync(string requestedBy, string idempotencyKey, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await Query(c, $"SELECT {Columns} FROM ops.Command c WHERE c.RequestedBy = @u AND c.IdempotencyKey = @k", [new SqlParameter("@u", requestedBy), new SqlParameter("@k", idempotencyKey)], ct)).FirstOrDefault();
    }

    public async Task<bool> TryAddAsync(CommandRecord r, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT ops.Command (CommandId, CorrelationId, RequestedBy, IdempotencyKey, RequestHash, AtmId, TerminalId, Region, VendorType, CommandType, RiskLevel, ParametersJson, Reason, ChangeTicket,
                                CreatedUtc, ExpiresUtc, State, StateChangedUtc, ApprovalsRequired, EmergencyOverride, DeliveryAttempts, Version)
            VALUES (@id, @corr, @by, @key, @hash, @atm, @term, @region, @vendor, @type, @level, @params, @reason, @ticket, @created, @expires, @state, @changed, @appr, 0, 0, 1)
            """;
        cmd.Parameters.AddRange(
        [
            new("@id", r.Id), new("@corr", r.CorrelationId), new("@by", r.RequestedBy), new("@key", r.IdempotencyKey), new("@hash", r.RequestHash), new("@atm", r.AtmId),
            new("@term", r.TerminalId), new("@region", r.Region), new("@vendor", (byte)r.Vendor), new("@type", r.Type), new("@level", (byte)r.Level),
            new("@params", JsonSerializer.Serialize(r.Parameters)), new("@reason", r.Reason), new("@ticket", N(r.ChangeTicket)), new("@created", D(r.CreatedUtc)),
            new("@expires", D(r.ExpiresUtc)), new("@state", (byte)r.State), new("@changed", D(r.StateChangedUtc)), new("@appr", (byte)r.ApprovalsRequired),
        ]);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            return true;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return false;   // the (requester, idempotency key) pair already exists
        }
    }

    public async Task<bool> TryUpdateAsync(CommandRecord u, int expectedVersion, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE ops.Command SET CommandType = @type, ParametersJson = @params, State = @state, StateChangedUtc = @changed, EmergencyOverride = @eo, OverrideBy = @oby, OverrideReason = @orsn,
                   DeliveryAttempts = @att, NextDeliveryUtc = @next, LeaseUntilUtc = @lease, ExecutionStartedUtc = @started, Result = @result, Error = @error, Version = @newv
             WHERE CommandId = @id AND Version = @v
            """;
        cmd.Parameters.AddRange(
        [
            new("@id", u.Id), new("@v", expectedVersion), new("@newv", expectedVersion + 1), new("@type", u.Type), new("@params", JsonSerializer.Serialize(u.Parameters)), new("@state", (byte)u.State),
            new("@changed", D(u.StateChangedUtc)), new("@eo", u.EmergencyOverride), new("@oby", N(u.OverrideBy)), new("@orsn", N(u.OverrideReason)), new("@att", u.DeliveryAttempts),
            new("@next", N(u.NextDeliveryUtc)), new("@lease", N(u.LeaseUntilUtc)), new("@started", N(u.ExecutionStartedUtc)), new("@result", N(u.Result)), new("@error", N(u.Error)),
        ]);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        foreach (var a in u.Approvals)
        {
            await using var ins = c.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "IF NOT EXISTS (SELECT 1 FROM ops.CommandApproval WHERE CommandId = @id AND Approver = @who) INSERT ops.CommandApproval (CommandId, Approver, ApprovedUtc, Comment) VALUES (@id, @who, @at, @comment)";
            ins.Parameters.AddRange([new("@id", u.Id), new("@who", a.Approver), new("@at", D(a.AtUtc)), new("@comment", N(a.Comment))]);
            await ins.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<CommandRecord>> ListOpenForTerminalAsync(string terminalId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await Query(c, $"SELECT {Columns} FROM ops.Command c WHERE c.TerminalId = @t AND c.State IN (1, 2, 3) ORDER BY c.CreatedUtc", [new SqlParameter("@t", terminalId)], ct);
    }

    public async Task<IReadOnlyList<CommandRecord>> ListOpenAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await Query(c, $"SELECT {Columns} FROM ops.Command c WHERE c.State IN (1, 2, 3) ORDER BY c.CreatedUtc", [], ct);
    }

    public async Task<int> CountOpenForAtmAsync(int atmId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM ops.Command WHERE AtmId = @a AND State IN (1, 2, 3)";
        cmd.Parameters.Add(new SqlParameter("@a", atmId));
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<IReadOnlyList<CommandRecord>> ListAsync(string? terminalId, CommandState? state, int take, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await Query(c, $"SELECT TOP (@take) {Columns} FROM ops.Command c WHERE (@t IS NULL OR c.TerminalId = @t) AND (@s IS NULL OR c.State = @s) ORDER BY c.CreatedUtc DESC",
            [new SqlParameter("@take", Math.Clamp(take, 1, 500)), new SqlParameter("@t", N(terminalId)), new SqlParameter("@s", state is null ? DBNull.Value : (byte)state)], ct);
    }

    private static async Task<List<CommandRecord>> Query(SqlConnection c, string sql, SqlParameter[] p, CancellationToken ct)
    {
        var list = new List<CommandRecord>();
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = sql;
            cmd.Parameters.AddRange(p);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                list.Add(new CommandRecord
                {
                    Id = r.GetGuid(0), CorrelationId = r.GetGuid(1), RequestedBy = r.GetString(2), IdempotencyKey = r.GetString(3), RequestHash = r.GetString(4).Trim(), AtmId = r.GetInt32(5),
                    TerminalId = r.GetString(6), Region = r.GetString(7), Vendor = (VendorFamily)r.GetByte(8), Type = r.GetString(9), Level = (RiskLevel)r.GetByte(10),
                    Parameters = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(11)) ?? [], Reason = r.GetString(12), ChangeTicket = S(r.GetValue(13)),
                    CreatedUtc = U(r.GetDateTime(14)), ExpiresUtc = U(r.GetDateTime(15)), State = (CommandState)r.GetByte(16), StateChangedUtc = U(r.GetDateTime(17)),
                    ApprovalsRequired = r.GetByte(18), EmergencyOverride = r.GetBoolean(19), OverrideBy = S(r.GetValue(20)), OverrideReason = S(r.GetValue(21)), DeliveryAttempts = r.GetInt32(22),
                    NextDeliveryUtc = U(r.GetValue(23)), LeaseUntilUtc = U(r.GetValue(24)), ExecutionStartedUtc = U(r.GetValue(25)), Result = S(r.GetValue(26)), Error = S(r.GetValue(27)), Version = r.GetInt32(28),
                });
            }
        }

        for (var i = 0; i < list.Count; i++)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Approver, ApprovedUtc, Comment FROM ops.CommandApproval WHERE CommandId = @id ORDER BY ApprovedUtc";
            cmd.Parameters.Add(new SqlParameter("@id", list[i].Id));
            var approvals = new List<Approval>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                approvals.Add(new Approval(r.GetString(0), U(r.GetDateTime(1)), S(r.GetValue(2))));
            }

            list[i] = list[i] with { Approvals = approvals };
        }

        return list;
    }
}

/// <summary>The audit chain in ops.CommandAudit, appended through ops.usp_AppendCommandAudit, which only accepts the row that follows the current head.</summary>
public sealed class SqlAuditSink(string connectionString) : IAuditSink
{
    public async Task<AuditRow?> HeadAsync(CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT TOP (1) Seq, AtUtc, Action, Actor, ActorType, CorrelationId, CommandId, TerminalId, Detail, SourceIp, PreviousHash, RowHash FROM ops.CommandAudit ORDER BY Seq DESC";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? Map(r) : null;
    }

    public async Task<bool> TryAppendAsync(AuditRow row, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.CommandText = "ops.usp_AppendCommandAudit";
        var e = row.Entry;
        cmd.Parameters.AddRange(
        [
            new("@Seq", row.Seq), new SqlParameter("@AtUtc", SqlDbType.DateTime2) { Value = row.AtUtc.UtcDateTime }, new("@Action", e.Action), new("@Actor", e.Actor), new("@ActorType", e.ActorType), new("@CorrelationId", e.CorrelationId),
            new("@CommandId", (object?)e.CommandId ?? DBNull.Value), new("@TerminalId", (object?)e.TerminalId ?? DBNull.Value), new("@Detail", (object?)e.Detail ?? DBNull.Value),
            new("@SourceIp", (object?)e.SourceIp ?? DBNull.Value), new("@PreviousHash", row.PreviousHash), new("@RowHash", row.RowHash),
        ]);
        var appended = new SqlParameter("@Appended", SqlDbType.Bit) { Direction = ParameterDirection.Output };
        cmd.Parameters.Add(appended);
        await cmd.ExecuteNonQueryAsync(ct);
        return appended.Value is true;
    }

    public async Task<IReadOnlyList<AuditRow>> ReadAllAsync(CancellationToken ct)
    {
        var list = new List<AuditRow>();
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Seq, AtUtc, Action, Actor, ActorType, CorrelationId, CommandId, TerminalId, Detail, SourceIp, PreviousHash, RowHash FROM ops.CommandAudit ORDER BY Seq";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(Map(r));
        }

        return list;
    }

    private static AuditRow Map(SqlDataReader r)
    {
        static string? S(object o) => o is DBNull ? null : (string)o;
        var entry = new AuditEntry(r.GetString(2), r.GetString(3), r.GetString(4), r.GetGuid(5), r.IsDBNull(6) ? null : r.GetGuid(6), S(r.GetValue(7)), S(r.GetValue(8)), S(r.GetValue(9)));
        return new AuditRow(r.GetInt64(0), new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc)), entry, r.GetString(10).Trim(), r.GetString(11).Trim());
    }
}

/// <summary>Looks an ATM up in core.ATM. There is no change-freeze table yet, so InChangeFreeze is always false; the agent counts as online when it sent a heartbeat in the last five minutes.</summary>
public sealed class SqlDeviceDirectory(string connectionString, TimeProvider time) : IDeviceDirectory
{
    public async Task<AtmTarget?> FindByTerminalAsync(string terminalId, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT a.AtmId, a.TerminalId, a.Region, v.VendorType, a.IsActive, h.LastSeenUtc
              FROM core.ATM a JOIN core.ATMVendor v ON v.VendorId = a.VendorId LEFT JOIN core.Heartbeat h ON h.AtmId = a.AtmId
             WHERE a.TerminalId = @t
            """;
        cmd.Parameters.Add(new SqlParameter("@t", terminalId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            return null;
        }

        var online = !r.IsDBNull(5) && time.GetUtcNow() - new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Utc)) < TimeSpan.FromMinutes(5);
        return new AtmTarget(r.GetInt32(0), r.GetString(1), r.GetString(2), (VendorFamily)r.GetByte(3), r.GetBoolean(4), false, online);
    }
}
