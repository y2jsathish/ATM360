using Atm360.Devices;
using Atm360.Devices.Vendors;
using Atm360.Devices.Xfs;
using Atm360.Xfs;
using Atm360.Xfs.Cim;
using Atm360.Xfs.Events;
using Atm360.Xfs.Events.Decoding;

namespace DeviceTests;

internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Phase 15E: the reader inside the Agent's device layer (status first, then the read-only cash-unit queries), snapshot comparison and CIM events.</summary>
public class CimDeviceTests
{
    private static TranslationContext Ctx(FakeNativeMemory memory, ManualTime? time = null, Action<CimOptions>? configure = null)
    {
        var policy = new TranslationPolicy();
        configure?.Invoke(policy.Cim);
        return new TranslationContext(VendorType.DieboldNixdorf, NullVendorExtrasStrategy.Instance, policy, new XfsLayoutOptions(), time ?? TimeProvider.System, null, memory);
    }

    private static FakeSession AcceptorSession(DeviceTestsFixture f)
    {
        var s = f.Session(XfsServiceClass.Cim);
        s.Responses[1301] = () => f.Wire.Alloc(Payloads.Cim(0).ToArray());
        s.Responses[1303] = () => (nint)DnFixtures.RootAddress;
        return s;
    }

    [Fact]
    public async Task The_cash_acceptor_reads_status_then_the_cash_unit_list_and_reports_ten_units()
    {
        await using var f = new DeviceTestsFixture();
        var s = AcceptorSession(f);
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s, ctx: Ctx(DnFixtures.StageAGraph())));

        var status = await d.ReadStatusAsync();

        Assert.Equal([1301u, 1303u, 1306u], s.Requested);   // 1306 is unanswered by this fake: note ids then keep no face value
        Assert.True(status.CashUnitsReported);
        Assert.Equal(10, status.Units.Count);
        Assert.Equal(DeviceState.Online, status.State);
        Assert.Contains(status.CashUnitDiagnostics, x => x.Contains("Banknote types were not read", StringComparison.Ordinal));
        Assert.DoesNotContain(status.Units, u => u.DataQuality == CashDataQuality.Verified);   // nothing is verified without an operator confirmation
        Assert.Equal(57, status.Units.Single(u => u.LogicalNumber == 5).NoteCount);
    }

    [Fact]
    public async Task A_service_that_refuses_the_cash_unit_category_keeps_the_status_and_is_not_asked_again_until_the_retry_time()
    {
        await using var f = new DeviceTestsFixture();
        var time = new ManualTime();
        var s = AcceptorSession(f);
        s.Failures[1303] = new XfsProtocolException("invalid category", (int)XfsResultCode.InvalidCategory, "WFSGetInfo", 10);
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s, ctx: Ctx(DnFixtures.StageAGraph(), time)));

        var first = await d.ReadStatusAsync();
        var second = await d.ReadStatusAsync();

        Assert.False(first.CashUnitsReported);
        Assert.Empty(first.Units);
        Assert.Equal(DeviceState.Online, first.State);
        Assert.Equal([1301u, 1303u, 1301u], s.Requested);   // the second read did not repeat 1303
        Assert.Contains(second.CashUnitDiagnostics, x => x.Contains("not asked again", StringComparison.Ordinal));

        time.Advance(TimeSpan.FromHours(2));
        await d.ReadStatusAsync();
        Assert.Equal(1303u, s.Requested[^1]);
    }

    [Fact]
    public async Task A_transient_failure_leaves_units_not_reported_and_the_next_read_tries_again()
    {
        await using var f = new DeviceTestsFixture();
        var s = AcceptorSession(f);
        s.Failures[1303] = new XfsTransientException("busy", (int)XfsResultCode.DeviceNotReady, "WFSGetInfo", 10);
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s, ctx: Ctx(DnFixtures.StageAGraph())));

        var first = await d.ReadStatusAsync();
        s.Failures.Remove(1303);
        var second = await d.ReadStatusAsync();

        Assert.False(first.CashUnitsReported);
        Assert.Contains(first.CashUnitDiagnostics, x => x.Contains("not zero", StringComparison.Ordinal));
        Assert.True(second.CashUnitsReported);
    }

    [Fact]
    public async Task Turning_the_cash_unit_read_off_restores_the_status_only_behaviour()
    {
        await using var f = new DeviceTestsFixture();
        var s = AcceptorSession(f);
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s, ctx: Ctx(DnFixtures.StageAGraph(), configure: o => o.ReadCashUnits = false)));

        var status = await d.ReadStatusAsync();

        Assert.Equal([1301u], s.Requested);
        Assert.False(status.CashUnitsReported);
    }

    [Fact]
    public async Task Memory_the_probe_does_not_confirm_gives_not_reported_never_a_read()
    {
        await using var f = new DeviceTestsFixture();
        var s = AcceptorSession(f);
        var nothing = new FakeNativeMemory(4);
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s, ctx: Ctx(nothing)));

        var status = await d.ReadStatusAsync();

        Assert.False(status.CashUnitsReported);
        Assert.Equal(0, nothing.Reads);
    }

    [Fact]
    public async Task Banknote_types_are_read_once_and_cached()
    {
        await using var f = new DeviceTestsFixture();
        var memory = DnFixtures.StageAGraph();
        // synthetic type list (mechanism test, not DN data): 1 type, id 263, currency TST, value 10
        memory.Add(0x7100_0000, [1, 0, 0x10, 0, 0, 0x71]);      // WFSCIMNOTETYPELIST: count 1, lppNoteTypes -> 0x71000010
        memory.Add(0x7100_0010, BitConverter.GetBytes(0x7100_0020u));
        var type = new byte[15];
        BitConverter.GetBytes((ushort)263).CopyTo(type, 0);
        "TST"u8.CopyTo(type.AsSpan(2));
        BitConverter.GetBytes(10u).CopyTo(type, 5);
        memory.Add(0x7100_0020, type);
        var s = AcceptorSession(f);
        s.Responses[1306] = () => 0x7100_0000;
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s, ctx: Ctx(memory)));

        var first = await d.ReadStatusAsync();
        await d.ReadStatusAsync();

        Assert.Equal(1, s.Requested.Count(c => c == 1306u));
        var c263 = first.Units.Single(u => u.LogicalNumber == 5).Counters.Single(c => c.NoteId == 263);
        Assert.Equal(("TST", 10L), (c263.Currency, c263.Denomination));
    }

    [Fact]
    public async Task The_recycler_and_the_other_devices_keep_their_existing_reads()
    {
        await using var f = new DeviceTestsFixture();
        var cdm = f.Session(XfsServiceClass.Cdm, 11);
        var cim = f.Session(XfsServiceClass.Cim, 12);
        cdm.Responses[301] = () => f.Wire.Alloc(Payloads.Cdm(0).ToArray());
        cdm.Failures[303] = new XfsProtocolException("x", (int)XfsResultCode.UnsupportedCategory, "WFSGetInfo");
        cim.Responses[1301] = () => f.Wire.Alloc(Payloads.Cim(0).ToArray());
        await using var recycler = new XfsCashRecycler(f.Deps(DeviceClass.CashRecycler, cdm, cim));

        var status = await recycler.ReadStatusAsync();

        Assert.True(status.AcceptorReported);
        Assert.Equal([1301u], cim.Requested);                         // the accept half of a recycler is asked for status only
        Assert.DoesNotContain(1303u, cim.Requested);
        Assert.DoesNotContain(1306u, cim.Requested);
        Assert.DoesNotContain(1303u, cdm.Requested);
    }

    // ---- snapshot comparison ----

    private static IReadOnlyList<CashUnitObservation> Observe(FakeNativeMemory memory, DateTimeOffset at, CimOptions? options = null)
    {
        var list = new CimCashUnitDecoder(memory).Decode((nint)DnFixtures.RootAddress);
        var units = CimCashUnitMapper.Map(list, null, options ?? new CimOptions());
        return CashUnitObservations.FromCim(new DeviceDescriptor { DeviceId = "CIM1", DeviceClass = DeviceClass.CashAcceptor, LogicalName = "DN_CimRm4V" }, VendorType.DieboldNixdorf, units, at);
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static IReadOnlyList<CashUnitChange> Changes(Action<FakeNativeMemory> mutate)
    {
        var before = DnFixtures.StageAGraph();
        var after = before.Clone();
        mutate(after);
        return CashUnitComparer.Compare(Observe(before, T0), Observe(after, T0.AddMinutes(1)));
    }

    [Fact]
    public void Two_identical_snapshots_have_no_changes()
    {
        Assert.Empty(Changes(_ => { }));
    }

    [Fact]
    public void A_count_change_is_arithmetic_with_an_undetermined_cause()
    {
        var changes = Changes(m => m.Patch(DnFixtures.UnitAddress(m, 7), 26, BitConverter.GetBytes(5u)));   // unit 8: ulCount 4 -> 5

        var c = Assert.Single(changes);
        Assert.Equal((CashUnitChangeKind.CountIncreased, "L8", 1, "Undetermined"), (c.Kind, c.CashUnitId, c.ObservedDelta, c.InferredCause));
    }

    [Fact]
    public void A_note_type_count_change_is_reported_per_note_id()
    {
        var changes = Changes(m =>
        {
            m.Patch(DnFixtures.UnitAddress(m, 4), 26, BitConverter.GetBytes(56u));        // unit 5: ulCount 57 -> 56
            var unit = m.Get(DnFixtures.UnitAddress(m, 4));
            var list = BitConverter.ToUInt32(unit, 40);
            var table = BitConverter.ToUInt32(m.Get(list), 2);
            var note265 = BitConverter.ToUInt32(m.Get(table), 4);
            m.Patch(note265, 2, BitConverter.GetBytes(26u));                              // note id 265: 27 -> 26
        });

        Assert.Contains(changes, c => c.Kind == CashUnitChangeKind.CountDecreased && c.CashUnitId == "L5" && c.ObservedDelta == -1);
        var n = Assert.Single(changes, c => c.Kind == CashUnitChangeKind.NoteTypeCountChanged);
        Assert.Equal((265, -1), (n.Counter!.NoteId, n.ObservedDelta));
    }

    [Fact]
    public void A_unit_whose_values_are_not_available_never_produces_a_count_change()
    {
        var changes = Changes(m => m.Patch(DnFixtures.UnitAddress(m, 2), 26, BitConverter.GetBytes(9u)));   // unit 3 is NOVAL: its ulCount means nothing

        Assert.Empty(changes);
    }

    [Fact]
    public void A_retract_units_counter_is_not_compared_as_an_item_count()
    {
        var changes = Changes(m => m.Patch(DnFixtures.UnitAddress(m, 0), 26, BitConverter.GetBytes(3u)));   // unit 1 is a retract unit: ulCount counts operations

        Assert.Empty(changes);
    }

    [Fact]
    public void A_changed_physical_id_on_the_same_logical_unit_is_a_reconfiguration_not_a_count_change()
    {
        var changes = Changes(m => m.Patch(DnFixtures.UnitAddress(m, 7), 10, "69799"u8.ToArray()));

        var c = Assert.Single(changes);
        Assert.Equal((CashUnitChangeKind.Reconfigured, "L8"), (c.Kind, c.CashUnitId));
    }

    [Fact]
    public void A_status_change_is_reported_with_the_threshold_kind()
    {
        var changes = Changes(m => m.Patch(DnFixtures.UnitAddress(m, 3), 34, BitConverter.GetBytes((ushort)3)));   // unit 4: OK -> LOW

        Assert.Contains(changes, c => c.Kind == CashUnitChangeKind.StatusChanged && c.CashUnitId == "L4");
        Assert.Contains(changes, c => c.Kind == CashUnitChangeKind.Low && c.CashUnitId == "L4");
    }

    [Fact]
    public void A_physical_unit_status_change_is_reported()
    {
        var changes = Changes(m =>
        {
            var unit = m.Get(DnFixtures.UnitAddress(m, 7));
            var table = BitConverter.ToUInt32(unit, 46);
            var phcu = BitConverter.ToUInt32(m.Get(table), 0);
            m.Patch(phcu, 21, BitConverter.GetBytes((ushort)4));   // usPStatus of unit 8's physical unit -> EMPTY
        });

        var c = Assert.Single(changes);
        Assert.Equal((CashUnitChangeKind.PhysicalUnitsChanged, "L8"), (c.Kind, c.CashUnitId));
    }

    [Fact]
    public void A_unit_that_disappears_is_removed_and_one_that_appears_is_inserted()
    {
        var removed = Changes(m => m.Patch(DnFixtures.RootAddress, 0, BitConverter.GetBytes((ushort)9)));
        var c = Assert.Single(removed);
        Assert.Equal((CashUnitChangeKind.Removed, "L10"), (c.Kind, c.CashUnitId));

        var before = DnFixtures.StageAGraph();
        before.Patch(DnFixtures.RootAddress, 0, BitConverter.GetBytes((ushort)9));
        var inserted = CashUnitComparer.Compare(Observe(before, T0), Observe(DnFixtures.StageAGraph(), T0.AddMinutes(1)));
        Assert.Equal((CashUnitChangeKind.Inserted, "L10"), (Assert.Single(inserted).Kind, Assert.Single(inserted).CashUnitId));
    }

    [Fact]
    public void A_failed_decode_followed_by_a_good_one_is_not_an_increase()
    {
        var before = DnFixtures.StageAGraph();
        before.Patch(DnFixtures.UnitAddress(before, 7), 2, BitConverter.GetBytes(99u));   // unit 8 fails the range check -> Unsupported, no count
        var changes = CashUnitComparer.Compare(Observe(before, T0), Observe(DnFixtures.StageAGraph(), T0.AddMinutes(1)));

        Assert.DoesNotContain(changes, c => c.Kind is CashUnitChangeKind.CountIncreased or CashUnitChangeKind.CountDecreased);
    }
}

/// <summary>Phase 15E: the verified CIM event decoders (ids and payloads from CWA 16926-15:2022 section 7) and the raw preservation of everything else.</summary>
public class CimEventTests
{
    private static XfsResultView View(Wire wire, long buffer, uint eventId) => new(wire.Result((nint)buffer, 0, 12, eventId));

    private static XfsEventDescriptor Descriptor(CimEventDecoder d, uint id) => d.Events.Single(e => e.EventId == id);

    [Fact]
    public void The_decoder_lists_exactly_the_verified_cim_events_with_the_spec_classes()
    {
        var d = new CimEventDecoder(new FakeNativeMemory());

        Assert.Equal(
            [(XfsEventClass.Service, 1301u), (XfsEventClass.Service, 1302u), (XfsEventClass.User, 1303u), (XfsEventClass.Service, 1304u), (XfsEventClass.Service, 1308u), (XfsEventClass.Service, 1318u)],
            d.Events.Select(e => (e.EventClass, e.EventId)));
        Assert.Equal(XfsServiceClass.Cim, d.ServiceClass);
        Assert.False(Descriptor(d, 1318).VerifiedAgainstSpec);   // the one 1318 seen on a DN200V does not match the structure: not claimed as verified
        Assert.All(d.Events.Where(e => e.EventId != 1318), e => Assert.True(e.VerifiedAgainstSpec));
    }

    [Fact]
    public void Safe_door_events_carry_no_payload()
    {
        using var wire = new Wire();
        var d = new CimEventDecoder(new FakeNativeMemory());

        var open = d.Decode(Descriptor(d, 1301), View(wire, 0, 1301));
        var closed = d.Decode(Descriptor(d, 1302), View(wire, 0, 1302));

        Assert.Equal(("Cim.SafeDoorOpen", 0), (open.Name, open.Fields.Count));
        Assert.Equal(("Cim.SafeDoorClosed", 0), (closed.Name, closed.Fields.Count));
    }

    [Fact]
    public void A_cash_unit_info_changed_event_decodes_the_unit_from_a_dn_structure()
    {
        using var wire = new Wire();
        var memory = DnFixtures.StageAGraph();
        var d = new CimEventDecoder(memory);

        var p = d.Decode(Descriptor(d, 1304), View(wire, DnFixtures.UnitAddress(memory, 7), 1304));   // unit 8

        Assert.Equal("Cim.CashUnitInfoChanged", p.Name);
        Assert.Equal("8", p.Fields["logicalNumber"]);
        Assert.Equal("69737", p.Fields["physicalUnitId"]);
        Assert.Equal("STATCULOW", p.Fields["status"]);
        Assert.Equal("AED", p.Fields["currency"]);
        Assert.Equal("100", p.Fields["denomination"]);
        Assert.Equal("4", p.Fields["noteCount"]);
    }

    [Fact]
    public void A_threshold_event_applies_the_same_null_rules_as_the_reader()
    {
        using var wire = new Wire();
        var memory = DnFixtures.StageAGraph();
        var d = new CimEventDecoder(memory);

        var retract = d.Decode(Descriptor(d, 1303), View(wire, DnFixtures.UnitAddress(memory, 0), 1303));   // unit 1: retract, blank currency, ulValues 0
        var noval = d.Decode(Descriptor(d, 1303), View(wire, DnFixtures.UnitAddress(memory, 2), 1303));     // unit 3: NOVAL

        Assert.Equal("Cim.CashUnitThreshold", retract.Name);
        Assert.DoesNotContain("noteCount", retract.Fields.Keys);
        Assert.DoesNotContain("denomination", retract.Fields.Keys);
        Assert.DoesNotContain("currency", retract.Fields.Keys);
        Assert.DoesNotContain("noteCount", noval.Fields.Keys);
        Assert.Equal("STATCUNOVAL", noval.Fields["status"]);
    }

    [Fact]
    public void A_counts_changed_event_lists_the_unit_numbers_and_never_reads_past_the_list()
    {
        using var wire = new Wire();
        var memory = new FakeNativeMemory();
        memory.Add(0x7200_0000, [3, 0, 0x00, 0x01, 0x00, 0x72]);                 // count 3, list at 0x72000100
        memory.Add(0x7200_0100, [5, 0, 8, 0, 9, 0]);
        var d = new CimEventDecoder(memory);

        var p = d.Decode(Descriptor(d, 1308), View(wire, 0x7200_0000, 1308));

        Assert.Equal(("Cim.CountsChanged", "3", "5,8,9"), (p.Name, p.Fields["count"], p.Fields["unitNumbers"]));

        memory.Remove(0x7200_0100);
        memory.Add(0x7200_0100, [5, 0]);                                         // only one of three entries readable
        var shortList = d.Decode(Descriptor(d, 1308), View(wire, 0x7200_0000, 1308));
        Assert.Equal("Unknown", shortList.Name);
        Assert.Contains("not readable", shortList.Fields["reason"], StringComparison.Ordinal);
    }

    [Fact]
    public void A_device_position_event_decodes_only_when_the_payload_is_the_one_word_structure()
    {
        using var wire = new Wire();
        var memory = new FakeNativeMemory();
        memory.Add(0x7300_0000, [1, 0]);
        var d = new CimEventDecoder(memory);

        var ok = d.Decode(Descriptor(d, 1318), View(wire, 0x7300_0000, 1318));

        Assert.Equal(("Cim.DevicePosition", "DEVICENOTINPOSITION"), (ok.Name, ok.Fields["position"]));
    }

    [Fact]
    public void The_unexplained_3240_byte_1318_payload_is_kept_raw_not_decoded()
    {
        using var wire = new Wire();
        var memory = new FakeNativeMemory();
        var payload = new byte[3240];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        memory.Add(0x7400_0000, payload);
        var d = new CimEventDecoder(memory);

        var p = d.Decode(Descriptor(d, 1318), View(wire, 0x7400_0000, 1318));

        Assert.Equal("Unknown", p.Name);
        Assert.Equal("3240", p.Fields["readableBytes"]);
        Assert.Equal("1318", p.Fields["eventId"]);
        Assert.Equal(64, p.Fields["rawPrefixHex"].Length);                       // 32 bytes, no more
        Assert.StartsWith("000102", p.Fields["rawPrefixHex"], StringComparison.Ordinal);
        Assert.DoesNotContain("position", p.Fields.Keys);
    }

    [Fact]
    public void An_unreadable_or_null_payload_is_never_dereferenced()
    {
        using var wire = new Wire();
        var memory = new FakeNativeMemory();
        var d = new CimEventDecoder(memory);

        var nullBuffer = d.Decode(Descriptor(d, 1304), View(wire, 0, 1304));
        var wild = d.Decode(Descriptor(d, 1304), View(wire, 0x7500_0000, 1304));

        Assert.Equal(("Unknown", "false"), (nullBuffer.Name, nullBuffer.Fields["hasBuffer"]));
        Assert.Equal("Unknown", wild.Name);
        Assert.Equal(0, memory.Reads);
    }

    [Fact]
    public void The_registry_decodes_cim_events_and_delivers_every_other_cim_id_unknown_with_its_raw_facts()
    {
        using var wire = new Wire();
        var memory = DnFixtures.StageAGraph();
        memory.Add(0x7600_0000, [0xDE, 0xAD, 0xBE, 0xEF]);
        var registry = new XfsEventDecoderRegistry();
        StandardEventDecoders.RegisterSystemAndUnknown(registry);
        registry.RegisterCimEvents(memory);

        var decoded = registry.TryDecode(XfsServiceClass.Cim, XfsEventClass.Service, 1304, View(wire, DnFixtures.UnitAddress(memory, 8), 1304), out var p1);
        var other = registry.TryDecode(XfsServiceClass.Cim, XfsEventClass.Service, 1307, View(wire, 0x7600_0000, 1307), out var p2);
        var cdm = registry.TryDecode(XfsServiceClass.Cdm, XfsEventClass.Service, 302, View(wire, 0x7600_0000, 302), out var p3);

        Assert.True(decoded);
        Assert.Equal("Cim.CashUnitInfoChanged", ((CanonicalPayload)p1!).Name);
        Assert.True(other);
        var unknown = (CanonicalPayload)p2!;
        Assert.Equal(("Unknown", "1307", "DEADBEEF", "4"), (unknown.Name, unknown.Fields["eventId"], unknown.Fields["rawPrefixHex"], unknown.Fields["readableBytes"]));
        Assert.True(cdm);                                                        // the previous (generic) fallback still serves other classes
        Assert.DoesNotContain("rawPrefixHex", ((CanonicalPayload)p3!).Fields.Keys);
    }

    [Fact]
    public void The_notification_keeps_the_raw_id_and_marks_undecoded_events()
    {
        var device = new DeviceDescriptor { DeviceId = "CIM1", DeviceClass = DeviceClass.CashAcceptor, LogicalName = "DN_CimRm4V" };
        XfsServiceEvent Event(uint id, CanonicalPayload payload) => new()
        {
            ServiceHandle = 12, ServiceClass = XfsServiceClass.Cim, EventClass = XfsEventClass.Service, EventId = id, ReceivedUtc = DateTimeOffset.UnixEpoch, Payload = payload,
        };

        var decoded = NotificationTranslator.Translate(
            Event(1304, new CanonicalPayload("Cim.CashUnitInfoChanged", new Dictionary<string, string> { ["logicalNumber"] = "8", ["noteCount"] = "4" })), device, VendorType.DieboldNixdorf);
        var raw = NotificationTranslator.Translate(
            Event(1318, new CanonicalPayload("Unknown", new Dictionary<string, string> { ["eventId"] = "1318", ["readableBytes"] = "3240", ["rawPrefixHex"] = "00010203", ["reason"] = "payload does not match" })), device, VendorType.DieboldNixdorf);

        Assert.Equal((1304u, "Cim.CashUnitInfoChanged", true, DeviceNotificationKind.ServiceEvent), (decoded.RawEventId, decoded.EventName, decoded.PayloadDecoded, decoded.Kind));
        Assert.Contains("logicalNumber=8", decoded.Detail, StringComparison.Ordinal);
        Assert.Equal((1318u, null, false), (raw.RawEventId, raw.EventName, raw.PayloadDecoded));
        Assert.Equal("00010203", raw.Fields!["rawPrefixHex"]);                  // kept locally for audit ...
        Assert.DoesNotContain("0001", raw.Detail, StringComparison.Ordinal);    // ... never copied into the journal text
        Assert.Contains("readableBytes=3240", raw.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void An_event_without_a_payload_keeps_the_old_shape()
    {
        var device = new DeviceDescriptor { DeviceId = "CIM1", DeviceClass = DeviceClass.CashAcceptor, LogicalName = "x" };
        var e = new XfsServiceEvent { ServiceHandle = 12, ServiceClass = XfsServiceClass.Cim, EventClass = XfsEventClass.Service, EventId = 1301, ReceivedUtc = DateTimeOffset.UnixEpoch };

        var n = NotificationTranslator.Translate(e, device, VendorType.DieboldNixdorf);

        Assert.Equal((1301u, null, null, false), (n.RawEventId, n.EventName, n.Fields, n.PayloadDecoded));
        Assert.Null(n.Detail);
    }
}

/// <summary>The monitoring path is read only: nothing in the CIM code can send a command.</summary>
public class CimReadOnlyTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ATM360.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("ATM360.sln not found above the test output.");
    }

    [Fact]
    public void The_cim_sources_contain_no_execute_call_site()
    {
        var files = Directory.GetFiles(Path.Combine(Root(), "src", "Xfs", "XFS.Cim"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Append(Path.Combine(Root(), "src", "Devices", "ATM.Devices.Xfs", "CimCashUnits.cs"))
            .ToList();
        Assert.True(files.Count >= 5);

        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var forbidden in new[] { "AsyncExecute", ".Execute(", "WFSExecute", "EnableExecute = true" })
            {
                Assert.False(text.Contains(forbidden, StringComparison.Ordinal), $"{Path.GetFileName(file)} contains '{forbidden}'");
            }
        }
    }

    [Fact]
    public void The_only_categories_the_reader_asks_for_are_the_two_information_queries()
    {
        Assert.Equal(1303u, CimIds.InfCashUnitInfo);
        Assert.Equal(1306u, CimIds.InfBanknoteTypes);
        Assert.Equal(CimIds.ServiceOffset + 3, CimIds.InfCashUnitInfo);
        Assert.Equal(CimIds.ServiceOffset + 6, CimIds.InfBanknoteTypes);
    }
}
