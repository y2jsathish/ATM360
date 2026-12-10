namespace Atm360.Alerting;

public static class RuleMatcher
{
    /// <summary>True when the event raises or refreshes the rule's alert.</summary>
    public static bool Raises(RuleDef r, EventFacts e) =>
        r.Enabled
        && string.Equals(r.EventType, e.EventType, StringComparison.Ordinal)
        && ConditionMatches(r, e)
        && (r.DeviceClass is null || r.DeviceClass == e.DeviceClass)
        && (r.VendorType is null || r.VendorType == e.VendorType)
        && e.Severity >= r.MinEventSeverity;

    /// <summary>True when the event reports that the rule's problem has gone (same condition, same device).</summary>
    public static bool Clears(RuleDef r, EventFacts e) =>
        r.Enabled
        && r.ClearEventType is not null
        && string.Equals(r.ClearEventType, e.EventType, StringComparison.Ordinal)
        && ConditionMatches(r, e)
        && (r.DeviceClass is null || r.DeviceClass == e.DeviceClass)
        && (r.VendorType is null || r.VendorType == e.VendorType);

    private static bool ConditionMatches(RuleDef r, EventFacts e) =>
        r.Condition is null || string.Equals(r.Condition, e.Condition, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One active alert per rule and device (or per rule and ATM for ATM-scoped rules). The key is stored in alr.Alerts.CorrelationKey, which a unique
    /// index guards, so two engines or a repeated event can never raise the same alert twice.
    /// </summary>
    public static string DedupKey(RuleDef r, int atmId, int? deviceId) =>
        r.Scope == RuleScope.Atm ? $"A{atmId}:R{r.RuleId}" : $"A{atmId}:R{r.RuleId}:D{deviceId ?? 0}";
}

/// <summary>
/// Severity matrix: event type and condition (through the rule) x device class and vendor (through the rule's filters) x site criticality.
/// Critical sites ('Standard' 0, 'High' 1, 'Critical' 2) lift the severity by that many levels, capped at Critical.
/// </summary>
public static class SeverityMatrix
{
    public static byte Effective(RuleDef rule, byte eventSeverity, byte siteCriticality)
    {
        int s = rule.BaseSeverity ?? eventSeverity;
        if (rule.CriticalityUplift)
        {
            s += Math.Clamp((int)siteCriticality, 0, 2);
        }

        return (byte)Math.Clamp(s, Sev.Info, Sev.Critical);
    }
}
