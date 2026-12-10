using Atm360.Agent.HostMonitor;
using Atm360.Agent.Transport;
using Atm360.Api.Contracts;
using Atm360.EventProcessing;
using Atm360.Monitoring;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ATM.Agent.Tests;

/// <summary>A machine described by dictionaries: any operating system, any registry, any fault.</summary>
public sealed class FakeEnv : IHostEnvironment
{
    public bool IsWindows { get; set; } = true;

    public bool IsLinux { get; set; }

    public string SystemDirectory { get; set; } = @"C:\Windows\System32";

    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> FileVersions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<DriveFacts> DriveList { get; } = [];

    public List<AdapterFacts> AdapterList { get; } = [new("Ethernet", true, 1000, false), new("Loopback", true, null, true)];

    public Dictionary<string, int> Processes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, (string, string?)> ServiceList { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<(string Key, string Value), string> Registry { get; } = [];

    public HashSet<string> RegistryKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

    public (ulong Idle, ulong Kernel, ulong User)? Cpu { get; set; } = (0, 0, 0);

    public (long, long)? Memory { get; set; } = (4096, 2048);

    public DateTimeOffset? Boot { get; set; } = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public string? ToolOutput { get; set; }

    public int ToolRuns { get; private set; }

    public string? ReadFile(string path) => Files.GetValueOrDefault(path);

    public bool FileExists(string path) => Files.ContainsKey(path) || FileVersions.ContainsKey(path);

    public string? FileVersion(string path) => FileVersions.GetValueOrDefault(path);

    public IReadOnlyList<DriveFacts> Drives() => DriveList;

    public IReadOnlyList<AdapterFacts> Adapters() => AdapterList;

    public int ProcessCount(string processName) => Processes.GetValueOrDefault(processName);

    public (string State, string? StartType)? ServiceState(string name) => ServiceList.TryGetValue(name, out var s) ? s : null;

    public string? RegistryString(string key, string value) => Registry.GetValueOrDefault((key, value));

    public bool RegistryKeyExists(string key) => RegistryKeys.Contains(key);

    public bool RegistryValueExists(string key, string value) => Registry.ContainsKey((key, value));

    public (ulong Idle, ulong Kernel, ulong User)? WindowsCpuTimes() => Cpu;

    public (long TotalMb, long AvailableMb)? WindowsMemory() => Memory;

    public DateTimeOffset? LastBootUtc() => Boot;

    public Task<string?> RunToolAsync(string path, string arguments, TimeSpan timeout, CancellationToken ct)
    {
        ToolRuns++;
        return Task.FromResult(ToolOutput);
    }

    public static FakeEnv Healthy()
    {
        var e = new FakeEnv();
        e.DriveList.Add(new DriveFacts(@"C:\", "Fixed", 100_000, 60_000));
        e.DriveList.Add(new DriveFacts(@"E:\", "Removable", 1_000, 10));
        const string nt = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        e.Registry[(nt, "ProductName")] = "Windows 10 IoT Enterprise LTSC";
        e.Registry[(nt, "CurrentBuild")] = "19044";
        e.Registry[(nt, "UBR")] = "5247";
        e.Registry[(nt, "CurrentMajorVersionNumber")] = "10";
        e.Registry[(nt, "CurrentMinorVersionNumber")] = "0";
        const string bios = @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS";
        e.Registry[(bios, "BIOSVendor")] = "American Megatrends Inc.";
        e.Registry[(bios, "BIOSVersion")] = "V1.02.B3";
        e.Registry[(bios, "BIOSReleaseDate")] = "03/14/2021";
        e.Registry[(bios, "SystemManufacturer")] = "Acme ATM";
        e.Registry[(bios, "SystemProductName")] = "PC285";
        e.FileVersions[Path.Combine(e.SystemDirectory, "msxfs.dll")] = "3.30.0.1";
        return e;
    }
}

public class VersionTests
{
    [Theory]
    [InlineData("1.4.2", "1.10.0", -1)]
    [InlineData("1.10.0", "1.4.2", 1)]
    [InlineData("2.0", "2.0.0.0", 0)]
    [InlineData("V1.02.B3", "1.2.3", 0)]
    [InlineData("12.0.90.2097", "12.0.90.2098", -1)]
    [InlineData("3.30.0.1 (WinBuild)", "3.30", 1)]
    public void Versions_compare_as_runs_of_digits(string a, string b, int expected) => Assert.Equal(expected, Math.Sign(Versions.Compare(a, b)!.Value));

    [Theory]
    [InlineData(null, "1.0")]
    [InlineData("unknown", "1.0")]
    [InlineData("1.0", "")]
    public void A_version_with_no_number_cannot_be_judged(string? a, string? b) => Assert.Null(Versions.Compare(a, b));

    [Fact]
    public void A_huge_number_does_not_overflow() => Assert.True(Versions.Compare("99999999999999", "1")! > 0);
}

public class ParserTests
{
    [Fact]
    public void Proc_stat_gives_total_and_idle_with_iowait_counted_as_idle()
    {
        var r = Parsers.ProcStat("cpu  100 0 50 800 50 0 0 0 0 0\ncpu0 1 1 1 1 1 1 1 1 1 1\n")!.Value;
        Assert.Equal((1000UL, 850UL), (r.Total, r.Idle));
        Assert.Null(Parsers.ProcStat("nothing here"));
        Assert.Null(Parsers.ProcStat("cpu 1 2"));
    }

    [Fact]
    public void Meminfo_gives_megabytes()
    {
        var r = Parsers.MemInfo("MemTotal:        8192000 kB\nMemFree:  100 kB\nMemAvailable:    4096000 kB\n")!.Value;
        Assert.Equal((8000L, 4000L), (r.TotalMb, r.AvailableMb));
        Assert.Null(Parsers.MemInfo("MemTotal: 1 kB\n"));
    }

    [Fact]
    public void Os_release_gives_name_and_version()
    {
        var r = Parsers.OsRelease("NAME=\"Ubuntu\"\nVERSION_ID=\"22.04\"\nID=ubuntu\n")!.Value;
        Assert.Equal(("Ubuntu", "22.04"), (r.Name, r.Version));
        Assert.Null(Parsers.OsRelease("ID=x"));
    }

    [Fact]
    public void Meinfo_output_gives_firmware_version_amt_state_and_provisioning()
    {
        var r = Parsers.MeInfoOutput("Intel(R) MEInfo Version: 12.0.0.1000\nFW Version                         : 12.0.90.2097\nIntel(R) AMT                       : Enabled\nProvisioning State                 : Pre-Provisioning\n");
        Assert.Equal("12.0.90.2097", r.FirmwareVersion);
        Assert.True(r.AmtPresent);
        Assert.Equal("Provisioned", r.Provisioning);
        var off = Parsers.MeInfoOutput("FW Version : 11.8.50.3399\nIntel(R) AMT : Disabled\nProvisioning State : Not Provisioned\n");
        Assert.False(off.AmtPresent);
        Assert.Equal("NotProvisioned", off.Provisioning);
        var none = Parsers.MeInfoOutput("garbage in\nno colon here");
        Assert.Equal((null, null, null), (none.FirmwareVersion, none.AmtPresent, none.Provisioning));
    }
}

public class ProbeTests
{
    private static async Task<HostSnapshotDto> Run(IHostProbe p, HostSnapshotDto? into = null)
    {
        into ??= new HostSnapshotDto();
        await p.CaptureAsync(into, default);
        return into;
    }

    [Fact]
    public async Task Cpu_is_the_busy_share_since_the_previous_sample_and_the_first_sample_is_unavailable()
    {
        var env = FakeEnv.Healthy();
        var p = new CpuProbe(env);
        var first = await Run(p);
        Assert.Null(first.Cpu);
        Assert.Contains(first.Unavailable, u => u.Section == "Cpu");

        env.Cpu = (Idle: 250, Kernel: 400, User: 600);   // kernel includes idle: total 1000, busy 750
        var second = await Run(p);
        Assert.Equal(75.0, second.Cpu!.Percent);

        env.Cpu = (Idle: 250, Kernel: 400, User: 600);   // time did not advance
        Assert.Null((await Run(p)).Cpu);
        env.Cpu = (Idle: 10, Kernel: 20, User: 30);       // counter went backwards (reboot)
        Assert.Null((await Run(p)).Cpu);
        env.Cpu = null;
        Assert.Contains((await Run(p)).Unavailable, u => u.Section == "Cpu");
    }

    [Fact]
    public async Task Cpu_on_linux_reads_proc_stat()
    {
        var env = new FakeEnv { IsWindows = false, IsLinux = true };
        env.Files["/proc/stat"] = "cpu 100 0 100 800 0 0 0 0 0 0\n";
        var p = new CpuProbe(env);
        await Run(p);
        env.Files["/proc/stat"] = "cpu 150 0 150 900 0 0 0 0 0 0\n";   // total +200, idle +100
        Assert.Equal(50.0, (await Run(p)).Cpu!.Percent);
    }

    [Fact]
    public async Task Memory_is_read_and_a_failure_is_reported_not_hidden()
    {
        var env = FakeEnv.Healthy();
        Assert.Equal(new MemoryDto(4096, 2048), (await Run(new MemoryProbe(env))).Memory);
        env.Memory = null;
        var s = await Run(new MemoryProbe(env));
        Assert.Null(s.Memory);
        Assert.Contains(s.Unavailable, u => u.Section == "Memory");
    }

    [Fact]
    public async Task Only_fixed_disks_are_reported()
    {
        var s = await Run(new DiskProbe(FakeEnv.Healthy()));
        Assert.Equal([@"C:\"], s.Disks!.Select(d => d.Name));
        var none = await Run(new DiskProbe(new FakeEnv()));
        Assert.Null(none.Disks);
        Assert.Contains(none.Unavailable, u => u.Section == "Disks");
    }

    [Fact]
    public async Task Network_leaves_out_loopback_and_an_empty_list_is_a_real_answer()
    {
        var env = FakeEnv.Healthy();
        Assert.Equal(["Ethernet"], (await Run(new NetworkProbe(env))).Network!.Adapters.Select(a => a.Name));
        env.AdapterList.Clear();
        Assert.Empty((await Run(new NetworkProbe(env))).Network!.Adapters);
    }

    [Fact]
    public async Task Services_are_only_those_named_and_a_missing_one_is_not_installed()
    {
        var env = FakeEnv.Healthy();
        env.ServiceList["Spooler"] = ("Running", "Automatic");
        var o = new HostMonitorOptions { Services = ["Spooler", "VendorAgent"] };
        var s = await Run(new ServiceProbe(env, o));
        Assert.Equal([("Spooler", "Running"), ("VendorAgent", "NotInstalled")], s.Services!.Select(x => (x.Name, x.State)));
        Assert.Null((await Run(new ServiceProbe(env, new HostMonitorOptions()))).Services);   // nothing asked: nothing reported, no noise
        Assert.Contains((await Run(new ServiceProbe(new FakeEnv { IsWindows = false, IsLinux = true }, o))).Unavailable, u => u.Section == "Services");
    }

    [Fact]
    public async Task Applications_are_judged_by_process_count()
    {
        var env = FakeEnv.Healthy();
        env.Processes["AtmApp"] = 2;
        var s = await Run(new ApplicationProbe(env, new HostMonitorOptions { Applications = ["AtmApp", "Missing"] }));
        Assert.Equal([("AtmApp", true, 2), ("Missing", false, 0)], s.Applications!.Select(a => (a.Name, a.Running, a.ProcessCount)));
    }

    [Fact]
    public async Task The_xfs_manager_is_present_with_its_version_or_missing()
    {
        var env = FakeEnv.Healthy();
        var present = (await Run(new XfsManagerProbe(env, new HostMonitorOptions()))).XfsManager!;
        Assert.Equal((true, "3.30.0.1"), (present.Installed, present.Version));
        env.FileVersions.Clear();
        var gone = (await Run(new XfsManagerProbe(env, new HostMonitorOptions()))).XfsManager!;
        Assert.False(gone.Installed);
        env.FileVersions[@"D:\xfs\msxfs.dll"] = "3.1";
        Assert.True((await Run(new XfsManagerProbe(env, new HostMonitorOptions { XfsManagerPath = @"D:\xfs\msxfs.dll" }))).XfsManager!.Installed);
        Assert.Contains((await Run(new XfsManagerProbe(new FakeEnv { IsWindows = false, IsLinux = true }, new HostMonitorOptions()))).Unavailable, u => u.Section == "XfsManager");
    }

    [Fact]
    public async Task Bios_is_read_from_the_registry_on_windows_and_from_dmi_on_linux()
    {
        var b = (await Run(new BiosProbe(FakeEnv.Healthy()))).Bios!;
        Assert.Equal(("American Megatrends Inc.", "V1.02.B3", "Acme ATM", "PC285"), (b.Vendor, b.Version, b.SystemManufacturer, b.SystemProduct));
        var linux = new FakeEnv { IsWindows = false, IsLinux = true };
        linux.Files["/sys/class/dmi/id/bios_vendor"] = "Acme\n";
        linux.Files["/sys/class/dmi/id/bios_version"] = "1.2.3\n";
        Assert.Equal(("Acme", "1.2.3"), ((await Run(new BiosProbe(linux))).Bios!.Vendor, (await Run(new BiosProbe(linux))).Bios!.Version));
        var empty = await Run(new BiosProbe(new FakeEnv()));
        Assert.Null(empty.Bios);
        Assert.Contains(empty.Unavailable, u => u.Section == "Bios");
    }

    [Fact]
    public async Task Windows_11_is_named_correctly_and_pending_reboot_is_detected_three_ways()
    {
        const string nt = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        var env = FakeEnv.Healthy();
        var os = (await Run(new OsProbe(env))).Os!;
        Assert.Equal(("Windows 10 IoT Enterprise LTSC", "10.0.19044.5247", false), (os.Name, os.Version, os.PendingReboot));

        env.Registry[(nt, "CurrentBuild")] = "22631";
        Assert.StartsWith("Windows 11", (await Run(new OsProbe(env))).Os!.Name);

        var signals = new List<Action<FakeEnv>>
        {
            e => e.RegistryKeys.Add(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"),
            e => e.RegistryKeys.Add(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"),
            e => e.Registry[(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations")] = "x",
        };
        foreach (var signal in signals)
        {
            var e = FakeEnv.Healthy();
            Assert.False((await Run(new OsProbe(e))).Os!.PendingReboot);
            signal(e);
            Assert.True((await Run(new OsProbe(e))).Os!.PendingReboot);
        }

        env.RegistryKeys.Add(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        Assert.True((await Run(new OsProbe(env))).Os!.PendingReboot);

        env.Registry.Remove((nt, "ProductName"));
        Assert.Contains((await Run(new OsProbe(env))).Unavailable, u => u.Section == "Os");
    }

    [Fact]
    public async Task Amt_reports_the_service_state_and_the_tool_output_and_says_when_it_cannot_know()
    {
        var env = FakeEnv.Healthy();
        env.ServiceList["LMS"] = ("Running", "Automatic");
        env.ToolOutput = "FW Version : 12.0.90.2097\nIntel(R) AMT : Enabled\nProvisioning State : Provisioned\n";
        var withTool = await Run(new AmtProbe(env, new HostMonitorOptions { MeInfoToolPath = @"C:\tools\MEInfo.exe" }));
        Assert.Equal(new AmtDto(true, "12.0.90.2097", "Provisioned", true), withTool.Amt);
        Assert.Empty(withTool.Unavailable);

        var noTool = await Run(new AmtProbe(env, new HostMonitorOptions()));
        Assert.Equal(new AmtDto(null, null, "Unknown", true), noTool.Amt);
        Assert.Contains(noTool.Unavailable, u => u.Section == "Amt");

        env.ServiceList.Clear();
        env.ToolOutput = null;
        var broken = await Run(new AmtProbe(env, new HostMonitorOptions { MeInfoToolPath = @"C:\tools\MEInfo.exe" }));
        Assert.False(broken.Amt!.ManagementServiceRunning);
        Assert.Contains(broken.Unavailable, u => u.Reason.Contains("did not answer"));
        Assert.Contains((await Run(new AmtProbe(new FakeEnv { IsWindows = false, IsLinux = true }, new HostMonitorOptions()))).Unavailable, u => u.Section == "Amt");
    }

    [Fact]
    public async Task The_real_machine_can_be_read_here_without_throwing()
    {
        var env = new SystemEnvironment();
        var o = new HostMonitorOptions { Applications = ["definitely-not-running-xyz"] };
        var collector = new HostSnapshotCollector(
            [new CpuProbe(env), new MemoryProbe(env), new DiskProbe(env), new NetworkProbe(env), new ServiceProbe(env, o), new ApplicationProbe(env, o), new XfsManagerProbe(env, o), new OsProbe(env), new BiosProbe(env), new AmtProbe(env, o)],
            o, TimeProvider.System);
        await collector.CaptureAsync(default);
        await Task.Delay(300);
        var s = await collector.CaptureAsync(default);
        Assert.NotNull(s.Memory);
        Assert.True(s.Memory.TotalMb > 0 && s.Memory.AvailableMb <= s.Memory.TotalMb);
        Assert.NotNull(s.Os);
        Assert.False(s.Applications!.Single().Running);
        if (OperatingSystem.IsLinux())
        {
            Assert.NotNull(s.Cpu);
            Assert.InRange(s.Cpu.Percent, 0, 100);
            Assert.Contains(s.Unavailable, u => u.Section == "XfsManager");   // not Windows: said, not hidden
        }
    }
}

public class ConditionTests
{
    private static HostMonitorOptions O() => new() { Enabled = true };

    private static ConditionResult Get(HostSnapshotDto s, string name, HostMonitorOptions? o = null) => HostConditionEvaluator.Evaluate(s, o ?? O()).Single(r => r.Name == name);

    [Fact]
    public void A_snapshot_with_no_sections_judges_nothing_so_nothing_reads_as_fine() => Assert.Empty(HostConditionEvaluator.Evaluate(new HostSnapshotDto(), O()));

    [Theory]
    [InlineData(89.9, false)]
    [InlineData(90, true)]
    [InlineData(100, true)]
    public void Cpu_high_at_the_threshold(double pct, bool bad) => Assert.Equal(bad, Get(new HostSnapshotDto { Cpu = new CpuDto(pct, 4) }, HostConditions.CpuHigh).Bad);

    [Theory]
    [InlineData(1000, 99, true)]
    [InlineData(1000, 100, false)]
    public void Memory_low_below_ten_percent(long total, long avail, bool bad) => Assert.Equal(bad, Get(new HostSnapshotDto { Memory = new MemoryDto(total, avail) }, HostConditions.MemoryLow).Bad);

    [Fact]
    public void A_disk_is_low_or_critical_never_both_and_either_percent_or_megabytes_counts()
    {
        HostSnapshotDto Disks(params DiskDto[] d) => new() { Disks = [.. d] };
        var healthy = Disks(new DiskDto("C:", "Fixed", 100_000, 50_000));
        Assert.False(Get(healthy, HostConditions.DiskLow).Bad);
        Assert.False(Get(healthy, HostConditions.DiskCritical).Bad);

        var low = Disks(new DiskDto("C:", "Fixed", 100_000, 8_000));          // 8% and 8 GB: low by percent only
        Assert.True(Get(low, HostConditions.DiskLow).Bad);
        Assert.False(Get(low, HostConditions.DiskCritical).Bad);
        Assert.Contains("C:", Get(low, HostConditions.DiskLow).Detail);

        var critical = Disks(new DiskDto("C:", "Fixed", 100_000, 4_000));      // 4%
        Assert.True(Get(critical, HostConditions.DiskCritical).Bad);
        Assert.False(Get(critical, HostConditions.DiskLow).Bad);

        var smallDisk = Disks(new DiskDto("D:", "Fixed", 4_000, 1_000));        // 25% free but only 1 GB: low by size
        Assert.True(Get(smallDisk, HostConditions.DiskLow).Bad);

        var worst = Disks(new DiskDto("C:", "Fixed", 100_000, 50_000), new DiskDto("D:", "Fixed", 100_000, 300));   // 300 MB: critical by size
        Assert.True(Get(worst, HostConditions.DiskCritical).Bad);
        Assert.Contains("D:", Get(worst, HostConditions.DiskCritical).Detail);
    }

    [Fact]
    public void A_service_or_application_that_is_not_running_is_named()
    {
        var s = new HostSnapshotDto
        {
            Services = [new ServiceStateDto("A", "Running", null), new ServiceStateDto("B", "Stopped", null), new ServiceStateDto("C", "NotInstalled", null)],
            Applications = [new ApplicationStateDto("App", false, 0), new ApplicationStateDto("Ok", true, 1)],
        };
        var svc = Get(s, HostConditions.ServiceStopped);
        Assert.True(svc.Bad);
        Assert.Contains("B (Stopped)", svc.Detail);
        Assert.Contains("C (NotInstalled)", svc.Detail);
        Assert.DoesNotContain("A", svc.Detail.Replace("Not running", string.Empty, StringComparison.Ordinal));
        Assert.Contains("App", Get(s, HostConditions.ApplicationDown).Detail);
        s.Services = [new ServiceStateDto("A", "Running", null)];
        Assert.False(Get(s, HostConditions.ServiceStopped).Bad);
    }

    [Fact]
    public void The_xfs_manager_network_and_reboot_conditions()
    {
        var s = new HostSnapshotDto { XfsManager = new XfsManagerDto(false, null, @"C:\Windows\System32\msxfs.dll"), Network = new NetworkDto([new NetworkAdapterDto("Ethernet", false, null)]), Os = new OsDto("Windows", "10", null, null, true) };
        Assert.True(Get(s, HostConditions.XfsManagerMissing).Bad);
        Assert.Contains("msxfs.dll", Get(s, HostConditions.XfsManagerMissing).Detail);
        Assert.True(Get(s, HostConditions.NetworkDown).Bad);
        Assert.True(Get(s, HostConditions.PendingReboot).Bad);
        s.XfsManager = new XfsManagerDto(true, "3.3", null);
        s.Network = new NetworkDto([new NetworkAdapterDto("Ethernet", false, null), new NetworkAdapterDto("Wi-Fi", true, null)]);
        s.Os = new OsDto("Windows", "10", null, null, false);
        Assert.False(Get(s, HostConditions.XfsManagerMissing).Bad);
        Assert.False(Get(s, HostConditions.NetworkDown).Bad);
        Assert.False(Get(s, HostConditions.PendingReboot).Bad);
        Assert.True(Get(new HostSnapshotDto { Network = new NetworkDto([]) }, HostConditions.NetworkDown).Bad);
        Assert.DoesNotContain(HostConditionEvaluator.Evaluate(new HostSnapshotDto { Os = new OsDto("Linux", null, null, null, null) }, O()), r => r.Name == HostConditions.PendingReboot);
    }

    [Fact]
    public void Remote_management_is_judged_only_when_required_and_known()
    {
        var down = new HostSnapshotDto { Amt = new AmtDto(true, "12.0", "NotProvisioned", false) };
        Assert.DoesNotContain(HostConditionEvaluator.Evaluate(down, O()), r => r.Name == HostConditions.RemoteManagementDown);   // not required here
        var o = new HostMonitorOptions { RequireRemoteManagement = true };
        var bad = Get(down, HostConditions.RemoteManagementDown, o);
        Assert.True(bad.Bad);
        Assert.Contains("not provisioned", bad.Detail);
        Assert.Contains("LMS", bad.Detail);
        Assert.False(Get(new HostSnapshotDto { Amt = new AmtDto(true, "12.0", "Provisioned", true) }, HostConditions.RemoteManagementDown, o).Bad);
        Assert.DoesNotContain(HostConditionEvaluator.Evaluate(new HostSnapshotDto { Amt = new AmtDto(null, null, "Unknown", null) }, o), r => r.Name == HostConditions.RemoteManagementDown);   // nothing known
    }

    [Fact]
    public void Baselines_flag_old_versions_and_skip_what_cannot_be_compared()
    {
        var o = new HostMonitorOptions
        {
            Baselines = [new VersionBaseline { Component = "Bios", MinVersion = "1.10.0" }, new VersionBaseline { Component = "AmtFirmware", MinVersion = "12.0.0" }, new VersionBaseline { Component = "Dispenser", MinVersion = "2.0" }],
        };
        var s = new HostSnapshotDto { Bios = new BiosDto("V", "1.4.2", null, null, null), Amt = new AmtDto(true, "12.0.90.2097", "Provisioned", true), Firmware = [new FirmwareDto("Dispenser", "weird")] };
        var r = Get(s, HostConditions.FirmwareBelowBaseline, o);
        Assert.True(r.Bad);
        Assert.Contains("Bios 1.4.2", r.Detail);
        Assert.DoesNotContain("AmtFirmware", r.Detail);
        Assert.DoesNotContain("Dispenser", r.Detail);   // "weird" has no number: not judged
        s.Bios = new BiosDto("V", "1.10.1", null, null, null);
        Assert.False(Get(s, HostConditions.FirmwareBelowBaseline, o).Bad);
        Assert.DoesNotContain(HostConditionEvaluator.Evaluate(new HostSnapshotDto(), o), x => x.Name == HostConditions.FirmwareBelowBaseline);   // nothing to compare
    }

    [Fact]
    public void Every_detail_fits_an_event_attribute()
    {
        var s = new HostSnapshotDto
        {
            Services = [.. Enumerable.Range(0, 50).Select(i => new ServiceStateDto("VeryLongServiceName" + i, "Stopped", null))],
            Disks = [.. Enumerable.Range(0, 30).Select(i => new DiskDto("Disk" + i, "Fixed", 1000, 1))],
        };
        Assert.All(HostConditionEvaluator.Evaluate(s, O()), r => Assert.True(r.Detail.Length <= 200, r.Name));
    }

    [Fact]
    public void Every_condition_name_has_an_alert_rule_seeded_by_the_database_script()
    {
        var script = File.ReadAllText(FindUp("db/13_HostOperations.sql"));
        Assert.All(HostConditions.All, c => Assert.Contains($"'{c}'", script));
    }

    private static string FindUp(string rel)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "ATM360.sln")))
        {
            d = d.Parent;
        }

        return Path.Combine(d!.FullName, rel);
    }
}

public class TrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private static ConditionResult Cpu(bool bad) => new(HostConditions.CpuHigh, bad, SeverityLevel.Warning, "cpu");

    [Fact]
    public void A_condition_is_raised_only_after_it_has_been_bad_for_its_delay()
    {
        var t = new ConditionTracker(new HostMonitorOptions { CpuRaiseAfter = TimeSpan.FromMinutes(5) });
        Assert.Empty(t.Update([Cpu(true)], T0));
        Assert.Empty(t.Update([Cpu(true)], T0.AddMinutes(4)));
        var up = Assert.Single(t.Update([Cpu(true)], T0.AddMinutes(5)));
        Assert.True(up.Raised);
        Assert.Equal(["CpuHigh"], t.Active);
        Assert.Empty(t.Update([Cpu(true)], T0.AddMinutes(6)));   // already raised: no second event
    }

    [Fact]
    public void A_condition_that_flickers_is_never_raised()
    {
        var t = new ConditionTracker(new HostMonitorOptions { CpuRaiseAfter = TimeSpan.FromMinutes(5) });
        for (var i = 0; i < 20; i++)
        {
            Assert.Empty(t.Update([Cpu(i % 4 != 3)], T0.AddMinutes(i)));   // bad for three minutes, good for one, again and again
        }

        Assert.Empty(t.Active);
    }

    [Fact]
    public void A_raised_condition_clears_after_the_clear_delay_and_a_relapse_restarts_it()
    {
        var o = new HostMonitorOptions { CpuRaiseAfter = TimeSpan.Zero, ClearAfter = TimeSpan.FromMinutes(2) };
        var t = new ConditionTracker(o);
        Assert.Single(t.Update([Cpu(true)], T0));
        Assert.Empty(t.Update([Cpu(false)], T0.AddMinutes(1)));
        Assert.Empty(t.Update([Cpu(true)], T0.AddMinutes(2)));      // relapse resets the clock
        Assert.Empty(t.Update([Cpu(false)], T0.AddMinutes(3)));
        Assert.Empty(t.Update([Cpu(false)], T0.AddMinutes(4)));
        var down = Assert.Single(t.Update([Cpu(false)], T0.AddMinutes(5)));
        Assert.False(down.Raised);
        Assert.Empty(t.Active);
    }

    [Fact]
    public void A_condition_the_snapshot_did_not_judge_keeps_its_state()
    {
        var t = new ConditionTracker(new HostMonitorOptions { CpuRaiseAfter = TimeSpan.Zero });
        t.Update([Cpu(true)], T0);
        Assert.Empty(t.Update([], T0.AddHours(5)));   // the CPU probe was unavailable for hours
        Assert.Equal(["CpuHigh"], t.Active);
    }

    [Fact]
    public void Facts_are_raised_at_once()
    {
        var t = new ConditionTracker(new HostMonitorOptions());
        Assert.Single(t.Update([new ConditionResult(HostConditions.XfsManagerMissing, true, SeverityLevel.Major, "x")], T0));
    }
}

internal sealed class RecordingSubmitter : IEventSubmitter
{
    public List<AtmEvent> Events { get; } = [];

    public bool Submit(AtmEvent e)
    {
        lock (Events)
        {
            Events.Add(e);
        }

        return true;
    }
}

internal sealed class ClockForTests(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public class MonitorServiceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private static (HostMonitorService Svc, FakeEnv Env, RecordingSubmitter Sink, ClockForTests Clock, HostMonitorOptions O) Make(Action<HostMonitorOptions>? tweak = null)
    {
        var o = new HostMonitorOptions { Enabled = true };
        tweak?.Invoke(o);
        var env = FakeEnv.Healthy();
        var clock = new ClockForTests(T0);
        var probes = new IHostProbe[] { new CpuProbe(env), new MemoryProbe(env), new DiskProbe(env), new NetworkProbe(env), new ServiceProbe(env, o), new ApplicationProbe(env, o), new XfsManagerProbe(env, o), new OsProbe(env), new BiosProbe(env), new AmtProbe(env, o) };
        var sink = new RecordingSubmitter();
        var svc = new HostMonitorService("ATM1", new HostSnapshotCollector(probes, o, clock), Options.Create(o), new AtmEventFactory(new EventAttributeSanitizer(new EventProcessingOptions())), sink, new HostMonitorStatus(), clock, NullLogger<HostMonitorService>.Instance);
        return (svc, env, sink, clock, o);
    }

    [Fact]
    public async Task A_condition_becomes_a_raised_event_after_its_delay_and_a_cleared_event_after_recovery()
    {
        var (svc, env, sink, clock, _) = Make(o => { o.CpuRaiseAfter = TimeSpan.FromMinutes(2); o.ClearAfter = TimeSpan.FromMinutes(1); });
        env.Cpu = (Idle: 0, Kernel: 0, User: 0);
        await svc.SampleOnceAsync(default);
        env.Cpu = (Idle: 0, Kernel: 1000, User: 0);   // 100% busy
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            env.Cpu = (Idle: 0, Kernel: env.Cpu!.Value.Kernel + 1000, User: 0);
            await svc.SampleOnceAsync(default);
        }

        var raised = Assert.Single(sink.Events, e => e.EventType == EventTypes.ConditionRaised);
        Assert.Equal("CpuHigh", raised.Attribute("condition"));
        Assert.NotNull(raised.Attribute("detail"));
        Assert.Null(raised.DeviceId);
        Assert.Equal("ATM1", raised.AtmId);
        Assert.Contains("CpuHigh", svc.Latest!.ActiveConditions);

        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            env.Cpu = (Idle: env.Cpu!.Value.Idle + 1000, Kernel: env.Cpu!.Value.Kernel + 1000, User: 0);   // idle again
            await svc.SampleOnceAsync(default);
        }

        Assert.Single(sink.Events, e => e.EventType == EventTypes.ConditionCleared && e.Attribute("condition") == "CpuHigh");
        Assert.Empty(svc.Latest!.ActiveConditions);
    }

    [Fact]
    public async Task Reports_are_due_on_the_interval_or_soon_after_a_change_and_not_again_once_delivered()
    {
        var (svc, env, sink, clock, o) = Make(x => x.ReportInterval = TimeSpan.FromMinutes(5));
        Assert.Null(svc.NextReport(clock.GetUtcNow()));                       // nothing sampled yet
        await svc.SampleOnceAsync(default);
        var first = svc.NextReport(clock.GetUtcNow());
        Assert.NotNull(first);                                                 // the first sample is always due
        Assert.Null(svc.NextReport(clock.GetUtcNow()));                       // not offered twice in a row before the interval
        clock.Advance(TimeSpan.FromMinutes(6));
        var again = svc.NextReport(clock.GetUtcNow());                         // undelivered: offered again
        Assert.NotNull(again);
        svc.Delivered(again!);
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(svc.NextReport(clock.GetUtcNow()));                       // nothing new since delivery
        await svc.SampleOnceAsync(default);
        Assert.NotNull(svc.NextReport(clock.GetUtcNow()));
        Assert.Empty(sink.Events);
        Assert.NotNull(o);
        Assert.NotNull(env);
    }

    [Fact]
    public async Task A_condition_change_is_reported_within_fifteen_seconds_not_after_the_whole_interval()
    {
        var (svc, env, _, clock, _) = Make(o => { o.ReportInterval = TimeSpan.FromMinutes(30); o.SampleInterval = TimeSpan.FromSeconds(30); });
        await svc.SampleOnceAsync(default);
        svc.Delivered(svc.NextReport(clock.GetUtcNow())!);
        clock.Advance(TimeSpan.FromMinutes(1));
        env.FileVersions.Clear();                                              // the XFS manager disappears (a fact: raised at once)
        await svc.SampleOnceAsync(default);
        var report = svc.NextReport(clock.GetUtcNow());
        Assert.NotNull(report);
        Assert.Contains("XfsManagerMissing", report!.Snapshot.ActiveConditions);
    }
}

internal sealed class FakeHostClient : IIngestClient, IHostSnapshotClient
{
    public Queue<HostSnapshotSendResult> Results { get; } = new();

    public List<(string Terminal, HostSnapshotDto Snapshot)> Sent { get; } = [];

    public Task<HostSnapshotSendResult> SendHostSnapshotAsync(string terminalId, HostSnapshotDto snapshot, CancellationToken ct)
    {
        Sent.Add((terminalId, snapshot));
        return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : new HostSnapshotSendResult(true));
    }

    public Task<SendResult> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct) => throw new NotSupportedException();

    public Task<HeartbeatSendResult> SendHeartbeatAsync(HeartbeatRequest request, CancellationToken ct) => throw new NotSupportedException();
}

internal sealed class EventsOnlyClient : IIngestClient
{
    public Task<SendResult> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct) => throw new NotSupportedException();

    public Task<HeartbeatSendResult> SendHeartbeatAsync(HeartbeatRequest request, CancellationToken ct) => throw new NotSupportedException();
}

public class SenderTests
{
    private sealed class Source : IHostSnapshotSource
    {
        public HostReport? Next { get; set; } = new(new HostSnapshotDto(), 1);

        public int DeliveredCount { get; private set; }

        public HostReport? NextReport(DateTimeOffset now) => Next;

        public void Delivered(HostReport report) => DeliveredCount++;
    }

    private static HostSnapshotSender Sender(IIngestClient? client, Source src) =>
        new(() => client, src, Options.Create(new TransportOptions { TerminalId = " ATM1 " }), TimeProvider.System, NullLogger<HostSnapshotSender>.Instance);

    [Fact]
    public async Task A_delivered_snapshot_is_marked_delivered_with_the_trimmed_terminal_id()
    {
        var c = new FakeHostClient();
        var s = new Source();
        await Sender(c, s).SendOnceAsync(default);
        Assert.Equal("ATM1", Assert.Single(c.Sent).Terminal);
        Assert.Equal(1, s.DeliveredCount);
    }

    [Fact]
    public async Task A_refused_snapshot_is_dropped_but_a_transient_failure_is_kept_for_the_next_poll()
    {
        var c = new FakeHostClient();
        var s = new Source();
        c.Results.Enqueue(new HostSnapshotSendResult(false, true, "bad"));
        await Sender(c, s).SendOnceAsync(default);
        Assert.Equal(1, s.DeliveredCount);
        c.Results.Enqueue(new HostSnapshotSendResult(false, false, "503"));
        await Sender(c, s).SendOnceAsync(default);
        Assert.Equal(1, s.DeliveredCount);
        Assert.Equal(2, c.Sent.Count);
    }

    [Fact]
    public async Task Nothing_is_sent_when_nothing_is_due_or_the_client_cannot_send_snapshots_or_is_absent()
    {
        var c = new FakeHostClient();
        await Sender(c, new Source { Next = null }).SendOnceAsync(default);
        Assert.Empty(c.Sent);
        var s = new Source();
        await Sender(new EventsOnlyClient(), s).SendOnceAsync(default);
        await Sender(null, s).SendOnceAsync(default);
        Assert.Equal(0, s.DeliveredCount);
    }
}

public class WiringTests
{
    private static IConfigurationRoot Cfg(params (string, string?)[] v) => ATM.Agent.Tests.Cfg.Of(v);

    [Fact]
    public void Disabled_by_default_registers_nothing()
    {
        var services = new ServiceCollection();
        Assert.False(services.AddAtm360HostMonitor(Cfg(), "ATM1"));
        Assert.Empty(services);
    }

    [Fact]
    public void An_invalid_enabled_configuration_fails_loudly()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAtm360HostMonitor(Cfg(("HostMonitor:Enabled", "true"), ("HostMonitor:SampleInterval", "00:00:01")), "ATM1"));
        Assert.Contains("SampleInterval", ex.Message);
    }

    [Fact]
    public void Enabled_registers_the_service_the_snapshot_source_and_a_health_check()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(new AtmEventFactory(new EventAttributeSanitizer(new EventProcessingOptions())));
        services.AddSingleton<IEventSubmitter>(new RecordingSubmitter());
        Assert.True(services.AddAtm360HostMonitor(Cfg(("HostMonitor:Enabled", "true")), "ATM1"));
        using var sp = services.BuildServiceProvider();
        Assert.Same(sp.GetRequiredService<HostMonitorService>(), sp.GetRequiredService<IHostSnapshotSource>());
        Assert.Contains(sp.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), h => h is HostMonitorService);
    }

    [Fact]
    public void The_agent_configuration_validator_reports_host_monitor_errors_only_when_enabled()
    {
        using var d = new TempDir();
        Assert.DoesNotContain(Atm360.Agent.ConfigurationValidator.Validate(ATM.Agent.Tests.Cfg.Valid(d.Path, ("HostMonitor:SampleInterval", "00:00:01"))), e => e.Contains("SampleInterval", StringComparison.Ordinal));
        Assert.Contains(Atm360.Agent.ConfigurationValidator.Validate(ATM.Agent.Tests.Cfg.Valid(d.Path, ("HostMonitor:Enabled", "true"), ("HostMonitor:SampleInterval", "00:00:01"))), e => e.Contains("SampleInterval", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DiskCriticalPercent", "50")]
    [InlineData("CpuHighPercent", "0")]
    [InlineData("ClearAfter", "-00:00:01")]
    [InlineData("MeInfoTimeout", "00:00:00")]
    public void Option_validation_rejects_nonsense(string key, string value)
    {
        var o = new HostMonitorOptions();
        Cfg(($"HostMonitor:{key}", value)).GetSection("HostMonitor").Bind(o);
        Assert.NotEmpty(o.Validate());
        Assert.Empty(new HostMonitorOptions().Validate());
    }
}
