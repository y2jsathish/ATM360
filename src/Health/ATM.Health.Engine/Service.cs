using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Health.Engine;

/// <summary>
/// Scores the fleet on one node at a time, using the same leadership scheme as the alert engine: a SQL Server application lock held by a dedicated,
/// non-pooled connection. If the leader dies the lock goes with its connection and another node takes over; nothing is lost because the scores are in
/// the database.
/// </summary>
public sealed class HealthScoringService(string lockConnectionString, HealthProcessor processor, IOptions<HealthScoringOptions> options, HealthStatus status, TimeProvider time, ILogger<HealthScoringService> log) : BackgroundService
{
    internal const string LockName = "ATM360.HealthScoring";
    private readonly HealthScoringOptions _o = options.Value;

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

                log.LogInformation("This node is the health scoring leader.");
                status.Update(s => s with { IsLeader = true, LastError = null });
                while (!ct.IsCancellationRequested)
                {
                    if (!await StillHoldsLockAsync(lockConn, ct))
                    {
                        log.LogWarning("Health scoring lost its leadership lock.");
                        break;
                    }

                    var t0 = time.GetTimestamp();
                    await processor.RunCycleAsync(ct);
                    var spent = time.GetElapsedTime(t0);
                    if (spent < _o.Interval)
                    {
                        await Task.Delay(_o.Interval - spent, time, ct);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Health scoring stopped and will start again.");
                status.Update(s => s with { IsLeader = false, LastError = ex.GetBaseException().Message });
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), time, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                if (lockConn is not null)
                {
                    await lockConn.DisposeAsync();   // not pooled: closing the connection ends the session and releases the lock
                }

                status.Update(s => s with { IsLeader = false });
            }
        }
    }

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
}
