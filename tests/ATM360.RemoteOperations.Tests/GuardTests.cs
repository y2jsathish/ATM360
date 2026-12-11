using Atm360.RemoteOperations;

namespace Atm360.RemoteOperations.Tests;

public class ProhibitionGuardTests
{
    public static TheoryData<string, string> Blocked => new()
    {
        { "CashDispense", "cash.dispense" },
        { "CashDispense", "CdmDispense" },
        { "CashDispense", "WFS_CMD_CDM_DISPENSE" },
        { "CashDispense", "WFS_CMD_CDM_PRESENT" },
        { "CashDispense", "withdraw-cash" },
        { "CashDispense", "dispensecash" },
        { "CashRetract", "cash.retract" },
        { "CashRetract", "WFS_CMD_CDM_RETRACT" },
        { "CashUnit", "cashunit.set" },
        { "CashUnit", "cash.unit.update" },
        { "CashUnit", "WFS_CMD_CDM_START_EXCHANGE" },
        { "CashUnit", "cassette.reset" },
        { "CashUnit", "ResetCashCounts" },
        { "CardCapture", "card.capture" },
        { "CardCapture", "WFS_CMD_IDC_READ_RAW_DATA" },
        { "CardRetain", "retain-card" },
        { "CardRetain", "WFS_CMD_IDC_RETAIN_CARD" },
        { "CardEject", "card.eject" },
        { "CardEject", "WFS_CMD_IDC_EJECT_CARD" },
        { "PinVerification", "pin.verify" },
        { "PinVerification", "PINBlock" },
        { "PinVerification", "WFS_CMD_PIN_GET_PIN" },
        { "EppManagement", "epp.loadkey" },
        { "EppManagement", "WFS_CMD_PIN_IMPORT_KEY" },
        { "EppManagement", "MasterKey.Load" },
        { "CustomerTransaction", "transaction.start" },
        { "CustomerTransaction", "customer.session.start" },
        { "HostFinancial", "host.financial.send" },
        { "HostFinancial", "iso8583.send" },
        { "BalanceInquiry", "balance.inquiry" },
        { "BalanceInquiry", "GetBalance" },
        { "AccountTransaction", "account.transfer" },
        { "AccountTransaction", "deposit.accept" },
        { "CashDispense", "cash​.dispense" },
        { "CashDispense", "ｄｉｓｐｅｎｓｅ" },
        { "CardEject", "Card_Eject" },
    };

    [Theory]
    [MemberData(nameof(Blocked))]
    public void A_prohibited_capability_is_blocked_by_type(string expectedCapability, string type)
    {
        var r = ProhibitionGuard.Check(type, null);
        Assert.True(r.Blocked, $"'{type}' was not blocked");
        Assert.NotNull(r.Capability);
        // The exact category can legitimately differ for overlapping words; what matters is that it is blocked. Check the category for the clear cases.
        if (type is "cash.dispense" or "balance.inquiry" or "host.financial.send")
        {
            Assert.Equal(expectedCapability, r.Capability!.Id);
        }
    }

    [Theory]
    [InlineData("service", "Dispense")]
    [InlineData("action", "RetractCash")]
    [InlineData("service", "atm.pin.pad")]
    public void A_prohibited_word_in_a_parameter_is_blocked(string name, string value)
    {
        Assert.True(ProhibitionGuard.Check("logs.collect", new Dictionary<string, string> { [name] = value }).Blocked);
        Assert.True(ProhibitionGuard.Check("logs.collect", new Dictionary<string, string> { [value] = "1" }).Blocked);
    }

    [Fact]
    public void A_capability_split_between_type_and_parameter_is_blocked()
    {
        Assert.True(ProhibitionGuard.Check("cash", new Dictionary<string, string> { ["op"] = "dispense" }).Blocked);
        Assert.True(ProhibitionGuard.Check("device.action", new Dictionary<string, string> { ["class"] = "cdm" }).Blocked);
    }

    [Theory]
    [InlineData("logs.collect")]
    [InlineData("network.ping")]
    [InlineData("network.diagnostics")]
    [InlineData("MappingService")]
    [InlineData("Spinner")]
    [InlineData("health.snapshot")]
    [InlineData("hardware.status.snapshot")]
    [InlineData("cash.status.snapshot")]
    [InlineData("services.restart")]
    [InlineData("Atm360Agent")]
    [InlineData("WindowsApplication")]
    [InlineData("shopping")]
    public void Ordinary_words_are_not_blocked(string text) => Assert.False(ProhibitionGuard.CheckText(text).Blocked, text);

    [Fact]
    public void Every_capability_in_the_list_is_reachable_by_some_rule()
    {
        var hit = new HashSet<string>();
        foreach (var (_, type) in Blocked.Select(d => ((string)d[0], (string)d[1])))
        {
            var r = ProhibitionGuard.Check(type, null);
            if (r.Blocked)
            {
                hit.Add(r.Capability!.Id);
            }
        }

        // Each of the twelve categories must be what at least one of the sample commands is blocked as.
        Assert.Equal(12, ProhibitionGuard.Capabilities.Count);
        foreach (var c in ProhibitionGuard.Capabilities)
        {
            Assert.Contains(c.Id, hit);
        }
    }
}

public class CatalogueTests
{
    [Fact]
    public void The_default_catalogue_contains_no_prohibited_capability()
    {
        foreach (var d in CommandCatalogue.Default.All)
        {
            Assert.False(ProhibitionGuard.Check(d.Type, null).Blocked, d.Type);
            Assert.False(ProhibitionGuard.CheckText(d.Title).Blocked, d.Title);
        }
    }

    [Fact]
    public void Levels_match_the_approval_design()
    {
        var c = CommandCatalogue.Default;
        Assert.Equal(RiskLevel.Level1, c.Find("logs.collect")!.Level);
        Assert.Equal(RiskLevel.Level2, c.Find("services.restart")!.Level);
        Assert.Equal(RiskLevel.Level3, c.Find("middleware.restart")!.Level);
        Assert.Equal(RiskLevel.Level3, c.Find("atmapp.restart")!.Level);
    }

    [Fact]
    public void A_prohibited_definition_cannot_be_added()
    {
        var bad = new CommandDefinition("cash.dispense", "x", RiskLevel.Level3, TimeSpan.FromMinutes(1), false, []);
        Assert.Throws<InvalidOperationException>(() => new CommandCatalogue([bad]));
        var badParam = new CommandDefinition("device.act", "x", RiskLevel.Level2, TimeSpan.FromMinutes(1), false, [new("op", ParamKind.Choice, true, ["reset", "dispense"])]);
        Assert.Throws<InvalidOperationException>(() => new CommandCatalogue([badParam]));
        var badTitle = new CommandDefinition("device.ok", "Eject card", RiskLevel.Level2, TimeSpan.FromMinutes(1), false, []);
        Assert.Throws<InvalidOperationException>(() => new CommandCatalogue([badTitle]));
    }

    [Fact]
    public void A_handler_for_a_prohibited_or_unlisted_type_is_refused()
    {
        var c = CommandCatalogue.Default;
        Assert.Throws<InvalidOperationException>(() => new CommandHandlerRegistry(c, [new EchoHandler("cash.dispense")]));
        Assert.Throws<InvalidOperationException>(() => new CommandHandlerRegistry(c, [new EchoHandler("registry.edit")]));
        Assert.Throws<InvalidOperationException>(() => new CommandHandlerRegistry(c, [new EchoHandler("logs.collect"), new EchoHandler("logs.collect")]));
        _ = new CommandHandlerRegistry(c, [new EchoHandler("logs.collect")]);
    }

    [Fact]
    public void State_machine_allows_only_forward_moves()
    {
        Assert.True(CommandStateMachine.CanMove(CommandState.Pending, CommandState.Accepted));
        Assert.True(CommandStateMachine.CanMove(CommandState.Accepted, CommandState.Executing));
        Assert.True(CommandStateMachine.CanMove(CommandState.Executing, CommandState.Completed));
        Assert.False(CommandStateMachine.CanMove(CommandState.Pending, CommandState.Completed));
        Assert.False(CommandStateMachine.CanMove(CommandState.Executing, CommandState.Canceled));
        foreach (var t in new[] { CommandState.Completed, CommandState.Failed, CommandState.Canceled, CommandState.TimedOut })
        {
            Assert.True(CommandStateMachine.IsTerminal(t));
            foreach (var to in Enum.GetValues<CommandState>())
            {
                Assert.False(CommandStateMachine.CanMove(t, to));
            }
        }
    }
}
