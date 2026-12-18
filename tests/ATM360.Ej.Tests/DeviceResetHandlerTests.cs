using Atm360.RemoteOperations;
using Atm360.RemoteOperations.Agent;
using Xunit;

namespace Atm360.Ej.Tests;

public class DeviceResetHandlerTests
{
    private static readonly DeviceFacts Safe = new(true, true, true, true, true, true);

    private static HandlerContext Ctx(string deviceClass) => new(Guid.NewGuid(), Guid.NewGuid(), "ATM001", new Dictionary<string, string> { ["deviceClass"] = deviceClass });

    [Fact]
    public async Task A_simulated_reset_succeeds_only_when_every_precondition_holds_and_says_so()
    {
        var a = new SimulatedResetAdapter();
        var r = await new DeviceResetHandler(Safe, a).HandleAsync(Ctx("PTR"), default);
        Assert.True(r.Success);
        Assert.StartsWith("SIMULATION", r.Summary);
        Assert.Equal(["PTR"], a.Calls);
    }

    [Fact]
    public async Task Unknown_state_or_any_unsafe_fact_refuses_and_the_adapter_is_never_called()
    {
        var a = new SimulatedResetAdapter();
        foreach (var f in new[] { new DeviceFacts(null, null, null, null, null, null), Safe with { NoCashActivity = false }, Safe with { NoCardHeld = null }, Safe with { AtmOutOfService = false } })
        {
            var r = await new DeviceResetHandler(f, a).HandleAsync(Ctx("CDM"), default);
            Assert.False(r.Success);
            Assert.Contains("refused", r.Error);
        }

        Assert.Empty(a.Calls);
    }

    [Theory]
    [InlineData("cdm")]
    [InlineData("ATM")]
    [InlineData("")]
    public async Task An_unknown_device_class_is_refused(string deviceClass)
    {
        var r = await new DeviceResetHandler(Safe).HandleAsync(Ctx(deviceClass), default);
        Assert.False(r.Success);
    }

    [Fact]
    public void The_agent_registry_accepts_the_handler_so_enabling_it_cannot_stop_the_agent_starting()
    {
        var registry = new CommandHandlerRegistry(CommandCatalogue.Default, [new DeviceResetHandler(Safe)]);
        Assert.NotNull(registry);
    }
}
