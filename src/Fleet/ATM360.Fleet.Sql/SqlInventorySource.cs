using Atm360.AssetManagement;
using Atm360.Inventory;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

/// <summary>
/// Builds inventory reports from what the platform already holds: core.ATMDevice (parts) and core.HostTelemetry (host versions), through the views in db/22_Inventory.sql.
/// It reads the database only. It never contacts a terminal. NOT VERIFIED against a SQL Server instance in the build environment.
/// </summary>
public sealed class SqlInventorySource(string connectionString, TimeProvider time) : IInventorySource
{
    public async Task<(IReadOnlyList<InventoryReport> Reports, long LastSeq)> NextBatchAsync(long afterSeq, int take, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);

        // One batch of linked, live assets, in AssetId order (the sequence).
        var assets = new List<(int Id, Guid Uid)>();
        await using (var q = c.CreateCommand())
        {
            q.CommandText = $"SELECT TOP ({Math.Clamp(take, 1, 5000)}) AssetId, AssetUid FROM fleet.Asset WHERE AssetId > @after AND AtmId IS NOT NULL AND State NOT IN (9, 11) ORDER BY AssetId";
            q.Parameters.Add(new SqlParameter("@after", (int)afterSeq));
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                assets.Add((r.GetInt32(0), r.GetGuid(1)));
            }
        }

        if (assets.Count == 0)
        {
            return (Array.Empty<InventoryReport>(), afterSeq);
        }

        var lo = assets[0].Id;
        var hi = assets[^1].Id;
        var parts = new Dictionary<int, List<ReportedComponent>>();
        await using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT AssetId, ComponentClass, LogicalName, Manufacturer, Model, SerialNumber, FirmwareVersion FROM fleet.vw_ReportedComponents WHERE AssetId BETWEEN @lo AND @hi";
            q.Parameters.Add(new SqlParameter("@lo", lo));
            q.Parameters.Add(new SqlParameter("@hi", hi));
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var id = r.GetInt32(0);
                if (!parts.TryGetValue(id, out var l))
                {
                    parts[id] = l = [];
                }

                l.Add(new ReportedComponent((ComponentClass)r.GetByte(1), r.GetString(2), S(r, 3), S(r, 4), S(r, 5), S(r, 6)));
            }
        }

        var hosts = new Dictionary<int, (DateTimeOffset At, string?[] V)>();
        await using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT AssetId, CapturedUtc, OsName, BiosVendor, BiosVersion, XfsManagerVersion, AmtVersion, AgentVersion FROM fleet.vw_ReportedHostVersions WHERE AssetId BETWEEN @lo AND @hi";
            q.Parameters.Add(new SqlParameter("@lo", lo));
            q.Parameters.Add(new SqlParameter("@hi", hi));
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                hosts[r.GetInt32(0)] = (new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc)), new string?[] { S(r, 2), S(r, 3), S(r, 4), S(r, 5), S(r, 6), S(r, 7) });
            }
        }

        var now = time.GetUtcNow();
        var reports = new List<InventoryReport>(assets.Count);
        foreach (var (id, uid) in assets)
        {
            var comps = parts.GetValueOrDefault(id) ?? [];
            if (hosts.TryGetValue(id, out var h))
            {
                reports.Add(ReportBuilder.Build(uid, now, comps, h.V[0], h.V[1], h.V[2], h.V[3], h.V[4], h.V[5]));
            }
            else
            {
                reports.Add(new InventoryReport(uid, now, comps, []));
            }
        }

        return (reports, hi);
    }

    private static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
