using Atm360.Xfs.Platform.Profiles;

namespace Atm360.Xfs.Platform.Configuration;

/// <summary>Validation rules for <see cref="XfsPlatformOptions"/>. Returns messages; an empty list means valid.</summary>
public static class XfsPlatformOptionsValidator
{
    public static IReadOnlyList<string> Validate(XfsPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();

        if (options.DiscoveryMode == XfsDiscoveryMode.Configured && string.IsNullOrWhiteSpace(options.DllPath))
        {
            errors.Add("Xfs:DllPath is required when Xfs:DiscoveryMode is Configured.");
        }

        if (options.DiscoveryCacheSeconds < 0)
        {
            errors.Add("Xfs:DiscoveryCacheSeconds must not be negative.");
        }

        foreach (var _ in options.AdditionalDllPaths.Where(string.IsNullOrWhiteSpace))
        {
            errors.Add("Xfs:AdditionalDllPaths contains an empty entry.");
        }

        foreach (var root in options.RegistrySearchRoots)
        {
            if (!XfsRegistryRoot.TryParse(root, out _))
            {
                errors.Add($"Xfs:RegistrySearchRoots entry '{root}' must start with HKLM\\, HKU\\ or HKCU\\.");
            }
        }

        foreach (var (vendor, paths) in options.CustomVendorPaths)
        {
            if (!XfsVendorProfiles.IsKnownId(vendor))
            {
                errors.Add($"Xfs:CustomVendorPaths names unknown vendor '{vendor}'. Known: {string.Join(", ", XfsVendorProfiles.All.Select(p => p.Id))}.");
            }

            if (paths.Any(string.IsNullOrWhiteSpace))
            {
                errors.Add($"Xfs:CustomVendorPaths:{vendor} contains an empty entry.");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.VendorOverride) && !XfsVendorProfiles.IsKnownId(options.VendorOverride))
        {
            errors.Add($"Xfs:VendorOverride '{options.VendorOverride}' is not a known profile id.");
        }

        return errors;
    }
}

/// <summary>A registry root as written in configuration.</summary>
public readonly record struct XfsRegistryRoot(string Hive, string SubKey)
{
    public static bool TryParse(string? text, out XfsRegistryRoot root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var i = text.IndexOf('\\', StringComparison.Ordinal);
        if (i <= 0 || i == text.Length - 1)
        {
            return false;
        }

        var hive = text[..i].ToUpperInvariant();
        if (hive is not ("HKLM" or "HKU" or "HKCU"))
        {
            return false;
        }

        root = new XfsRegistryRoot(hive, text[(i + 1)..]);
        return true;
    }
}
