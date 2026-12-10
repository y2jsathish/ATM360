using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Atm360.Health.Engine;

/// <summary>An ATM's inputs plus what is stored for it now.</summary>
public sealed record AtmRow(AtmHealthInput Input, StoredHealth? Stored);

public sealed record StoredHealth(int? Overall, HealthState State, IReadOnlyDictionary<HealthCategory, int?> Scores, string? ReasonsJson, string AlgorithmVersion, DateTime CalculatedUtc);

/// <summary>All SQL for the health service.</summary>
public class HealthStore(string connectionString)
{
    /// <summary>Test seam: when set, only these ATMs are read, so a second service (a test) cannot rewrite the health of ATMs that are not its own.</summary>
    protected virtual IReadOnlyCollection<int>? OnlyAtmIds => null;

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);

    private static SqlParameter P2(string name, DateTime v) => new(name, SqlDbType.DateTime2) { Value = v };

    /// <summary>The next page of active ATMs after <paramref name="afterAtmId"/>, with heartbeat, devices, active alerts and the stored score.</summary>
    public async Task<IReadOnlyList<AtmRow>> ReadPageAsync(int afterAtmId, int take, DateTime nowUtc, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        var only = OnlyAtmIds;
        var filter = only is null ? "" : "AND a.AtmId IN (" + (only.Count == 0 ? "NULL" : string.Join(',', only)) + ")";   // integers only, never text
        var page = new List<(int Id, string? Os, HeartbeatFact? Hb, bool HasCash, bool HasSiu, StoredHealth? Stored)>();
        await using (var cmd = new SqlCommand(
            $"""
            SELECT TOP (@n) a.AtmId, a.OperatingSystem,
                   hb.LastSeenUtc, hb.BufferedEventCount, hb.ClockOffsetMs, hb.AgentUptimeSeconds,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM core.ATMDevice d WHERE d.AtmId = a.AtmId AND d.IsActive = 1 AND d.DeviceClass IN (2, 3)) THEN 1 ELSE 0 END AS BIT),
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM core.ATMDevice d WHERE d.AtmId = a.AtmId AND d.IsActive = 1 AND d.DeviceClass = 6) THEN 1 ELSE 0 END AS BIT),
                   h.AtmId, h.OverallScore, h.HealthState, h.DeviceScore, h.CashScore, h.NetworkScore, h.ServiceScore, h.OsScore, h.SecurityScore, h.ReasonsJson, h.AlgorithmVersion, h.CalculatedUtc
            FROM core.ATM a
            LEFT JOIN core.Heartbeat hb ON hb.AtmId = a.AtmId
            LEFT JOIN core.ATMHealth h ON h.AtmId = a.AtmId
            WHERE a.IsActive = 1 AND a.AtmId > @after {filter}
            ORDER BY a.AtmId
            """, c))
        {
            cmd.Parameters.AddWithValue("@n", take);
            cmd.Parameters.AddWithValue("@after", afterAtmId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var id = r.GetInt32(0);
                var hb = r.IsDBNull(2) ? null : new HeartbeatFact(Utc(r.GetDateTime(2)), r.IsDBNull(3) ? null : r.GetInt32(3), r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : r.GetInt64(5));
                StoredHealth? st = null;
                if (!r.IsDBNull(8))
                {
                    int? N(int i) => r.IsDBNull(i) ? null : r.GetByte(i);
                    st = new StoredHealth(N(9), (HealthState)r.GetByte(10),
                        new Dictionary<HealthCategory, int?> { [HealthCategory.Device] = N(11), [HealthCategory.Cash] = N(12), [HealthCategory.Network] = N(13), [HealthCategory.Service] = N(14), [HealthCategory.Os] = N(15), [HealthCategory.Security] = N(16) },
                        r.IsDBNull(17) ? null : r.GetString(17), r.GetString(18), Utc(r.GetDateTime(19)));
                }

                page.Add((id, r.IsDBNull(1) ? null : r.GetString(1), hb, r.GetBoolean(6), r.GetBoolean(7), st));
            }
        }

        if (page.Count == 0)
        {
            return [];
        }

        // Active alerts for the ids in this page. Severity is the rule's own base severity when it has one, so a critical site does not score lower for the same fault.
        var byAtm = new Dictionary<int, List<ActiveAlertFact>>();
        var firstId = page[0].Id;
        var lastId = page[^1].Id;
        await using (var cmd = new SqlCommand(
            """
            SELECT al.AtmId, al.AlertType, CAST(COALESCE(r.BaseSeverity, al.Severity) AS TINYINT)
            FROM alr.Alerts al
            LEFT JOIN alr.AlertEngineState s ON s.AlertId = al.AlertId
            LEFT JOIN alr.AlertRules r ON r.RuleId = s.RuleId
            WHERE al.State IN (1, 2) AND al.AtmId BETWEEN @lo AND @hi
            """, c))
        {
            cmd.Parameters.AddWithValue("@lo", firstId);
            cmd.Parameters.AddWithValue("@hi", lastId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var atm = r.GetInt32(0);
                if (!byAtm.TryGetValue(atm, out var l))
                {
                    byAtm[atm] = l = [];
                }

                l.Add(new ActiveAlertFact(r.GetString(1), r.GetByte(2)));
            }
        }

        return [.. page.Select(x => new AtmRow(
            new AtmHealthInput { AtmId = x.Id, NowUtc = nowUtc, Heartbeat = x.Hb, OperatingSystem = x.Os, HasCashDevice = x.HasCash, HasSecurityDevice = x.HasSiu, Alerts = byAtm.TryGetValue(x.Id, out var a) ? a : [], PreviousState = x.Stored?.State },
            x.Stored))];
    }

    /// <summary>Writes the scores and, where asked, a history row, in one transaction per page.</summary>
    public async Task WriteAsync(IReadOnlyList<(int AtmId, HealthResult Result, string Algorithm, DateTime NowUtc, bool History)> changes, CancellationToken ct)
    {
        if (changes.Count == 0)
        {
            return;
        }

        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        foreach (var (atmId, res, algo, now, history) in changes)
        {
            await using var cmd = new SqlCommand(
                """
                UPDATE core.ATMHealth SET OverallScore = @o, HealthState = @st, DeviceScore = @d, CashScore = @c, NetworkScore = @n, ServiceScore = @s, OsScore = @os, SecurityScore = @sec,
                       ReasonsJson = @rs, AlgorithmVersion = @v, CalculatedUtc = @t
                WHERE AtmId = @a;
                IF @@ROWCOUNT = 0
                    INSERT core.ATMHealth (AtmId, OverallScore, HealthState, DeviceScore, CashScore, NetworkScore, ServiceScore, OsScore, SecurityScore, ReasonsJson, AlgorithmVersion, CalculatedUtc)
                    VALUES (@a, @o, @st, @d, @c, @n, @s, @os, @sec, @rs, @v, @t);
                IF @h = 1
                    INSERT core.ATMHealthHistory (CalculatedUtc, AtmId, OverallScore, HealthState, DeviceScore, CashScore, NetworkScore, ServiceScore, OsScore, SecurityScore, AlgorithmVersion)
                    VALUES (@t, @a, @o, @st, @d, @c, @n, @s, @os, @sec, @v);
                """, c, tx);
            cmd.Parameters.AddWithValue("@a", atmId);
            AddScore(cmd, "@o", res.Overall);
            cmd.Parameters.AddWithValue("@st", (byte)res.State);
            AddScore(cmd, "@d", res.Score(HealthCategory.Device));
            AddScore(cmd, "@c", res.Score(HealthCategory.Cash));
            AddScore(cmd, "@n", res.Score(HealthCategory.Network));
            AddScore(cmd, "@s", res.Score(HealthCategory.Service));
            AddScore(cmd, "@os", res.Score(HealthCategory.Os));
            AddScore(cmd, "@sec", res.Score(HealthCategory.Security));
            cmd.Parameters.AddWithValue("@rs", ReasonsToJson(res.Reasons));
            cmd.Parameters.AddWithValue("@v", algo);
            cmd.Parameters.Add(P2("@t", now));
            cmd.Parameters.AddWithValue("@h", history ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    private static void AddScore(SqlCommand cmd, string name, int? v) => cmd.Parameters.Add(new SqlParameter(name, SqlDbType.TinyInt) { Value = v is null ? DBNull.Value : (byte)v.Value });

    /// <summary>At most 1000 characters (the column's size): the most important reasons first, then cut cleanly at an item boundary.</summary>
    internal static string ReasonsToJson(IReadOnlyList<string> reasons)
    {
        var kept = new List<string>();
        foreach (var r in reasons)
        {
            kept.Add(r.Length > 200 ? r[..200] : r);
            if (JsonSerializer.Serialize(kept).Length > 1000)
            {
                kept.RemoveAt(kept.Count - 1);
                break;
            }
        }

        return JsonSerializer.Serialize(kept);
    }
}
