namespace Atm360.RemoteOperations;

/// <summary>Operator-facing risk class (Low, Medium, High, Critical). Derived from the stored <see cref="RiskLevel"/>; it never replaces it, so database constraints and approval floors are unchanged.</summary>
public enum RiskClass : byte
{
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4,
}

public static class RiskClassifier
{
    /// <summary>Level 1 types that move data off the ATM, so they are Medium rather than Low.</summary>
    public static readonly IReadOnlySet<string> DataEgressTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "logs.collect", "evidence.collect", "file.pull", "ej.collect", "ej.discover.download",
    };

    /// <summary>Level 3 types that are High, not Critical: they need two approvers but do not interrupt customer service by themselves.</summary>
    public static readonly IReadOnlySet<string> HighAtLevel3 = new HashSet<string>(StringComparer.Ordinal)
    {
        ProhibitionGuard.DeviceResetType,
    };

    public static RiskClass For(CommandDefinition d) => For(d.Type, d.Level);

    public static RiskClass For(string type, RiskLevel level) => level switch
    {
        RiskLevel.Level1 => DataEgressTypes.Contains(type) ? RiskClass.Medium : RiskClass.Low,
        RiskLevel.Level2 => RiskClass.High,
        _ => HighAtLevel3.Contains(type) ? RiskClass.High : RiskClass.Critical,
    };
}
