using Atm360.Devices;
using Atm360.Devices.Xfs;
using Atm360.Xfs;
using Atm360.Xfs.Cim;

namespace DeviceTests;

/// <summary>
/// Phase 15E: the CIM cash-unit reader over the REAL DN200V Stage A 1.2.1 native graph (52 exact-size blocks at their 32-bit addresses) and the operator's
/// Stage B confirmation of logical units 5, 8, 9 and 10. Units 1, 2, 3, 4, 6 and 7 are decoded structurally only: no test here asserts them as certified.
/// </summary>
public class CimCashUnitReaderTests
{
    private static CimCashUnitList DecodeStageA(FakeNativeMemory? memory = null)
    {
        memory ??= DnFixtures.StageAGraph();
        return new CimCashUnitDecoder(memory).Decode((nint)DnFixtures.RootAddress);
    }

    private static IReadOnlyList<CashAcceptorUnit> Map(CimCashUnitList list, CimOptions? options = null, CimNoteTypeList? types = null) =>
        CimCashUnitMapper.Map(list, types, options ?? new CimOptions());

    [Fact]
    public void The_x86_layout_sizes_are_the_3_50_sizes_and_follow_the_pointer_size()
    {
        Assert.Equal(6, CimStruct.CashInfo(4).Size);
        Assert.Equal(88, CimStruct.CashIn(4).Size);
        Assert.Equal(51, CimStruct.PhysicalCu(4).Size);
        Assert.Equal(6, CimStruct.NoteNumberList(4).Size);
        Assert.Equal(6, CimStruct.NoteNumber(4).Size);
        Assert.Equal(15, CimStruct.NoteType(4).Size);
        Assert.Equal(10, CimStruct.CashInfo(8).Size);
        var offsets = CimStruct.CashIn(4);
        Assert.Equal(36, offsets["bAppLock"].Offset);
        Assert.Equal(40, offsets["lpNoteNumberList"].Offset);
        Assert.Equal(44, offsets["usNumPhysicalCUs"].Offset);
        Assert.Equal(60, offsets["lpszCashUnitName"].Offset);
        Assert.Equal(84, offsets["ulMinimum"].Offset);
    }

    [Fact]
    public void The_dn200v_graph_decodes_ten_logical_units_keyed_by_the_number_as_received()
    {
        var list = DecodeStageA();

        Assert.True(list.RootReadable);
        Assert.Equal(10, list.DeclaredCount);
        Assert.Equal(10, list.Units.Count);
        Assert.All(list.Units, u => Assert.True(u.Plausible, string.Join(" ", u.Diagnostics)));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], list.Units.Select(u => (int)u.Number));
        Assert.All(list.Units, u => Assert.Single(u.Physical));
    }

    [Fact]
    public void The_four_operator_confirmed_units_match_the_dn_diagnostics_field_by_field()
    {
        var units = Map(DecodeStageA());
        foreach (var c in DnFixtures.ConfirmedUnits())
        {
            var u = Assert.Single(units, x => x.LogicalNumber == c.LogicalId);
            Assert.Equal(c.PhysicalId, u.PhysicalUnitId);
            Assert.Equal(c.Currency, u.Currency);
            Assert.Equal(c.Denomination, u.Denomination);
            Assert.Equal(c.NoteCount, u.NoteCount);
            Assert.Equal(c.Status, u.Status.ToString(), ignoreCase: true);   // the fixture says "OK", the enum says Ok
            Assert.True(u.Decoded);
            Assert.Single(u.PhysicalUnits);
            Assert.Equal(c.PhysicalId, u.PhysicalUnits[0].PhysicalUnitId);
        }

        Assert.Equal([5, 8, 9, 10], DnFixtures.ConfirmedUnits().Select(c => c.LogicalId));
    }

    [Fact]
    public void Unit_5_is_a_mixed_cash_in_unit_whose_note_list_adds_up_to_the_confirmed_count()
    {
        var u5 = Map(DecodeStageA()).Single(u => u.LogicalNumber == 5);

        Assert.Equal(CassetteType.Deposit, u5.UnitType);
        Assert.Equal("TYPECASHIN", u5.TypeLabel);
        Assert.Null(u5.Currency);              // cCurrencyID is blank: mixed
        Assert.Null(u5.Denomination);          // ulValues is 0: not a denomination
        Assert.Equal(57, u5.NoteCount);
        Assert.Equal([(263, 28L), (265, 27L), (271, 2L)], u5.Counters.Select(c => (c.NoteId!.Value, c.Count)));
        Assert.Equal(57, u5.Counters.Sum(c => c.Count));
        Assert.All(u5.Counters, c =>
        {
            Assert.Null(c.Denomination);       // a note id is never turned into a face value by guesswork
            Assert.Null(c.Currency);
            Assert.Equal(DenominationCounter.NoteNumberList, c.Basis);
        });
    }

    [Fact]
    public void Dispense_units_8_9_10_carry_their_denomination_as_a_unit_level_counter()
    {
        var units = Map(DecodeStageA());
        foreach (var (n, den, count) in new[] { (8, 100L, 4L), (9, 500L, 4L), (10, 1000L, 0L) })
        {
            var u = units.Single(x => x.LogicalNumber == n);
            var c = Assert.Single(u.Counters);
            Assert.Equal(("AED", den, count, DenominationCounter.UnitValue), (c.Currency, c.Denomination, c.Count, c.Basis));
            Assert.Null(c.NoteId);
            Assert.Equal("TYPECDMSPECIFIC", u.TypeLabel);
            Assert.Equal("CDM_TYPEBILLCASSETTE", u.CdmTypeLabel);
        }
    }

    [Fact]
    public void Units_1_2_3_4_6_7_keep_unsupported_fields_null_and_are_never_verified()
    {
        var units = Map(DecodeStageA());
        foreach (var n in new[] { 1, 2, 3, 4, 6, 7 })
        {
            var u = units.Single(x => x.LogicalNumber == n);
            Assert.Null(u.Denomination);       // ulValues 0
            Assert.Null(u.Currency);           // blank
            Assert.DoesNotContain(u.Counters, c => c.Denomination is not null);
            Assert.NotEqual(CashDataQuality.Verified, u.DataQuality);
        }

        Assert.Null(units.Single(u => u.LogicalNumber == 1).NoteCount);   // retract unit: ulCount counts retract operations
        Assert.Null(units.Single(u => u.LogicalNumber == 2).NoteCount);
        var u3 = units.Single(u => u.LogicalNumber == 3);
        Assert.Equal(7, u3.RawStatus);                                    // STATCUNOVAL: the values are not available
        Assert.Null(u3.NoteCount);
        Assert.Equal(CashState.Unknown, u3.Status);
        Assert.Equal(CassetteType.Recycle, u3.UnitType);
        var u4 = units.Single(u => u.LogicalNumber == 4);
        Assert.Equal(CashState.Ok, u4.Status);                            // logical OK ...
        Assert.Equal(CashState.Empty, u4.PhysicalUnits.Single().Status);  // ... physical EMPTY: both kept, neither is "fixed"
        Assert.Equal("CDM_TYPERETRACTCASSETTE", units.Single(u => u.LogicalNumber == 6).CdmTypeLabel);
        Assert.Equal("CDM_TYPEREJECTCASSETTE", units.Single(u => u.LogicalNumber == 7).CdmTypeLabel);
    }

    [Fact]
    public void Physical_ids_repeat_across_logical_units_so_identity_is_the_logical_number()
    {
        var units = Map(DecodeStageA());

        Assert.Equal([2, 5, 6, 7], units.Where(u => u.PhysicalUnitId == "69736").Select(u => u.LogicalNumber).Order());
        Assert.Equal([1, 4], units.Where(u => u.PhysicalUnitId == "08726").Select(u => u.LogicalNumber).Order());

        var observations = CashUnitObservations.FromCim(new DeviceDescriptor { DeviceId = "CIM1", DeviceClass = DeviceClass.CashAcceptor, LogicalName = "DN_CimRm4V" }, VendorType.DieboldNixdorf, units, DateTimeOffset.UnixEpoch);
        Assert.Equal(10, observations.Select(o => o.Key).Distinct().Count());
        Assert.All(observations, o => Assert.Equal($"L{o.LogicalNumber}", o.CashUnitId));
        Assert.All(observations, o => Assert.NotEqual(o.PhysicalUnitId, o.CashUnitId));
    }

    [Fact]
    public void Only_an_operator_confirmation_that_matches_makes_a_unit_verified_and_never_all_ten()
    {
        var options = new CimOptions();
        foreach (var c in DnFixtures.ConfirmedUnits())
        {
            options.ConfirmedUnits.Add(new CimConfirmedUnit { LogicalNumber = c.LogicalId, PhysicalUnitId = c.PhysicalId, Currency = c.Currency, Denomination = c.Denomination });
        }

        var units = Map(DecodeStageA(), options);

        Assert.Equal([5, 8, 9, 10], units.Where(u => u.DataQuality == CashDataQuality.Verified).Select(u => u.LogicalNumber).Order());
        Assert.NotEqual(10, units.Count(u => u.DataQuality == CashDataQuality.Verified));
        Assert.All(units.Where(u => u.LogicalNumber is 1 or 2 or 3 or 4 or 6 or 7), u => Assert.NotEqual(CashDataQuality.Verified, u.DataQuality));
    }

    [Fact]
    public void A_confirmation_that_does_not_match_what_was_read_leaves_the_unit_unverified_and_says_so()
    {
        var options = new CimOptions();
        options.ConfirmedUnits.Add(new CimConfirmedUnit { LogicalNumber = 8, PhysicalUnitId = "69737", Currency = "AED", Denomination = 200 });

        var u8 = Map(DecodeStageA(), options).Single(u => u.LogicalNumber == 8);

        Assert.Equal(CashDataQuality.Reported, u8.DataQuality);
        Assert.Contains(u8.Diagnostics, d => d.Contains("does not match", StringComparison.Ordinal));
    }

    [Fact]
    public void Banknote_types_give_note_ids_a_currency_and_face_value_only_when_the_service_reports_them()
    {
        // synthetic types (mechanism test, NOT DN data): the currency "TST" and the values are invented for this test on purpose
        var types = new CimNoteTypeList([new CimNoteType(263, "TST", 10, 0, true), new CimNoteType(265, "TST", 20, 0, true)], []);

        var u5 = Map(DecodeStageA(), types: types).Single(u => u.LogicalNumber == 5);

        Assert.Equal(("TST", 10L, DenominationCounter.NoteNumberListWithBanknoteTypes), (u5.Counters[0].Currency, u5.Counters[0].Denomination, u5.Counters[0].Basis));
        Assert.Equal(("TST", 20L), (u5.Counters[1].Currency, u5.Counters[1].Denomination));
        Assert.Null(u5.Counters[2].Denomination);   // 271 is not in the type list: stays null
        Assert.Equal(DenominationCounter.NoteNumberList, u5.Counters[2].Basis);
    }

    [Fact]
    public void A_unit_that_fails_a_range_check_keeps_its_raw_fields_and_publishes_no_values()
    {
        var memory = DnFixtures.StageAGraph();
        memory.Patch(DnFixtures.UnitAddress(memory, 7), 2, BitConverter.GetBytes(99u));     // fwType of unit 8 -> 99 (spec range is 1..6)

        var list = DecodeStageA(memory);
        var units = Map(list);

        var bad = units.Single(u => u.LogicalNumber == 8);
        Assert.False(bad.Decoded);
        Assert.Equal(CashDataQuality.Unsupported, bad.DataQuality);
        Assert.Null(bad.NoteCount);
        Assert.Null(bad.Denomination);
        Assert.Empty(bad.Counters);
        Assert.Equal(99, bad.RawFields["fwType"]);
        Assert.Contains(list.Diagnostics, d => d.Contains("fwType 99", StringComparison.Ordinal));
        Assert.Equal(9, units.Count(u => u.Decoded));   // the other nine are untouched
        Assert.Equal(57, units.Single(u => u.LogicalNumber == 5).NoteCount);
    }

    [Fact]
    public void A_structure_the_probe_cannot_confirm_is_not_decoded_and_not_guessed()
    {
        var memory = DnFixtures.StageAGraph();
        var address = DnFixtures.UnitAddress(memory, 9);
        memory.Remove(address);
        memory.Add(address, new byte[40]);   // only 40 of the 88 bytes are readable

        var list = DecodeStageA(memory);

        Assert.Equal(9, list.Units.Count);
        Assert.DoesNotContain(list.Units, u => u.Number == 10);
        Assert.Contains(list.Diagnostics, d => d.Contains("40 of 88 bytes", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unreadable_root_reports_nothing_instead_of_throwing_or_reading()
    {
        var empty = new FakeNativeMemory(4);

        var list = new CimCashUnitDecoder(empty).Decode(0x1000);

        Assert.False(list.RootReadable);
        Assert.Empty(list.Units);
        Assert.Equal(0, empty.Reads);
        Assert.False(new CimCashUnitDecoder(new NullNativeMemory()).Decode(0x1000).RootReadable);
    }

    [Fact]
    public void A_huge_declared_count_is_bounded_by_the_limit_and_by_what_is_readable()
    {
        var memory = DnFixtures.StageAGraph();
        memory.Patch(DnFixtures.RootAddress, 0, BitConverter.GetBytes((ushort)60000));

        var list = new CimCashUnitDecoder(memory, new CimDecodeLimits { MaxUnits = 64 }).Decode((nint)DnFixtures.RootAddress);

        Assert.Equal(60000, list.DeclaredCount);
        Assert.Equal(10, list.Units.Count);   // only the 10 table entries that are readable
        Assert.Contains(list.Diagnostics, d => d.Contains("exceeds the limit", StringComparison.Ordinal));
        Assert.Contains(list.Diagnostics, d => d.Contains("pointer table entries are readable", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_logical_numbers_are_kept_apart_and_never_merged()
    {
        var memory = DnFixtures.StageAGraph();
        memory.Patch(DnFixtures.UnitAddress(memory, 9), 0, BitConverter.GetBytes((ushort)8));    // unit 10 now claims usNumber 8

        var units = Map(DecodeStageA(memory));
        var obs = CashUnitObservations.FromCim(new DeviceDescriptor { DeviceId = "CIM1", DeviceClass = DeviceClass.CashAcceptor, LogicalName = "x" }, VendorType.DieboldNixdorf, units, DateTimeOffset.UnixEpoch);

        Assert.Equal(2, units.Count(u => u.LogicalNumber == 8));
        Assert.Equal(10, obs.Select(o => o.Key).Distinct().Count());
        Assert.Contains(obs, o => o.CashUnitId == "L8#2");
    }

    [Fact]
    public void Raw_fields_are_preserved_for_audit()
    {
        var u8 = Map(DecodeStageA()).Single(u => u.LogicalNumber == 8);

        Assert.Equal(100, u8.RawFields["ulValues"]);
        Assert.Equal(4, u8.RawFields["ulCount"]);
        Assert.Equal(3, u8.RawFields["usStatus"]);
        Assert.Equal(6, u8.RawFields["fwType"]);
        Assert.Equal(0, u8.RawFields["fwItemType"]);
        Assert.Equal(8, u8.RawFields["usNumber"]);
    }
}
