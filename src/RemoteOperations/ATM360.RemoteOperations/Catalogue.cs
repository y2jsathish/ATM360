namespace Atm360.RemoteOperations;

/// <summary>
/// The allow-list. A command is possible only if it is listed here, and listing it here is a code change that goes through review, not a setting.
/// Every definition is checked against <see cref="ProhibitionGuard"/> when the catalogue is built, so a prohibited capability cannot be added by mistake.
/// Which listed types are switched on for a site is a separate setting (<see cref="RemoteOperationsOptions.EnabledCommandTypes"/>), empty by default.
/// </summary>
public sealed class CommandCatalogue
{
    private readonly Dictionary<string, CommandDefinition> _byType;

    public CommandCatalogue(IEnumerable<CommandDefinition> definitions)
    {
        _byType = new Dictionary<string, CommandDefinition>(StringComparer.Ordinal);
        foreach (var d in definitions)
        {
            var g = ProhibitionGuard.Check(d.Type, null);
            var t = ProhibitionGuard.CheckText(d.Title);
            if (g.Blocked || t.Blocked)
            {
                throw new InvalidOperationException($"Command '{d.Type}' names a prohibited capability ({(g.Blocked ? g : t).Capability!.Name}) and cannot be in the catalogue.");
            }

            foreach (var p in d.Parameters)
            {
                var pg = ProhibitionGuard.CheckText(p.Name);
                if (!pg.Blocked && p.Allowed is not null)
                {
                    pg = p.Allowed.Where(v => !ProhibitionGuard.IsExemptResetClass(d.Type, p.Name, v)).Select(ProhibitionGuard.CheckText).FirstOrDefault(x => x.Blocked) ?? GuardResult.Clear;
                }

                if (pg.Blocked)
                {
                    throw new InvalidOperationException($"Command '{d.Type}' parameter '{p.Name}' names a prohibited capability ({pg.Capability!.Name}).");
                }
            }

            if (d.Timeout <= TimeSpan.Zero)
            {
                throw new InvalidOperationException($"Command '{d.Type}' needs a positive timeout.");
            }

            if (!_byType.TryAdd(d.Type, d))
            {
                throw new InvalidOperationException($"Command '{d.Type}' is listed twice.");
            }
        }
    }

    public IReadOnlyCollection<CommandDefinition> All => _byType.Values;

    public CommandDefinition? Find(string? type) => type is not null && _byType.TryGetValue(type, out var d) ? d : null;

    public static readonly IReadOnlyList<string> LogSources = ["WindowsApplication", "WindowsSystem", "Atm360", "Xfs", "Vendor", "Service", "Network"];

    /// <summary>The services an operator may name for a restart or a configuration read. A service not on this list is refused whatever its name.</summary>
    public static readonly IReadOnlyList<string> OutputFormats = ["zip", "json", "html"];

    public static readonly IReadOnlyList<string> ScStates = ["active", "inactive", "all"];

    public static readonly IReadOnlyList<string> CimClassNames = ["Win32_OperatingSystem", "Win32_ComputerSystem", "Win32_LogicalDisk", "Win32_BIOS"];

    public static readonly IReadOnlyList<string> ManagedServices = ["Atm360Agent", "Atm360Worker", "Atm360Projection", "VynamicViewAgent", "XfsManager", "MonitoringAgent"];

    public static readonly IReadOnlyList<string> ManagedApplications = ["Atm360Agent", "Atm360Component", "VynamicViewComponent", "MonitoringService"];

    /// <summary>The default catalogue for Phase 17. Handlers for the Level 1 collection commands arrive in later pull requests; until a handler exists the agent answers "not supported".</summary>
    public static CommandCatalogue Default { get; } = new(
    [
        // Level 1: read-only collection.
        new("logs.collect", "Collect logs", RiskLevel.Level1, TimeSpan.FromMinutes(10), true,
        [
            new("source", ParamKind.Choice, true, LogSources),
            new("sinceMinutes", ParamKind.Integer, false, Min: 1, Max: 10080),
            new("maxMegabytes", ParamKind.Integer, false, Min: 1, Max: 500),
        ]),
        new("file.pull", "Copy one approved file from the ATM to the server", RiskLevel.Level1, TimeSpan.FromMinutes(30), true,
        [
            new("name", ParamKind.FileName, true),
        ]),
        new("health.snapshot", "ATM health snapshot", RiskLevel.Level1, TimeSpan.FromMinutes(2), true, [new("format", ParamKind.Choice, false, OutputFormats)]),
        new("hardware.status.snapshot", "Hardware status snapshot (read only)", RiskLevel.Level1, TimeSpan.FromMinutes(2), true, [new("format", ParamKind.Choice, false, OutputFormats)]),
        new("cash.status.snapshot", "Cash status snapshot (read only)", RiskLevel.Level1, TimeSpan.FromMinutes(2), true, [new("format", ParamKind.Choice, false, OutputFormats)]),
        new("network.diagnostics", "Network diagnostics", RiskLevel.Level1, TimeSpan.FromMinutes(5), true, [new("format", ParamKind.Choice, false, OutputFormats)]),
        new("device.inventory", "Device inventory", RiskLevel.Level1, TimeSpan.FromMinutes(5), true, [new("format", ParamKind.Choice, false, OutputFormats)]),
        new("evidence.collect", "Diagnostic bundle", RiskLevel.Level1, TimeSpan.FromMinutes(20), true,
        [
            new("sinceMinutes", ParamKind.Integer, false, Min: 1, Max: 10080),
        ]),
        new("services.list", "List services", RiskLevel.Level1, TimeSpan.FromMinutes(2), true, []),
        new("services.config.collect", "Collect service configuration", RiskLevel.Level1, TimeSpan.FromMinutes(2), true,
        [
            new("service", ParamKind.Choice, true, ManagedServices),
        ]),
        new("apps.status", "Application status and version", RiskLevel.Level1, TimeSpan.FromMinutes(2), true,
        [
            new("application", ParamKind.Choice, true, ManagedApplications),
        ]),

        // Level 1: fixed operating-system diagnostics (Phase 20). No shell, no operator text in any command line.
        new("diag.hostname", "Host name", RiskLevel.Level1, TimeSpan.FromMinutes(1), true, []),
        new("diag.ipconfig", "Network configuration (ipconfig /all)", RiskLevel.Level1, TimeSpan.FromMinutes(1), true, []),
        new("diag.systeminfo", "System information (systeminfo)", RiskLevel.Level1, TimeSpan.FromMinutes(2), true, []),
        new("diag.sc.query", "Service query (sc.exe query)", RiskLevel.Level1, TimeSpan.FromMinutes(1), true, [new("state", ParamKind.Choice, false, ScStates)]),
        new("diag.wmi", "Windows management data (WMI query)", RiskLevel.Level1, TimeSpan.FromMinutes(1), true, [new("class", ParamKind.Choice, true, CimClassNames)]),
        new("diag.processes", "Process list", RiskLevel.Level1, TimeSpan.FromMinutes(1), true, []),

        // Level 3: needs two approvals. Writes one new, non-executable file into an approved folder on the ATM; never overwrites.
        // Phase 20: simulation only. The agent runs this against a simulated adapter and says so in the result; no real adapter exists until the vendor specialist approves the procedure and a lab test passes.
        new("device.reset", "Reset a device (SIMULATION ONLY, no hardware is touched)", RiskLevel.Level2, TimeSpan.FromMinutes(5), false,
        [
            new("deviceClass", ParamKind.Choice, true, ProhibitionGuard.ResetDeviceClasses),
        ]),
        // Phase 20: simulation only. The agent checks the reboot preconditions and the loop guard, then reports what it would have done. It never restarts anything.
        new("os.reboot", "Restart the ATM (SIMULATION ONLY, nothing is restarted)", RiskLevel.Level3, TimeSpan.FromMinutes(5), false, []),
        new("file.push", "Copy one approved file from the server library to the ATM", RiskLevel.Level3, TimeSpan.FromMinutes(30), false,
        [
            new("name", ParamKind.FileName, true),
            new("source", ParamKind.FileName, true),
            new("sha256", ParamKind.Sha256, true),
        ]),
        // Level 2: restart of ATM360 components and local monitoring applications.
        new("services.restart", "Restart a managed service", RiskLevel.Level2, TimeSpan.FromMinutes(5), false,
        [
            new("service", ParamKind.Choice, true, ManagedServices),
        ]),
        new("apps.restart", "Restart a managed application", RiskLevel.Level2, TimeSpan.FromMinutes(5), false,
        [
            new("application", ParamKind.Choice, true, ManagedApplications),
        ]),

        // Level 3: ATM middleware and the ATM application. Two-person approval.
        new("middleware.restart", "Restart ATM middleware", RiskLevel.Level3, TimeSpan.FromMinutes(10), false, []),
        new("atmapp.restart", "Restart ATM application", RiskLevel.Level3, TimeSpan.FromMinutes(10), false, []),
    ]);
}
