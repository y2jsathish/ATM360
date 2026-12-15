using Atm360.Xfs.Platform.Registry;
using Atm360.Xfs.Platform.Configuration;
using Microsoft.Extensions.Configuration;

namespace Atm360.Agent.Tests;

public sealed class XfsPlatformCompositionTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void Defaults_keep_the_ProBase_location()
    {
        var o = AgentComposition.BindXfsPlatform(Config());

        Assert.Contains(@"C:\ProBase\bin\msxfs.dll", o.AdditionalDllPaths);
        Assert.Empty(XfsPlatformOptionsValidator.Validate(o));
    }

    [Fact]
    public void The_old_LibraryPath_key_is_still_read_and_DllPath_wins_when_both_are_set()
    {
        Assert.Equal(@"D:\old\msxfs.dll", AgentComposition.BindXfsPlatform(Config(("Xfs:LibraryPath", @"D:\old\msxfs.dll"))).DllPath);
        Assert.Equal(@"D:\new\msxfs.dll", AgentComposition.BindXfsPlatform(Config(("Xfs:LibraryPath", @"D:\old\msxfs.dll"), ("Xfs:DllPath", @"D:\new\msxfs.dll"))).DllPath);
    }

    [Fact]
    public void A_configured_list_replaces_the_default_list()
    {
        var o = AgentComposition.BindXfsPlatform(Config(("Xfs:AdditionalDllPaths:0", @"E:\x\msxfs.dll")));

        Assert.Equal([@"E:\x\msxfs.dll"], o.AdditionalDllPaths);
    }

    [Fact]
    public void Bad_xfs_settings_are_reported_by_the_configuration_validator()
    {
        var errors = ConfigurationValidator.Validate(Config(("Xfs:VendorOverride", "Fujitsu"), ("Xfs:DiscoveryMode", "Configured")));

        Assert.Contains(errors, e => e.Contains("VendorOverride", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("DllPath is required", StringComparison.Ordinal));
    }
}

public sealed class CimConfigurationTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void Cash_unit_reading_is_on_by_default_and_nothing_is_confirmed()
    {
        var o = new Atm360.Devices.Vendors.VendorAdapterOptions();

        AgentComposition.ApplyCim(o, Config());

        Assert.True(o.Policy.Cim.ReadCashUnits);
        Assert.True(o.Policy.Cim.ReadNoteTypes);
        Assert.Empty(o.Policy.Cim.ConfirmedUnits);
    }

    [Fact]
    public void The_switches_and_the_operator_confirmed_units_bind_from_configuration()
    {
        var o = new Atm360.Devices.Vendors.VendorAdapterOptions();

        AgentComposition.ApplyCim(o, Config(
            ("Xfs:Cim:ReadCashUnits", "false"),
            ("Xfs:Cim:ReadNoteTypes", "false"),
            ("Xfs:Cim:ConfirmedUnits:0:LogicalNumber", "8"),
            ("Xfs:Cim:ConfirmedUnits:0:PhysicalUnitId", "69737"),
            ("Xfs:Cim:ConfirmedUnits:0:Currency", "AED"),
            ("Xfs:Cim:ConfirmedUnits:0:Denomination", "100"),
            ("Xfs:Cim:ConfirmedUnits:1:LogicalNumber", "not-a-number")));

        Assert.False(o.Policy.Cim.ReadCashUnits);
        Assert.False(o.Policy.Cim.ReadNoteTypes);
        var c = Assert.Single(o.Policy.Cim.ConfirmedUnits);   // the malformed entry is ignored, not guessed
        Assert.Equal((8, "69737", "AED", 100L), (c.LogicalNumber, c.PhysicalUnitId, c.Currency, c.Denomination));
    }
}

public sealed class DeviceDiscoveryReportTests
{
    private static XfsRegistryHiveView View(params (string Name, string Class)[] services) =>
        new("HKU .DEFAULT", "64-bit", true, [.. services.Select(s => new XfsLogicalServiceEntry(s.Name, s.Class, "Provider", null, null, null))], []);

    [Fact]
    public void Lists_services_once_and_offers_a_snippet_with_the_mapped_class()
    {
        var text = DeviceDiscoveryReport.Render([View(("DN_CardReader", "IDC"), ("DN_Cash", "CDM30")), View(("dn_cardreader", "IDC"))], "diebold-nixdorf");

        Assert.Contains("2 logical service(s) found", text, StringComparison.Ordinal);
        Assert.Contains("\"LogicalName\": \"DN_CardReader\", \"DeviceClass\": \"CardReader\"", text, StringComparison.Ordinal);
        Assert.Contains("\"LogicalName\": \"DN_Cash\", \"DeviceClass\": \"CashDispenser\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Classes_the_agent_does_not_monitor_are_named_but_not_offered()
    {
        var text = DeviceDiscoveryReport.Render([View(("Cam1", "CAM"))], "generic");

        Assert.Contains("Not offered", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"LogicalName\": \"Cam1\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_registry_says_so()
    {
        Assert.Contains("No XFS logical services", DeviceDiscoveryReport.Render([View()], "generic"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("IDC", "CardReader")]
    [InlineData("CDM30", "CashDispenser")]
    [InlineData("ptr", "ReceiptPrinter")]
    [InlineData("PIN", "PinPad")]
    [InlineData("SIU", "Siu")]
    [InlineData("CAM", null)]
    public void Class_text_maps_to_device_class(string text, string? expected) => Assert.Equal(expected, DeviceDiscoveryReport.ClassFor(text));
}
