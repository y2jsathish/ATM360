using Atm360.Devices;
using Atm360.Monitoring;

namespace MonitoringTests;

public class EvaluatorTests
{
    private static MonitoredCondition[] Conditions(DeviceStatusSnapshot s) => [.. ConditionEvaluator.Evaluate(s).Select(f => f.Condition)];

    [Theory]
    [InlineData(DeviceState.Online, MonitoredCondition.Online)]
    [InlineData(DeviceState.Busy, MonitoredCondition.Online)]
    [InlineData(DeviceState.Offline, MonitoredCondition.Offline)]
    [InlineData(DeviceState.PoweredOff, MonitoredCondition.Offline)]
    [InlineData(DeviceState.NoDevice, MonitoredCondition.Offline)]
    [InlineData(DeviceState.HardwareError, MonitoredCondition.HardwareError)]
    [InlineData(DeviceState.UserError, MonitoredCondition.Warning)]
    [InlineData(DeviceState.FraudAttempt, MonitoredCondition.FraudSuspected)]
    [InlineData(DeviceState.PotentialFraud, MonitoredCondition.FraudSuspected)]
    [InlineData(DeviceState.Unknown, MonitoredCondition.Warning)]
    public void Device_state_maps_to_its_condition(DeviceState state, MonitoredCondition expected) =>
        Assert.Contains(expected, Conditions(S.Card(state)));

    [Theory]
    [InlineData(DeviceState.Offline)]
    [InlineData(DeviceState.PoweredOff)]
    [InlineData(DeviceState.NoDevice)]
    [InlineData(DeviceState.HardwareError)]
    public void A_device_that_is_down_is_out_of_service(DeviceState state) =>
        Assert.Contains(MonitoredCondition.OutOfService, Conditions(S.Card(state)));

    [Theory]
    [InlineData(DeviceState.Online)]
    [InlineData(DeviceState.Busy)]
    [InlineData(DeviceState.UserError)]
    public void A_working_device_is_not_out_of_service(DeviceState state) =>
        Assert.DoesNotContain(MonitoredCondition.OutOfService, Conditions(S.Card(state)));

    [Theory]
    [InlineData(DeviceSignal.MediaJam, MonitoredCondition.MechanicalError)]
    [InlineData(DeviceSignal.PaperJam, MonitoredCondition.MechanicalError)]
    [InlineData(DeviceSignal.CashUnitFault, MonitoredCondition.MechanicalError)]
    [InlineData(DeviceSignal.CashLow, MonitoredCondition.CashLow)]
    [InlineData(DeviceSignal.CashEmpty, MonitoredCondition.CashEmpty)]
    [InlineData(DeviceSignal.PaperLow, MonitoredCondition.PaperLow)]
    [InlineData(DeviceSignal.PaperOut, MonitoredCondition.PaperOut)]
    [InlineData(DeviceSignal.Tamper, MonitoredCondition.Tamper)]
    [InlineData(DeviceSignal.CabinetDoorOpen, MonitoredCondition.DoorOpen)]
    [InlineData(DeviceSignal.SafeDoorOpen, MonitoredCondition.SafeOpen)]
    [InlineData(DeviceSignal.FraudSuspected, MonitoredCondition.FraudSuspected)]
    [InlineData(DeviceSignal.VendorError, MonitoredCondition.HardwareError)]
    [InlineData(DeviceSignal.VendorWarning, MonitoredCondition.Warning)]
    [InlineData(DeviceSignal.UnrecognizedStatusCode, MonitoredCondition.Warning)]
    [InlineData(DeviceSignal.CashDataUnavailable, MonitoredCondition.Warning)]
    [InlineData(DeviceSignal.RetainBinHigh, MonitoredCondition.Warning)]
    [InlineData(DeviceSignal.RetainBinFull, MonitoredCondition.Warning)]
    [InlineData(DeviceSignal.TonerLow, MonitoredCondition.Warning)]
    [InlineData(DeviceSignal.TonerOut, MonitoredCondition.Warning)]
    [InlineData(DeviceSignal.EncryptorNotReady, MonitoredCondition.Warning)]
    public void Every_signal_maps_to_a_condition(DeviceSignal signal, MonitoredCondition expected) =>
        Assert.Contains(expected, Conditions(S.Card(DeviceState.Online, null, signal)));

    [Fact]
    public void Every_defined_signal_is_handled_so_a_new_signal_cannot_be_forgotten()
    {
        foreach (var signal in Enum.GetValues<DeviceSignal>())
        {
            var findings = ConditionEvaluator.Evaluate(S.Card(DeviceState.Online, null, signal));
            Assert.True(findings.Any(f => f.Condition != MonitoredCondition.Online), $"{signal} produced no condition");
        }
    }

    [Fact]
    public void Findings_are_distinct_per_condition_keep_the_highest_severity_and_are_ordered_worst_first()
    {
        var findings = ConditionEvaluator.Evaluate(S.Card(DeviceState.Online, null, DeviceSignal.TonerLow, DeviceSignal.RetainBinFull, DeviceSignal.Tamper));
        Assert.Equal(findings.Select(f => f.Condition).Distinct().Count(), findings.Count);
        Assert.Equal(SeverityLevel.Minor, findings.Single(f => f.Condition == MonitoredCondition.Warning).Severity);
        Assert.Equal(MonitoredCondition.Tamper, findings[0].Condition);
        Assert.Equal(findings.OrderByDescending(f => f.Severity).Select(f => f.Severity), findings.Select(f => f.Severity));
    }

    [Fact]
    public void A_dispenser_with_no_usable_denomination_is_out_of_service_even_though_it_is_online()
    {
        var units = new[] { S.Unit(1, 10, CashState.Empty), S.Unit(2, 20, CashState.Inoperative), S.Unit(3, 50, CashState.Missing) };
        Assert.Contains(MonitoredCondition.OutOfService, Conditions(S.Cdm(units: units)));
    }

    [Fact]
    public void One_usable_denomination_keeps_the_dispenser_in_service_and_two_units_of_one_denomination_count_once()
    {
        var oneLeft = new[] { S.Unit(1, 10, CashState.Empty), S.Unit(2, 20, CashState.Ok) };
        Assert.DoesNotContain(MonitoredCondition.OutOfService, Conditions(S.Cdm(units: oneLeft)));

        var twoCassettesOneDenom = new[] { S.Unit(1, 20, CashState.Empty), S.Unit(2, 20, CashState.Low) };
        Assert.DoesNotContain(MonitoredCondition.OutOfService, Conditions(S.Cdm(units: twoCassettesOneDenom)));
    }

    [Fact]
    public void Missing_cash_data_or_no_dispensing_units_never_raise_out_of_service()
    {
        Assert.DoesNotContain(MonitoredCondition.OutOfService, Conditions(S.Cdm(units: [], reported: false)));
        Assert.DoesNotContain(MonitoredCondition.OutOfService, Conditions(S.Cdm(units: [S.Unit(9, 0, CashState.Ok, 0, CassetteType.Reject)])));
        Assert.DoesNotContain(MonitoredCondition.OutOfService, Conditions(S.Cdm(units: [])));
    }

    [Fact]
    public void Printer_paper_out_is_not_out_of_service()
    {
        Assert.DoesNotContain(MonitoredCondition.OutOfService, Conditions(S.Printer(DeviceState.Online, DeviceSignal.PaperOut)));
    }
}

public class HealthTests
{
    private static HealthScore? Score(DeviceStatusSnapshot s) =>
        new DeviceHealthCalculator().Calculate(s, ConditionEvaluator.Evaluate(s));

    [Fact]
    public void A_clean_online_device_scores_100()
    {
        var s = Score(S.Card());
        Assert.Equal(100, s!.Value.Value);
        Assert.Equal(HealthState.Healthy, s.Value.State);
    }

    [Theory]
    [InlineData(DeviceSignal.PaperLow, 95)]
    [InlineData(DeviceSignal.CashLow, 90)]
    [InlineData(DeviceSignal.PaperJam, 75)]
    [InlineData(DeviceSignal.Tamper, 60)]
    public void Single_conditions_subtract_their_severity_penalty(DeviceSignal signal, int expected) =>
        Assert.Equal(expected, Score(S.Card(DeviceState.Online, null, signal))!.Value.Value);

    [Fact]
    public void Penalties_add_up_per_distinct_condition_and_never_go_below_zero()
    {
        var s = Score(S.Card(DeviceState.Online, null, DeviceSignal.Tamper, DeviceSignal.PaperJam, DeviceSignal.CashEmpty, DeviceSignal.SafeDoorOpen));
        Assert.Equal(0, s!.Value.Value);
        Assert.Equal(HealthState.Critical, s.Value.State);
    }

    [Fact]
    public void Two_signals_for_the_same_condition_are_penalised_once()
    {
        // MediaJam and PaperJam both mean MechanicalError
        Assert.Equal(75, Score(S.Card(DeviceState.Online, null, DeviceSignal.MediaJam, DeviceSignal.PaperJam))!.Value.Value);
    }

    [Theory]
    [InlineData(DeviceState.HardwareError, 30)]
    [InlineData(DeviceState.Offline, 20)]
    [InlineData(DeviceState.PoweredOff, 10)]
    [InlineData(DeviceState.NoDevice, 0)]
    [InlineData(DeviceState.FraudAttempt, 10)]
    [InlineData(DeviceState.UserError, 70)]
    public void State_ceilings_cap_the_score_even_when_nothing_else_is_wrong(DeviceState state, int ceiling)
    {
        var score = Score(S.Card(state))!.Value.Value;
        Assert.True(score <= ceiling);
    }

    [Fact]
    public void Unknown_state_has_no_score()
    {
        Assert.Null(Score(S.Card(DeviceState.Unknown)));
    }

    [Theory]
    [InlineData(100, HealthState.Healthy)]
    [InlineData(80, HealthState.Healthy)]
    [InlineData(79, HealthState.Degraded)]
    [InlineData(50, HealthState.Degraded)]
    [InlineData(49, HealthState.Critical)]
    [InlineData(0, HealthState.Critical)]
    public void Bands_follow_phase_2(int value, HealthState expected) => Assert.Equal(expected, new HealthScore(value).State);

    [Fact]
    public void Score_range_is_enforced()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HealthScore(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HealthScore(101));
    }
}
