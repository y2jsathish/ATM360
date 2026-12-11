using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Atm360.Diagnostics;

public sealed record ServiceInfo(string Name, string DisplayName, string Status, string StartType);

public sealed record ProcessInfo(int Id, string Name, long WorkingSetMb, DateTimeOffset? StartedUtc);

public sealed record AdapterInfo(string Name, string Type, string Status, string Mac, IReadOnlyList<string> Addresses, IReadOnlyList<string> Gateways, IReadOnlyList<string> Dns);

public sealed record DriveSummary(string Name, string Format, long TotalMb, long FreeMb);

/// <summary>Read-only facts about the computer. Command lines and environment variables are never read because they often hold secrets.</summary>
public interface ISystemProbe
{
    IReadOnlyDictionary<string, string> HostInfo();

    IReadOnlyList<ServiceInfo> Services();

    IReadOnlyList<ProcessInfo> Processes();

    IReadOnlyList<string> InstalledSoftware();

    IReadOnlyList<AdapterInfo> Adapters();

    IReadOnlyList<DriveSummary> Drives();
}

public sealed class LocalSystemProbe : ISystemProbe
{
    public IReadOnlyDictionary<string, string> HostInfo() => new Dictionary<string, string>
    {
        ["machineName"] = Environment.MachineName,
        ["os"] = RuntimeInformation.OSDescription,
        ["osArchitecture"] = RuntimeInformation.OSArchitecture.ToString(),
        ["processArchitecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
        ["runtime"] = RuntimeInformation.FrameworkDescription,
        ["processorCount"] = Environment.ProcessorCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["uptimeHours"] = (Environment.TickCount64 / 3_600_000).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["timeZone"] = TimeZoneInfo.Local.Id,
    };

    public IReadOnlyList<ServiceInfo> Services()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        return WindowsServices();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IReadOnlyList<ServiceInfo> WindowsServices()
    {
        return [.. System.ServiceProcess.ServiceController.GetServices().Select(s =>
        {
            using (s)
            {
                string start;
                try
                {
                    start = s.StartType.ToString();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    start = "Unknown";
                }

                return new ServiceInfo(s.ServiceName, s.DisplayName, s.Status.ToString(), start);
            }
        }).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public IReadOnlyList<ProcessInfo> Processes() => [.. Process.GetProcesses().Select(p =>
    {
        using (p)
        {
            DateTimeOffset? started = null;
            long ws = 0;
            try
            {
                started = p.StartTime.ToUniversalTime();
                ws = p.WorkingSet64 / (1024 * 1024);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                // access denied or the process ended; the name and id are still useful
            }

            return new ProcessInfo(p.Id, p.ProcessName, ws, started);
        }
    }).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id)];

    public IReadOnlyList<string> InstalledSoftware()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var list = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
            foreach (var name in root?.GetSubKeyNames() ?? [])
            {
                using var k = root!.OpenSubKey(name);
                if (k?.GetValue("DisplayName") is string dn && !string.IsNullOrWhiteSpace(dn))
                {
                    list.Add($"{dn} {k.GetValue("DisplayVersion")}".Trim());
                }
            }
        }

        return [.. list];
    }

    public IReadOnlyList<AdapterInfo> Adapters() => [.. NetworkInterface.GetAllNetworkInterfaces().Select(n =>
    {
        var props = n.GetIPProperties();
        return new AdapterInfo(n.Name, n.NetworkInterfaceType.ToString(), n.OperationalStatus.ToString(), n.GetPhysicalAddress().ToString(),
            [.. props.UnicastAddresses.Select(a => a.Address.ToString())], [.. props.GatewayAddresses.Select(g => g.Address.ToString())], [.. props.DnsAddresses.Select(d => d.ToString())]);
    })];

    public IReadOnlyList<DriveSummary> Drives() => [.. DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
        .Select(d => new DriveSummary(d.Name, d.DriveFormat, d.TotalSize / (1024 * 1024), d.AvailableFreeSpace / (1024 * 1024)))];
}

public sealed record ProbeResult(string Check, string Target, bool Ok, long? Milliseconds, string? Detail);

public interface INetworkProbe
{
    Task<ProbeResult> PingAsync(string host, CancellationToken ct);

    Task<ProbeResult> ResolveAsync(string host, CancellationToken ct);

    Task<ProbeResult> TcpAsync(string host, int port, CancellationToken ct);
}

/// <summary>Probes only the targets in the agent's own configuration (the ATM360 server, the host, DNS), never an address an operator typed, so the feature cannot be used to scan a network.</summary>
public sealed class NetworkProbe(TimeSpan timeout) : INetworkProbe
{
    public async Task<ProbeResult> PingAsync(string host, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var p = new Ping();
            var r = await p.SendPingAsync(host, timeout).WaitAsync(ct);
            return new ProbeResult("ping", host, r.Status == IPStatus.Success, r.Status == IPStatus.Success ? r.RoundtripTime : null, r.Status.ToString());
        }
        catch (Exception ex) when (ex is PingException or SocketException or ArgumentException or InvalidOperationException)
        {
            return new ProbeResult("ping", host, false, sw.ElapsedMilliseconds, ex.GetBaseException().Message);
        }
    }

    public async Task<ProbeResult> ResolveAsync(string host, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var a = await Dns.GetHostAddressesAsync(host, ct).WaitAsync(timeout, ct);
            return new ProbeResult("dns", host, a.Length > 0, sw.ElapsedMilliseconds, string.Join(", ", a.Take(4)));
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or ArgumentException)
        {
            return new ProbeResult("dns", host, false, sw.ElapsedMilliseconds, ex.GetBaseException().Message);
        }
    }

    public async Task<ProbeResult> TcpAsync(string host, int port, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var c = new TcpClient();
            await c.ConnectAsync(host, port, ct).AsTask().WaitAsync(timeout, ct);
            return new ProbeResult("tcp", $"{host}:{port}", true, sw.ElapsedMilliseconds, null);
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or ArgumentException)
        {
            return new ProbeResult("tcp", $"{host}:{port}", false, sw.ElapsedMilliseconds, ex.GetBaseException().Message);
        }
    }
}
