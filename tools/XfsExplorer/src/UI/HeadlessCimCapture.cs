using Atm360.Xfs.Platform.Registry;
using System.IO;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.UI;

/// <summary>Console-less entry for the CIM cash-unit capture: writes its summary to the temp startup log and the evidence folder, opens no window.</summary>
internal static class HeadlessCimCapture
{
    public static int Run(string[] args)
    {
        var parsed = CimCaptureArguments.TryParse(args, out var error);
        if (parsed is null)
        {
            Program.Write($"CIM capture: {error} Usage: {CimCaptureArguments.Usage}");
            return 64;
        }

        try
        {
            var facts = MachineFacts.Current();
            var discovered = new Atm360.Xfs.Platform.Discovery.XfsEnvironmentDiscovery(new Atm360.Xfs.Platform.Configuration.XfsPlatformOptions(), new Atm360.Xfs.Platform.Discovery.PhysicalXfsFileProbe(),
                new Atm360.Xfs.Platform.Discovery.XfsMachineDirectories(facts.SystemDirectory, facts.SysWow64Directory)).Discover();
            if (discovered.DllPath is { } dll && Path.IsPathRooted(dll) && Path.GetDirectoryName(dll) is { Length: > 0 } dir)
            {
                Environment.SetEnvironmentVariable("PATH", dir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            }

            var host = ExplorerXfsHost.CreateForWindows(discovered.DllPath, new Atm360.XfsExplorer.Core.SafetyAuditLog(), null, false, discovered.Profile);
            var store = Atm360.XfsExplorer.Storage.ExplorerStore.InMemory();
            using var writer = new StringWriter();
            var code = Task.Run(async () =>
            {
                await using var session = new ExplorerSession(host, new WindowsXfsRegistryReader(), new PhysicalFileProbe(), new ProcessModuleLister(), store);
                return await CimCaptureCommand.RunAsync(session, parsed, writer).ConfigureAwait(false);
            }).GetAwaiter().GetResult();
            Program.Write("CIM capture: " + writer.ToString().Trim() + $" exit={code}");
            return code;
        }
        catch (Exception ex)
        {
            Program.Fatal("CIM capture failed", ex);
            return 1;
        }
    }
}
