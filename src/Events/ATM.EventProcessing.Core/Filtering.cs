using System.Collections.Concurrent;
using Atm360.Monitoring;

namespace Atm360.EventProcessing;

/// <summary>
/// Ordered include/exclude rules, first match wins. One safety rule sits above the configuration: an event at or above
/// <see cref="EventProcessingOptions.ProtectedFromSeverity"/> cannot be excluded unless the site has said so explicitly. A mistyped rule must
/// not be able to hide a hardware fault or a fraud attempt; the override is counted so the mistake is visible.
/// </summary>
public sealed class EventFilter(EventProcessingOptions options, EventProcessingMetrics metrics)
{
    private readonly ConcurrentDictionary<string, long> _excludedByRule = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, long> ExcludedByRule => _excludedByRule;

    public bool Passes(AtmEvent e)
    {
        var action = options.DefaultFilterAction;
        string rule = "default";
        foreach (var r in options.FilterRules)
        {
            if (r.Matches(e))
            {
                action = r.Action;
                rule = r.Name;
                break;
            }
        }

        if (action == FilterAction.Include)
        {
            return true;
        }

        if (e.Severity >= options.ProtectedFromSeverity && !options.AllowExcludingHighSeverity)
        {
            metrics.GuardOverride();
            return true;
        }

        _excludedByRule.AddOrUpdate(rule, 1, static (_, n) => n + 1);
        metrics.FilteredOut();
        return false;
    }
}
