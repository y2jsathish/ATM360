using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Services;

/// <summary>Configuration section "StatusDerivation". Off by default; the user site turns it on (Phase 16).</summary>
public sealed class StatusDerivationOptions
{
    public const string SectionName = "StatusDerivation";

    public bool Enabled { get; set; }

    /// <summary>How often connectivity and maintenance windows are re-evaluated for the whole fleet. Silence produces no event, so it has to be swept.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    public IReadOnlyList<string> Validate() =>
        Interval < TimeSpan.FromSeconds(1) || Interval > TimeSpan.FromMinutes(10) ? ["StatusDerivation:Interval must be between 1 second and 10 minutes."] : [];
}

public sealed record StatusSweepSnapshot(bool IsLeader, DateTime? LastCycleUtc, int LastChanged, string? LastError);

public sealed class StatusSweepState
{
    private readonly object _gate = new();
    private StatusSweepSnapshot _s = new(false, null, 0, null);

    public StatusSweepSnapshot Snapshot()
    {
        lock (_gate)
        {
            return _s;
        }
    }

    public void Update(Func<StatusSweepSnapshot, StatusSweepSnapshot> f)
    {
        lock (_gate)
        {
            _s = f(_s);
        }
    }
}

/// <summary>
/// Calls core.usp_RefreshAtmStatus on one node at a time (a SQL Server application lock held by a dedicated, non-pooled connection, the same scheme as the alert
/// engine and health scoring). The procedure writes only ATMs whose connectivity or displayed operational state changed.
/// </summary>
public sealed class StatusSweepService(string connectionString, IOptions<StatusDerivationOptions> options, StatusSweepState state, TimeProvider time, ILogger<StatusSweepService> log) : BackgroundService
{
    internal const string LockName = "ATM360.StatusDerivation";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var interval = options.Value.Interval;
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

                log.LogInformation("This node is the status derivation leader.");
                state.Update(s => s with { IsLeader = true, LastError = null });
                while (!ct.IsCancellationRequested)
                {
                    if (!await StillHoldsLockAsync(lockConn, ct))
                    {
                        log.LogWarning("Status derivation lost its leadership lock.");
                        break;
                    }

                    var t0 = time.GetTimestamp();
                    var changed = await RefreshAsync(ct);
                    state.Update(s => s with { LastCycleUtc = time.GetUtcNow().UtcDateTime, LastChanged = changed, LastError = null });
                    var spent = time.GetElapsedTime(t0);
                    if (spent < interval)
                    {
                        await Task.Delay(interval - spent, time, ct);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Status derivation stopped and will start again.");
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

    internal async Task<int> RefreshAsync(CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new SqlCommand("core.usp_RefreshAtmStatus", c) { CommandType = System.Data.CommandType.StoredProcedure, CommandTimeout = 120 };
        var changed = new SqlParameter("@Changed", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
        cmd.Parameters.Add(changed);
        await cmd.ExecuteNonQueryAsync(ct);
        return changed.Value is int n ? n : 0;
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

public sealed class StatusSweepHealthCheck(StatusSweepState state, IOptions<StatusDerivationOptions> options, TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var s = state.Snapshot();
        var data = new Dictionary<string, object> { ["leader"] = s.IsLeader, ["lastChanged"] = s.LastChanged };
        var limit = TimeSpan.FromSeconds(Math.Max(120, options.Value.Interval.TotalSeconds * 4));
        if (s.IsLeader && s.LastCycleUtc is { } last && time.GetUtcNow().UtcDateTime - last > limit)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Status derivation has not completed a cycle since {last:u}.", data: data));
        }

        if (s.LastError is not null && !s.IsLeader && s.LastCycleUtc is null)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Status derivation cannot run: {s.LastError}", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy(s.IsLeader ? "Leader." : "Standby.", data));
    }
}

public static class StatusSweepRegistration
{
    /// <summary>Registers the sweep when StatusDerivation:Enabled is true. It connects with ConnectionStrings:Worker (a login in atm360_worker). Returns whether it was enabled.</summary>
    public static bool AddAtm360StatusDerivation(this IServiceCollection services, IConfiguration configuration)
    {
        var o = configuration.GetSection(StatusDerivationOptions.SectionName).Get<StatusDerivationOptions>() ?? new StatusDerivationOptions();
        if (!o.Enabled)
        {
            return false;
        }

        var errors = o.Validate().ToList();
        var cs = configuration.GetConnectionString("Worker");
        if (string.IsNullOrWhiteSpace(cs))
        {
            errors.Add("ConnectionStrings:Worker is required when StatusDerivation:Enabled is true (a login in role atm360_worker).");
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Status derivation configuration is invalid: " + string.Join(" ", errors));
        }

        services.AddSingleton(Options.Create(o));
        services.AddSingleton<StatusSweepState>();
        services.AddSingleton<IHostedService>(sp => new StatusSweepService(cs!, sp.GetRequiredService<IOptions<StatusDerivationOptions>>(), sp.GetRequiredService<StatusSweepState>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<StatusSweepService>>()));
        services.AddSingleton<StatusSweepHealthCheck>();
        services.AddHealthChecks().AddCheck<StatusSweepHealthCheck>("status-derivation", tags: ["ready"]);
        return true;
    }
}
