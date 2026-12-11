using Atm360.Xfs.Platform.Registry;
using System.IO;
using System.Windows;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.Storage;
using Atm360.XfsExplorer.UI.ViewModels;
using Atm360.XfsExplorer.XFS;
using Serilog;

namespace Atm360.XfsExplorer.UI;

public partial class App : Application
{
    private ExplorerSession? _session;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var paths = ResolvePaths();
        Program.Write($"Data folder: {paths.Root}");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(paths.Logs, "xfsexplorer-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14)
            .CreateLogger();
        Log.Information("ATM360 XFS Explorer {Version} starting (read-only), {Bitness}-bit process", ExplorerSession.ToolVersion, Environment.Is64BitProcess ? 64 : 32);

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled UI exception");
            _ = MessageBox.Show(args.Exception.Message, "ATM360 XFS Explorer", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        try
        {
            var loggers = new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger);
            var facts = MachineFacts.Current();
            // shared platform discovery (same search order and vendor profiles as the Agent); registry hints are added later, by the session
            var discovered = new Atm360.Xfs.Platform.Discovery.XfsEnvironmentDiscovery(new Atm360.Xfs.Platform.Configuration.XfsPlatformOptions(), new Atm360.Xfs.Platform.Discovery.PhysicalXfsFileProbe(),
                new Atm360.Xfs.Platform.Discovery.XfsMachineDirectories(facts.SystemDirectory, facts.SysWow64Directory)).Discover();
            var xfsDll = discovered.DllPath;
            var profile = discovered.Profile;
            Log.Information("XFS vendor profile at start-up: {Profile} ({Evidence}), field verified {Verified}", profile.Id, discovered.ProfileEvidence, profile.FieldVerified);
            if (xfsDll is not null && Path.IsPathRooted(xfsDll))
            {
                // vendor DLLs that sit beside msxfs.dll (for example C:\ProBase\bin) must be resolvable too
                var dir = Path.GetDirectoryName(xfsDll);
                if (!string.IsNullOrEmpty(dir))
                {
                    Environment.SetEnvironmentVariable("PATH", dir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
                }
            }

            Log.Information("XFS manager DLL: {Dll}", xfsDll ?? "(not found, Windows search order will be used)");
            // The DN200V manager posts nothing to a message-only window (field export 132757), so the default is a hidden top-level window.
            // ATM360_XFS_WINDOW=messageonly switches back.
            var messageOnly = string.Equals(Environment.GetEnvironmentVariable("ATM360_XFS_WINDOW"), "messageonly", StringComparison.OrdinalIgnoreCase);
            Log.Information("XFS event window: {Mode}", messageOnly ? "message-only" : "hidden top-level");
            // ATM360_XFS_EVENTMAP=dn or documented forces the event message numbers when the profile guess is wrong for a machine.
            var forced = Environment.GetEnvironmentVariable("ATM360_XFS_EVENTMAP");
            if (string.Equals(forced, "dn", StringComparison.OrdinalIgnoreCase))
            {
                profile = Atm360.Xfs.Platform.Profiles.XfsVendorProfiles.ById("DN")!;
            }
            else if (string.Equals(forced, "documented", StringComparison.OrdinalIgnoreCase))
            {
                profile = Atm360.Xfs.Platform.Profiles.XfsVendorProfiles.Generic;
            }

            Log.Information("XFS event numbers: {Map}", profile.EventMessages);
            var host = ExplorerXfsHost.CreateForWindows(xfsDll, new SafetyAuditLog(), loggers, messageOnly, profile);
            var store = new ExplorerStore(paths.Database);
            _ = store.ApplyRetention(RetentionPolicy.Default, DateTimeOffset.UtcNow);
            _session = new ExplorerSession(host, new WindowsXfsRegistryReader(), new PhysicalFileProbe(), new ProcessModuleLister(), store);
            var window = new MainWindow { DataContext = new MainViewModel(_session, paths) };
            window.Show();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            _ = MessageBox.Show($"The Explorer could not start: {ex.Message}", "ATM360 XFS Explorer", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>ProgramData is the default; if it cannot be created or written (locked-down ATM), fall back to the user's profile.</summary>
    private static ExplorerPaths ResolvePaths()
    {
        foreach (var baseFolder in new[] { Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.LocalApplicationData })
        {
            var root = Path.Combine(Environment.GetFolderPath(baseFolder), "ATM360", "XfsExplorer");
            try
            {
                var logs = Path.Combine(root, "logs");
                _ = Directory.CreateDirectory(logs);
                var probe = Path.Combine(logs, ".write-test");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return new ExplorerPaths(root, Path.Combine(root, "explorer.db"), logs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Program.Write($"Cannot use {root}: {ex.Message}");
            }
        }

        throw new IOException("Neither ProgramData nor the user profile is writable.");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _session?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(15));
        }
        finally
        {
            Log.CloseAndFlush();
        }

        base.OnExit(e);
    }
}
