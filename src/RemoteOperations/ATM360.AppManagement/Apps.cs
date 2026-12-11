using System.Diagnostics;
using Atm360.RemoteOperations;
using Atm360.ServiceManagement;

namespace Atm360.AppManagement;

public sealed class AppEntry
{
    /// <summary>Logical managed service that hosts this application, if any. Restart goes through the service manager.</summary>
    public string? Service { get; set; }

    public string? ProcessName { get; set; }

    public string? ExecutablePath { get; set; }

    /// <summary>A loopback URL that answers 2xx when the application is healthy.</summary>
    public string? HealthUrl { get; set; }

    public string? MinVersion { get; set; }

    public string? MaxVersion { get; set; }
}

public sealed class AppManagementOptions
{
    public const string SectionName = "RemoteOperations:Agent:Apps";

    /// <summary>Logical application name (a catalogue managed application) to how it is found on this ATM.</summary>
    public Dictionary<string, AppEntry> Applications { get; set; } = [];

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        foreach (var (name, a) in Applications)
        {
            if (!CommandCatalogue.ManagedApplications.Contains(name))
            {
                e.Add($"Apps:Applications has '{name}', which is not a managed application.");
            }

            if (a.Service is not null && !CommandCatalogue.ManagedServices.Contains(a.Service))
            {
                e.Add($"Apps:Applications:{name}:Service '{a.Service}' is not a managed service.");
            }

            if (a.HealthUrl is not null && !(Uri.TryCreate(a.HealthUrl, UriKind.Absolute, out var u) && u.IsLoopback && u.Scheme is "http" or "https"))
            {
                e.Add($"Apps:Applications:{name}:HealthUrl must be an http(s) loopback address; the agent never probes another host.");
            }

            foreach (var v in new[] { a.MinVersion, a.MaxVersion })
            {
                if (v is not null && !Version.TryParse(v, out _))
                {
                    e.Add($"Apps:Applications:{name} has an invalid version '{v}'.");
                }
            }

            if (a.ProcessName is not null && ProhibitionGuard.CheckText(a.ProcessName).Blocked)
            {
                e.Add($"Apps:Applications:{name}:ProcessName names a prohibited capability.");
            }
        }

        return e;
    }
}

public interface IAppProbe
{
    int ProcessCount(string processName);

    string? FileVersion(string path);

    /// <summary>The HTTP status, or null when nothing answered.</summary>
    Task<int?> HealthAsync(string url, CancellationToken ct);
}

public sealed class LocalAppProbe : IAppProbe
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(3) }) { Timeout = TimeSpan.FromSeconds(5) };

    public int ProcessCount(string processName)
    {
        var ps = Process.GetProcessesByName(processName);
        try
        {
            return ps.Length;
        }
        finally
        {
            foreach (var p in ps)
            {
                p.Dispose();
            }
        }
    }

    public string? FileVersion(string path)
    {
        try
        {
            return File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileVersion : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<int?> HealthAsync(string url, CancellationToken ct)
    {
        try
        {
            using var r = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            return (int)r.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }
}

public enum VersionVerdict
{
    Unknown,
    Compatible,
    TooOld,
    TooNew,
}

public sealed record AppStatus(string Application, ServiceRunState? ServiceState, int? Processes, string? Version, VersionVerdict Verdict, int? HealthStatus, bool Healthy);

public sealed class AppManager(AppManagementOptions options, IAppProbe probe, ServiceManager services)
{
    public AppEntry? Find(string name) => options.Applications.GetValueOrDefault(name);

    public async Task<AppStatus?> StatusAsync(string name, CancellationToken ct)
    {
        if (Find(name) is not { } a)
        {
            return null;
        }

        ServiceRunState? svc = a.Service is null ? null : await services.StateAsync(a.Service, ct);
        int? procs = a.ProcessName is null ? null : probe.ProcessCount(a.ProcessName);
        var version = a.ExecutablePath is null ? null : probe.FileVersion(a.ExecutablePath);
        int? health = a.HealthUrl is null ? null : await probe.HealthAsync(a.HealthUrl, ct);
        var verdict = Compatibility.Check(version, a.MinVersion, a.MaxVersion);
        var up = (svc is null || svc == ServiceRunState.Running) && (procs is null || procs > 0) && (a.HealthUrl is null || health is >= 200 and < 300);
        return new AppStatus(name, svc, procs, version, verdict, health, up && (a.Service is not null || a.ProcessName is not null || a.HealthUrl is not null));
    }

    /// <summary>Service-backed applications only. A process the agent started is never killed or launched: that is a different risk and is not offered.</summary>
    public async Task<HandlerResult> RestartAsync(string name, CancellationToken ct)
    {
        if (Find(name) is not { } a)
        {
            return new HandlerResult(false, Error: $"'{name}' is not configured on this ATM.");
        }

        if (a.Service is null)
        {
            return new HandlerResult(false, Error: $"'{name}' is not hosted by a managed service, so it cannot be restarted remotely.");
        }

        var r = await services.RestartAsync(a.Service, ct);
        return r.Success ? new HandlerResult(true, r.Summary) : new HandlerResult(false, Error: r.Summary);
    }
}

public static class Compatibility
{
    public static VersionVerdict Check(string? version, string? min, string? max)
    {
        if (version is null || !Version.TryParse(Normalise(version), out var v))
        {
            return VersionVerdict.Unknown;
        }

        if (min is not null && Version.TryParse(min, out var lo) && v < lo)
        {
            return VersionVerdict.TooOld;
        }

        if (max is not null && Version.TryParse(max, out var hi) && v > hi)
        {
            return VersionVerdict.TooNew;
        }

        return VersionVerdict.Compatible;
    }

    /// <summary>File versions such as "5.2.1.0 (build)" keep only the leading dotted number.</summary>
    internal static string Normalise(string v)
    {
        var end = 0;
        while (end < v.Length && (char.IsAsciiDigit(v[end]) || v[end] == '.'))
        {
            end++;
        }

        return v[..end].TrimEnd('.');
    }
}

public sealed class AppsStatusHandler(AppManager manager) : ICommandHandler
{
    public string CommandType => "apps.status";

    public async Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct)
    {
        var name = context.Parameters.GetValueOrDefault("application", string.Empty);
        var s = await manager.StatusAsync(name, ct);
        return s is null
            ? new HandlerResult(false, Error: $"'{name}' is not configured on this ATM.")
            : new HandlerResult(true, $"{s.Application}: healthy={s.Healthy}; service={s.ServiceState?.ToString() ?? "n/a"}; processes={s.Processes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"}; version={s.Version ?? "unknown"} ({s.Verdict}); health={s.HealthStatus?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"}");
    }
}

public sealed class AppsRestartHandler(AppManager manager) : ICommandHandler
{
    public string CommandType => "apps.restart";

    public Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct) =>
        manager.RestartAsync(context.Parameters.GetValueOrDefault("application", string.Empty), ct);
}

public static class AppHandlers
{
    public static IReadOnlyList<ICommandHandler> Create(AppManager manager) => [new AppsStatusHandler(manager), new AppsRestartHandler(manager)];
}

/// <summary>
/// Server-side: which agent and component versions may run together. Pure data and a pure function, so the matrix can be reviewed and tested without an ATM.
/// </summary>
public sealed record CompatibilityRule(string Component, string MinVersion, string? MaxVersion, string? RequiresComponent = null, string? RequiresMinVersion = null);

public sealed record CompatibilityFinding(string Component, string? Version, string Problem);

public static class CompatibilityEvaluator
{
    public static IReadOnlyList<CompatibilityFinding> Evaluate(IEnumerable<CompatibilityRule> rules, IReadOnlyDictionary<string, string> installed)
    {
        var findings = new List<CompatibilityFinding>();
        foreach (var r in rules)
        {
            if (!installed.TryGetValue(r.Component, out var v))
            {
                continue;
            }

            var verdict = Compatibility.Check(v, r.MinVersion, r.MaxVersion);
            if (verdict == VersionVerdict.Unknown)
            {
                findings.Add(new(r.Component, v, "version could not be read"));
            }
            else if (verdict != VersionVerdict.Compatible)
            {
                findings.Add(new(r.Component, v, verdict == VersionVerdict.TooOld ? $"older than {r.MinVersion}" : $"newer than the tested {r.MaxVersion}"));
            }

            if (r.RequiresComponent is not null)
            {
                if (!installed.TryGetValue(r.RequiresComponent, out var dep))
                {
                    findings.Add(new(r.Component, v, $"needs {r.RequiresComponent}, which is not installed"));
                }
                else if (r.RequiresMinVersion is not null && Compatibility.Check(dep, r.RequiresMinVersion, null) != VersionVerdict.Compatible)
                {
                    findings.Add(new(r.Component, v, $"needs {r.RequiresComponent} {r.RequiresMinVersion} or later, found {dep}"));
                }
            }
        }

        return findings;
    }
}
