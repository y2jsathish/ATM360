using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Live;

/// <summary>Writes this node's connections to core.DashboardSession on a timer. Never fails the node: a database problem is logged and retried on the next tick.</summary>
public sealed class PresenceReporter(string connectionString, ConnectionRegistry registry, IOptions<LiveOptions> options, TimeProvider time, ILogger<PresenceReporter> log) : BackgroundService
{
    private readonly LiveOptions _o = options.Value;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ReportOnceAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Could not report dashboard presence; will retry.");
            }

            try
            {
                await Task.Delay(_o.Presence.FlushInterval, time, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await ReportAsync([], stop.Token);   // a node that stops cleanly removes its own rows at once
        }
        catch (Exception)
        {
            // stale rows are removed by the next reporter anyway
        }
    }

    internal Task ReportOnceAsync(CancellationToken ct) => ReportAsync(registry.Snapshot(), ct);

    private async Task ReportAsync(IReadOnlyList<LiveConnection> connections, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(connections.Select(c => new { i = c.ConnectionId, u = c.User, c = c.ConnectedUtc, g = c.Groups.Count }));
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("core.usp_ReportLiveSessions", conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add(new SqlParameter("@NodeName", SqlDbType.NVarChar, 64) { Value = _o.NodeName });
        cmd.Parameters.Add(new SqlParameter("@Json", SqlDbType.NVarChar, -1) { Value = json });
        cmd.Parameters.Add(new SqlParameter("@StaleAfterSeconds", SqlDbType.Int) { Value = (int)_o.Presence.StaleAfter.TotalSeconds });
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
