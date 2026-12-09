using Atm360.Devices;

namespace Atm360.Monitoring;

public sealed class DeviceHealthOptions
{
    /// <summary>Points deducted per distinct condition, by severity.</summary>
    public Dictionary<SeverityLevel, int> Penalty { get; } = new()
    {
        [SeverityLevel.Info] = 0,
        [SeverityLevel.Warning] = 5,
        [SeverityLevel.Minor] = 10,
        [SeverityLevel.Major] = 25,
        [SeverityLevel.Critical] = 40,
    };

    /// <summary>The score can never exceed this when the device is in the given state, whatever else is fine.</summary>
    public Dictionary<DeviceState, int> StateCeiling { get; } = new()
    {
        [DeviceState.HardwareError] = 30,
        [DeviceState.Offline] = 20,
        [DeviceState.PoweredOff] = 10,
        [DeviceState.NoDevice] = 0,
        [DeviceState.FraudAttempt] = 10,
        [DeviceState.PotentialFraud] = 40,
        [DeviceState.UserError] = 70,
    };
}

/// <summary>
/// Device-level health, 0 to 100. Formula: <c>score = max(0, 100 - sum of penalties of the distinct conditions)</c>, then capped by a
/// ceiling for the device state. Online and OutOfService are not penalised themselves: Online is the absence of a problem, and
/// OutOfService is a consequence of conditions that are already counted. A device with unknown state has no score (Phase 2: excluded
/// from scoring until it reports). ATM-level health (six categories) is Phase 12 and builds on these scores.
/// </summary>
public sealed class DeviceHealthCalculator(DeviceHealthOptions? options = null)
{
    private readonly DeviceHealthOptions _options = options ?? new DeviceHealthOptions();

    public HealthScore? Calculate(DeviceStatusSnapshot status, IReadOnlyList<ConditionFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(findings);
        if (status.State == DeviceState.Unknown)
        {
            return null;
        }

        var penalty = findings
            .Where(f => f.Condition is not (MonitoredCondition.Online or MonitoredCondition.OutOfService))
            .GroupBy(f => f.Condition)
            .Sum(g => _options.Penalty.GetValueOrDefault(g.Max(f => f.Severity)));

        var score = Math.Max(0, 100 - penalty);
        if (_options.StateCeiling.TryGetValue(status.State, out var ceiling))
        {
            score = Math.Min(score, ceiling);
        }

        return new HealthScore(score);
    }
}
