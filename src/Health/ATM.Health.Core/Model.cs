namespace Atm360.Health;

/// <summary>The six health categories of core.ATMHealth.</summary>
public enum HealthCategory
{
    Device,
    Cash,
    Network,
    Service,
    Os,
    Security,
}

/// <summary>Matches ref.HealthState.</summary>
public enum HealthState : byte
{
    Unknown = 0,
    Healthy = 1,
    Degraded = 2,
    Critical = 3,
}

/// <summary>An alert that is open or acknowledged right now. Suppressed and resolved alerts are not passed in.</summary>
public sealed record ActiveAlertFact(string AlertType, byte Severity);

/// <summary>What the last heartbeat said. Buffered count, offset and uptime are null when the agent did not report them.</summary>
public sealed record HeartbeatFact(DateTime LastSeenUtc, int? BufferedEvents, int? ClockOffsetMs, long? UptimeSeconds);

/// <summary>Everything the scorer knows about one ATM.</summary>
public sealed record AtmHealthInput
{
    public required int AtmId { get; init; }

    public required DateTime NowUtc { get; init; }

    public HeartbeatFact? Heartbeat { get; init; }

    public string? OperatingSystem { get; init; }

    /// <summary>The ATM has a cash dispenser or recycler registered. Without one, cash is not supported and is left out of the score.</summary>
    public bool HasCashDevice { get; init; }

    /// <summary>The ATM has a sensors and indicators unit registered. Without one, security is left out unless an alert says otherwise.</summary>
    public bool HasSecurityDevice { get; init; }

    public IReadOnlyList<ActiveAlertFact> Alerts { get; init; } = [];

    /// <summary>The state stored from the previous cycle, used so a score hovering at a band edge does not flap.</summary>
    public HealthState? PreviousState { get; init; }
}

/// <summary>The result. A null score means the category was left out (no data, or not supported), never zero.</summary>
public sealed record HealthResult(int? Overall, HealthState State, IReadOnlyDictionary<HealthCategory, int?> Scores, IReadOnlyList<string> Reasons)
{
    public int? Score(HealthCategory c) => Scores.TryGetValue(c, out var v) ? v : null;
}
