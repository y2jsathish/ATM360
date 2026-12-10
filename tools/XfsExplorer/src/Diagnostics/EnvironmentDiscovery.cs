using System.Runtime.InteropServices;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.Diagnostics;

/// <summary>Operating system facts, injectable so discovery is testable.</summary>
public sealed record MachineFacts(string MachineName, string OsDescription, string OsVersion, bool Is64BitOs, bool Is64BitProcess, string SystemDirectory, string? SysWow64Directory)
{
    public static MachineFacts Current() => new(
        Environment.MachineName, RuntimeInformation.OSDescription, Environment.OSVersion.VersionString,
        Environment.Is64BitOperatingSystem, Environment.Is64BitProcess, Environment.SystemDirectory,
        OperatingSystem.IsWindows() ? Path.Combine(Path.GetDirectoryName(Environment.SystemDirectory) ?? string.Empty, "SysWOW64") : null);
}

/// <summary>Detects which ATM platform the machine looks like. Evidence-based and conservative: "Unknown" beats a wrong guess.</summary>
public static class VendorDetector
{
    private static readonly (string Vendor, string[] Needles)[] Rules =
    [
        ("Diebold Nixdorf (ProBase)", ["diebold", "nixdorf", "probase", "dn_", "wincor"]),
        ("NCR (APTRA)", ["ncr", "aptra"]),
        ("Hyosung", ["hyosung", "nautilus"]),
        ("GRG", ["grg"]),
        ("OKI", ["oki"]),
    ];

    public static (string? Vendor, string? Evidence) Detect(IEnumerable<string?> hints)
    {
        var list = hints.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h!).ToList();
        foreach (var (vendor, needles) in Rules)
        {
            foreach (var hint in list)
            {
                foreach (var needle in needles)
                {
                    if (hint.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        return (vendor, $"'{hint}' contains '{needle}'");
                    }
                }
            }
        }

        return (null, null);
    }
}

public sealed class EnvironmentDiscoveryOptions
{
    /// <summary>Where the XFS manager DLL is looked for after the explicit override. Order matters. {SYS} and {WOW} expand to System32 and SysWOW64.</summary>
    public List<string> XfsDllCandidates { get; } = ["{WOW}\\msxfs.dll", "{SYS}\\msxfs.dll", "C:\\ProBase\\bin\\msxfs.dll", "msxfs.dll"];

    public string? XfsDllOverride { get; set; }

    /// <summary>Registry values that may carry a model name. Candidates only: confirm on each vendor image.</summary>
    public List<(string Key, string Value)> ModelRegistryCandidates { get; } = [];
}

public sealed class EnvironmentDiscovery(IRegistryReader registry, IFileProbe files, IModuleLister modules, MachineFacts? machine = null, TimeProvider? time = null, Func<bool>? xfsLoadable = null)
{
    private readonly MachineFacts _machine = machine ?? MachineFacts.Current();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public EnvironmentSnapshot Capture(EnvironmentDiscoveryOptions? options = null, string? xfsManagerVersion = null)
    {
        options ??= new EnvironmentDiscoveryOptions();
        var warnings = new List<string>();

        string? dllPath = null;
        if (!string.IsNullOrWhiteSpace(options.XfsDllOverride))
        {
            dllPath = files.Resolve(options.XfsDllOverride, []);
            if (dllPath is null)
            {
                warnings.Add($"Configured XFS DLL '{options.XfsDllOverride}' was not found.");
            }
        }

        foreach (var candidate in options.XfsDllCandidates)
        {
            if (dllPath is not null)
            {
                break;
            }

            var expanded = candidate.Replace("{SYS}", _machine.SystemDirectory, StringComparison.Ordinal)
                .Replace("{WOW}", _machine.SysWow64Directory ?? _machine.SystemDirectory, StringComparison.Ordinal);
            dllPath = files.Resolve(expanded, []);
        }

        var dllFacts = dllPath is null ? null : files.Describe(dllPath);
        if (dllPath is null)
        {
            warnings.Add("XFS manager DLL (msxfs.dll) was not found. Install the vendor XFS manager, or set the DLL path in Settings.");
        }

        var dirs = new List<string> { _machine.SystemDirectory };
        if (_machine.SysWow64Directory is not null)
        {
            dirs.Add(_machine.SysWow64Directory);
        }

        var registryViews = new XfsRegistryScanner(registry, files).Scan(dirs);
        if (registryViews.All(v => !v.KeyPresent))
        {
            warnings.Add("No XFS configuration key found in either registry view (HKLM\\SOFTWARE\\XFS, HKLM\\SOFTWARE\\WOW6432Node\\XFS).");
        }

        foreach (var view in registryViews)
        {
            foreach (var p in view.Providers.Where(p => !p.DllFound && p.DllName is not null))
            {
                warnings.Add($"Service provider '{p.Name}' ({view.View}) names DLL '{p.DllName}', which was not found.");
            }

            foreach (var s in view.LogicalServices.Where(s => s.DeviceClass == DeviceClassId.Unknown))
            {
                warnings.Add($"Logical service '{s.LogicalName}' has an unrecognised class '{s.ClassText}'.");
            }
        }

        var hints = registryViews.SelectMany(v => v.Providers.Select(p => p.Vendor).Concat(v.Providers.Select(p => p.DllName)).Concat(v.Providers.Select(p => p.Name))
            .Concat(v.LogicalServices.Select(s => s.ProviderName))).Append(dllFacts?.Company);
        var (vendor, _) = VendorDetector.Detect(hints);

        string? model = null;
        foreach (var (key, value) in options.ModelRegistryCandidates)
        {
            foreach (var view in new[] { RegistryViewKind.Native64, RegistryViewKind.Wow6432 })
            {
                if (registry.Values(view, key).TryGetValue(value, out var m) && !string.IsNullOrWhiteSpace(m))
                {
                    model = m;
                    break;
                }
            }

            if (model is not null)
            {
                break;
            }
        }

        var xfsModules = modules.List().Where(m =>
            m.Name.Contains("xfs", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("probase", StringComparison.OrdinalIgnoreCase)
            || registryViews.Any(v => v.Providers.Any(p => p.DllName is not null && Path.GetFileName(p.DllName).Equals(m.Name, StringComparison.OrdinalIgnoreCase)))).ToList();

        return new EnvironmentSnapshot(_time.GetUtcNow(), _machine.MachineName, _machine.OsDescription, _machine.OsVersion, _machine.Is64BitOs, _machine.Is64BitProcess,
            dllPath, dllFacts?.FileVersion, xfsLoadable?.Invoke() ?? false, xfsManagerVersion, vendor, model, registryViews, xfsModules, warnings);
    }

    /// <summary>Distinct logical services across both registry views (32-bit view wins on duplicates: the ATM software is 32-bit).</summary>
    public static IReadOnlyList<LogicalServiceInfo> LogicalServices(EnvironmentSnapshot snapshot) =>
        [.. snapshot.Registry.OrderByDescending(v => v.View == "32-bit").SelectMany(v => v.LogicalServices)
            .GroupBy(s => s.LogicalName, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .OrderBy(s => s.DeviceClass).ThenBy(s => s.LogicalName, StringComparer.OrdinalIgnoreCase)];
}
