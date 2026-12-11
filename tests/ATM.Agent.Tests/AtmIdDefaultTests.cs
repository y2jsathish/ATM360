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
