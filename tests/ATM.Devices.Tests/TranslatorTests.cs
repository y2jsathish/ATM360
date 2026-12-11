using Atm360.Devices;
using Atm360.Devices.Xfs;
using Atm360.Xfs;

namespace DeviceTests;

public class TranslatorTests
{
    private static readonly TranslationContext Ctx = TranslationContext.Generic;

    private static XfsResultView View(Wire w, PayloadWriter p) => new(w.Result(p));

    [Theory]
    [InlineData(0, DeviceState.Online)]
    [InlineData(1, DeviceState.Offline)]
    [InlineData(2, DeviceState.PoweredOff)]
    [InlineData(3, DeviceState.NoDevice)]
    [InlineData(4, DeviceState.HardwareError)]
    [InlineData(5, DeviceState.UserError)]
    [InlineData(6, DeviceState.Busy)]
    [InlineData(7, DeviceState.FraudAttempt)]
    [InlineData(8, DeviceState.PotentialFraud)]
    public void Device_state_codes_map_to_the_common_state_and_keep_the_raw_code(int raw, DeviceState expected)
    {
        using var w = new Wire();
        var status = CardReaderTranslator.Translate(View(w, Payloads.Idc(raw)), Ctx);
        Assert.Equal(expected, status.State);
        Assert.Equal(raw, status.RawDeviceCode);
        Assert.Equal(expected is DeviceState.FraudAttempt or DeviceState.PotentialFraud, status.Has(DeviceSignal.FraudSuspected));
    }

    [Fact]
    public void An_unknown_device_code_is_unknown_and_leaves_a_trace_instead_of_reading_as_fine()
    {
        using var w = new Wire();
        var status = CardReaderTranslator.Translate(View(w, Payloads.Idc(99)), Ctx);
        Assert.Equal(DeviceState.Unknown, status.State);
        Assert.True(status.Has(DeviceSignal.UnrecognizedStatusCode));
    }

    [Fact]
    public void A_result_without_payload_is_a_protocol_error()
    {
        using var w = new Wire();
        var result = w.Result(0);
        Assert.Throws<XfsProtocolException>(() => CardReaderTranslator.Translate(new XfsResultView(result), Ctx));
    }

    private static readonly TranslationContext DnCtx = TranslationContext.Generic with { Vendor = VendorType.DieboldNixdorf };

    [Theory]
    [InlineData(1, MediaState.NotPresent)]
    [InlineData(2, MediaState.Present)]
    public void Diebold_dip_reader_media_words_seen_on_the_DN200V(int media, MediaState expected)
    {
        using var w = new Wire();
        var s = CardReaderTranslator.Translate(View(w, Payloads.Idc(0, media: media, retain: 2)), DnCtx);
        Assert.Equal(expected, s.Media);
        Assert.Equal(RetainBinState.NotSupported, s.RetainBin);
        Assert.False(s.Has(DeviceSignal.MediaJam));
        Assert.False(s.Has(DeviceSignal.RetainBinFull));
    }

    [Fact]
    public void The_translators_follow_the_capability_rules_not_the_vendor_name()
    {
        using var w = new Wire();
        var rules = Atm360.Xfs.Platform.Profiles.XfsCapabilityRules.Default with { CardReaderUsesVendorMediaCodes = true, SiuAuxTamperIsReliable = false };
        var ncrWithDnRules = TranslationContext.Generic with { Vendor = VendorType.NCR, CapabilityOverride = rules };

        var card = CardReaderTranslator.Translate(View(w, Payloads.Idc(0, media: 2, retain: 2)), ncrWithDnRules);
        var siu = SiuTranslator.Translate(View(w, Payloads.Siu(0, doors: [1, 0, 0], aux: [2, 1, 0, 2])), ncrWithDnRules);

        Assert.False(card.Has(DeviceSignal.MediaJam));
        Assert.DoesNotContain(DeviceSignal.Tamper, siu.Signals);
    }

    [Fact]
    public void Other_vendors_still_read_media_2_as_jammed_and_retain_2_as_full()
    {
        using var w = new Wire();
        var s = CardReaderTranslator.Translate(View(w, Payloads.Idc(0, media: 2, retain: 2)), Ctx);
        Assert.True(s.Has(DeviceSignal.MediaJam));
        Assert.True(s.Has(DeviceSignal.RetainBinFull));
    }

    [Fact]
    public void Card_reader_reports_media_retain_bin_and_card_count()
    {
        using var w = new Wire();
        var s = CardReaderTranslator.Translate(View(w, Payloads.Idc(0, media: 2, retain: 3, cards: 4)), Ctx);
        Assert.Equal(MediaState.Jammed, s.Media);
        Assert.Equal(RetainBinState.High, s.RetainBin);
        Assert.Equal(4, s.RetainedCards);
        Assert.Contains(DeviceSignal.MediaJam, s.Signals);
        Assert.Contains(DeviceSignal.RetainBinHigh, s.Signals);
        Assert.Equal(DeviceClass.CardReader, s.DeviceClass);
        Assert.Equal(new DateTime(2026, 12, 9), s.DeviceTimestampLocal);

        var full = CardReaderTranslator.Translate(View(w, Payloads.Idc(0, retain: 2)), Ctx);
        Assert.Contains(DeviceSignal.RetainBinFull, full.Signals);
    }

    [Fact]
    public void Healthy_card_reader_has_no_signals()
    {
        using var w = new Wire();
        var s = CardReaderTranslator.Translate(View(w, Payloads.Idc(0)), Ctx);
        Assert.Empty(s.Signals);
        Assert.Empty(s.VendorExtras);
    }

    [Fact]
    public void Dispenser_status_reports_safe_door_and_dispenser_fault()
    {
        using var w = new Wire();
        var s = CdmTranslator.TranslateStatus(View(w, Payloads.Cdm(0, safeDoor: 2, dispenser: 2)), Ctx);
        Assert.Equal(DoorState.Open, s.SafeDoor);
        Assert.Equal(ModuleState.Fault, s.Dispenser);
        Assert.Contains(DeviceSignal.SafeDoorOpen, s.Signals);
        Assert.Contains(DeviceSignal.CashUnitFault, s.Signals);
    }

    private static IReadOnlyList<CashUnitSnapshot> Units(Wire w, params byte[][] units) =>
        CdmTranslator.TranslateUnits(View(w, Payloads.CashUnitInfo(w, units)), Ctx);

    [Fact]
    public void Cash_units_are_decoded_with_name_currency_denomination_and_counts()
    {
        using var w = new Wire();
        var units = Units(w, Payloads.CashUnit(w, 1, 3, "Cassette 1", "C1", "USD", 20, 2000, 1500, 3, 100, 2500, 0));
        var u = Assert.Single(units);
        Assert.Equal(1, u.Number);
        Assert.Equal("Cassette 1", u.Name);
        Assert.Equal("C1", u.UnitId);
        Assert.Equal("USD", u.Currency);
        Assert.Equal(20, u.Denomination);
        Assert.Equal(1500, u.Count);
        Assert.Equal(2000, u.InitialCount);
        Assert.Equal(3, u.RejectCount);
        Assert.Equal(100, u.Minimum);
        Assert.Equal(2500, u.Maximum);
        Assert.Equal(CassetteType.Dispense, u.Type);
        Assert.Equal(CashState.Ok, u.State);
        Assert.Equal(60.0, u.FillPercent);
        Assert.False(u.StatesDisagree);
    }

    [Fact]
    public void Vendor_low_and_empty_are_respected()
    {
        using var w = new Wire();
        var units = Units(w,
            Payloads.CashUnit(w, 1, 3, "A", "A", "EUR", 10, 1000, 80, 0, 100, 1000, 3),
            Payloads.CashUnit(w, 2, 3, "B", "B", "EUR", 50, 1000, 0, 0, 100, 1000, 4));
        Assert.Equal(CashState.Low, units[0].State);
        Assert.Equal(CashState.Empty, units[1].State);
        Assert.False(units[0].StatesDisagree);
    }

    [Fact]
    public void Device_saying_ok_while_the_counts_say_low_is_flagged_and_the_worse_state_wins()
    {
        using var w = new Wire();
        var u = Assert.Single(Units(w, Payloads.CashUnit(w, 1, 3, "A", "A", "EUR", 10, 1000, 50, 0, 100, 1000, 0)));
        Assert.Equal(CashState.Ok, u.VendorState);
        Assert.Equal(CashState.Low, u.DerivedState);
        Assert.Equal(CashState.Low, u.State);
        Assert.True(u.StatesDisagree);

        var zero = Assert.Single(Units(w, Payloads.CashUnit(w, 1, 3, "A", "A", "EUR", 10, 1000, 0, 0, 100, 1000, 0)));
        Assert.Equal(CashState.Empty, zero.State);
        Assert.True(zero.StatesDisagree);
    }

    [Fact]
    public void Reject_and_retract_units_are_not_judged_by_dispensing_thresholds()
    {
        using var w = new Wire();
        var units = Units(w,
            Payloads.CashUnit(w, 8, 2, "Reject", "R", "", 0, 0, 0, 0, 0, 500, 0),
            Payloads.CashUnit(w, 9, 6, "Retract", "T", "", 0, 0, 0, 0, 0, 500, 1));
        Assert.Equal(CassetteType.Reject, units[0].Type);
        Assert.Equal(CashState.Ok, units[0].State); // zero in a reject bin is good, not Empty
        Assert.Equal(CassetteType.Retract, units[1].Type);
        Assert.Equal(CashState.Full, units[1].State);
        Assert.Null(units[0].Currency);
    }

    [Theory]
    [InlineData(0, 100, 1000, CashState.Empty)]
    [InlineData(100, 100, 1000, CashState.Low)]
    [InlineData(101, 100, 1000, CashState.Ok)]
    [InlineData(200, 0, 1000, CashState.Low)] // fallback 20 percent
    [InlineData(201, 0, 1000, CashState.Ok)]
    [InlineData(5, 0, 0, CashState.Ok)] // no thresholds at all: cannot judge, so not Low
    public void Derived_state_uses_minimum_first_then_the_fallback_percentage(int count, int min, int max, CashState expected) =>
        Assert.Equal(expected, CdmTranslator.Derive(count, min, max, new TranslationPolicy()));

    [Theory]
    [InlineData(5, CashState.Inoperative)]
    [InlineData(6, CashState.Missing)]
    [InlineData(9, CashState.Manipulated)]
    [InlineData(1, CashState.Full)]
    [InlineData(2, CashState.High)]
    public void Other_vendor_cash_statuses_map(int code, CashState expected)
    {
        using var w = new Wire();
        var u = Assert.Single(Units(w, Payloads.CashUnit(w, 1, 3, "A", "A", "EUR", 10, 1000, 500, 0, 100, 1000, code)));
        Assert.Equal(expected, u.VendorState);
    }

    [Fact]
    public void Empty_unit_list_and_corrupt_counts_are_handled()
    {
        using var w = new Wire();
        Assert.Empty(Units(w));
        var corrupt = new PayloadWriter().U16(0).U16(60000).Ptr(0);
        var result = w.Result(corrupt);
        Assert.Throws<XfsProtocolException>(() => CdmTranslator.TranslateUnits(new XfsResultView(result), Ctx));
    }

    [Fact]
    public void WithUnits_raises_cash_signals_and_computes_the_lowest_state()
    {
        using var w = new Wire();
        var status = CdmTranslator.TranslateStatus(View(w, Payloads.Cdm(0)), Ctx);
        var units = Units(w,
            Payloads.CashUnit(w, 1, 3, "A", "A", "EUR", 10, 1000, 900, 0, 100, 1000, 0),
            Payloads.CashUnit(w, 2, 3, "B", "B", "EUR", 20, 1000, 50, 0, 100, 1000, 3),
            Payloads.CashUnit(w, 3, 3, "C", "C", "EUR", 50, 1000, 0, 0, 100, 1000, 4),
            Payloads.CashUnit(w, 4, 2, "Reject", "R", "", 0, 0, 0, 0, 0, 500, 0));
        var result = CdmTranslator.WithUnits(status, units);
        Assert.True(result.UnitsReported);
        Assert.Contains(DeviceSignal.CashLow, result.Signals);
        Assert.Contains(DeviceSignal.CashEmpty, result.Signals);
        Assert.Equal(CashState.Empty, result.LowestCashState);

        var unavailable = CdmTranslator.WithUnitsUnavailable(status);
        Assert.False(unavailable.UnitsReported);
        Assert.Contains(DeviceSignal.CashDataUnavailable, unavailable.Signals);
        Assert.Equal(CashState.Unknown, unavailable.LowestCashState);
    }

    [Fact]
    public void Recycler_combines_the_worst_state_and_marks_the_acceptor_as_reported_only_with_a_cim()
    {
        using var w = new Wire();
        var cdm = CdmTranslator.TranslateStatus(View(w, Payloads.Cdm(0)), Ctx);
        var cim = CimTranslator.Translate(View(w, Payloads.Cim(device: 4, door: 2, acceptor: 1)), Ctx);

        var both = CimTranslator.Compose(cdm, cim);
        Assert.Equal(DeviceState.HardwareError, both.State);
        Assert.Equal(ModuleState.NeedsAttention, both.Acceptor);
        Assert.Equal(DoorState.Open, both.AcceptorSafeDoor);
        Assert.True(both.AcceptorReported);
        Assert.Contains(DeviceSignal.SafeDoorOpen, both.Signals);

        var dispenseOnly = CimTranslator.Compose(cdm, null);
        Assert.False(dispenseOnly.AcceptorReported);
        Assert.Equal(ModuleState.Unknown, dispenseOnly.Acceptor);
        Assert.Equal(DeviceState.Online, dispenseOnly.State);
    }

    [Theory]
    [InlineData(new[] { 0, 1, 3 }, PaperState.Low)]
    [InlineData(new[] { 2, 0 }, PaperState.Low)] // one source out, another still has paper
    [InlineData(new[] { 2, 2 }, PaperState.Out)]
    [InlineData(new[] { 2, 3 }, PaperState.Out)] // unsupported sources are ignored
    [InlineData(new[] { 5, 0 }, PaperState.Jammed)]
    [InlineData(new[] { 3, 3 }, PaperState.NotSupported)]
    [InlineData(new[] { 0 }, PaperState.Ok)]
    [InlineData(new[] { 4 }, PaperState.Unknown)]
    public void Paper_is_aggregated_across_supported_sources(int[] supplies, PaperState expected)
    {
        using var w = new Wire();
        // pad unreported sources as NotSupported (3), as providers do
        var padded = supplies.Concat(Enumerable.Repeat(3, 16 - supplies.Length)).ToArray();
        var s = PrinterTranslator.Translate(View(w, Payloads.Ptr(0, supplies: padded)), Ctx);
        Assert.Equal(expected, s.Paper);
        Assert.Equal(expected == PaperState.Low, s.Has(DeviceSignal.PaperLow));
        Assert.Equal(expected == PaperState.Out, s.Has(DeviceSignal.PaperOut));
        Assert.Equal(expected == PaperState.Jammed, s.Has(DeviceSignal.PaperJam));
    }

    [Fact]
    public void Printer_reports_toner_media_and_only_supported_sources()
    {
        using var w = new Wire();
        var supplies = new[] { 0, 1 }.Concat(Enumerable.Repeat(3, 14)).ToArray();
        var s = PrinterTranslator.Translate(View(w, Payloads.Ptr(0, media: 2, supplies: supplies, toner: 2)), Ctx);
        Assert.Equal(2, s.PaperSources.Count);
        Assert.Equal(TonerState.Out, s.Toner);
        Assert.Contains(DeviceSignal.TonerOut, s.Signals);
        Assert.Contains(DeviceSignal.MediaJam, s.Signals);
        Assert.Equal(DeviceClass.ReceiptPrinter, s.DeviceClass);
    }

    [Theory]
    [InlineData(0, EncryptorState.Ready, false)]
    [InlineData(1, EncryptorState.NotReady, true)]
    [InlineData(2, EncryptorState.NotInitialized, true)]
    [InlineData(3, EncryptorState.Busy, false)]
    public void PIN_pad_encryptor_state_and_signal(int code, EncryptorState expected, bool signal)
    {
        using var w = new Wire();
        var s = PinPadTranslator.Translate(View(w, Payloads.Pin(0, code)), Ctx);
        Assert.Equal(expected, s.Encryptor);
        Assert.Equal(signal, s.Has(DeviceSignal.EncryptorNotReady));
    }

    [Fact]
    public void SIU_reports_doors_and_raises_open_and_tamper_signals()
    {
        using var w = new Wire();
        var s = SiuTranslator.Translate(View(w, Payloads.Siu(0, doors: [2, 2, 1], aux: [1, 1, 2, 2])), Ctx);
        Assert.Equal(3, s.Doors.Count);
        Assert.Contains(DeviceSignal.CabinetDoorOpen, s.Signals);
        Assert.Contains(DeviceSignal.SafeDoorOpen, s.Signals);
        Assert.Contains(DeviceSignal.Tamper, s.Signals);
        Assert.Equal(SensorState.Active, s.Sensors.Single(x => x.Type == SensorType.Tamper).State);
        Assert.Equal(SensorState.Clear, s.Sensors.Single(x => x.Type == SensorType.InternalTamper).State);
        // the operator switch being active is information, not an alarm
        Assert.Equal(SensorState.Active, s.Sensors.Single(x => x.Type == SensorType.OperatorSwitch).State);
    }

    [Theory]
    [InlineData(1, SensorState.Active)] // safe door closed on the DN200V
    [InlineData(2, SensorState.Clear)]  // safe door open
    public void Diebold_SIU_word_that_follows_the_safe_door_is_not_reported_as_tamper(int word, SensorState expected)
    {
        using var w = new Wire();
        var s = SiuTranslator.Translate(View(w, Payloads.Siu(0, doors: [1, 0, 0], aux: [2, word, 0, 2])), DnCtx);
        Assert.DoesNotContain(DeviceSignal.Tamper, s.Signals);
        Assert.DoesNotContain(s.Sensors, x => x.Type == SensorType.Tamper);
        Assert.Equal(expected, s.Sensors.Single(x => x.Type == SensorType.Other).State);

        // every other vendor still reads the same word as a tamper alarm
        var generic = SiuTranslator.Translate(View(w, Payloads.Siu(0, doors: [1, 0, 0], aux: [2, word, 0, 2])), Ctx);
        Assert.Equal(word == 1, generic.Signals.Contains(DeviceSignal.Tamper));
    }

    [Fact]
    public void SIU_closed_locked_and_unavailable_doors_raise_nothing_and_unavailable_ones_are_omitted()
    {
        using var w = new Wire();
        var s = SiuTranslator.Translate(View(w, Payloads.Siu(0, doors: [1, 3, 0], aux: [0, 2, 2, 2])), Ctx);
        Assert.Empty(s.Signals);
        Assert.Equal(2, s.Doors.Count);
        Assert.DoesNotContain(s.Sensors, x => x.State == SensorState.NotAvailable);
    }

    [Fact]
    public void SIU_tampered_door_is_a_tamper_and_an_unexpected_sensor_code_is_flagged_not_assumed_clear()
    {
        using var w = new Wire();
        var tamperedDoor = SiuTranslator.Translate(View(w, Payloads.Siu(0, doors: [5])), Ctx);
        Assert.Contains(DeviceSignal.Tamper, tamperedDoor.Signals);

        var odd = SiuTranslator.Translate(View(w, Payloads.Siu(0, aux: [0, 77])), Ctx);
        Assert.Equal(SensorState.Unknown, odd.Sensors.Single(x => x.Type == SensorType.Tamper).State);
        Assert.Contains(DeviceSignal.UnrecognizedStatusCode, odd.Signals);
        Assert.DoesNotContain(DeviceSignal.Tamper, odd.Signals);
    }

    [Fact]
    public void Device_state_ranking_picks_the_worse_module()
    {
        Assert.Equal(DeviceState.HardwareError, DeviceStateRanking.Worst(DeviceState.Online, DeviceState.HardwareError));
        Assert.Equal(DeviceState.Offline, DeviceStateRanking.Worst(DeviceState.Busy, DeviceState.Offline));
        Assert.Equal(DeviceState.FraudAttempt, DeviceStateRanking.Worst(DeviceState.HardwareError, DeviceState.FraudAttempt));
    }
}
