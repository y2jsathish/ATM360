namespace Atm360.Alerting;

/// <summary>Values of ref.SeverityLevel, ref.AlertState and ref.AlertAction (Phase 3). Kept here so the decision code reads without magic numbers.</summary>
public static class Sev
{
    public const byte Info = 1;
    public const byte Warning = 2;
    public const byte Minor = 3;
    public const byte Major = 4;
    public const byte Critical = 5;

    public static string Name(byte v) => v switch { 1 => "Info", 2 => "Warning", 3 => "Minor", 4 => "Major", 5 => "Critical", _ => "Unknown" };
}

public static class AlertStates
{
    public const byte Open = 1;
    public const byte Acknowledged = 2;
    public const byte Suppressed = 3;
    public const byte Resolved = 4;
    public const byte Closed = 5;

    public static string Name(byte v) => v switch { 1 => "Open", 2 => "Acknowledged", 3 => "Suppressed", 4 => "Resolved", 5 => "Closed", _ => "Unknown" };

    public static bool IsActive(byte state) => state is Open or Acknowledged or Suppressed;
}

public static class AlertActions
{
    public const byte Raised = 1;
    public const byte OccurrenceAdded = 2;
    public const byte Escalated = 3;
    public const byte Suppressed = 5;
    public const byte Unsuppressed = 6;
    public const byte AutoResolved = 9;
    public const byte Reopened = 10;
}

public enum RuleScope
{
    Device,
    Atm,
}

/// <summary>Rule type for the engine's own heartbeat-silence trigger (there is no event to match: the silence is the signal).</summary>
public static class SpecialEvents
{
    public const string SilentAtm = "$SilentAtm";
}

/// <summary>A row of alr.AlertRules.</summary>
public sealed record RuleDef
{
    public required int RuleId { get; init; }

    public required string Name { get; init; }

    public bool Enabled { get; init; } = true;

    public required string EventType { get; init; }

    public string? Condition { get; init; }

    public byte? DeviceClass { get; init; }

    public byte? VendorType { get; init; }

    public byte MinEventSeverity { get; init; } = Sev.Info;

    public required string AlertType { get; init; }

    public required string Title { get; init; }

    public byte? BaseSeverity { get; init; }

    public bool CriticalityUplift { get; init; } = true;

    public RuleScope Scope { get; init; } = RuleScope.Device;

    public string? ClearEventType { get; init; }

    public int ResolveHoldSeconds { get; init; } = 60;

    public int? QuietResolveMinutes { get; init; }

    public bool SuppressesChildren { get; init; }

    public int FlapWindowMinutes { get; init; } = 30;

    public int FlapThreshold { get; init; } = 3;

    public bool NotifyOnRaise { get; init; } = true;
}

/// <summary>What the engine needs to know about an event. Built from evt.HardwareEvents, so it carries no free text beyond the allow-listed attributes.</summary>
public sealed record EventFacts
{
    public required Guid EventId { get; init; }

    public required int AtmId { get; init; }

    public int? DeviceId { get; init; }

    public byte? DeviceClass { get; init; }

    public byte VendorType { get; init; }

    public required string EventType { get; init; }

    public string? Condition { get; init; }

    public string? Detail { get; init; }

    public byte Severity { get; init; } = Sev.Info;

    public required DateTime OccurredUtc { get; init; }

    public DateTime ReceivedUtc { get; init; }

    public bool Replayed { get; init; }
}

public sealed record AtmFacts(int AtmId, string TerminalId, string Region, byte Criticality, DateTime? MaintenanceStartUtc, DateTime? MaintenanceEndUtc)
{
    public bool InMaintenance(DateTime atUtc) => MaintenanceStartUtc is { } s && MaintenanceEndUtc is { } e && atUtc >= s && atUtc < e;
}

/// <summary>The active (Open, Acknowledged or Suppressed) alert with the same key, if any.</summary>
public sealed record ActiveAlert(long AlertId, byte State, byte Severity, DateTime LastSeenUtc, DateTime? ClearReportedUtc, string? SuppressReason);

/// <summary>The latest Resolved alert with the same key, used to detect flapping.</summary>
public sealed record RecentResolved(long AlertId, DateTime ResolvedUtc, int ReopenCount, DateTime? FlapWindowStartUtc);

public sealed record ChannelDef(int ChannelId, string Name, string Type, string Target, string? SecretName, byte MinSeverity, string? Region, bool NotifyOnRaise, bool NotifyOnResolve, bool Enabled);

public sealed record EscalationStep(int StepId, byte MinSeverity, byte Level, int AfterMinutes, int ChannelId);

public static class NotificationKinds
{
    public const string Raised = "Raised";
    public const string Escalated = "Escalated";
    public const string Released = "Released";
    public const string Resolved = "Resolved";
}
