using Atm360.RemoteOperations;
using Xunit;

namespace Atm360.RemoteOperations.Tests;

public class DeviceResetTests
{
    private static DeviceFacts Safe => new(true, true, true, true, true, true);

    [Fact]
    public async Task Safe_state_simulation_succeeds_and_calls_the_adapter_once()
    {
        var a = new SimulatedResetAdapter();
        var r = await DeviceReset.RunAsync(new("CDM", true, "Simulated"), Safe, a, default);
        Assert.Equal(ResetVerdict.Done, r.Verdict);
        Assert.Single(a.Calls);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    public async Task Any_false_or_unknown_precondition_refuses_and_never_touches_the_adapter(int which)
    {
        foreach (var bad in new bool?[] { false, null })
        {
            var f = which switch
            {
                0 => Safe with { AtmOutOfService = bad },
                1 => Safe with { NoActiveTransaction = bad },
                2 => Safe with { NoCashActivity = bad },
                3 => Safe with { NoCardHeld = bad },
                4 => Safe with { NoMaintenanceSession = bad },
                _ => Safe with { DeviceStateKnown = bad },
            };
            var a = new SimulatedResetAdapter();
            var r = await DeviceReset.RunAsync(new("IDC", true, "Simulated"), f, a, default);
            Assert.Equal(ResetVerdict.Refused, r.Verdict);
            Assert.Empty(a.Calls);
        }
    }

    [Theory]
    [InlineData("idc")] [InlineData("ATM")] [InlineData("")] [InlineData("IDC;calc")]
    public void Other_device_classes_are_refused(string c) => Assert.NotNull(DeviceReset.Preconditions(c, Safe));

    [Fact]
    public async Task A_real_reset_on_a_vendor_adapter_is_not_approved()
    {
        var r = await DeviceReset.RunAsync(new("PTR", false, "DieboldNixdorf"), Safe, new NotApprovedResetAdapter("DieboldNixdorf"), default);
        Assert.Equal(ResetVerdict.NotApproved, r.Verdict);
    }

    [Fact]
    public async Task Simulated_and_real_modes_cannot_be_crossed()
    {
        Assert.Equal(ResetVerdict.Refused, (await DeviceReset.RunAsync(new("SIU", false, "x"), Safe, new SimulatedResetAdapter(), default)).Verdict);
        Assert.Equal(ResetVerdict.Refused, (await DeviceReset.RunAsync(new("SIU", true, "x"), Safe, new NotApprovedResetAdapter("NCR"), default)).Verdict);
    }
}

public class DeviceResetCommandTests
{
    [Fact]
    public void The_command_is_in_the_catalogue_as_a_high_risk_choice_of_the_five_classes_and_passes_the_guard()
    {
        var def = CommandCatalogue.Default.Find("device.reset");
        Assert.NotNull(def);
        Assert.Equal(RiskClass.High, RiskClassifier.For(def!));
        Assert.Equal(ProhibitionGuard.ResetDeviceClasses, def.Parameters.Single().Allowed);
        Assert.Contains("SIMULATION", def.Title);
        foreach (var c in ProhibitionGuard.ResetDeviceClasses) { Assert.False(ProhibitionGuard.Check("device.reset", new Dictionary<string, string> { ["deviceClass"] = c }).Blocked); }
    }
}
