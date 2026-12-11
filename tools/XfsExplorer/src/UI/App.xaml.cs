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
            var xfsDll = XfsManagerLocator.Find(new PhysicalFileProbe(), null, facts.SystemDirectory, facts.SysWow64Directory);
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
            var host = ExplorerXfsHost.CreateForWindows(xfsDll, new SafetyAuditLog(), loggers, messageOnly);
            var store = new ExplorerStore(paths.Database);
            _ = store.ApplyRetention(RetentionPolicy.Default, DateTimeOffset.UtcNow);
            _session = new ExplorerSession(host, new WindowsRegistryReader(), new PhysicalFileProbe(), new ProcessModuleLister(), store);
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
