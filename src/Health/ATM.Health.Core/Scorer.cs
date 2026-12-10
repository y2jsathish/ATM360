using System.Globalization;

namespace Atm360.Health;

/// <summary>
/// ATM health, 0 to 100, from six categories. Pure: the same input always gives the same answer.
/// <list type="bullet">
/// <item>Alert categories (device, cash, security, plus any alert mapped to another category): 100 minus a penalty per distinct alert type, by severity.</item>
/// <item>Network: heartbeat age (fresh 100, late 60, silent 0) minus a clock-offset penalty.</item>
/// <item>Service: the agent's outbox backlog and a recent restart. Left out when the agent does not report them, or when the ATM is silent (stale).</item>
/// <item>OS: 100, or the unsupported-OS score. Left out when the OS is unknown.</item>
/// </list>
/// A category with no evidence is left out, never scored as 100: cash without a dispenser, security without a sensors unit, and every alert-derived
/// category while the ATM is silent and has nothing active. The overall score is the weighted mean of what is left, then capped: silent ATM, and Major or
/// Critical alerts each impose a ceiling, so a weighted average cannot hide one serious problem.
/// </summary>
public sealed class HealthScorer(HealthOptions? options = null)
{
    private readonly HealthOptions _o = options ?? new HealthOptions();

    public HealthResult Score(AtmHealthInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var reasons = new List<string>();
        var hb = input.Heartbeat;
        var silent = hb is not null && input.NowUtc - hb.LastSeenUtc >= _o.SilentAfter;

        // distinct alert types per category, worst severity of each
        var byCategory = input.Alerts
            .GroupBy(a => a.AlertType, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Type: g.Key, Severity: g.Max(a => a.Severity)))
            .GroupBy(a => _o.CategoryByAlertType.GetValueOrDefault(a.Type, HealthCategory.Device))
            .ToDictionary(g => g.Key, g => g.ToList());

        var scores = new Dictionary<HealthCategory, int?>();
        foreach (var c in Enum.GetValues<HealthCategory>())
        {
            scores[c] = null;
        }

        int? FromAlerts(HealthCategory c, bool supported)
        {
            if (!byCategory.TryGetValue(c, out var list))
            {
                return supported && !silent && hb is not null ? 100 : null;   // no alerts is only evidence of health while we can hear the ATM
            }

            var penalty = 0;
            foreach (var (type, sev) in list.OrderByDescending(x => x.Severity))
            {
                var p = _o.Penalty.GetValueOrDefault(sev);
                penalty += p;
                reasons.Add($"{type} (severity {sev}) lowers {c} by {p}.");
            }

            return Math.Max(0, 100 - penalty);
        }

        scores[HealthCategory.Device] = FromAlerts(HealthCategory.Device, supported: true);
        scores[HealthCategory.Cash] = FromAlerts(HealthCategory.Cash, input.HasCashDevice);
        scores[HealthCategory.Security] = FromAlerts(HealthCategory.Security, input.HasSecurityDevice);

        // network
        if (hb is not null)
        {
            var age = input.NowUtc - hb.LastSeenUtc;
            var net = silent ? 0 : age >= _o.HeartbeatLateAfter ? _o.LateNetworkScore : 100;
            if (silent)
            {
                reasons.Add($"No heartbeat for {Minutes(age)}: the ATM is silent.");
            }
            else if (net < 100)
            {
                reasons.Add($"Heartbeat is late ({Minutes(age)}).");
            }

            if (hb.ClockOffsetMs is { } off)
            {
                var p = _o.ClockOffsetPenalty.Where(kv => Math.Abs((long)off) >= kv.Key).Select(kv => kv.Value).DefaultIfEmpty(0).Max();
                if (p > 0)
                {
                    net -= p;
                    reasons.Add($"Clock is {Math.Abs(off) / 1000} s off: lowers Network by {p}.");
                }
            }

            if (byCategory.TryGetValue(HealthCategory.Network, out var nl))
            {
                net -= nl.Sum(x => _o.Penalty.GetValueOrDefault(x.Severity));
                reasons.AddRange(nl.Select(x => $"{x.Type} (severity {x.Severity}) lowers Network."));
            }

            scores[HealthCategory.Network] = Math.Clamp(net, 0, 100);
        }
        else if (byCategory.TryGetValue(HealthCategory.Network, out var only))
        {
            scores[HealthCategory.Network] = Math.Max(0, 100 - only.Sum(x => _o.Penalty.GetValueOrDefault(x.Severity)));
        }

        // service (agent)
        var service = FromAlertsOnly(HealthCategory.Service);
        if (hb is not null && !silent && (hb.BufferedEvents is not null || hb.UptimeSeconds is not null))
        {
            service ??= 100;
            if (hb.BufferedEvents is { } n)
            {
                var p = _o.BacklogPenalty.Where(kv => n >= kv.Key).Select(kv => kv.Value).DefaultIfEmpty(0).Max();
                if (p > 0)
                {
                    service -= p;
                    reasons.Add($"{n} events are waiting in the agent: lowers Service by {p}.");
                }
            }

            if (hb.UptimeSeconds is { } up && TimeSpan.FromSeconds(up) < _o.RecentRestart)
            {
                service -= _o.RecentRestartPenalty;
                reasons.Add("The agent restarted a few minutes ago.");
            }

            service = Math.Clamp(service.Value, 0, 100);
        }

        scores[HealthCategory.Service] = service;

        // operating system
        var os = FromAlertsOnly(HealthCategory.Os);
        if (!string.IsNullOrWhiteSpace(input.OperatingSystem))
        {
            var unsupported = _o.UnsupportedOperatingSystems.Any(p => input.OperatingSystem.Trim().StartsWith(p, StringComparison.OrdinalIgnoreCase));
            var osScore = unsupported ? _o.UnsupportedOsScore : 100;
            if (unsupported)
            {
                reasons.Add($"{input.OperatingSystem.Trim()} is no longer supported by its vendor.");
            }

            os = os is { } a ? Math.Min(a, osScore) : osScore;
        }

        scores[HealthCategory.Os] = os;

        int? FromAlertsOnly(HealthCategory c) =>
            byCategory.TryGetValue(c, out var l) ? Math.Max(0, 100 - l.Sum(x => _o.Penalty.GetValueOrDefault(x.Severity))) : null;

        // overall
        double wsum = 0, total = 0;
        foreach (var (c, s) in scores)
        {
            if (s is { } v && _o.Weights.GetValueOrDefault(c) is var w and > 0)
            {
                wsum += w * v;
                total += w;
            }
        }

        if (total <= 0)
        {
            return new HealthResult(null, HealthState.Unknown, scores, reasons.Count == 0 ? ["No health data yet."] : reasons);
        }

        var overall = (int)Math.Round(wsum / total, MidpointRounding.AwayFromZero);
        if (silent && overall > _o.SilentCeiling)
        {
            overall = _o.SilentCeiling;
        }

        foreach (var sev in input.Alerts.Select(a => a.Severity).Distinct())
        {
            if (_o.AlertCeiling.TryGetValue(sev, out var ceiling) && overall > ceiling)
            {
                overall = ceiling;
                reasons.Add($"A severity {sev} alert is active, so the score cannot be above {ceiling}.");
            }
        }

        return new HealthResult(overall, StateFor(overall, input.PreviousState), scores, reasons);
    }

    /// <summary>The band for a score, with hysteresis: getting worse is immediate, getting better must clear the band's lower edge by the recovery margin.</summary>
    public HealthState StateFor(int overall, HealthState? previous)
    {
        var raw = Band(overall);
        if (previous is null or HealthState.Unknown || raw >= previous)
        {
            return raw;   // first sighting, or the same or a worse band
        }

        var state = previous.Value;
        while (state > raw)
        {
            var next = (HealthState)((byte)state - 1);
            if (overall < LowerEdge(next) + _o.RecoveryMargin)
            {
                break;
            }

            state = next;
        }

        return state;
    }

    private HealthState Band(int s) => s >= _o.HealthyFrom ? HealthState.Healthy : s >= _o.DegradedFrom ? HealthState.Degraded : HealthState.Critical;

    private int LowerEdge(HealthState s) => s == HealthState.Healthy ? _o.HealthyFrom : _o.DegradedFrom;

    private static string Minutes(TimeSpan t) => t.TotalMinutes >= 1 ? t.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture) + " min" : ((int)t.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " s";
}
