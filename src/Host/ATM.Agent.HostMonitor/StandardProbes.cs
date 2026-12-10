using System.Globalization;
using Atm360.Api.Contracts;

namespace Atm360.Agent.HostMonitor;

/// <summary>CPU use over the time since the previous sample. The first sample has nothing to compare with and reports itself unavailable.</summary>
public sealed class CpuProbe(IHostEnvironment env) : IHostProbe
{
    private (ulong Busy, ulong Total)? _previous;

    public string Name => "Cpu";

    public ProbeKind Kind => ProbeKind.Fast;

    public Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
    {
        (ulong Busy, ulong Total)? now;
        if (env.IsWindows)
        {
            now = env.WindowsCpuTimes() is { } t ? (t.Kernel + t.User - t.Idle, t.Kernel + t.User) : null;   // kernel time includes idle time
        }
        else if (env.IsLinux)
        {
            now = Parsers.ProcStat(env.ReadFile("/proc/stat") ?? string.Empty) is { } s ? (s.Total - s.Idle, s.Total) : null;
        }
        else
        {
            into.Unavailable(Name, "This operating system is not supported.");
            return Task.CompletedTask;
        }

        if (now is null)
        {
            into.Unavailable(Name, "The processor times could not be read.");
            return Task.CompletedTask;
        }

        var prev = _previous;
        _previous = now;
        if (prev is null)
        {
            into.Unavailable(Name, "First sample: nothing to compare with yet.");
            return Task.CompletedTask;
        }

        var total = now.Value.Total - prev.Value.Total;
        if (now.Value.Total < prev.Value.Total || total == 0)
        {
            into.Unavailable(Name, "The processor times did not advance.");
            return Task.CompletedTask;
        }

        var busy = Math.Clamp((double)(now.Value.Busy - prev.Value.Busy) / total * 100.0, 0, 100);
        into.Cpu = new CpuDto(Math.Round(busy, 1), Environment.ProcessorCount);
        return Task.CompletedTask;
    }
}

public sealed class MemoryProbe(IHostEnvironment env) : IHostProbe
{
    public string Name => "Memory";

    public ProbeKind Kind => ProbeKind.Fast;

    public Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
    {
        var m = env.IsWindows ? env.WindowsMemory() : env.IsLinux ? Parsers.MemInfo(env.ReadFile("/proc/meminfo") ?? string.Empty) : null;
        if (m is { TotalMb: > 0 } v && v.AvailableMb >= 0)
        {
            into.Memory = new MemoryDto(v.TotalMb, Math.Min(v.AvailableMb, v.TotalMb));
        }
        else
        {
            into.Unavailable(Name, "Memory use could not be read.");
        }

        return Task.CompletedTask;
    }
}

/// <summary>Fixed disks only. Removable media and network shares are not the ATM's own storage and would raise false alarms.</summary>
public sealed class DiskProbe(IHostEnvironment env) : IHostProbe
{
    public string Name => "Disks";

    public ProbeKind Kind => ProbeKind.Fast;

    public Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
    {
        var disks = env.Drives().Where(d => d.Kind == "Fixed" && d.TotalMb > 0).Take(64).Select(d => new DiskDto(d.Name, d.Kind, d.TotalMb, Math.Clamp(d.FreeMb, 0, d.TotalMb))).ToList();
        if (disks.Count == 0)
        {
            into.Unavailable(Name, "No fixed disk could be read.");
        }
        else
        {
            into.Disks = disks;
        }

        return Task.CompletedTask;
    }
}

public sealed class NetworkProbe(IHostEnvironment env) : IHostProbe
{
    public string Name => "Network";

    public ProbeKind Kind => ProbeKind.Fast;

    public Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
    {
        var a = env.Adapters().Where(x => !x.IsLoopbackOrTunnel).Take(64).Select(x => new NetworkAdapterDto(x.Name, x.Up, x.SpeedMbps)).ToList();
        into.Network = new NetworkDto(a);   // an empty list is a real answer: this machine has no network adapter
        return Task.CompletedTask;
    }
}

/// <summary>Only the services named in the configuration, so the report stays small and each name is a decision somebody made.</summary>
public sealed class ServiceProbe(IHostEnvironment env, HostMonitorOptions options) : IHostProbe
{
    public string Name => "Services";

    public ProbeKind Kind => ProbeKind.Fast;

    public Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
    {
        if (options.Services.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (!env.IsWindows)
        {
            into.Unavailable(Name, "Windows services are read on Windows only.");
            return Task.CompletedTask;
        }

        into.Services = [.. options.Services.Select(n =>
        {
            var s = env.ServiceState(n);
            return new ServiceStateDto(n, s?.State ?? "NotInstalled", s?.StartType);
        })];
        return Task.CompletedTask;
    }
}

public sealed class ApplicationProbe(IHostEnvironment env, HostMonitorOptions options) : IHostProbe
{
    public string Name => "Applications";

    public ProbeKind Kind => ProbeKind.Fast;

    public Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
    {
        if (options.Applications.Count > 0)
        {
            into.Applications = [.. options.Applications.Select(n => { var c = env.ProcessCount(n); return new ApplicationStateDto(n, c > 0, c); })];
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// The CEN/XFS manager (msxfs.dll). Judged by the library being present and its file version. The XFS configuration registry is not read: a
/// missing library is certain, a missing registry value could be a vendor layout this agent does not know.
/// </summary>
public sealed class XfsManagerProbe(IHostEnvironment env, HostMonitorOptions options) : IHostProbe
{
    public string Name => "XfsManager";

    public ProbeKind Kind => ProbeKind.Fast;

    public Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
    {
        if (!env.IsWindows)
        {
            into.Unavailable(Name, "The XFS manager exists on Windows only.");
            return Task.CompletedTask;
        }

        var path = string.IsNullOrWhiteSpace(options.XfsManagerPath) ? Path.Combine(env.SystemDirectory, "msxfs.dll") : options.XfsManagerPath;
        into.XfsManager = env.FileExists(path) ? new XfsManagerDto(true, env.FileVersion(path), path) : new XfsManagerDto(false, null, path);
        return Task.CompletedTask;
    }
}

public sealed class BiosProbe(IHostEnvironment env) : IHostProbe
{
    private const string WindowsKey = @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS";

    public string Name => "Bios";

    public ProbeKind Kind => ProbeKind.Inventory;

    public Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
    {
        BiosDto? bios = null;
        if (env.IsWindows)
        {
            bios = new BiosDto(env.RegistryString(WindowsKey, "BIOSVendor"), env.RegistryString(WindowsKey, "BIOSVersion"), env.RegistryString(WindowsKey, "BIOSReleaseDate"),
                env.RegistryString(WindowsKey, "SystemManufacturer"), env.RegistryString(WindowsKey, "SystemProductName"));
        }
        else if (env.IsLinux)
        {
            string? Dmi(string f) => env.ReadFile("/sys/class/dmi/id/" + f)?.Trim();
            bios = new BiosDto(Dmi("bios_vendor"), Dmi("bios_version"), Dmi("bios_date"), Dmi("sys_vendor"), Dmi("product_name"));
        }

        if (bios is null || (bios.Version is null && bios.Vendor is null))
        {
            into.Unavailable(Name, "The BIOS identity could not be read.");
        }
        else
        {
            into.Bios = bios;
        }

        return Task.CompletedTask;
    }
}

public sealed class OsProbe(IHostEnvironment env) : IHostProbe
{
    private const string Nt = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public string Name => "Os";

    public ProbeKind Kind => ProbeKind.Fast;

    public Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
    {
        if (env.IsWindows)
        {
            var name = env.RegistryString(Nt, "ProductName");
            if (string.IsNullOrWhiteSpace(name))
            {
                into.Unavailable(Name, "The Windows product name could not be read.");
                return Task.CompletedTask;
            }

            var build = env.RegistryString(Nt, "CurrentBuild") ?? env.RegistryString(Nt, "CurrentBuildNumber");
            if (int.TryParse(build, NumberStyles.None, CultureInfo.InvariantCulture, out var b) && b >= 22000 && name.StartsWith("Windows 10", StringComparison.OrdinalIgnoreCase))
            {
                name = "Windows 11" + name["Windows 10".Length..];   // Windows 11 still writes "Windows 10" into ProductName
            }

            var ubr = env.RegistryString(Nt, "UBR");
            var major = env.RegistryString(Nt, "CurrentMajorVersionNumber");
            var minor = env.RegistryString(Nt, "CurrentMinorVersionNumber");
            var version = major is not null && minor is not null ? $"{major}.{minor}.{build}" : env.RegistryString(Nt, "CurrentVersion") is { } cv ? $"{cv}.{build}" : build;
            if (version is not null && ubr is not null)
            {
                version += "." + ubr;
            }

            into.Os = new OsDto(name.Trim(), version, build, env.LastBootUtc(), PendingRebootWindows());
        }
        else if (env.IsLinux)
        {
            var os = Parsers.OsRelease(env.ReadFile("/etc/os-release") ?? string.Empty);
            if (os is null)
            {
                into.Unavailable(Name, "/etc/os-release could not be read.");
                return Task.CompletedTask;
            }

            into.Os = new OsDto(os.Value.Name, os.Value.Version, null, env.LastBootUtc(), env.FileExists("/var/run/reboot-required"));
        }
        else
        {
            into.Unavailable(Name, "This operating system is not supported.");
        }

        return Task.CompletedTask;
    }

    private bool PendingRebootWindows() =>
        env.RegistryKeyExists(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")
        || env.RegistryKeyExists(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")
        || env.RegistryValueExists(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations");
}

/// <summary>
/// Intel Active Management Technology, read-only: whether the management service runs and, if the bank installs Intel's MEInfo tool, the engine's
/// firmware version and AMT state. Nothing here connects to the management engine, configures it or sends it a command.
/// </summary>
public sealed class AmtProbe(IHostEnvironment env, HostMonitorOptions options) : IHostProbe
{
    public string Name => "Amt";

    public ProbeKind Kind => ProbeKind.Inventory;

    public async Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
    {
        if (!env.IsWindows)
        {
            into.Unavailable(Name, "Intel AMT is read on Windows only.");
            return;
        }

        var svc = env.ServiceState(options.AmtServiceName);
        bool? running = svc is null ? false : svc.Value.State == "Running";
        MeInfo? me = null;
        if (!string.IsNullOrWhiteSpace(options.MeInfoToolPath))
        {
            var text = await env.RunToolAsync(options.MeInfoToolPath, string.Empty, options.MeInfoTimeout, ct);
            if (text is null)
            {
                into.Unavailable(Name, "The MEInfo tool did not answer.");
            }
            else
            {
                me = Parsers.MeInfoOutput(text);
            }
        }
        else
        {
            into.Unavailable(Name, "No MEInfo tool is configured, so the management engine firmware version is not known.");
        }

        into.Amt = new AmtDto(me?.AmtPresent, me?.FirmwareVersion, me?.Provisioning ?? "Unknown", running);
    }
}
