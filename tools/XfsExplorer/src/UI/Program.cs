using System.IO;
using System.Runtime.InteropServices;

namespace Atm360.XfsExplorer.UI;

/// <summary>
/// Entry point with an early crash trail. A WPF application that fails before its window opens normally leaves nothing behind
/// (no dialog, no log), which is useless on an ATM. Everything here writes to the temp folder, which is always writable.
/// </summary>
public static class Program
{
    public static string StartupLogPath { get; } = Path.Combine(Path.GetTempPath(), "ATM360-XfsExplorer-startup.log");

    [STAThread]
    public static int Main(string[] args)
    {
        Write($"Main entered. version={Atm360.XfsExplorer.Diagnostics.ExplorerSession.ToolVersion} args=[{string.Join(' ', args)}] 64bitProcess={Environment.Is64BitProcess} 64bitOS={Environment.Is64BitOperatingSystem} os={RuntimeInformation.OSDescription} dir={AppContext.BaseDirectory}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Fatal("Unhandled exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => Write("Unobserved task exception: " + e.Exception);
        if (args.Any(a => string.Equals(a, Atm360.XfsExplorer.Diagnostics.CimCaptureArguments.Switch, StringComparison.OrdinalIgnoreCase)))
        {
            return HeadlessCimCapture.Run(args);
        }

        try
        {
            var app = new App();
            app.InitializeComponent();
            var code = app.Run();
            Write($"Exited normally with code {code}.");
            return code;
        }
        catch (Exception ex)
        {
            Fatal("Startup failed", ex);
            return 1;
        }
    }

    public static void Write(string message)
    {
        try
        {
            File.AppendAllText(StartupLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // nothing more can be done if even the temp folder is not writable
        }
    }

    public static void Fatal(string what, Exception? ex)
    {
        Write($"{what}: {ex}");
        _ = MessageBoxW(0, $"{what}.\n\n{ex?.Message}\n\nDetails: {StartupLogPath}", "ATM360 XFS Explorer", 0x10);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
}
