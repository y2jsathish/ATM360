using Atm360.Agent;
using Atm360.Devices;
using Atm360.Monitoring;

namespace Atm360.Agent.Tests;

public sealed class AtmIdDefaultTests
{
    [Fact]
    public void Devices_without_an_AtmId_get_the_agent_id_and_devices_with_one_keep_it()
    {
        var o = new MonitoringOptions();
        o.Devices.Add(new DeviceDescriptor { DeviceId = "CARD", DeviceClass = DeviceClass.CardReader, LogicalName = "IDC" });
        o.Devices.Add(new DeviceDescriptor { DeviceId = "CASH", DeviceClass = DeviceClass.CashDispenser, LogicalName = "CDM", AtmId = "ATM-9" });

        AgentComposition.DefaultAtmId(o, "ADB0XXXX");

        Assert.Equal("ADB0XXXX", o.Devices[0].AtmId);
        Assert.Equal("ATM-9", o.Devices[1].AtmId);
    }
}

public sealed class XfsLogicalNameAuditTests
{
    [Fact]
    public void A_configured_name_missing_from_the_registry_is_reported_and_matching_is_case_insensitive()
    {
        var messages = XfsLogicalNameAudit.Check(["CASH", "Card", "TYPO"], ["card", "CASH"]);
        Assert.Single(messages);
        Assert.Contains("TYPO", messages[0], StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_registry_gives_one_message_and_no_devices_give_none()
    {
        Assert.Single(XfsLogicalNameAudit.Check(["CASH"], []));
        Assert.Empty(XfsLogicalNameAudit.Check([], ["CASH"]));
    }
}
