namespace Atm360.Alerting;

public enum RaiseOutcome
{
    /// <summary>A new alert.</summary>
    New,

    /// <summary>The alert is already active; count another occurrence.</summary>
    AddOccurrence,

    /// <summary>A recent Resolved alert with the same key comes back to Open (flap handling).</summary>
    Reopen,
}

/// <summary>What to do with a matching event. Suppress starts (or returns) the alert Suppressed with SuppressReason; Notify is false for suppressed, flapping and stale alerts; Note goes to alr.AlertHistory.Notes.</summary>
public sealed record RaiseDecision(RaiseOutcome Outcome, byte Severity, bool Suppress, string? SuppressReason, long? ParentAlertId, bool Notify, string Note, int ReopenCount, DateTime? FlapWindowStartUtc);

public sealed class DeciderOptions
{
    /// <summary>An event older than this when the engine sees it is recorded but not announced: the condition may long since have cleared (agent replay after an outage).</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(15);
}

public static class AlertDecider
{
    /// <summary>
    /// What a matching event does. <paramref name="parentAlertId"/> is an active alert on the same ATM whose rule suppresses children, or null.
    /// Pure: the same inputs always give the same answer, so every policy below is tested without a database.
    /// </summary>
    public static RaiseDecision OnRaise(RuleDef rule, EventFacts ev, AtmFacts atm, ActiveAlert? active, RecentResolved? recent, long? parentAlertId, DateTime nowUtc, DeciderOptions? options = null)
    {
        options ??= new DeciderOptions();
        var severity = SeverityMatrix.Effective(rule, ev.Severity, atm.Criticality);
        var stale = nowUtc - ev.OccurredUtc > options.StaleAfter;
        var detail = Trim(ev.Detail, 300);

        if (active is not null)
        {
            // Severity only ever rises while an alert is active; it falls when the alert is resolved and raised again.
            return new RaiseDecision(RaiseOutcome.AddOccurrence, Math.Max(active.Severity, severity), false, null, null, false, detail, 0, null);
        }

        var suppress = false;
        string? reason = null;
        long? parent = null;
        if (atm.InMaintenance(ev.OccurredUtc))
        {
            suppress = true;
            reason = "Maintenance";
        }
        else if (parentAlertId is { } p && !rule.SuppressesChildren)
        {
            suppress = true;
            reason = "Parent";
            parent = p;
        }

        var notify = rule.NotifyOnRaise && !suppress && !stale;
        var note = suppress ? $"Suppressed ({reason}). {detail}".Trim() : stale ? $"Recorded late; not announced. {detail}".Trim() : detail;

        if (recent is not null && rule.FlapWindowMinutes > 0 && ev.OccurredUtc - recent.ResolvedUtc <= TimeSpan.FromMinutes(rule.FlapWindowMinutes))
        {
            var windowStart = recent.FlapWindowStartUtc is { } w && recent.ResolvedUtc - w <= TimeSpan.FromMinutes(rule.FlapWindowMinutes) ? w : recent.ResolvedUtc;
            var reopens = (recent.FlapWindowStartUtc is null || windowStart != recent.FlapWindowStartUtc ? 0 : recent.ReopenCount) + 1;
            var flapping = reopens >= rule.FlapThreshold;
            if (flapping && notify)
            {
                note = $"Flapping: reopened {reopens} times in {rule.FlapWindowMinutes} min; notifications held. {detail}".Trim();
            }

            return new RaiseDecision(RaiseOutcome.Reopen, severity, suppress, reason, parent, notify && !flapping, note, reopens, windowStart);
        }

        return new RaiseDecision(RaiseOutcome.New, severity, suppress, reason, parent, notify, note, 0, null);
    }

    /// <summary>Records that the problem was reported gone. The alert resolves later (<see cref="ResolveDue"/>) if it does not come back first.</summary>
    public static bool ShouldRecordClear(ActiveAlert? active, EventFacts ev) =>
        active is not null && ev.OccurredUtc >= active.LastSeenUtc && (active.ClearReportedUtc is null || ev.OccurredUtc > active.ClearReportedUtc);

    /// <summary>The reason to auto-resolve an active alert now, or null.</summary>
    public static string? ResolveDue(RuleDef rule, ActiveAlert alert, DateTime nowUtc)
    {
        if (alert.ClearReportedUtc is { } c && nowUtc - c >= TimeSpan.FromSeconds(rule.ResolveHoldSeconds))
        {
            return $"Cleared by the device ({rule.ResolveHoldSeconds}s without recurrence).";
        }

        if (rule.QuietResolveMinutes is { } q && nowUtc - alert.LastSeenUtc >= TimeSpan.FromMinutes(q))
        {
            return $"No recurrence for {q} minutes.";
        }

        return null;
    }

    private static string Trim(string? s, int max) => s is null ? string.Empty : s.Length <= max ? s : s[..max];
}

public static class EscalationPlanner
{
    /// <summary>The steps that apply to an alert of this severity at this level, or empty when the ladder ends.</summary>
    public static IReadOnlyList<EscalationStep> StepsFor(IEnumerable<EscalationStep> all, byte severity, byte level) =>
        [.. all.Where(s => s.Level == level && severity >= s.MinSeverity)];

    /// <summary>When level <paramref name="nextLevel"/> is due, measured from <paramref name="fromUtc"/> (the raise, or the previous level). Null when there is no such level.</summary>
    public static DateTime? DueAt(IEnumerable<EscalationStep> all, byte severity, byte nextLevel, DateTime fromUtc)
    {
        var steps = StepsFor(all, severity, nextLevel);
        return steps.Count == 0 ? null : fromUtc.AddMinutes(steps.Min(s => s.AfterMinutes));
    }
}

public static class NotificationRouter
{
    /// <summary>Channels that should hear about a raise, release or resolve.</summary>
    public static IReadOnlyList<ChannelDef> ForState(IEnumerable<ChannelDef> channels, string kind, byte severity, string region) =>
        [.. channels.Where(c => c.Enabled
            && severity >= c.MinSeverity
            && (c.Region is null || string.Equals(c.Region, region, StringComparison.OrdinalIgnoreCase))
            && (kind == NotificationKinds.Resolved ? c.NotifyOnResolve : c.NotifyOnRaise))];

    /// <summary>Channels named by the escalation steps for this level. A channel's own severity and region filters still apply.</summary>
    public static IReadOnlyList<ChannelDef> ForEscalation(IEnumerable<ChannelDef> channels, IEnumerable<EscalationStep> steps, byte severity, string region)
    {
        var ids = steps.Select(s => s.ChannelId).ToHashSet();
        return [.. channels.Where(c => ids.Contains(c.ChannelId) && c.Enabled && (c.Region is null || string.Equals(c.Region, region, StringComparison.OrdinalIgnoreCase)))];
    }

    /// <summary>Unique per alert, kind, level, channel and second: a transition that is replayed produces the same key and is stored once.</summary>
    public static string DedupKey(long alertId, string kind, byte level, int channelId, DateTime atUtc) => $"{alertId}:{kind}:{level}:{channelId}:{atUtc:yyyyMMddHHmmss}";
}

public sealed record RetryPolicy(int MaxAttempts = 8, TimeSpan Initial = default, TimeSpan Max = default)
{
    public TimeSpan InitialDelay => Initial == default ? TimeSpan.FromSeconds(30) : Initial;

    public TimeSpan MaxDelay => Max == default ? TimeSpan.FromMinutes(30) : Max;

    /// <summary>Doubling delay with full jitter, so a recovering mail server is not hit by every queued message at once.</summary>
    public TimeSpan Delay(int attempts, double random01)
    {
        var ceiling = Math.Min(MaxDelay.TotalSeconds, InitialDelay.TotalSeconds * Math.Pow(2, Math.Clamp(attempts - 1, 0, 20)));
        return TimeSpan.FromSeconds(Math.Max(1, ceiling * (0.5 + 0.5 * Math.Clamp(random01, 0, 1))));
    }

    public bool GiveUp(int attempts, bool permanent) => permanent || attempts >= MaxAttempts;

    /// <summary>4xx answers other than timeout, conflict and throttling are the receiver's final word: retrying cannot help.</summary>
    public static bool IsPermanent(int httpStatus) => httpStatus is >= 400 and < 500 && httpStatus is not (408 or 409 or 425 or 429);
}
