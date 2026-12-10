using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Alerting.Engine;

/// <summary>
/// Runs the engine on one node at a time. Every node competes for a SQL Server application lock held by a dedicated connection; the holder is the
/// leader and the rest wait. If the leader dies, its connection drops, the lock is released and another node takes over (nothing is lost: the
/// read position is in the database).
/// </summary>
public sealed class AlertEngineService(string lockConnectionString, AlertProcessor processor, IOptions<AlertingOptions> options, EngineStatus status, TimeProvider time, ILogger<AlertEngineService> log) : BackgroundService
{
    internal const string LockName = "ATM360.AlertEngine";
    private readonly AlertingOptions _o = options.Value;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            SqlConnection? lockConn = null;
            try
            {
                lockConn = new SqlConnection(LockConnectionString(lockConnectionString));
                await lockConn.OpenAsync(ct);
                if (!await TryLockAsync(lockConn, ct))
                {
                    status.Update(s => s with { IsLeader = false });
                    await Task.Delay(TimeSpan.FromSeconds(15), time, ct);
                    continue;
                }

                log.LogInformation("This node is the alert engine leader.");
                status.Update(s => s with { IsLeader = true, LastError = null });
                await RunLeaderAsync(lockConn, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "The alert engine stopped and will start again.");
                status.Update(s => s with { IsLeader = false, LastError = ex.GetBaseException().Message });
                await SafeDelay(TimeSpan.FromSeconds(10), ct);
            }
            finally
            {
                if (lockConn is not null)
                {
                    await lockConn.DisposeAsync();   // the connection is not pooled, so closing it ends the session and releases the lock
                }

                status.Update(s => s with { IsLeader = false });
            }
        }
    }

    private async Task RunLeaderAsync(SqlConnection lockConn, CancellationToken ct)
    {
        var lastSweep = DateTime.MinValue;
        await processor.RefreshCachesAsync(true, ct);
        while (!ct.IsCancellationRequested)
        {
            if (!await StillHoldsLockAsync(lockConn, ct))
            {
                log.LogWarning("The alert engine lost its leadership lock.");
                return;
            }

            var read = await processor.FeedAsync(ct);
            var now = time.GetUtcNow().UtcDateTime;
            if (now - lastSweep >= _o.SweepInterval)
            {
                lastSweep = now;
                await processor.SweepAsync(ct);
            }

            status.Update(s => s with { LastCycleUtc = now, LastError = null });
            if (read < _o.BatchSize)
            {
                await Task.Delay(_o.PollInterval, time, ct);   // caught up; a full batch means more is waiting
            }
        }
    }

    /// <summary>The leadership connection must not be pooled: a pooled connection would go back to the pool still holding the lock.</summary>
    internal static string LockConnectionString(string connectionString) => new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

    internal static async Task<bool> TryLockAsync(SqlConnection c, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("DECLARE @r INT; EXEC @r = sp_getapplock @Resource = @n, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;", c);
        cmd.Parameters.AddWithValue("@n", LockName);
        return (int)(await cmd.ExecuteScalarAsync(ct))! >= 0;
    }

    internal static async Task<bool> StillHoldsLockAsync(SqlConnection c, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT APPLOCK_MODE('public', @n, 'Session')", c);
        cmd.Parameters.AddWithValue("@n", LockName);
        return string.Equals((string?)await cmd.ExecuteScalarAsync(ct), "Exclusive", StringComparison.Ordinal);
    }

    private async Task SafeDelay(TimeSpan d, CancellationToken ct)
    {
        try
        {
            await Task.Delay(d, time, ct);
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }
}
