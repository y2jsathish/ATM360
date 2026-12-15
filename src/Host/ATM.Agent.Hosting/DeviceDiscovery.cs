using System.Text;
using Atm360.Xfs.Platform.Configuration;
using Atm360.Xfs.Platform.Discovery;
using Atm360.Xfs.Platform.Registry;
using Microsoft.Extensions.Configuration;

namespace Atm360.Agent;

/// <summary>
/// <c>--discover-devices</c>: lists the XFS logical services found in the registry with a ready-to-edit <c>Monitoring:Devices</c> snippet, so an engineer
/// does not type the logical names by hand. Read-only: nothing is written or applied, and the DeviceClass guess is only a starting point to be checked.
/// </summary>
public static class DeviceDiscoveryReport
{
    /// <summary>Reads the registry on Windows; on other systems reports that discovery is not possible.</summary>
    public static string Run(IConfiguration configuration)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "Device discovery reads the Windows XFS registry and is available on Windows only.";
        }

        var options = AgentComposition.BindXfsPlatform(configuration);
        var files = new PhysicalXfsFileProbe();
        var environment = new XfsEnvironmentDiscovery(options, files).Discover();
        var dllDirectory = environment.DllPath is { } dll && Path.IsPathRooted(dll) ? Path.GetDirectoryName(dll) : null;
        var catalog = new XfsRegistryCatalog(new WindowsXfsRegistryReader(), files, options.RegistrySearchRoots);
        return Render(catalog.Scan(dllDirectory is null ? null : [dllDirectory]), environment.Profile.Id);
    }

    /// <summary>Pure formatting, testable without a registry.</summary>
    public static string Render(IReadOnlyList<XfsRegistryHiveView> views, string profileId)
    {
        var services = views.SelectMany(v => v.LogicalServices)
            .GroupBy(s => s.LogicalName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"Vendor profile: {profileId}");
        if (services.Count == 0)
        {
            sb.AppendLine("No XFS logical services were found in the registry. Nothing to configure.");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine($"{services.Count} logical service(s) found:");
        foreach (var s in services)
        {
            sb.AppendLine($"  {s.LogicalName,-28} class {s.ClassText,-8} provider {s.ProviderName}");
        }

        sb.AppendLine();
        sb.AppendLine("Monitoring:Devices snippet (check DeviceClass and remove devices you do not want monitored; the agent applies nothing from this output):");
        sb.AppendLine("\"Devices\": [");
        var monitored = services.Select(s => (Service: s, Class: ClassFor(s.ClassText))).Where(x => x.Class is not null).ToList();
        for (var i = 0; i < monitored.Count; i++)
        {
            var (svc, cls) = monitored[i];
            var comma = i < monitored.Count - 1 ? "," : string.Empty;
            sb.AppendLine($"  {{ \"DeviceId\": \"{Id(svc.LogicalName)}\", \"LogicalName\": \"{svc.LogicalName}\", \"DeviceClass\": \"{cls}\" }}{comma}");
        }

        sb.AppendLine("]");
        var skipped = services.Where(s => ClassFor(s.ClassText) is null).Select(s => s.LogicalName).ToList();
        if (skipped.Count > 0)
        {
            sb.AppendLine($"Not offered (class not monitored by the agent): {string.Join(", ", skipped)}");
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>XFS class text such as "CDM" or "CDM30" to the agent's device class; null when the agent does not monitor that class.</summary>
    internal static string? ClassFor(string classText)
    {
        var t = string.Concat((classText ?? string.Empty).TakeWhile(char.IsLetter)).ToUpperInvariant();
        return t switch
        {
            "IDC" => "CardReader",
            "CDM" => "CashDispenser",
            "CIM" => "CashAcceptor",
            "PTR" => "ReceiptPrinter",
            "PIN" => "PinPad",
            "SIU" => "Siu",
            _ => null,
        };
    }

    private static string Id(string logicalName) => string.Concat(logicalName.Select(c => char.IsLetterOrDigit(c) ? c : '-'));
}
