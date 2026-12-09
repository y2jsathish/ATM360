using Atm360.Devices;

namespace Atm360.Monitoring;

public sealed class MonitoringOptions
{
    /// <summary>Devices monitored at start-up when the default inventory is used. More can be added at run time.</summary>
    public List<DeviceDescriptor> Devices { get; } = [];

    public TimeSpan DefaultPollInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Per-class override. The SIU defaults to a short interval because tamper and door changes are the most time-critical conditions.</summary>
    public Dictionary<DeviceClass, TimeSpan> PollIntervals { get; } = new()
    {
        [DeviceClass.Siu] = TimeSpan.FromSeconds(5),
        [DeviceClass.PinPad] = TimeSpan.FromSeconds(60),
    };

    /// <summary>Random spread applied to every wait (0.1 = plus or minus 10 percent) so many devices do not poll in lock-step.</summary>
    public double PollJitter { get; set; } = 0.1;

    /// <summary>A status is stale when no successful read has happened for this many poll intervals.</summary>
    public double StaleAfterIntervals { get; set; } = 3;

    public TimeSpan MinimumStaleAfter { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan StalenessSweepInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Wait after a failed read before trying again on the same session.</summary>
    public TimeSpan FailureRetryInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Consecutive failed reads that justify rebuilding the session instead of retrying it.</summary>
    public int FailuresBeforeRecovery { get; set; } = 3;

    public TimeSpan RecoveryInitialBackoff { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan RecoveryMaxBackoff { get; set; } = TimeSpan.FromSeconds(60);

    public double RecoveryBackoffMultiplier { get; set; } = 2;

    public double RecoveryJitter { get; set; } = 0.2;

    /// <summary>Consecutive failed recovery attempts after which the device is reported Unreachable (probing continues).</summary>
    public int UnreachableAfterRecoveryFailures { get; set; } = 5;

    public TimeSpan MisconfiguredRetryInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Refresh requests (from device events) arriving within this window are served by one read.</summary>
    public TimeSpan RefreshDebounce { get; set; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Device classes whose failure takes the whole ATM out of service. Default: dispensing and recycling (cash-out is the core service)
    /// and the card reader. Phase 2 qualifies the card reader as critical only when the ATM has no alternative service role; this
    /// engine does not model alternative roles, so remove CardReader here for sites that have one.
    /// </summary>
    public HashSet<DeviceClass> CriticalDeviceClasses { get; } = [DeviceClass.CashDispenser, DeviceClass.CashRecycler, DeviceClass.CardReader];

    public TimeSpan PollIntervalFor(DeviceClass deviceClass) =>
        PollIntervals.TryGetValue(deviceClass, out var i) ? i : DefaultPollInterval;

    public TimeSpan StaleAfterFor(DeviceClass deviceClass)
    {
        var scaled = TimeSpan.FromTicks((long)(PollIntervalFor(deviceClass).Ticks * StaleAfterIntervals));
        return scaled < MinimumStaleAfter ? MinimumStaleAfter : scaled;
    }
}

/// <summary>Exponential back-off with jitter. Pure: the randomness is passed in so tests are deterministic.</summary>
public sealed class BackoffPolicy(TimeSpan initial, TimeSpan max, double multiplier, double jitter)
{
    /// <summary>Delay before attempt number <paramref name="attempt"/> (1-based). <paramref name="random01"/> is a value in [0,1).</summary>
    public TimeSpan Delay(int attempt, double random01)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var exp = initial.TotalMilliseconds * Math.Pow(multiplier, attempt - 1);
        var capped = Math.Min(exp, max.TotalMilliseconds);
        var spread = capped * jitter * ((random01 * 2) - 1);
        return TimeSpan.FromMilliseconds(Math.Max(0, capped + spread));
    }

    public static BackoffPolicy From(MonitoringOptions o) =>
        new(o.RecoveryInitialBackoff, o.RecoveryMaxBackoff, o.RecoveryBackoffMultiplier, o.RecoveryJitter);
}
