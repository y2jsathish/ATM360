using System.Data;
using Microsoft.Data.SqlClient;

namespace Atm360.Alerting.Engine;

public sealed record EventCursor(DateTime ReceivedUtc, Guid EventId);

public sealed record ActiveAlertRow(long AlertId, int AtmId, byte State, byte Severity, DateTime LastSeenUtc, DateTime? ClearReportedUtc, string? SuppressReason, long? ParentAlertId, int RuleId, int EscalationLevel, DateTime? NextEscalationUtc, DateTime? SuppressedUntilUtc, bool HasEngineState);

public sealed record NewAlert(Guid Uid, long Id);

public sealed record ClaimedNotification(long NotificationId, long AlertId, int ChannelId, string Kind, byte Level, string Payload, int Attempts);

internal static class Sql
{
    public static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);

    public static DateTime? Utc(DateTime? d) => d is null ? null : DateTime.SpecifyKind(d.Value, DateTimeKind.Utc);
}

/// <summary>Opens connections and hands out transactions. All SQL for the engine lives here and in <see cref="StoreTx"/>.</summary>
public class AlertStore(string connectionString, string checkpointName = "AlertEngine")
{
    /// <summary>
    /// Whether the engine may act on this ATM. Always true in production. A subclass narrows it so a second engine (a test, or a staged roll-out) cannot
    /// touch ATMs that belong to another: out-of-scope events still move the read position but match no rule, and out-of-scope alerts are never swept.
    /// </summary>
    protected virtual bool IsInScope(int atmId) => true;

    public async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    public async Task<T> InTransactionAsync<T>(Func<StoreTx, Task<T>> work, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var t = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            var r = await work(new StoreTx(c, t, ct, checkpointName));
            await t.CommitAsync(ct);
            return r;
        }
        catch
        {
            try
            {
                await t.RollbackAsync(CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                // the connection is already gone; nothing to roll back
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<RuleDef>> LoadRulesAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand(
            """
            SELECT RuleId, Name, Enabled, EventType, Condition, DeviceClass, VendorType, MinEventSeverity, AlertType, Title, BaseSeverity, CriticalityUplift,
                   Scope, ClearEventType, ResolveHoldSeconds, QuietResolveMinutes, SuppressesChildren, FlapWindowMinutes, FlapThreshold, NotifyOnRaise
            FROM alr.AlertRules
            """, c);
        var list = new List<RuleDef>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new RuleDef
            {
                RuleId = r.GetInt32(0),
                Name = r.GetString(1),
                Enabled = r.GetBoolean(2),
                EventType = r.GetString(3),
                Condition = r.IsDBNull(4) ? null : r.GetString(4),
                DeviceClass = r.IsDBNull(5) ? null : r.GetByte(5),
                VendorType = r.IsDBNull(6) ? null : r.GetByte(6),
                MinEventSeverity = r.GetByte(7),
                AlertType = r.GetString(8),
                Title = r.GetString(9),
                BaseSeverity = r.IsDBNull(10) ? null : r.GetByte(10),
                CriticalityUplift = r.GetBoolean(11),
                Scope = string.Equals(r.GetString(12), "Atm", StringComparison.Ordinal) ? RuleScope.Atm : RuleScope.Device,
                ClearEventType = r.IsDBNull(13) ? null : r.GetString(13),
                ResolveHoldSeconds = r.GetInt32(14),
                QuietResolveMinutes = r.IsDBNull(15) ? null : r.GetInt32(15),
                SuppressesChildren = r.GetBoolean(16),
                FlapWindowMinutes = r.GetInt32(17),
                FlapThreshold = r.GetInt32(18),
                NotifyOnRaise = r.GetBoolean(19),
            });
        }

        return list;
    }

    public async Task<IReadOnlyList<ChannelDef>> LoadChannelsAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT ChannelId, Name, ChannelType, Target, SecretName, MinSeverity, Region, NotifyOnRaise, NotifyOnResolve, Enabled FROM alr.NotificationChannels", c);
        var list = new List<ChannelDef>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new ChannelDef(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetByte(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetBoolean(7), r.GetBoolean(8), r.GetBoolean(9)));
        }

        return list;
    }

    public async Task<IReadOnlyList<EscalationStep>> LoadStepsAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT StepId, MinSeverity, [Level], AfterMinutes, ChannelId FROM alr.EscalationSteps WHERE Enabled = 1", c);
        var list = new List<EscalationStep>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new EscalationStep(r.GetInt32(0), r.GetByte(1), r.GetByte(2), r.GetInt32(3), r.GetInt32(4)));
        }

        return list;
    }

    public async Task<AtmFacts?> LoadAtmAsync(int atmId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT TerminalId, Region, SiteCriticality, MaintenanceStartUtc, MaintenanceEndUtc FROM core.ATM WHERE AtmId = @a", c);
        cmd.Parameters.AddWithValue("@a", atmId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new AtmFacts(atmId, r.GetString(0), r.GetString(1), r.GetByte(2), Sql.Utc(r.IsDBNull(3) ? null : r.GetDateTime(3)), Sql.Utc(r.IsDBNull(4) ? null : r.GetDateTime(4)))
            : null;
    }

    public async Task<EventCursor> GetCursorAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT ReceivedUtc, EventId FROM alr.EngineCheckpoint WHERE Name = @name", c);
        cmd.Parameters.AddWithValue("@name", checkpointName);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new EventCursor(Sql.Utc(r.GetDateTime(0)), r.GetGuid(1)) : throw new InvalidOperationException($"alr.EngineCheckpoint has no '{checkpointName}' row. Run db/11_Alerting.sql.");
    }

    public async Task SetCursorAsync(EventCursor cursor, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await StoreTx.SetCursorAsync(c, null, checkpointName, cursor, ct);
    }

    /// <summary>Test seam: when set, only this ATM's events are read (so unrelated rows cannot move the cursor).</summary>
    protected virtual int? OnlyAtmId => null;

    /// <summary>Events that arrived after the cursor and are old enough to be settled, in arrival order.</summary>
    public virtual async Task<IReadOnlyList<(EventFacts Event, EventCursor Position)>> ReadEventsAsync(EventCursor from, DateTime settledBeforeUtc, int max, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand(
            """
            SELECT TOP (@n) e.EventId, e.AtmId, e.DeviceId, d.DeviceClass, e.VendorType, e.EventType, e.Severity, e.OccurredUtc, e.ReceivedUtc, e.Replayed,
                   JSON_VALUE(e.Attributes, '$.condition'), JSON_VALUE(e.Attributes, '$.detail')
            FROM evt.HardwareEvents e
            LEFT JOIN core.ATMDevice d ON d.DeviceId = e.DeviceId
            WHERE e.ReceivedUtc <= @settled AND (@atm IS NULL OR e.AtmId = @atm) AND (e.ReceivedUtc > @w OR (e.ReceivedUtc = @w AND e.EventId > @id))
            ORDER BY e.ReceivedUtc, e.EventId
            """, c);
        cmd.Parameters.AddWithValue("@n", max);
        cmd.Parameters.AddWithValue("@atm", (object?)OnlyAtmId ?? DBNull.Value);
        cmd.Parameters.Add(new SqlParameter("@settled", SqlDbType.DateTime2) { Value = settledBeforeUtc });
        cmd.Parameters.Add(new SqlParameter("@w", SqlDbType.DateTime2) { Value = from.ReceivedUtc });
        cmd.Parameters.AddWithValue("@id", from.EventId);
        var list = new List<(EventFacts, EventCursor)>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var received = Sql.Utc(r.GetDateTime(8));
            var id = r.GetGuid(0);
            var inScope = IsInScope(r.GetInt32(1));
            list.Add((new EventFacts
            {
                EventId = id,
                AtmId = r.GetInt32(1),
                DeviceId = r.IsDBNull(2) ? null : r.GetInt32(2),
                DeviceClass = r.IsDBNull(3) ? null : r.GetByte(3),
                VendorType = r.GetByte(4),
                EventType = inScope ? r.GetString(5) : "$foreign",
                Severity = r.GetByte(6),
                OccurredUtc = Sql.Utc(r.GetDateTime(7)),
                ReceivedUtc = received,
                Replayed = r.GetBoolean(9),
                Condition = r.IsDBNull(10) ? null : r.GetString(10),
                Detail = r.IsDBNull(11) ? null : r.GetString(11),
            }, new EventCursor(received, id)));
        }

        return list;
    }

    public virtual async Task<IReadOnlyList<int>> GetSilentAtmIdsAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("core.usp_GetSilentAtms", c) { CommandType = CommandType.StoredProcedure };
        var ids = new List<int>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            ids.Add(r.GetInt32(0));
        }

        return ids;
    }

    public virtual async Task<int> CountActiveAtmsAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM core.ATM WHERE IsActive = 1", c);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private const string ActiveSelect =
        """
        SELECT a.AlertId, a.AtmId, a.State, a.Severity, a.LastSeenUtc, s.ClearReportedUtc, s.SuppressReason, s.ParentAlertId, ISNULL(s.RuleId, 0),
               ISNULL(s.EscalationLevel, 0), s.NextEscalationUtc, a.SuppressedUntilUtc, CASE WHEN s.AlertId IS NULL THEN 0 ELSE 1 END
        FROM alr.Alerts a LEFT JOIN alr.AlertEngineState s ON s.AlertId = a.AlertId
        """;

    /// <summary>Active alerts that carry engine state and a pending clear, or whose rule resolves on silence.</summary>
    public Task<List<ActiveAlertRow>> ResolveCandidatesAsync(IReadOnlyCollection<int> quietRuleIds, CancellationToken ct)
    {
        var quiet = quietRuleIds.Count == 0 ? "0" : string.Join(',', quietRuleIds);
        return QueryActiveAsync($"{ActiveSelect} WHERE a.State IN (1,2,3) AND s.AlertId IS NOT NULL AND (s.ClearReportedUtc IS NOT NULL OR s.RuleId IN ({quiet}))", ct);
    }

    public Task<List<ActiveAlertRow>> SuppressedByEngineAsync(CancellationToken ct) =>
        QueryActiveAsync($"{ActiveSelect} WHERE a.State = 3 AND s.SuppressReason IS NOT NULL", ct);

    public Task<List<ActiveAlertRow>> OperatorSuppressionExpiredAsync(DateTime nowUtc, CancellationToken ct) =>
        QueryActiveAsync($"{ActiveSelect} WHERE a.State = 3 AND a.SuppressedUntilUtc IS NOT NULL AND a.SuppressedUntilUtc <= @now AND (s.AlertId IS NULL OR s.SuppressReason IS NULL)", ct, ("@now", nowUtc));

    public Task<List<ActiveAlertRow>> EscalationDueAsync(DateTime nowUtc, CancellationToken ct) =>
        QueryActiveAsync($"{ActiveSelect} WHERE a.State = 1 AND s.NextEscalationUtc IS NOT NULL AND s.NextEscalationUtc <= @now", ct, ("@now", nowUtc));

    public Task<List<ActiveAlertRow>> ActiveForRuleAsync(int ruleId, CancellationToken ct) =>
        QueryActiveAsync($"{ActiveSelect} WHERE a.State IN (1,2,3) AND s.RuleId = @r", ct, ("@r", ruleId));

    public async Task<int> StopEscalationOfHandledAlertsAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("UPDATE s SET NextEscalationUtc = NULL FROM alr.AlertEngineState s JOIN alr.Alerts a ON a.AlertId = s.AlertId WHERE s.NextEscalationUtc IS NOT NULL AND a.State <> 1", c);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<List<ActiveAlertRow>> QueryActiveAsync(string sql, CancellationToken ct, params (string, object)[] p)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, c);
        foreach (var (n, v) in p)
        {
            cmd.Parameters.Add(v is DateTime d ? new SqlParameter(n, SqlDbType.DateTime2) { Value = Sql.Utc(d) } : new SqlParameter(n, v));
        }

        var list = new List<ActiveAlertRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var row = ReadActive(r);
            if (IsInScope(row.AtmId))
            {
                list.Add(row);
            }
        }

        return list;
    }

    internal static ActiveAlertRow ReadActive(SqlDataReader r) =>
        new(r.GetInt64(0), r.GetInt32(1), r.GetByte(2), r.GetByte(3), Sql.Utc(r.GetDateTime(4)), Sql.Utc(r.IsDBNull(5) ? null : r.GetDateTime(5)),
            r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetInt64(7), r.GetInt32(8), r.GetByte(9), Sql.Utc(r.IsDBNull(10) ? null : r.GetDateTime(10)),
            Sql.Utc(r.IsDBNull(11) ? null : r.GetDateTime(11)), r.GetInt32(12) == 1);

    /// <summary>Takes up to <paramref name="max"/> due notifications and leases them, so a second node or a crash cannot double-send within the lease.</summary>
    public async Task<IReadOnlyList<ClaimedNotification>> ClaimAsync(int max, DateTime nowUtc, TimeSpan lease, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand(
            """
            ;WITH due AS
            (
                SELECT TOP (@n) *
                FROM alr.NotificationOutbox WITH (ROWLOCK, READPAST, UPDLOCK)
                WHERE Status = 1 AND NextAttemptUtc <= @now AND (LeaseUntilUtc IS NULL OR LeaseUntilUtc < @now)
                ORDER BY NextAttemptUtc, NotificationId
            )
            UPDATE due SET LeaseUntilUtc = @lease, Attempts = Attempts + 1
            OUTPUT inserted.NotificationId, inserted.AlertId, inserted.ChannelId, inserted.Kind, inserted.[Level], inserted.Payload, inserted.Attempts
            """, c);
        cmd.Parameters.AddWithValue("@n", max);
        cmd.Parameters.Add(new SqlParameter("@now", SqlDbType.DateTime2) { Value = nowUtc });
        cmd.Parameters.Add(new SqlParameter("@lease", SqlDbType.DateTime2) { Value = nowUtc + lease });
        var list = new List<ClaimedNotification>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new ClaimedNotification(r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetString(3), r.GetByte(4), r.GetString(5), r.GetInt32(6)));
        }

        return list;
    }

    public async Task MarkSentAsync(long id, DateTime nowUtc, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("UPDATE alr.NotificationOutbox SET Status = 2, SentUtc = @now, LeaseUntilUtc = NULL, LastError = NULL WHERE NotificationId = @id", c);
        cmd.Parameters.Add(new SqlParameter("@now", SqlDbType.DateTime2) { Value = nowUtc });
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkRetryAsync(long id, DateTime nextUtc, string error, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("UPDATE alr.NotificationOutbox SET NextAttemptUtc = @next, LeaseUntilUtc = NULL, LastError = @e WHERE NotificationId = @id", c);
        cmd.Parameters.Add(new SqlParameter("@next", SqlDbType.DateTime2) { Value = nextUtc });
        cmd.Parameters.AddWithValue("@e", Cut(error, 400));
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Gives up on a notification and leaves a tamper-evident audit record: someone was not told and the record says so.</summary>
    public async Task MarkDeadAsync(ClaimedNotification n, string error, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await using (var cmd = new SqlCommand("UPDATE alr.NotificationOutbox SET Status = 3, LeaseUntilUtc = NULL, LastError = @e WHERE NotificationId = @id", c, tx))
        {
            cmd.Parameters.AddWithValue("@e", Cut(error, 400));
            cmd.Parameters.AddWithValue("@id", n.NotificationId);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await using (var audit = new SqlCommand("aud.usp_AppendAuditLog", c, tx) { CommandType = CommandType.StoredProcedure })
        {
            audit.Parameters.AddWithValue("@ActorType", "Service");
            audit.Parameters.AddWithValue("@Actor", "alert-engine");
            audit.Parameters.AddWithValue("@Action", "NotificationFailed");
            audit.Parameters.AddWithValue("@EntityType", "Alert");
            audit.Parameters.AddWithValue("@EntityId", n.AlertId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            audit.Parameters.AddWithValue("@Details", System.Text.Json.JsonSerializer.Serialize(new { n.NotificationId, n.ChannelId, n.Kind, n.Attempts, error = Cut(error, 200) }));
            await audit.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<(int Pending, TimeSpan? OldestPending, int Dead)> OutboxHealthAsync(DateTime nowUtc, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "SELECT SUM(CASE WHEN Status = 1 THEN 1 ELSE 0 END), MIN(CASE WHEN Status = 1 THEN NextAttemptUtc END), SUM(CASE WHEN Status = 3 AND CreatedUtc > DATEADD(HOUR, -24, @now) THEN 1 ELSE 0 END) FROM alr.NotificationOutbox", c);
        cmd.Parameters.Add(new SqlParameter("@now", SqlDbType.DateTime2) { Value = nowUtc });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var pending = r.IsDBNull(0) ? 0 : r.GetInt32(0);
        TimeSpan? oldest = r.IsDBNull(1) ? null : nowUtc - Sql.Utc(r.GetDateTime(1));
        return (pending, oldest is { } o && o > TimeSpan.Zero ? o : null, r.IsDBNull(2) ? 0 : r.GetInt32(2));
    }

    internal static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>One database transaction's worth of engine operations.</summary>
public sealed class StoreTx(SqlConnection c, SqlTransaction t, CancellationToken ct, string checkpointName)
{
    private SqlCommand Cmd(string sql, params (string, object?)[] p)
    {
        var cmd = new SqlCommand(sql, c, t);
        foreach (var (n, v) in p)
        {
            // AddWithValue would send a DateTime as the old 3.33 ms datetime type and round it, possibly into the future
            cmd.Parameters.Add(v is DateTime d ? new SqlParameter(n, SqlDbType.DateTime2) { Value = Sql.Utc(d) } : new SqlParameter(n, v ?? DBNull.Value));
        }

        return cmd;
    }

    private static SqlParameter Dt(string name, DateTime value) => new(name, SqlDbType.DateTime2) { Value = value };

    internal static async Task SetCursorAsync(SqlConnection c, SqlTransaction? t, string name, EventCursor cursor, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("UPDATE alr.EngineCheckpoint SET ReceivedUtc = @r, EventId = @e WHERE Name = @name", c, t);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.Add(Dt("@r", cursor.ReceivedUtc));
        cmd.Parameters.AddWithValue("@e", cursor.EventId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task SetCursorAsync(EventCursor cursor) => SetCursorAsync(c, t, checkpointName, cursor, ct);

    public async Task<ActiveAlertRow?> FindActiveByKeyAsync(string key)
    {
        await using var cmd = Cmd(
            """
            SELECT a.AlertId, a.AtmId, a.State, a.Severity, a.LastSeenUtc, s.ClearReportedUtc, s.SuppressReason, s.ParentAlertId, ISNULL(s.RuleId, 0),
                   ISNULL(s.EscalationLevel, 0), s.NextEscalationUtc, a.SuppressedUntilUtc, CASE WHEN s.AlertId IS NULL THEN 0 ELSE 1 END
            FROM alr.Alerts a WITH (UPDLOCK, ROWLOCK) LEFT JOIN alr.AlertEngineState s ON s.AlertId = a.AlertId
            WHERE a.CorrelationKey = @k AND a.State IN (1,2,3)
            """, ("@k", key));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? AlertStore.ReadActive(r) : null;
    }

    public async Task<ActiveAlertRow?> FindActiveByIdAsync(long alertId)
    {
        await using var cmd = Cmd(
            """
            SELECT a.AlertId, a.AtmId, a.State, a.Severity, a.LastSeenUtc, s.ClearReportedUtc, s.SuppressReason, s.ParentAlertId, ISNULL(s.RuleId, 0),
                   ISNULL(s.EscalationLevel, 0), s.NextEscalationUtc, a.SuppressedUntilUtc, CASE WHEN s.AlertId IS NULL THEN 0 ELSE 1 END
            FROM alr.Alerts a WITH (UPDLOCK, ROWLOCK) LEFT JOIN alr.AlertEngineState s ON s.AlertId = a.AlertId
            WHERE a.AlertId = @id AND a.State IN (1,2,3)
            """, ("@id", alertId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? AlertStore.ReadActive(r) : null;
    }

    public async Task<RecentResolved?> FindRecentResolvedAsync(string key)
    {
        await using var cmd = Cmd(
            """
            SELECT TOP 1 a.AlertId, a.ResolvedUtc, ISNULL(s.ReopenCount, 0), s.FlapWindowStartUtc
            FROM alr.Alerts a WITH (UPDLOCK, ROWLOCK) LEFT JOIN alr.AlertEngineState s ON s.AlertId = a.AlertId
            WHERE a.CorrelationKey = @k AND a.State = 4
            ORDER BY a.ResolvedUtc DESC
            """, ("@k", key));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new RecentResolved(r.GetInt64(0), Sql.Utc(r.GetDateTime(1)), r.GetInt32(2), Sql.Utc(r.IsDBNull(3) ? null : r.GetDateTime(3))) : null;
    }

    /// <summary>An active alert on the ATM raised by a rule that suppresses children.</summary>
    public async Task<long?> FindActiveParentAsync(int atmId, IReadOnlyCollection<int> parentRuleIds)
    {
        if (parentRuleIds.Count == 0)
        {
            return null;
        }

        await using var cmd = Cmd(
            $"SELECT TOP 1 a.AlertId FROM alr.Alerts a JOIN alr.AlertEngineState s ON s.AlertId = a.AlertId WHERE a.AtmId = @a AND a.State IN (1,2) AND s.RuleId IN ({string.Join(',', parentRuleIds)}) ORDER BY a.AlertId",
            ("@a", atmId));
        return await cmd.ExecuteScalarAsync(ct) is long id ? id : null;
    }

    public async Task<NewAlert> InsertAlertAsync(int atmId, int? deviceId, string alertType, string title, byte severity, byte state, string key, DateTime firstSeen, Guid? causedBy, bool replayed)
    {
        await using var cmd = Cmd(
            """
            INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, State, CorrelationKey, OccurrenceCount, FirstSeenUtc, LastSeenUtc, CausedByEventId, CausedByOccurredUtc, Replayed)
            OUTPUT INSERTED.AlertId, INSERTED.AlertUid
            VALUES (@atm, @dev, @type, @title, @sev, @st, @key, 1, @t, @t, @ev, @evt, @rp)
            """,
            ("@atm", atmId), ("@dev", deviceId), ("@type", alertType), ("@title", title), ("@sev", severity), ("@st", state), ("@key", key), ("@t", firstSeen),
            ("@ev", causedBy == Guid.Empty ? null : causedBy), ("@evt", causedBy is { } g && g != Guid.Empty ? firstSeen : null), ("@rp", replayed));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return new NewAlert(r.GetGuid(1), r.GetInt64(0));
    }

    public async Task AddOccurrenceAsync(long alertId, DateTime at, byte severity)
    {
        await using var cmd = Cmd(
            "UPDATE alr.Alerts SET OccurrenceCount = OccurrenceCount + 1, LastSeenUtc = CASE WHEN @t > LastSeenUtc THEN @t ELSE LastSeenUtc END, Severity = @sev WHERE AlertId = @id",
            ("@t", at), ("@sev", severity), ("@id", alertId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ReopenAsync(long alertId, DateTime at, byte severity, byte state)
    {
        await using var cmd = Cmd(
            """
            UPDATE alr.Alerts SET State = @st, Severity = @sev, OccurrenceCount = OccurrenceCount + 1, LastSeenUtc = CASE WHEN @t > LastSeenUtc THEN @t ELSE LastSeenUtc END,
                   ResolvedUtc = NULL, ResolutionReason = NULL, AcknowledgedUtc = NULL, AcknowledgedBy = NULL, SuppressedUntilUtc = NULL
            WHERE AlertId = @id
            """, ("@st", state), ("@sev", severity), ("@t", at), ("@id", alertId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetStateAsync(long alertId, byte state, DateTime? resolvedUtc = null, string? resolutionReason = null)
    {
        await using var cmd = Cmd(
            "UPDATE alr.Alerts SET State = @st, ResolvedUtc = @r, ResolutionReason = @why, SuppressedUntilUtc = NULL WHERE AlertId = @id",
            ("@st", state), ("@r", resolvedUtc), ("@why", resolutionReason), ("@id", alertId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task AddHistoryAsync(long alertId, byte action, byte? from, byte to, string? notes)
    {
        await using var cmd = Cmd(
            "INSERT alr.AlertHistory (AlertId, Action, Actor, FromState, ToState, Notes) VALUES (@a, @act, N'system:alert-engine', @f, @t, @n)",
            ("@a", alertId), ("@act", action), ("@f", from), ("@t", to), ("@n", string.IsNullOrWhiteSpace(notes) ? null : AlertStore.Cut(notes, 400)));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task InsertStateAsync(long alertId, int ruleId, long? parent, string? reason, DateTime? nextEscalation, int reopenCount, DateTime? flapStart)
    {
        await using var cmd = Cmd(
            """
            INSERT alr.AlertEngineState (AlertId, RuleId, ParentAlertId, SuppressReason, NextEscalationUtc, ReopenCount, FlapWindowStartUtc)
            VALUES (@a, @r, @p, @why, @next, @rc, @fw)
            """, ("@a", alertId), ("@r", ruleId), ("@p", parent), ("@why", reason), ("@next", nextEscalation), ("@rc", reopenCount), ("@fw", flapStart));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Starts the engine state afresh for a reopened alert (escalation ladder and clear marker restart).</summary>
    public async Task ResetStateForReopenAsync(long alertId, int ruleId, long? parent, string? reason, DateTime? nextEscalation, int reopenCount, DateTime? flapStart)
    {
        await using var cmd = Cmd(
            """
            UPDATE alr.AlertEngineState SET RuleId = @r, ParentAlertId = @p, SuppressReason = @why, ClearReportedUtc = NULL, EscalationLevel = 0,
                   NextEscalationUtc = @next, ReopenCount = @rc, FlapWindowStartUtc = @fw WHERE AlertId = @a
            """, ("@a", alertId), ("@r", ruleId), ("@p", parent), ("@why", reason), ("@next", nextEscalation), ("@rc", reopenCount), ("@fw", flapStart));
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
        {
            await InsertStateAsync(alertId, ruleId, parent, reason, nextEscalation, reopenCount, flapStart);
        }
    }

    public async Task SetClearReportedAsync(long alertId, DateTime? at)
    {
        await using var cmd = Cmd("UPDATE alr.AlertEngineState SET ClearReportedUtc = @t WHERE AlertId = @a", ("@t", at), ("@a", alertId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ReleaseStateAsync(long alertId, DateTime? nextEscalation)
    {
        await using var cmd = Cmd("UPDATE alr.AlertEngineState SET SuppressReason = NULL, ParentAlertId = NULL, EscalationLevel = 0, NextEscalationUtc = @n WHERE AlertId = @a", ("@n", nextEscalation), ("@a", alertId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetSuppressionAsync(long alertId, string reason, long? parent)
    {
        await using var cmd = Cmd("UPDATE alr.AlertEngineState SET SuppressReason = @r, ParentAlertId = @p WHERE AlertId = @a", ("@r", reason), ("@p", parent), ("@a", alertId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetEscalationAsync(long alertId, byte level, DateTime? next)
    {
        await using var cmd = Cmd("UPDATE alr.AlertEngineState SET EscalationLevel = @l, NextEscalationUtc = @n WHERE AlertId = @a", ("@l", level), ("@n", next), ("@a", alertId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ClearEscalationAsync(long alertId)
    {
        await using var cmd = Cmd("UPDATE alr.AlertEngineState SET NextEscalationUtc = NULL WHERE AlertId = @a", ("@a", alertId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<(Guid Uid, string AlertType, string Title, byte Severity, byte State, int Occurrences, DateTime First, DateTime Last)> LoadForNotificationAsync(long alertId)
    {
        await using var cmd = Cmd("SELECT AlertUid, AlertType, Title, Severity, State, OccurrenceCount, FirstSeenUtc, LastSeenUtc FROM alr.Alerts WHERE AlertId = @a", ("@a", alertId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return (r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetByte(3), r.GetByte(4), r.GetInt32(5), Sql.Utc(r.GetDateTime(6)), Sql.Utc(r.GetDateTime(7)));
    }

    /// <summary>Channels that were told about this alert (a Raised, Escalated or Released row exists), for sending the matching Resolved message.</summary>
    public async Task<IReadOnlyList<int>> NotifiedChannelsAsync(long alertId)
    {
        await using var cmd = Cmd("SELECT DISTINCT ChannelId FROM alr.NotificationOutbox WHERE AlertId = @a AND Kind IN ('Raised','Escalated','Released')", ("@a", alertId));
        var ids = new List<int>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            ids.Add(r.GetInt32(0));
        }

        return ids;
    }

    public async Task EnqueueAsync(string dedupKey, long alertId, int channelId, string kind, byte level, string payloadJson, DateTime nextAttemptUtc)
    {
        await using var cmd = Cmd(
            """
            INSERT alr.NotificationOutbox (DedupKey, AlertId, ChannelId, Kind, [Level], Payload, NextAttemptUtc)
            SELECT @k, @a, @c, @kind, @l, @p, @next WHERE NOT EXISTS (SELECT 1 FROM alr.NotificationOutbox WHERE DedupKey = @k)
            """, ("@k", dedupKey), ("@a", alertId), ("@c", channelId), ("@kind", kind), ("@l", level), ("@p", payloadJson), ("@next", nextAttemptUtc));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
