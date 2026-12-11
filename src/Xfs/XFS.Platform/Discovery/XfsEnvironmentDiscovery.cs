using Atm360.Xfs.Platform.Configuration;
using Atm360.Xfs.Platform.Profiles;

namespace Atm360.Xfs.Platform.Discovery;

/// <summary>Facts about a file, as far as the platform needs them.</summary>
public sealed record XfsFileFacts(string Path, string? FileVersion, string? Company);

/// <summary>File system access, injectable so discovery is testable without a Windows machine.</summary>
public interface IXfsFileProbe
{
    /// <summary>Full path of a file given as a bare name or a path; bare names are searched in <paramref name="extraDirectories"/> and PATH. Null if absent.</summary>
    string? Resolve(string nameOrPath, IReadOnlyList<string> extraDirectories);

    XfsFileFacts? Describe(string path);
}

/// <summary>Supplies vendor evidence from outside the DLL search, for example provider and DLL names from the XFS registry.</summary>
public interface IXfsVendorHintSource
{
    IEnumerable<string?> Hints();
}

/// <summary>The Windows folders that normally hold msxfs.dll.</summary>
public sealed record XfsMachineDirectories(string System, string? SysWow64)
{
    public static XfsMachineDirectories Current() => new(
        Environment.SystemDirectory,
        OperatingSystem.IsWindows() ? Path.Combine(Path.GetDirectoryName(Environment.SystemDirectory) ?? string.Empty, "SysWOW64") : null);
}

/// <summary>One location tried during the DLL search, kept for the report.</summary>
public sealed record XfsDllSearchStep(string Source, string Candidate, string? Found);

/// <summary>What discovery found. The Agent and the Explorer both read this; neither re-implements the search.</summary>
public sealed record XfsEnvironment(
    DateTimeOffset DiscoveredAt,
    string? DllPath,
    string? DllFileVersion,
    string? DllCompany,
    IReadOnlyList<XfsDllSearchStep> Searched,
    IXfsVendorProfile Profile,
    string ProfileEvidence,
    IReadOnlyList<string> Warnings);

/// <summary>Finds the XFS manager and decides which vendor profile applies (Rule 4).</summary>
public interface IXfsEnvironmentDiscovery
{
    /// <summary>Cached for <see cref="XfsPlatformOptions.DiscoveryCacheSeconds"/>; <paramref name="refresh"/> forces a new search.</summary>
    XfsEnvironment Discover(bool refresh = false);
}

/// <summary>
/// DLL search order (one order for every consumer): Xfs:DllPath, ATM360_XFS_DLL, SysWOW64, System32, Xfs:CustomVendorPaths,
/// Xfs:AdditionalDllPaths, then the bare name on PATH. In <see cref="XfsDiscoveryMode.Configured"/> only Xfs:DllPath is tried.
/// </summary>
public sealed class XfsEnvironmentDiscovery : IXfsEnvironmentDiscovery
{
    public const string DllEnvironmentVariable = "ATM360_XFS_DLL";
    public const string DllFileName = "msxfs.dll";

    private readonly XfsPlatformOptions _options;
    private readonly IXfsFileProbe _files;
    private readonly XfsMachineDirectories _dirs;
    private readonly IXfsVendorProfileResolver _resolver;
    private readonly IReadOnlyList<IXfsVendorHintSource> _hintSources;
    private readonly TimeProvider _time;
    private readonly Func<string, string?> _env;
    private readonly object _gate = new();
    private XfsEnvironment? _cached;

    public XfsEnvironmentDiscovery(
        XfsPlatformOptions options,
        IXfsFileProbe files,
        XfsMachineDirectories? dirs = null,
        IXfsVendorProfileResolver? resolver = null,
        IEnumerable<IXfsVendorHintSource>? hintSources = null,
        TimeProvider? time = null,
        Func<string, string?>? environmentVariable = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _dirs = dirs ?? XfsMachineDirectories.Current();
        _resolver = resolver ?? new XfsVendorProfileResolver();
        _hintSources = hintSources?.ToList() ?? [];
        _time = time ?? TimeProvider.System;
        _env = environmentVariable ?? Environment.GetEnvironmentVariable;
    }

    public XfsEnvironment Discover(bool refresh = false)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (!refresh && _cached is not null && now - _cached.DiscoveredAt < TimeSpan.FromSeconds(_options.DiscoveryCacheSeconds))
            {
                return _cached;
            }

            return _cached = Run(now);
        }
    }

    private XfsEnvironment Run(DateTimeOffset now)
    {
        var warnings = new List<string>();
        var steps = new List<XfsDllSearchStep>();
        string? dll = null;

        foreach (var (source, candidate) in Candidates())
        {
            var found = _files.Resolve(candidate, []);
            steps.Add(new XfsDllSearchStep(source, candidate, found));
            if (found is not null)
            {
                dll = found;
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(_options.DllPath) && dll is null)
        {
            warnings.Add($"Configured XFS DLL '{_options.DllPath}' was not found.");
        }

        var facts = dll is null ? null : _files.Describe(dll);
        if (dll is null)
        {
            warnings.Add("XFS manager DLL (msxfs.dll) was not found. Install the vendor XFS manager or set Xfs:DllPath.");
        }

        var hints = new List<string?> { facts?.Company, dll };
        hints.AddRange(_options.CustomVendorPaths.Where(kv => dll is not null && kv.Value.Any(p => dll.StartsWith(Path.GetDirectoryName(p) ?? p, StringComparison.OrdinalIgnoreCase))).Select(kv => kv.Key));
        foreach (var source in _hintSources)
        {
            hints.AddRange(source.Hints());
        }

        var resolution = _resolver.Resolve(hints, _options.VendorOverride);
        if (resolution.Ambiguous)
        {
            warnings.Add($"Vendor evidence is ambiguous, using Generic XFS: {resolution.Evidence}");
        }

        return new XfsEnvironment(now, dll, facts?.FileVersion, facts?.Company, steps, resolution.Profile, resolution.Evidence, warnings);
    }

    private IEnumerable<(string Source, string Candidate)> Candidates()
    {
        if (!string.IsNullOrWhiteSpace(_options.DllPath))
        {
            yield return ("Xfs:DllPath", _options.DllPath);
        }

        if (_options.DiscoveryMode == XfsDiscoveryMode.Configured)
        {
            yield break;
        }

        var fromEnvironment = _env(DllEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            yield return (DllEnvironmentVariable, fromEnvironment);
        }

        if (_dirs.SysWow64 is not null)
        {
            yield return ("SysWOW64", Join(_dirs.SysWow64, DllFileName));
        }

        yield return ("System32", Join(_dirs.System, DllFileName));

        foreach (var (vendor, paths) in _options.CustomVendorPaths)
        {
            foreach (var p in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
            {
                yield return ($"Xfs:CustomVendorPaths:{vendor}", p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? p : Join(p, DllFileName));
            }
        }

        foreach (var p in _options.AdditionalDllPaths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            yield return ("Xfs:AdditionalDllPaths", p);
        }

        yield return ("PATH", DllFileName);
    }

    /// <summary>Joins with the separator the folder already uses, so a Windows path stays a Windows path wherever the code runs (tests, tooling).</summary>
    private static string Join(string folder, string file) =>
        folder.TrimEnd('\\', '/') + (folder.Contains('\\', StringComparison.Ordinal) ? '\\' : '/') + file;
}
