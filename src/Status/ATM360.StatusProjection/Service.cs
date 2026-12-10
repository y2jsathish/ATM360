using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.StatusProjection;

/// <summary>Receives committed transitions. The API implements it with SignalR; the default does nothing.</summary>
public interface IStatusChangeSink
{
    Task PublishAsync(IReadOnlyList<AtmStatusChange> changes, CancellationToken ct);
}

public sealed class NullStatusChangeSink : IStatusChangeSink
{
    public Task PublishAsync(IReadOnlyList<AtmStatusChange> changes, CancellationToken ct) => Task.CompletedTask;
}

public sealed record ProjectionCycleResult(int AtmsProjected, int Changed, int Failed, TimeSpan Duration);

public interface IStatusProjectionService
{
    /// <summary>Projects every active ATM once, a page at a time.</summary>
    Task<ProjectionCycleResult> RunCycleAsync(CancellationToken ct);

    /// <summary>Calculates one ATM from the stored facts without writing. For diagnostics and tests.</summary>
    Task<AtmStateResult?> PreviewAsync(int atmId, CancellationToken ct);
}

/// <summary>Reads the health band that goes with a status transition. Scoring itself stays in the Phase 12 health service.</summary>
public interface IHealthProjectionService
{
    Task<IReadOnlyDictionary<int, byte>> GetBandsAsync(IReadOnlyCollection<int> atmIds, CancellationToken ct);
}

public sealed class SqlHealthProjectionService(StatusStore store) : IHealthProjectionService
{
    public Task<IReadOnlyDictionary<int, byte>> GetBandsAsync(IReadOnlyCollection<int> atmIds, CancellationToken ct) => store.ReadHealthAsync(atmIds, ct);
}

public sealed record StatusProjectionSnapshot
{
    public bool IsLeader { get; init; }

    public DateTime? LastCycleUtc { get; init; }

    public TimeSpan LastCycleDuration { get; init; }

    public int AtmsProjected { get; init; }

    public int LastChanged { get; init; }

    public int LastFailed { get; init; }

    public string? LastError { get; init; }
}

public sealed class StatusProjectionState
{
    private readonly object _gate = new();
    private StatusProjectionSnapshot _s = new();

    public StatusProjectionSnapshot Snapshot()
    {
        lock (_gate)
        {
            return _s;
        }
    }

    public void Update(Func<StatusProjectionSnapshot, StatusProjectionSnapshot> f)
    {
        lock (_gate)
        {
            _s = f(_s);
        }
    }
}

public sealed class StatusProjectionService(StatusStore store, IATMStateCalculator calculator, IHealthProjectionService health, IStatusChangeSink sink, IOptions<StatusProjectionOptions> options,
    StatusProjectionState state, TimeProvider time, ILogger<StatusProjectionService> log) : IStatusProjectionService
{
    private readonly StatusProjectionOptions _o = options.Value;

    public async Task<ProjectionCycleResult> RunCycleAsync(CancellationToken ct)
    {
        var t0 = time.GetTimestamp();
        var now = time.GetUtcNow().UtcDateTime;
        int projected = 0, changedTotal = 0, failed = 0;
        var after = 0;
        while (true)
        {
            var page = await store.ReadPageAsync(after, _o.PageSize, now, ct);
            if (page.Count == 0)
            {
                break;
            }

            var results = new List<(int AtmId, AtmStateResult Result)>(page.Count);
            var changes = new List<AtmStatusChange>();
            foreach (var row in page)
            {
                try
                {
                    var res = calculator.Calculate(row.Facts);
                    results.Add((row.Facts.AtmId, res));
                    projected++;
                    if (res.Connectivity != row.Stored.Connectivity || res.Operational != row.Stored.Operational)
                    {
                        changes.Add(new AtmStatusChange(row.Facts.AtmId, row.Facts.TerminalId, row.Facts.Region, row.Facts.VendorType, row.Stored, res, now, null));
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    log.LogError(ex, "Projecting ATM {AtmId} failed; its stored status is left as it was.", row.Facts.AtmId);
                }
            }

            changedTotal += await store.WriteAsync(results, now, ct);
            if (_o.Publish && changes.Count > 0)
            {
                try
                {
                    var bands = await health.GetBandsAsync([.. changes.Select(c => c.AtmId)], ct);
                    await sink.PublishAsync([.. changes.Select(c => bands.TryGetValue(c.AtmId, out var b) ? c with { HealthState = b } : c)], ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "Could not publish {Count} status changes. They are stored.", changes.Count);
                }
            }

            after = page[^1].Facts.AtmId;
            if (page.Count < _o.PageSize)
            {
                break;
            }
        }

        var spent = time.GetElapsedTime(t0);
        var result = new ProjectionCycleResult(projected, changedTotal, failed, spent);
        state.Update(s => s with { LastCycleUtc = time.GetUtcNow().UtcDateTime, LastCycleDuration = spent, AtmsProjected = projected, LastChanged = changedTotal, LastFailed = failed, LastError = null });
        return result;
    }

    public async Task<AtmStateResult?> PreviewAsync(int atmId, CancellationToken ct)
    {
        var page = await store.ReadPageAsync(atmId - 1, 1, time.GetUtcNow().UtcDateTime, ct);
        return page.Count == 1 && page[0].Facts.AtmId == atmId ? calculator.Calculate(page[0].Facts) : null;
    }
}

/// <summary>
/// Runs the projection on one node at a time (a SQL Server application lock held by a dedicated, non-pooled connection, as for the alert engine and health scoring).
/// Once an hour the leader also trims status history older than the retention.
/// </summary>
public sealed class StatusProjectionWorker(string connectionString, IStatusProjectionService service, StatusStore store, IOptions<StatusProjectionOptions> options,
    StatusProjectionState state, TimeProvider time, ILogger<StatusProjectionWorker> log) : BackgroundService
{
    internal const string LockName = "ATM360.StatusProjection";
    private DateTime _lastPurge = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var o = options.Value;
        while (!ct.IsCancellationRequested)
        {
            SqlConnection? lockConn = null;
            try
            {
                lockConn = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
                await lockConn.OpenAsync(ct);
                if (!await TryLockAsync(lockConn, ct))
                {
                    state.Update(s => s with { IsLeader = false });
                    await Task.Delay(TimeSpan.FromSeconds(15), time, ct);
                    continue;
                }

                log.LogInformation("This node is the status projection leader.");
                if (await store.ReadEngineFlagAsync(ct) != 1)
                {
                    log.LogWarning("cfg Status.ProjectionEngine is not 1, so the ingest path still refreshes status itself and can briefly disagree with this engine. Set it to 1 (see the Phase 9C deployment steps).");
                }

                state.Update(s => s with { IsLeader = true, LastError = null });
                while (!ct.IsCancellationRequested)
                {
                    if (!await StillHoldsLockAsync(lockConn, ct))
                    {
                        log.LogWarning("Status projection lost its leadership lock.");
                        break;
                    }

                    var t0 = time.GetTimestamp();
                    await service.RunCycleAsync(ct);
                    await PurgeIfDueAsync(o, ct);
                    var spent = time.GetElapsedTime(t0);
                    if (spent < o.Interval)
                    {
                        await Task.Delay(o.Interval - spent, time, ct);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Status projection stopped and will start again.");
                state.Update(s => s with { IsLeader = false, LastError = ex.GetBaseException().Message });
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
                    await lockConn.DisposeAsync();
                }

                state.Update(s => s with { IsLeader = false });
            }
        }
    }

    private async Task PurgeIfDueAsync(StatusProjectionOptions o, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (now - _lastPurge < TimeSpan.FromHours(1))
        {
            return;
        }

        _lastPurge = now;
        try
        {
            var n = await store.PurgeHistoryAsync(now - o.HistoryRetention, ct);
            if (n > 0)
            {
                log.LogInformation("Removed {Count} status history rows older than {Days} days.", n, o.HistoryRetention.TotalDays);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Could not trim status history.");
        }
    }

    private static async Task<bool> TryLockAsync(SqlConnection c, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("DECLARE @r INT; EXEC @r = sp_getapplock @Resource = @n, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;", c);
        cmd.Parameters.AddWithValue("@n", LockName);
        return (int)(await cmd.ExecuteScalarAsync(ct))! >= 0;
    }

    private static async Task<bool> StillHoldsLockAsync(SqlConnection c, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT APPLOCK_MODE('public', @n, 'Session')", c);
        cmd.Parameters.AddWithValue("@n", LockName);
        return string.Equals((string?)await cmd.ExecuteScalarAsync(ct), "Exclusive", StringComparison.Ordinal);
    }
}

public sealed class StatusProjectionHealthCheck(StatusProjectionState state, IOptions<StatusProjectionOptions> options, TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var s = state.Snapshot();
        var data = new Dictionary<string, object> { ["leader"] = s.IsLeader, ["atmsProjected"] = s.AtmsProjected, ["lastChanged"] = s.LastChanged, ["lastFailed"] = s.LastFailed, ["lastCycleMs"] = (long)s.LastCycleDuration.TotalMilliseconds };
        var limit = TimeSpan.FromSeconds(Math.Max(120, options.Value.Interval.TotalSeconds * 4));
        if (s.IsLeader && s.LastCycleUtc is { } last && time.GetUtcNow().UtcDateTime - last > limit)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Status projection has not completed a cycle since {last:u}.", data: data));
        }

        if (s.LastError is not null && !s.IsLeader && s.LastCycleUtc is null)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Status projection cannot run: {s.LastError}", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy(s.IsLeader ? "Leader." : "Standby.", data));
    }
}
