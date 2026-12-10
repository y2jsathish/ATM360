using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Win32;

namespace Atm360.Agent.HostMonitor;

/// <summary>The real machine. Windows calls are wrapped so that nothing outside Windows ever reaches them.</summary>
public sealed partial class SystemEnvironment : IHostEnvironment
{
    public bool IsWindows => OperatingSystem.IsWindows();

    public bool IsLinux => OperatingSystem.IsLinux();

    public string SystemDirectory => Environment.SystemDirectory;

    public string? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool FileExists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public string? FileVersion(string path)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(v.FileVersion) ? $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}.{v.FilePrivatePart}" : v.FileVersion.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            return null;
        }
    }

    public IReadOnlyList<DriveFacts> Drives()
    {
        var list = new List<DriveFacts>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady)
                {
                    list.Add(new DriveFacts(d.Name, d.DriveType == DriveType.Fixed ? "Fixed" : d.DriveType.ToString(), d.TotalSize / (1024 * 1024), d.AvailableFreeSpace / (1024 * 1024)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // a drive that vanishes between listing and reading is not worth reporting
            }
        }

        // On Linux every pseudo file system is "Fixed"; only real block devices under /dev are the machine's own disks.
        return IsLinux ? [.. list.Where(d => d.Name == "/" || d.Name.StartsWith("/boot", StringComparison.Ordinal) || d.Name.StartsWith("/home", StringComparison.Ordinal) || d.Name.StartsWith("/var", StringComparison.Ordinal))] : list;
    }

    public IReadOnlyList<AdapterFacts> Adapters() =>
        [.. NetworkInterface.GetAllNetworkInterfaces().Select(n => new AdapterFacts(
            n.Name,
            n.OperationalStatus == OperationalStatus.Up,
            n.Speed > 0 ? n.Speed / 1_000_000 : null,
            n.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))];

    public int ProcessCount(string processName)
    {
        var all = Process.GetProcessesByName(processName);
        try
        {
            return all.Length;
        }
        finally
        {
            foreach (var p in all)
            {
                p.Dispose();
            }
        }
    }

    public (string State, string? StartType)? ServiceState(string name) => OperatingSystem.IsWindows() ? WindowsService(name) : null;

    [SupportedOSPlatform("windows")]
    private static (string State, string? StartType)? WindowsService(string name)
    {
        try
        {
            using var sc = new ServiceController(name);
            return (sc.Status.ToString(), sc.StartType.ToString());
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;   // not installed (or the service manager refused): reported as NotInstalled
        }
    }

    public string? RegistryString(string key, string value) => OperatingSystem.IsWindows() ? ReadRegistry(key, value) : null;

    [SupportedOSPlatform("windows")]
    private static string? ReadRegistry(string key, string value)
    {
        try
        {
            return Registry.GetValue(key, value, null)?.ToString();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool RegistryKeyExists(string key) => OperatingSystem.IsWindows() && KeyExists(key);

    [SupportedOSPlatform("windows")]
    private static bool KeyExists(string key)
    {
        try
        {
            var (root, sub) = Split(key);
            using var k = root?.OpenSubKey(sub, writable: false);
            return k is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public bool RegistryValueExists(string key, string value) => OperatingSystem.IsWindows() && ValueExists(key, value);

    [SupportedOSPlatform("windows")]
    private static bool ValueExists(string key, string value)
    {
        try
        {
            var (root, sub) = Split(key);
            using var k = root?.OpenSubKey(sub, writable: false);
            return k?.GetValue(value) is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static (RegistryKey? Root, string Sub) Split(string key)
    {
        const string hklm = @"HKEY_LOCAL_MACHINE\";
        // The agent is a 32-bit process; ask for the 64-bit view so it sees what the 64-bit operating system wrote.
        return key.StartsWith(hklm, StringComparison.OrdinalIgnoreCase) ? (RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64), key[hklm.Length..]) : (null, key);
    }

    public DateTimeOffset? LastBootUtc() => DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    public (ulong Idle, ulong Kernel, ulong User)? WindowsCpuTimes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel, user) : null;
    }

    public (long TotalMb, long AvailableMb)? WindowsMemory()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var s = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref s) ? ((long)(s.TotalPhys / (1024 * 1024)), (long)(s.AvailPhys / (1024 * 1024))) : null;
    }

    public async Task<string?> RunToolAsync(string path, string arguments, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(path, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var output = p.StandardOutput.ReadToEndAsync(cts.Token);
            try
            {
                await p.WaitForExitAsync(cts.Token);
                return await output;
            }
            catch (OperationCanceledException)
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // already gone
                }

                ct.ThrowIfCancellationRequested();
                return null;   // timed out
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }
}
