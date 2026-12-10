using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Atm360.StatusProjection;

/// <summary>All SQL for the projection engine. Reads four small result sets per page of ATMs and writes one stored procedure call per page.</summary>
public class StatusStore(string connectionString)
{
    /// <summary>Test seam: when set, only these ATMs are read, so a test cannot rewrite ATMs that are not its own.</summary>
    protected virtual IReadOnlyCollection<int>? OnlyAtmIds => null;

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);

    public async Task<IReadOnlyList<AtmRow>> ReadPageAsync(int afterAtmId, int take, DateTime nowUtc, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        var only = OnlyAtmIds;
        var filter = only is null ? "" : "AND a.AtmId IN (" + (only.Count == 0 ? "NULL" : string.Join(',', only)) + ")";   // integers only, never text
        var atms = new List<(AtmFacts Facts, StoredStatus Stored)>();
        await using (var cmd = new SqlCommand(
            $"""
            SELECT TOP (@n) a.AtmId, a.TerminalId, a.Region, v.VendorType, a.Connectivity, a.Operational, a.StatusReason, a.StatusSinceUtc,
                   a.ReportedOperational, a.ReportedReason, a.MaintenanceStartUtc, a.MaintenanceEndUtc, hb.LastSeenUtc
            FROM core.ATM a
            JOIN core.ATMVendor v ON v.VendorId = a.VendorId
            LEFT JOIN core.Heartbeat hb ON hb.AtmId = a.AtmId
            WHERE a.IsActive = 1 AND a.AtmId > @after {filter}
            ORDER BY a.AtmId
            """, c))
        {
            cmd.Parameters.AddWithValue("@n", take);
            cmd.Parameters.AddWithValue("@after", afterAtmId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var facts = new AtmFacts
                {
                    AtmId = r.GetInt32(0),
                    TerminalId = r.GetString(1),
                    Region = r.GetString(2),
                    VendorType = r.GetByte(3),
                    NowUtc = nowUtc,
                    AgentReported = r.IsDBNull(8) ? null : (Operational)r.GetByte(8),
                    AgentReportedReason = r.IsDBNull(9) ? null : r.GetString(9),
                    MaintenanceStartUtc = r.IsDBNull(10) ? null : Utc(r.GetDateTime(10)),
                    MaintenanceEndUtc = r.IsDBNull(11) ? null : Utc(r.GetDateTime(11)),
                    LastHeartbeatUtc = r.IsDBNull(12) ? null : Utc(r.GetDateTime(12)),
                };
                atms.Add((facts, new StoredStatus((Connectivity)r.GetByte(4), (Operational)r.GetByte(5), r.IsDBNull(6) ? null : r.GetString(6), Utc(r.GetDateTime(7)))));
            }
        }

        if (atms.Count == 0)
        {
            return [];
        }

        var lo = atms[0].Facts.AtmId;
        var hi = atms[^1].Facts.AtmId;
        var devices = new Dictionary<int, List<DeviceFact>>();
        await using (var cmd = new SqlCommand(
            """
            SELECT d.AtmId, d.DeviceId, d.DeviceClass, d.LogicalName, s.State, s.Alarm, s.DetailJson, s.TamperActive, s.ObservedUtc
            FROM core.ATMDevice d
            LEFT JOIN core.DeviceStatus s ON s.DeviceId = d.DeviceId
            WHERE d.IsActive = 1 AND d.AtmId BETWEEN @lo AND @hi
            """, c))
        {
            cmd.Parameters.AddWithValue("@lo", lo);
            cmd.Parameters.AddWithValue("@hi", hi);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var fact = new DeviceFact(r.GetInt32(1), r.GetByte(2), r.GetString(3), r.IsDBNull(4) ? (byte)0 : r.GetByte(4), r.IsDBNull(5) ? (byte)0 : r.GetByte(5),
                    ConditionsFromDetail(r.IsDBNull(6) ? null : r.GetString(6)), r.IsDBNull(7) ? null : r.GetBoolean(7), r.IsDBNull(8) ? null : Utc(r.GetDateTime(8)));
                Bucket(devices, r.GetInt32(0)).Add(fact);
            }
        }

        var cash = new Dictionary<int, List<CashFact>>();
        await using (var cmd = new SqlCommand(
            """
            SELECT d.AtmId, c.DeviceId, c.CashState, c.CassetteType
            FROM core.CashCassette c
            JOIN core.ATMDevice d ON d.DeviceId = c.DeviceId
            WHERE d.IsActive = 1 AND d.AtmId BETWEEN @lo AND @hi
            """, c))
        {
            cmd.Parameters.AddWithValue("@lo", lo);
            cmd.Parameters.AddWithValue("@hi", hi);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                Bucket(cash, r.GetInt32(0)).Add(new CashFact(r.GetInt32(1), r.GetByte(2), r.GetByte(3)));
            }
        }

        var alerts = new Dictionary<int, AlertFact>();
        await using (var cmd = new SqlCommand("SELECT AtmId, MAX(Severity), COUNT(*) FROM alr.Alerts WHERE State IN (1, 2) AND AtmId BETWEEN @lo AND @hi GROUP BY AtmId", c))
        {
            cmd.Parameters.AddWithValue("@lo", lo);
            cmd.Parameters.AddWithValue("@hi", hi);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                alerts[r.GetInt32(0)] = new AlertFact(r.GetByte(1), r.GetInt32(2));
            }
        }

        return [.. atms.Select(x => new AtmRow(
            x.Facts with
            {
                Devices = devices.TryGetValue(x.Facts.AtmId, out var d) ? d : [],
                Cash = cash.TryGetValue(x.Facts.AtmId, out var cc) ? cc : [],
                Alerts = alerts.TryGetValue(x.Facts.AtmId, out var al) ? al : null,
            },
            x.Stored))];
    }

    /// <summary>Writes the page's results in one call. The procedure ignores rows that did not change.</summary>
    public async Task<int> WriteAsync(IReadOnlyList<(int AtmId, AtmStateResult Result)> results, DateTime nowUtc, CancellationToken ct)
    {
        if (results.Count == 0)
        {
            return 0;
        }

        var json = JsonSerializer.Serialize(results.Select(r => new { a = r.AtmId, c = (byte)r.Result.Connectivity, o = (byte)r.Result.Operational, r = r.Result.Reason }));
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("core.usp_ApplyAtmStatusBatch", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = 120 };
        cmd.Parameters.Add(new SqlParameter("@Json", SqlDbType.NVarChar, -1) { Value = json });
        cmd.Parameters.Add(new SqlParameter("@Now", SqlDbType.DateTime2) { Value = nowUtc });
        var changed = new SqlParameter("@Changed", SqlDbType.Int) { Direction = ParameterDirection.Output };
        cmd.Parameters.Add(changed);
        await cmd.ExecuteNonQueryAsync(ct);
        return changed.Value is int n ? n : 0;
    }

    /// <summary>The cfg value Status.ProjectionEngine (1 = ingest leaves status to the engine). Used to warn about a mismatch at startup.</summary>
    public async Task<int> ReadEngineFlagAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT cfg.fn_GetInt('Status.ProjectionEngine', 0)", c);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<int> PurgeHistoryAsync(DateTime olderThanUtc, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("core.usp_PurgeAtmStatusHistory", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
        cmd.Parameters.Add(new SqlParameter("@OlderThanUtc", SqlDbType.DateTime2) { Value = olderThanUtc });
        var deleted = new SqlParameter("@Deleted", SqlDbType.Int) { Direction = ParameterDirection.Output };
        cmd.Parameters.Add(deleted);
        await cmd.ExecuteNonQueryAsync(ct);
        return deleted.Value is int n ? n : 0;
    }

    /// <summary>Health bands for the given ATMs from core.ATMHealth (Phase 12 owns the scoring).</summary>
    public async Task<IReadOnlyDictionary<int, byte>> ReadHealthAsync(IReadOnlyCollection<int> atmIds, CancellationToken ct)
    {
        var map = new Dictionary<int, byte>();
        if (atmIds.Count == 0)
        {
            return map;
        }

        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand($"SELECT AtmId, HealthState FROM core.ATMHealth WHERE AtmId IN ({string.Join(',', atmIds)})", c);   // integers only
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            map[r.GetInt32(0)] = r.GetByte(1);
        }

        return map;
    }

    internal static IReadOnlyCollection<string> ConditionsFromDetail(string? detailJson)
    {
        if (string.IsNullOrWhiteSpace(detailJson))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(detailJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("conditions", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                return [.. arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)];
            }
        }
        catch (JsonException)
        {
        }

        return [];
    }

    private static List<T> Bucket<T>(Dictionary<int, List<T>> map, int key)
    {
        if (!map.TryGetValue(key, out var l))
        {
            map[key] = l = [];
        }

        return l;
    }
}
