using Atm360.Devices;
using Atm360.Devices.Xfs;
using Atm360.Xfs;

namespace DeviceTests;

public class ExtrasTests
{
    private static TranslationContext With(IVendorExtrasStrategy strategy) =>
        TranslationContext.Generic with { Extras = strategy };

    [Fact]
    public void Extras_are_parsed_into_a_case_insensitive_dictionary_and_kept_verbatim()
    {
        using var w = new Wire();
        var extra = w.MultiString("Serial=ABC123", "FwVersion = 4.2", "FlagOnly", "serial=XYZ");
        var view = new XfsResultView(w.Result(Payloads.Idc(0, extra: extra)));
        var s = CardReaderTranslator.Translate(view, TranslationContext.Generic);

        Assert.Equal("XYZ", s.VendorExtras["SERIAL"]); // later duplicate wins
        Assert.Equal("4.2", s.VendorExtras["FwVersion"]);
        Assert.Equal(string.Empty, s.VendorExtras["FlagOnly"]);
    }

    [Fact]
    public void A_null_extra_pointer_yields_no_extras()
    {
        using var w = new Wire();
        var s = CardReaderTranslator.Translate(new XfsResultView(w.Result(Payloads.Idc(0))), TranslationContext.Generic);
        Assert.Empty(s.VendorExtras);
    }

    [Fact]
    public void Alias_rules_turn_vendor_keys_into_common_signals()
    {
        using var w = new Wire();
        var strategy = new AliasMapExtrasStrategy([
            new ExtraSignalRule("ShutterFault", ["1", "TRUE"], DeviceSignal.VendorError),
            new ExtraSignalRule("Warn", ["on"], DeviceSignal.VendorWarning),
            new ExtraSignalRule("NeverPresent", ["1"], DeviceSignal.Tamper),
        ]);
        var extra = w.MultiString("shutterfault=true", "Warn=OFF");
        var s = CardReaderTranslator.Translate(new XfsResultView(w.Result(Payloads.Idc(0, extra: extra))), With(strategy));

        Assert.Equal([DeviceSignal.VendorError], s.Signals);
    }

    [Fact]
    public void Extra_pointer_is_only_followed_for_classes_whose_layout_is_confirmed()
    {
        // Printer layout is not confirmed by default: the pointer position is null and nothing is dereferenced.
        Assert.Null(new XfsLayoutOptions().ExtraPointerOffset[XfsServiceClass.Ptr]);
        Assert.Null(new XfsLayoutOptions().ExtraPointerOffset[XfsServiceClass.Pin]);
        Assert.Null(new XfsLayoutOptions().ExtraPointerOffset[XfsServiceClass.Siu]);
        Assert.Equal(12, new XfsLayoutOptions().ExtraPointerOffset[XfsServiceClass.Idc]);
    }

    [Fact]
    public void Cdm_and_cim_extra_pointers_sit_after_the_positions_pointer()
    {
        using var w = new Wire();
        var extra = w.MultiString("K=V");
        var cdm = CdmTranslator.TranslateStatus(new XfsResultView(w.Result(Payloads.Cdm(0, extra: extra))), TranslationContext.Generic);
        Assert.Equal("V", cdm.VendorExtras["K"]);

        var rules = new AliasMapExtrasStrategy([new ExtraSignalRule("K", ["V"], DeviceSignal.VendorWarning)]);
        var cim = CimTranslator.Translate(new XfsResultView(w.Result(Payloads.Cim(0, extra: extra))), With(rules));
        Assert.Contains(DeviceSignal.VendorWarning, cim.Signals);
    }

    [Fact]
    public void Null_strategy_adds_nothing()
    {
        Assert.Empty(NullVendorExtrasStrategy.Instance.Interpret(new Dictionary<string, string> { ["a"] = "b" }).Signals);
    }
}
