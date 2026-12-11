using Atm360.ServiceManagement;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atm360.AppManagement;

public static class VynamicViewConditions
{
    public const string Down = "VynamicViewDown";
    public const string Incompatible = "VynamicViewIncompatible";
}

public sealed class VynamicViewOptions
{
    public const string SectionName = "RemoteOperations:Agent:VynamicView";

    public bool Enabled { get; set; }

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Consecutive bad samples before a condition is raised, so a restart in progress does not raise an alert.</summary>
    public int RaiseAfter { get; set; } = 2;

    /// <summary>The managed application that stands for Vynamic View on this ATM. It must be configured under Apps.</summary>
    public string Application { get; set; } = "VynamicViewComponent";
}

/// <summary>Where Vynamic View conditions go. The host writes them to the event journal, so they reach the server the same way every other condition does.</summary>
public interface IVynamicViewReporter
{
    void Raised(string condition, string detail);

    void Cleared(string condition, string detail);
}

public sealed record VynamicViewReading(bool Down, bool Incompatible, string Detail);

/// <summary>
/// Vynamic View is watched from the outside only: is its service running, does its process exist, does its loopback health URL answer, and is its file version inside the range the site
/// has tested. ATM360 calls no Vynamic View API and reads none of its data, because no vendor interface is documented in this repository. A site with a vendor-provided health API can supply
/// one through the application's <c>HealthUrl</c>.
/// </summary>
public static class VynamicViewEvaluator
{
    public static VynamicViewReading Evaluate(AppStatus? s)
    {
        if (s is null)
        {
            return new VynamicViewReading(false, false, "Vynamic View is not configured on this ATM.");
        }

        var down = !s.Healthy;
        var bad = s.Verdict is VersionVerdict.TooOld or VersionVerdict.TooNew;
        var parts = new List<string>();
        if (down)
        {
            parts.Add($"not healthy (service {s.ServiceState?.ToString() ?? "n/a"}, processes {s.Processes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"}, health {s.HealthStatus?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"})");
        }

        if (bad)
        {
            parts.Add($"version {s.Version} is {(s.Verdict == VersionVerdict.TooOld ? "older" : "newer")} than the tested range");
        }

        return new VynamicViewReading(down, bad, parts.Count == 0 ? "Healthy and within the tested version range." : string.Join("; ", parts));
    }
}

/// <summary>Turns readings into raise and clear calls, once per change. Raises after <c>raiseAfter</c> bad readings in a row, clears on the first good one.</summary>
public sealed class VynamicViewTracker(int raiseAfter, IVynamicViewReporter reporter)
{
    private readonly Dictionary<string, int> _bad = new(StringComparer.Ordinal);
    private readonly HashSet<string> _raised = new(StringComparer.Ordinal);

    public void Observe(VynamicViewReading r)
    {
        Step(VynamicViewConditions.Down, r.Down, r.Detail);
        Step(VynamicViewConditions.Incompatible, r.Incompatible, r.Detail);
    }

    private void Step(string name, bool bad, string detail)
    {
        if (bad)
        {
            var n = _bad.GetValueOrDefault(name) + 1;
            _bad[name] = n;
            if (n >= raiseAfter && _raised.Add(name))
            {
                reporter.Raised(name, detail);
            }
        }
        else
        {
            _bad[name] = 0;
            if (_raised.Remove(name))
            {
                reporter.Cleared(name, detail);
            }
        }
    }
}

public sealed class VynamicViewWatcher(AppManager apps, VynamicViewOptions options, IVynamicViewReporter reporter, ILogger<VynamicViewWatcher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tracker = new VynamicViewTracker(options.RaiseAfter, reporter);
        using var timer = new PeriodicTimer(options.Interval);
        do
        {
            try
            {
                tracker.Observe(VynamicViewEvaluator.Evaluate(await apps.StatusAsync(options.Application, stoppingToken)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Vynamic View check failed; it will run again.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
