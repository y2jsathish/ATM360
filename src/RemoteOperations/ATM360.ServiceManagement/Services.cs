using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace Atm360.ServiceManagement;

public enum ServiceRunState
{
    Unknown,
    NotInstalled,
    Stopped,
    StartPending,
    StopPending,
    Running,
    Paused,
}

/// <summary>Configuration of one service as the service control manager holds it. Secrets never appear: the image path is cut back to the executable and the account name is shown without a password (Windows never exposes one).</summary>
public sealed record ServiceConfigInfo(string WindowsName, string? DisplayName, string? Executable, string? Account, string? StartType, IReadOnlyList<string> DependsOn, string? Description);

/// <summary>The only place that talks to the service control manager. Swappable so the logic is testable without Windows.</summary>
public interface IServiceControl
{
    Task<ServiceRunState> GetStateAsync(string windowsName, CancellationToken ct);

    Task StopAsync(string windowsName, CancellationToken ct);

    Task StartAsync(string windowsName, CancellationToken ct);

    ServiceConfigInfo? ReadConfig(string windowsName);

    /// <summary>Windows names of services that depend on this one and are not stopped. Stopping the service would stop or break them. Implementations that cannot tell return an empty list.</summary>
    Task<IReadOnlyList<string>> GetRunningDependentsAsync(string windowsName, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>Called when the agent is asked to restart itself. The implementation must report completion first and then exit non-zero so the service control manager's recovery action starts it again.</summary>
public interface ISelfRestarter
{
    bool IsAvailable { get; }

    void ScheduleRestart(TimeSpan delay);
}

public sealed class UnavailableSelfRestarter : ISelfRestarter
{
    public bool IsAvailable => false;

    public void ScheduleRestart(TimeSpan delay) => throw new InvalidOperationException("Self restart is not available in this host.");
}

public sealed class ServiceManagementOptions
{
    public const string SectionName = "RemoteOperations:Agent:Services";

    private static readonly Regex WindowsName = new("^[A-Za-z0-9_.\\- ]{1,80}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>Logical name (one of the catalogue's managed services) to the real Windows service name on this ATM. A logical name that is not mapped cannot be acted on.</summary>
    public Dictionary<string, string> ServiceMap { get; set; } = [];

    /// <summary>The logical name that is this agent itself.</summary>
    public string SelfService { get; set; } = "Atm360Agent";

    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(45);

    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>After the service reports Running it must still be Running after this long, so a service that starts and immediately dies is not reported as healed.</summary>
    public TimeSpan StableFor { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan SelfRestartDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Local-time windows ("HH:mm-HH:mm", may cross midnight) in which a restart may run, for example "02:00-04:00". Empty means no restriction, which is the behaviour before Phase 20. Outside a window the restart is refused, not delayed.</summary>
    public List<string> MaintenanceWindows { get; set; } = [];

    /// <summary>When true (default) a restart is refused while a service that depends on the target is running, and the dependents are named.</summary>
    public bool RefuseWhenDependentsRunning { get; set; } = true;

    public static bool TryParseWindow(string text, out TimeSpan start, out TimeSpan end)
    {
        start = end = default;
        var parts = text.Split('-');
        return parts.Length == 2
            && TimeSpan.TryParseExact(parts[0].Trim(), "hh\\:mm", System.Globalization.CultureInfo.InvariantCulture, out start)
            && TimeSpan.TryParseExact(parts[1].Trim(), "hh\\:mm", System.Globalization.CultureInfo.InvariantCulture, out end)
            && start != end;
    }

    /// <summary>True when no window is configured or the local time of day falls inside one.</summary>
    public bool InMaintenanceWindow(DateTimeOffset localNow)
    {
        if (MaintenanceWindows.Count == 0) { return true; }
        var t = localNow.TimeOfDay;
        foreach (var w in MaintenanceWindows)
        {
            if (!TryParseWindow(w, out var a, out var b)) { continue; }
            if (a < b ? t >= a && t < b : t >= a || t < b) { return true; }
        }

        return false;
    }

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        foreach (var (logical, real) in ServiceMap)
        {
            if (!Atm360.RemoteOperations.CommandCatalogue.ManagedServices.Contains(logical))
            {
                e.Add($"Services:ServiceMap has '{logical}', which is not a managed service.");
            }

            if (!WindowsName.IsMatch(real))
            {
                e.Add($"Services:ServiceMap:{logical} is not a valid service name.");
            }
            else if (Atm360.RemoteOperations.ProhibitionGuard.CheckText(real).Blocked)
            {
                e.Add($"Services:ServiceMap:{logical} names a prohibited capability.");
            }
        }

        foreach (var w in MaintenanceWindows)
        {
            if (!TryParseWindow(w, out _, out _))
            {
                e.Add($"Services:MaintenanceWindows entry '{w}' must look like 02:00-04:00.");
            }
        }

        if (StopTimeout <= TimeSpan.Zero || StartTimeout <= TimeSpan.Zero || PollInterval <= TimeSpan.Zero)
        {
            e.Add("Services timeouts must be positive.");
        }

        return e;
    }
}

public sealed record ServiceRestartResult(bool Success, string Summary, ServiceRunState Before, ServiceRunState After);

/// <summary>
/// Stops, starts and verifies a managed service. One restart per service at a time, so a manual restart and a self-healing restart cannot collide.
/// A restart succeeds only when the service is Running and still Running after <see cref="ServiceManagementOptions.StableFor"/>.
/// </summary>
public sealed class ServiceManager(IServiceControl control, ServiceManagementOptions options, ISelfRestarter selfRestarter, TimeProvider time)
{
    private readonly Dictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public ServiceManagementOptions Options => options;

    public string? Resolve(string logical) => options.ServiceMap.GetValueOrDefault(logical);

    public async Task<ServiceRunState> StateAsync(string logical, CancellationToken ct)
    {
        var real = Resolve(logical);
        return real is null ? ServiceRunState.Unknown : await control.GetStateAsync(real, ct);
    }

    public async Task<IReadOnlyList<(string Logical, string? Real, ServiceRunState State)>> ListAsync(CancellationToken ct)
    {
        var list = new List<(string, string?, ServiceRunState)>();
        foreach (var logical in Atm360.RemoteOperations.CommandCatalogue.ManagedServices)
        {
            var real = Resolve(logical);
            list.Add((logical, real, real is null ? ServiceRunState.Unknown : await control.GetStateAsync(real, ct)));
        }

        return list;
    }

    public ServiceConfigInfo? Config(string logical) => Resolve(logical) is { } real ? control.ReadConfig(real) : null;

    public async Task<ServiceRestartResult> RestartAsync(string logical, CancellationToken ct)
    {
        if (!Atm360.RemoteOperations.CommandCatalogue.ManagedServices.Contains(logical))
        {
            return new(false, $"'{logical}' is not a managed service.", ServiceRunState.Unknown, ServiceRunState.Unknown);
        }

        var real = Resolve(logical);
        if (real is null)
        {
            return new(false, $"'{logical}' is not mapped to a Windows service on this ATM.", ServiceRunState.Unknown, ServiceRunState.Unknown);
        }

        SemaphoreSlim gate;
        lock (_locks)
        {
            if (!_locks.TryGetValue(logical, out gate!))
            {
                _locks[logical] = gate = new SemaphoreSlim(1, 1);
            }
        }

        if (!await gate.WaitAsync(0, ct))
        {
            return new(false, $"A restart of '{logical}' is already in progress.", ServiceRunState.Unknown, ServiceRunState.Unknown);
        }

        try
        {
            var before = await control.GetStateAsync(real, ct);
            if (before == ServiceRunState.NotInstalled)
            {
                return new(false, $"'{logical}' ({real}) is not installed.", before, before);
            }

            if (!options.InMaintenanceWindow(time.GetLocalNow()))
            {
                return new(false, $"'{logical}' was not restarted: it is outside the maintenance window ({string.Join(", ", options.MaintenanceWindows)}).", before, before);
            }

            if (string.Equals(logical, options.SelfService, StringComparison.Ordinal))
            {
                if (!selfRestarter.IsAvailable)
                {
                    return new(false, "The agent cannot restart itself in this host.", before, before);
                }

                selfRestarter.ScheduleRestart(options.SelfRestartDelay);
                return new(true, $"Agent restart scheduled in {options.SelfRestartDelay.TotalSeconds:0} s. The service control manager must be set to restart this service on failure; completion of the restart is confirmed by the next heartbeat, not by this result.", before, before);
            }

            if (options.RefuseWhenDependentsRunning && !string.Equals(logical, options.SelfService, StringComparison.Ordinal))
            {
                var dependents = await control.GetRunningDependentsAsync(real, ct);
                if (dependents.Count > 0)
                {
                    return new(false, $"'{logical}' was not restarted: these services depend on it and are running: {string.Join(", ", dependents.Take(10))}. Nothing was stopped.", before, before);
                }
            }

            if (before is ServiceRunState.Running or ServiceRunState.Paused or ServiceRunState.StartPending)
            {
                await control.StopAsync(real, ct);
                if (!await WaitForAsync(real, s => s == ServiceRunState.Stopped, options.StopTimeout, ct))
                {
                    return new(false, $"'{logical}' did not stop within {options.StopTimeout.TotalSeconds:0} s. It was not started again, and no process was killed.", before, await control.GetStateAsync(real, ct));
                }
            }

            await control.StartAsync(real, ct);
            if (!await WaitForAsync(real, s => s == ServiceRunState.Running, options.StartTimeout, ct))
            {
                return new(false, $"'{logical}' did not reach Running within {options.StartTimeout.TotalSeconds:0} s.", before, await control.GetStateAsync(real, ct));
            }

            await Task.Delay(options.StableFor, time, ct);
            var after = await control.GetStateAsync(real, ct);
            return after == ServiceRunState.Running
                ? new(true, $"'{logical}' restarted: {before} to Running, stable for {options.StableFor.TotalSeconds:0} s.", before, after)
                : new(false, $"'{logical}' started but is {after} after {options.StableFor.TotalSeconds:0} s.", before, after);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException or UnauthorizedAccessException)
        {
            return new(false, $"{ex.GetType().Name}: {ex.Message}", ServiceRunState.Unknown, ServiceRunState.Unknown);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> WaitForAsync(string real, Func<ServiceRunState, bool> wanted, TimeSpan timeout, CancellationToken ct)
    {
        var until = time.GetUtcNow() + timeout;
        while (true)
        {
            if (wanted(await control.GetStateAsync(real, ct)))
            {
                return true;
            }

            if (time.GetUtcNow() >= until)
            {
                return false;
            }

            await Task.Delay(options.PollInterval, time, ct);
        }
    }
}

/// <summary>Used where there is no Windows service control manager. It reports every service as not installed and starts and stops nothing.</summary>
public sealed class UnsupportedServiceControl : IServiceControl
{
    public Task<ServiceRunState> GetStateAsync(string windowsName, CancellationToken ct) => Task.FromResult(ServiceRunState.NotInstalled);

    public Task StopAsync(string windowsName, CancellationToken ct) => Task.CompletedTask;

    public Task StartAsync(string windowsName, CancellationToken ct) => Task.CompletedTask;

    public ServiceConfigInfo? ReadConfig(string windowsName) => null;
}

/// <summary>The real service control manager. Compiled everywhere, runs only on Windows, and has not been run against a real ATM from this repository's cloud build.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsServiceControl : IServiceControl
{
    public Task<ServiceRunState> GetStateAsync(string windowsName, CancellationToken ct)
    {
        try
        {
            using var sc = new System.ServiceProcess.ServiceController(windowsName);
            return Task.FromResult(sc.Status switch
            {
                System.ServiceProcess.ServiceControllerStatus.Running => ServiceRunState.Running,
                System.ServiceProcess.ServiceControllerStatus.Stopped => ServiceRunState.Stopped,
                System.ServiceProcess.ServiceControllerStatus.StartPending or System.ServiceProcess.ServiceControllerStatus.ContinuePending => ServiceRunState.StartPending,
                System.ServiceProcess.ServiceControllerStatus.StopPending or System.ServiceProcess.ServiceControllerStatus.PausePending => ServiceRunState.StopPending,
                System.ServiceProcess.ServiceControllerStatus.Paused => ServiceRunState.Paused,
                _ => ServiceRunState.Unknown,
            });
        }
        catch (InvalidOperationException)
        {
            return Task.FromResult(ServiceRunState.NotInstalled);
        }
    }

    public Task StopAsync(string windowsName, CancellationToken ct)
    {
        using var sc = new System.ServiceProcess.ServiceController(windowsName);
        if (sc.CanStop)
        {
            sc.Stop();
        }

        return Task.CompletedTask;
    }

    public Task StartAsync(string windowsName, CancellationToken ct)
    {
        using var sc = new System.ServiceProcess.ServiceController(windowsName);
        sc.Start();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> GetRunningDependentsAsync(string windowsName, CancellationToken ct)
    {
        try
        {
            using var sc = new System.ServiceProcess.ServiceController(windowsName);
            return Task.FromResult<IReadOnlyList<string>>([.. sc.DependentServices.Where(d => d.Status != System.ServiceProcess.ServiceControllerStatus.Stopped).Select(d => d.ServiceName)]);
        }
        catch (InvalidOperationException)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }
    }

    public ServiceConfigInfo? ReadConfig(string windowsName)
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + windowsName);
        if (key is null)
        {
            return null;
        }

        var start = key.GetValue("Start") is int s ? s switch { 2 => "Automatic", 3 => "Manual", 4 => "Disabled", 0 => "Boot", 1 => "System", _ => s.ToString(System.Globalization.CultureInfo.InvariantCulture) } : null;
        var depends = key.GetValue("DependOnService") is string[] d ? d : [];
        return new ServiceConfigInfo(windowsName, key.GetValue("DisplayName") as string, ExecutableOnly(key.GetValue("ImagePath") as string), key.GetValue("ObjectName") as string, start, depends, key.GetValue("Description") as string);
    }

    /// <summary>Command lines can carry arguments with connection strings or keys. Keep only the program.</summary>
    internal static string? ExecutableOnly(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return null;
        }

        var t = imagePath.Trim();
        if (t.StartsWith('"'))
        {
            var end = t.IndexOf('"', 1);
            return end > 0 ? t[1..end] : t.Trim('"');
        }

        var space = t.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 ? t[..space] : t;
    }
}

internal static class Text
{
    public static string Render(IEnumerable<string> lines)
    {
        var sb = new StringBuilder();
        foreach (var l in lines)
        {
            sb.Append(l).Append("; ");
        }

        return sb.ToString().TrimEnd(' ', ';');
    }
}
