using Atm360.Agent;
using Atm360.Monitoring;
using Atm360.Devices;
using Atm360.EventProcessing;

namespace ATM.Agent.Tests;

public class CommandLineTests
{
    [Theory]
    [InlineData(new string[0], AgentCommand.Run)]
    [InlineData(new[] { "--console" }, AgentCommand.Run)]
    [InlineData(new[] { "--validate-config" }, AgentCommand.ValidateConfig)]
    [InlineData(new[] { "--VERSION" }, AgentCommand.Version)]
    [InlineData(new[] { "--help" }, AgentCommand.Help)]
    [InlineData(new[] { "--discover-devices" }, AgentCommand.DiscoverDevices)]
    [InlineData(new[] { "--Agent:AgentId=ATM1", "--validate-config" }, AgentCommand.ValidateConfig)]
    public void Known_switches(string[] args, AgentCommand expected)
    {
        Assert.Equal(expected, AgentCommandLine.Parse(args, out var error));
        Assert.Null(error);
    }

    [Theory]
    [InlineData("install")]
    [InlineData("--flag")]
    [InlineData("-x")]
    public void Unknown_arguments_are_a_usage_error(string arg)
    {
        AgentCommandLine.Parse([arg], out var error);
        Assert.NotNull(error);
    }
}

public class ConfigurationValidatorTests
{
    private static IReadOnlyList<string> Check(params (string, string?)[] extra)
    {
        using var d = new TempDir();
        return ConfigurationValidator.Validate(Cfg.Valid(d.Path, extra));
    }

    private static (string, string?)[] Device(int i, string id, string? logical, string cls = "CashDispenser") =>
    [
        ($"Monitoring:Devices:{i}:DeviceId", id),
        ($"Monitoring:Devices:{i}:LogicalName", logical),
        ($"Monitoring:Devices:{i}:DeviceClass", cls),
    ];

    [Fact]
    public void A_minimal_configuration_with_devices_is_valid()
    {
        Assert.Empty(Check([.. Device(0, "CDM1", "CashDispenser1"), .. Device(1, "IDC1", "CardReader1", "CardReader")]));
    }

    [Fact]
    public void Every_problem_is_reported_at_once()
    {
        var errors = Check(
            [
                .. Device(0, "CDM1", "CashDispenser1"),
                .. Device(1, "CDM1", ""),
                ("Monitoring:DefaultPollInterval", "00:00:00"),
                ("EventProcessing:NormalQueueCapacity", "0"),
                ("Agent:HeartbeatInterval", "00:00:00"),
            ]);
        Assert.Contains(errors, e => e.Contains("used more than once"));
        Assert.Contains(errors, e => e.Contains("LogicalName"));
        Assert.Contains(errors, e => e.Contains("DefaultPollInterval"));
        Assert.Contains(errors, e => e.Contains("queue capacities"));
        Assert.Contains(errors, e => e.Contains("HeartbeatInterval"));
    }

    [Fact]
    public void A_value_that_cannot_be_parsed_is_reported_instead_of_crashing()
    {
        var errors = Check([.. Device(0, "CDM1", "x", "Toaster")]);
        Assert.Contains(errors, e => e.Contains("DeviceClass 'Toaster'"));
    }

    [Fact]
    public void A_filter_rule_the_binder_cannot_read_is_not_silently_dropped()
    {
        var errors = Check(
            ("EventProcessing:FilterRules:0:Name", "x"),
            ("EventProcessing:FilterRules:0:Action", "Banish"));
        Assert.Contains(errors, e => e.Contains("FilterRules"));
    }

    [Fact]
    public void An_unwritable_data_directory_is_reported()
    {
        using var d = new TempDir();
        var file = Path.Combine(d.Path, "afile");
        File.WriteAllText(file, "x");
        var errors = ConfigurationValidator.Validate(Cfg.Of(("Agent:DataDirectory", file)));
        Assert.Contains(errors, e => e.Contains("not writable"));
    }

    [Fact]
    public void Inconsistent_disk_and_backoff_settings_are_reported()
    {
        var errors = Check(("Agent:DiskCriticalBytes", "1000"), ("Agent:DiskLowBytes", "10"), ("Monitoring:RecoveryInitialBackoff", "00:01:00"), ("Monitoring:RecoveryMaxBackoff", "00:00:10"));
        Assert.Contains(errors, e => e.Contains("DiskCriticalBytes"));
        Assert.Contains(errors, e => e.Contains("RecoveryMaxBackoff"));
    }
}

public class BindingTests
{
    [Fact]
    public void Devices_poll_intervals_and_critical_classes_bind_and_a_list_replaces_the_default()
    {
        var c = Cfg.Of(
            ("Monitoring:Devices:0:DeviceId", "CDM1"),
            ("Monitoring:Devices:0:AtmId", "ATM7"),
            ("Monitoring:Devices:0:LogicalName", "CashDispenser1"),
            ("Monitoring:Devices:0:DeviceClass", "CashDispenser"),
            ("Monitoring:Devices:0:Vendor", "NCR"),
            ("Monitoring:PollIntervals:Siu", "00:00:03"),
            ("Monitoring:CriticalDeviceClasses:0", "CashDispenser"));
        var m = AgentComposition.BindMonitoring(c);
        var d = Assert.Single(m.Devices);
        Assert.Equal("ATM7", d.AtmId);
        Assert.Equal(VendorType.NCR, d.Vendor);
        Assert.Equal(TimeSpan.FromSeconds(3), m.PollIntervals[DeviceClass.Siu]);
        Assert.Equal(TimeSpan.FromSeconds(60), m.PollIntervals[DeviceClass.PinPad]); // untouched default
        Assert.Equal([DeviceClass.CashDispenser], m.CriticalDeviceClasses);
    }

    [Fact]
    public void Event_processing_settings_bind_filter_rules_replace_the_default_and_the_journal_defaults_under_the_data_directory()
    {
        var c = Cfg.Of(
            ("Agent:AgentId", "ATM0042"),
            ("Agent:DataDirectory", "/data/atm360"),
            ("EventProcessing:DedupWindow", "00:00:05"),
            ("EventProcessing:FilterRules:0:Name", "drop-ptr-info"),
            ("EventProcessing:FilterRules:0:Action", "Exclude"),
            ("EventProcessing:FilterRules:0:DeviceClass", "ReceiptPrinter"),
            ("EventProcessing:FilterRules:0:MaxSeverity", "Info"),
            ("EventProcessing:Catalog:0:EventClass", "Service"),
            ("EventProcessing:Catalog:0:RawEventId", "7"),
            ("EventProcessing:Catalog:0:EventType", "CashUnitThreshold"),
            ("EventProcessing:JournalDirectory", ""));
        var agent = AgentComposition.BindAgent(c);
        var e = AgentComposition.BindEventProcessing(c, agent);
        Assert.Equal("ATM0042", e.AgentId);
        Assert.Equal(TimeSpan.FromSeconds(5), e.DedupWindow);
        var rule = Assert.Single(e.FilterRules);
        Assert.Equal("drop-ptr-info", rule.Name);
        Assert.Equal(FilterAction.Exclude, rule.Action);
        Assert.Equal(SeverityLevel.Info, rule.MaxSeverity);
        Assert.Equal("CashUnitThreshold", Assert.Single(e.Catalog).EventType);
        Assert.Equal(Path.Combine("/data/atm360", "journal"), e.JournalDirectory);
    }

    [Fact]
    public void Without_filter_rules_in_configuration_the_default_rule_stays()
    {
        var e = AgentComposition.BindEventProcessing(Cfg.Of(), new AgentOptions());
        Assert.Single(e.FilterRules);
    }

    [Fact]
    public void Defaults_for_an_empty_configuration()
    {
        var a = AgentComposition.BindAgent(Cfg.Of());
        Assert.Equal(Environment.MachineName, a.EffectiveAgentId);
        Assert.EndsWith("ATM360", a.EffectiveDataDirectory);
        Assert.Equal(Path.Combine(a.EffectiveDataDirectory, "heartbeat.json"), a.HeartbeatFilePath);
    }
}
