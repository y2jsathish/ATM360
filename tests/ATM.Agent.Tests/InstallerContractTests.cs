using Atm360.Agent;
using Atm360.Monitoring;
using Atm360.Xfs;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ATM.Agent.Tests;

/// <summary>
/// The installer checks a site file with <c>ATM360.Agent.exe --validate-config --config-file=PATH</c>, so these tests pin that contract: the file named is
/// the one validated, a bad file gives exit code 78 with every problem listed, and a missing file is not silently ignored.
/// </summary>
public class ConfigFileValidationTests
{
    private static async Task<(int Code, string Output)> Run(params string[] args)
    {
        var w = new StringWriter();
        var code = await AgentProgram.RunAsync(args, w);
        return (code, w.ToString());
    }

    private const string Dn200V = """
        {
          "Agent": { "AgentId": "DN200V-LAB" },
          "Monitoring": { "Devices": [
            { "DeviceId": "DN200V-IDC", "AtmId": "DN200V-LAB", "DeviceClass": "CardReader",    "LogicalName": "DN_SecDipCardRdr" },
            { "DeviceId": "DN200V-CDM", "AtmId": "DN200V-LAB", "DeviceClass": "CashDispenser", "LogicalName": "DN_CdmRm4V" },
            { "DeviceId": "DN200V-CIM", "AtmId": "DN200V-LAB", "DeviceClass": "CashAcceptor",  "LogicalName": "DN_CimRm4V" },
            { "DeviceId": "DN200V-PTR", "AtmId": "DN200V-LAB", "DeviceClass": "ReceiptPrinter","LogicalName": "DN_PtrRcpt" },
            { "DeviceId": "DN200V-SIU", "AtmId": "DN200V-LAB", "DeviceClass": "Siu",           "LogicalName": "DN_SystemCtrlInt" } ] }
        }
        """;

    [Fact]
    public void Config_file_argument_is_read_case_insensitively_and_made_absolute()
    {
        Assert.Null(AgentComposition.ConfigFileFromArgs([]));
        Assert.Null(AgentComposition.ConfigFileFromArgs(["--config-file="]));
        Assert.Equal(Path.GetFullPath("x.json"), AgentComposition.ConfigFileFromArgs(["--CONFIG-FILE=x.json"]));
        Assert.Equal(Path.Combine(Path.GetTempPath(), "a b", "c.json"), AgentComposition.ConfigFileFromArgs([$"--config-file=\"{Path.Combine(Path.GetTempPath(), "a b", "c.json")}\""]));
    }

    [Fact]
    public async Task The_DN200V_lab_configuration_is_accepted()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "site.json");
        await File.WriteAllTextAsync(file, Dn200V);
        var r = await Run("--validate-config", $"--config-file={file}", $"--Agent:DataDirectory={Path.Combine(dir.Path, "data")}");
        Assert.Equal(0, r.Code);
    }

    [Theory]
    [InlineData("CashInModule")]
    [InlineData("Printer")]
    [InlineData("SensorsAndIndicators")]
    public async Task Device_classes_that_the_installer_dry_run_once_accepted_are_rejected_with_the_list_of_valid_ones(string deviceClass)
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "site.json");
        await File.WriteAllTextAsync(file, Dn200V.Replace("\"Siu\"", $"\"{deviceClass}\""));
        var r = await Run("--validate-config", $"--config-file={file}", $"--Agent:DataDirectory={Path.Combine(dir.Path, "data")}");
        Assert.Equal(AgentExitCodes.Configuration, r.Code);
        Assert.Contains(deviceClass, r.Output);
        Assert.Contains("CardReader, CashDispenser, CashRecycler, ReceiptPrinter, PinPad, Siu, Other, CashAcceptor", r.Output);
    }

    [Fact]
    public async Task Missing_logical_name_and_duplicate_device_ids_are_both_reported()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "site.json");
        await File.WriteAllTextAsync(file, Dn200V.Replace("\"DN_PtrRcpt\"", "\"\"").Replace("DN200V-SIU", "DN200V-IDC"));
        var r = await Run("--validate-config", $"--config-file={file}", $"--Agent:DataDirectory={Path.Combine(dir.Path, "data")}");
        Assert.Equal(AgentExitCodes.Configuration, r.Code);
        Assert.Contains("LogicalName", r.Output);
        Assert.Contains("used more than once", r.Output);
    }

    [Fact]
    public async Task A_device_that_names_a_different_ATM_than_the_agent_is_rejected()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "site.json");
        await File.WriteAllTextAsync(file, Dn200V.Replace("\"AtmId\": \"DN200V-LAB\", \"DeviceClass\": \"Siu\"", "\"AtmId\": \"OTHER-ATM\", \"DeviceClass\": \"Siu\""));
        var r = await Run("--validate-config", $"--config-file={file}", $"--Agent:DataDirectory={Path.Combine(dir.Path, "data")}");
        Assert.Equal(AgentExitCodes.Configuration, r.Code);
        Assert.Contains("differs from Agent:AgentId", r.Output);
    }

    [Fact]
    public async Task A_missing_config_file_is_an_error_and_not_a_silent_default()
    {
        using var dir = new TempDir();
        var r = await Run("--validate-config", $"--config-file={Path.Combine(dir.Path, "nope.json")}", $"--Agent:DataDirectory={dir.Path}");
        Assert.Equal(AgentExitCodes.Configuration, r.Code);
        Assert.Contains("does not exist", r.Output);
    }

    [Fact]
    public async Task A_file_that_is_not_json_is_a_configuration_error_not_a_crash()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "site.json");
        await File.WriteAllTextAsync(file, "{ not json");
        var r = await Run("--validate-config", $"--config-file={file}", $"--Agent:DataDirectory={dir.Path}");
        Assert.Equal(AgentExitCodes.Configuration, r.Code);
    }
}

public class HealthDiagnosticsTests
{
    private sealed class Health(HealthReport? last) : IAgentHealthState
    {
        public HealthReport? Last => last;

        public HealthStatus Overall => last?.Status ?? HealthStatus.Degraded;
    }

    private static DeviceStateEntry Dev(string id, DeviceLinkState link, DateTimeOffset? ok = null) => FakeDevices.Entry(id, link) with { LastSuccessUtc = ok };

    [Fact]
    public void Before_the_first_health_evaluation_health_is_Unknown_with_a_reason_and_nothing_is_claimed_about_hardware()
    {
        var d = AgentStatusProvider.BuildDiagnostics("Running", [Dev("a", DeviceLinkState.Connecting)], null, new Health(null));
        Assert.True(d.AgentRunning);
        Assert.False(d.XfsManagerConnected);
        Assert.Equal("Unknown", d.HealthStatus);
        Assert.Contains("first health evaluation", d.HealthReason);
        Assert.Equal(0, d.ConnectedDevices);
        Assert.Equal(1, d.PendingDevices);
        Assert.Null(d.LastSuccessfulStatusRead);
        Assert.Null(d.LastEventReceived);
        Assert.Equal("Starting", d.MonitoringLevel);
    }

    [Fact]
    public void Counts_come_from_the_device_states_and_the_monitoring_level_follows_them()
    {
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 5, TimeSpan.Zero);
        var xfs = new XfsSummary(true, 3, 0, 0, RegisteredSessions: 3, EventsReceived: 9, LastEventUtc: t);
        var report = new HealthReport(new Dictionary<string, HealthReportEntry>(), HealthStatus.Healthy, TimeSpan.Zero);

        var all = AgentStatusProvider.BuildDiagnostics("Running", [Dev("a", DeviceLinkState.Connected, t), Dev("b", DeviceLinkState.Connected, t)], xfs, new Health(report));
        Assert.Equal("Operational", all.MonitoringLevel);
        Assert.Equal(2, all.ConnectedDevices);
        Assert.Equal(t, all.LastSuccessfulStatusRead);
        Assert.Equal(3, all.RegisteredEventSubscriptions);
        Assert.Equal(t, all.LastEventReceived);
        Assert.Equal("Healthy", all.HealthStatus);

        var some = AgentStatusProvider.BuildDiagnostics("Running", [Dev("a", DeviceLinkState.Connected, t), Dev("b", DeviceLinkState.Unreachable)], xfs, new Health(report));
        Assert.Equal("Partial", some.MonitoringLevel);
        Assert.Equal(new[] { "b" }, some.FailedDeviceIds);

        var none = AgentStatusProvider.BuildDiagnostics("Running", [Dev("a", DeviceLinkState.Unreachable), Dev("b", DeviceLinkState.Misconfigured)], xfs, new Health(report));
        Assert.Equal("Failed", none.MonitoringLevel);
        Assert.Equal(2, none.FailedDevices);

        Assert.Equal("NotConfigured", AgentStatusProvider.BuildDiagnostics("Running", [], null, new Health(null)).MonitoringLevel);
    }

    [Fact]
    public async Task Devices_that_have_not_been_read_yet_are_not_healthy()
    {
        var ctx = new HealthCheckContext();
        var connecting = new FakeDevices(Dev("a", DeviceLinkState.Connecting), Dev("b", DeviceLinkState.Connecting));
        Assert.Equal(HealthStatus.Degraded, (await new DevicesHealthCheck(connecting).CheckHealthAsync(ctx)).Status);
        var mixed = new FakeDevices(Dev("a", DeviceLinkState.Connected), Dev("b", DeviceLinkState.Recovering));
        Assert.Equal(HealthStatus.Degraded, (await new DevicesHealthCheck(mixed).CheckHealthAsync(ctx)).Status);
        var ok = new FakeDevices(Dev("a", DeviceLinkState.Connected));
        Assert.Equal(HealthStatus.Healthy, (await new DevicesHealthCheck(ok).CheckHealthAsync(ctx)).Status);
    }

    [Fact] // CIM-012
    public async Task Four_working_devices_and_one_failed_CIM_is_degraded_with_the_exact_reason_and_the_other_four_stay_connected()
    {
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 5, TimeSpan.Zero);
        var xfs = new XfsSummary(true, 5, 0, 0, RegisteredSessions: 5, EventsReceived: 9, LastEventUtc: t);
        var cim = Dev("DN200V-CIM", DeviceLinkState.Misconfigured) with { LastError = "XFS WFSGetInfo failed: InvalidCategory (-19). Check DeviceClass." };
        var all = new[] { Dev("IDC", DeviceLinkState.Connected, t), Dev("CDM", DeviceLinkState.Connected, t), Dev("PTR", DeviceLinkState.Connected, t), Dev("SIU", DeviceLinkState.Connected, t), cim };

        var d = AgentStatusProvider.BuildDiagnostics("Running", all, xfs, new Health(null));
        Assert.True(d.AgentRunning);
        Assert.True(d.XfsManagerConnected);
        Assert.Equal(5, d.ConfiguredDevices);
        Assert.Equal(4, d.ConnectedDevices);
        Assert.Equal(1, d.FailedDevices);
        Assert.Equal("Partial", d.MonitoringLevel);
        Assert.Contains("InvalidCategory", d.FailedDeviceReasons!["DN200V-CIM"]);

        var check = await new DevicesHealthCheck(new FakeDevices(all)).CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Degraded, check.Status);
        Assert.Contains("DN200V-CIM: XFS WFSGetInfo failed: InvalidCategory", check.Description);

        // all five reading: not degraded, no failures
        var ok = all.Take(4).Append(Dev("CIM", DeviceLinkState.Connected, t)).ToArray();
        var good = AgentStatusProvider.BuildDiagnostics("Running", ok, xfs, new Health(null));
        Assert.Equal(5, good.ConnectedDevices);
        Assert.Equal(0, good.FailedDevices);
        Assert.Equal("Operational", good.MonitoringLevel);
    }
}
