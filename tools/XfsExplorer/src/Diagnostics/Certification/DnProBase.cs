using Atm360.Xfs.Platform.Registry;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.Diagnostics.Certification;

public sealed record ChecklistItem(string Id, string Title, CheckOutcome Outcome, string Detail);

public sealed class DnProBaseOptions
{
    /// <summary>
    /// Registry locations that may hold the ProBase / ProTopas version. These are CANDIDATES written from general knowledge of the product,
    /// not confirmed facts: verify on a real DN machine and correct them in Settings. The checklist says "unknown" rather than guess.
    /// </summary>
    public List<(string Key, string Value)> VersionCandidates { get; } =
    [
        (@"SOFTWARE\Wincor Nixdorf\ProTopas\CurrentVersion", "Version"),
        (@"SOFTWARE\Diebold Nixdorf\ProBase\CurrentVersion", "Version"),
        (@"SOFTWARE\WOW6432Node\Wincor Nixdorf\ProTopas\CurrentVersion", "Version"),
    ];

    /// <summary>XFS classes a DN cash machine is expected to expose.</summary>
    public List<DeviceClassId> ExpectedClasses { get; } = [DeviceClassId.Cdm, DeviceClassId.Idc, DeviceClassId.Ptr, DeviceClassId.Pin, DeviceClassId.Siu];
}

/// <summary>Diebold Nixdorf ProBase validation checklist: what the machine has, before ATM360.Agent is installed.</summary>
public sealed class DnProBaseValidator(IXfsRegistryReader registry, DnProBaseOptions? options = null)
{
    private readonly DnProBaseOptions _options = options ?? new DnProBaseOptions();

    public IReadOnlyList<ChecklistItem> Validate(EnvironmentSnapshot env, IReadOnlyList<ConnectionInfo> connections, IReadOnlyList<StatusCapture> statuses)
    {
        var items = new List<ChecklistItem>();
        var services = EnvironmentDiscovery.LogicalServices(env);
        var providers = env.Registry.SelectMany(v => v.Providers).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

        var dnLooking = env.DetectedVendor?.Contains("Diebold", StringComparison.OrdinalIgnoreCase) == true;
        items.Add(new("DN-V01", "Machine looks like Diebold Nixdorf", dnLooking ? CheckOutcome.Pass : CheckOutcome.Fail,
            dnLooking ? $"Detected '{env.DetectedVendor}'." : $"Detected '{env.DetectedVendor ?? "nothing"}'. Run this checklist on a DN ProBase machine."));

        string? version = null;
        foreach (var (key, value) in _options.VersionCandidates)
        {
            foreach (var view in new[] { XfsRegistryViewKind.Native64, XfsRegistryViewKind.Wow6432 })
            {
                if (registry.Values(view, key).TryGetValue(value, out var v) && !string.IsNullOrWhiteSpace(v))
                {
                    version = $"{v} (from {key}\\{value}, {view})";
                    break;
                }
            }

            if (version is not null)
            {
                break;
            }
        }

        items.Add(new("DN-V02", "ProBase version", version is null ? CheckOutcome.Manual : CheckOutcome.Pass,
            version ?? "Not found in the candidate registry keys. Read it from the ProBase installation and enter it in Settings; the candidate keys are unconfirmed."));

        items.Add(new("DN-V03", "XFS manager present and loadable", env.XfsManagerDllPath is not null && env.XfsManagerLoadable ? CheckOutcome.Pass : CheckOutcome.Fail,
            $"DLL {env.XfsManagerDllPath ?? "not found"}, version {env.XfsManagerDllVersion ?? "unknown"}, loadable {env.XfsManagerLoadable}."));

        var bitnessOk = !(env.XfsManagerDllPath?.Contains("SysWOW64", StringComparison.OrdinalIgnoreCase) == true && env.Is64BitProcess);
        items.Add(new("DN-V04", "Explorer bitness matches the XFS manager", bitnessOk ? CheckOutcome.Pass : CheckOutcome.Fail,
            bitnessOk ? $"{(env.Is64BitProcess ? "64" : "32")}-bit process." : "The XFS manager is in SysWOW64 (32-bit) but this process is 64-bit. Run the x86 build of the Explorer."));

        items.Add(new("DN-V05", "XFS configuration found in the registry", env.Registry.Any(v => v.KeyPresent) ? CheckOutcome.Pass : CheckOutcome.Fail,
            string.Join("; ", env.Registry.Select(v => $"{v.View}: {(v.KeyPresent ? $"{v.LogicalServices.Count} logical services, {v.Providers.Count} providers" : "not present")}"))));

        var missing = _options.ExpectedClasses.Where(c => services.All(s => s.DeviceClass != c)).Select(DeviceClasses.ShortName).ToList();
        items.Add(new("DN-V06", "Expected logical services are configured", missing.Count == 0 ? CheckOutcome.Pass : CheckOutcome.Fail,
            missing.Count == 0 ? $"{services.Count} logical services: {string.Join(", ", services.Select(s => s.LogicalName))}." : $"No logical service for: {string.Join(", ", missing)}. A machine without a printer or PIN pad may be legitimate; confirm."));

        var notFound = providers.Where(p => p.DllName is not null && !p.DllFound).Select(p => p.Name).ToList();
        items.Add(new("DN-V07", "Service provider DLLs exist", notFound.Count == 0 ? CheckOutcome.Pass : CheckOutcome.Fail,
            notFound.Count == 0 ? $"{providers.Count} providers: " + string.Join(", ", providers.Select(p => $"{p.Name} {p.Version ?? "?"}")) : $"Missing: {string.Join(", ", notFound)}."));

        items.Add(new("DN-V08", "Loaded XFS-related modules", env.XfsModules.Count > 0 ? CheckOutcome.Pass : CheckOutcome.Manual,
            env.XfsModules.Count > 0 ? string.Join(", ", env.XfsModules.Select(m => $"{m.Name} {m.Version}")) : "None loaded yet. Open a service first; providers load on WFSOpen."));

        var open = connections.Where(c => c.State == ConnectionState.Connected).ToList();
        items.Add(new("DN-V09", "Open handles", open.Count > 0 ? CheckOutcome.Pass : CheckOutcome.Manual,
            open.Count > 0 ? string.Join(", ", open.Select(c => $"{c.LogicalName}=h{c.ServiceHandle}")) : "No service is open."));

        var failed = connections.Where(c => c.State == ConnectionState.Error).Select(c => $"{c.LogicalName} ({c.LastError})").ToList();
        items.Add(new("DN-V10", "Every attempted open succeeded", failed.Count == 0 && connections.Count > 0 ? CheckOutcome.Pass : connections.Count == 0 ? CheckOutcome.Manual : CheckOutcome.Fail,
            failed.Count == 0 ? $"{connections.Count} attempted." : string.Join("; ", failed)));

        var caps = Reporting.ReportBuilder.CapabilityMatrix(new Reporting.ReportInput(env, connections, statuses, [], [], string.Empty));
        items.Add(new("DN-V11", "Device capabilities established", caps.Count > 0 && caps.All(c => c.StatusRead) ? CheckOutcome.Pass : caps.Count == 0 ? CheckOutcome.Manual : CheckOutcome.Fail,
            string.Join("; ", caps.Select(c => $"{c.LogicalName}: status {(c.StatusRead ? "read" : "not read")}, parsed {(c.StatusParsed ? "yes" : "no")}"))));

        return items;
    }

    public static string Markdown(IReadOnlyList<ChecklistItem> items) =>
        "# Diebold Nixdorf ProBase validation checklist\n\n" + Reporting.Md.Table(["ID", "Check", "Outcome", "Detail"], items.Select(i => new string?[] { i.Id, i.Title, i.Outcome.ToString(), i.Detail }));
}
