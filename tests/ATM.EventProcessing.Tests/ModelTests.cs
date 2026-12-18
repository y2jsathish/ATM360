using Atm360.Devices;
using Atm360.EventProcessing;
using Atm360.Monitoring;

namespace ATM.EventProcessing.Tests;

public class SanitizerTests
{
    private static EventAttributeSanitizer Make(Action<EventProcessingOptions>? c = null)
    {
        var o = new EventProcessingOptions();
        c?.Invoke(o);
        return new EventAttributeSanitizer(o);
    }

    [Fact]
    public void Keys_not_on_the_allow_list_are_dropped()
    {
        var r = Make().Sanitize([new("detail", "ok"), new("whatever", "x")]);
        Assert.Equal("ok", r["detail"]);
        Assert.False(r.ContainsKey("whatever"));
    }

    [Theory]
    [InlineData("card_number")]
    [InlineData("pinblock")]
    [InlineData("Track2")]
    [InlineData("masterkey")]
    public void Sensitive_looking_keys_are_dropped_even_when_allow_listed(string key)
    {
        var s = Make(o => o.AllowedAttributeKeys.Add(key));
        Assert.Empty(s.Sanitize([new(key, "1")]));
    }

    [Fact]
    public void Luhn_valid_card_numbers_are_redacted_in_values()
    {
        var r = Make().Sanitize([new("detail", "card 4111 1111 1111 1111 rejected"), new("reason", "pan=4111-1111-1111-1111;")]);
        Assert.Equal("card " + EventAttributeSanitizer.RedactedPan + " rejected", r["detail"]);
        Assert.Contains(EventAttributeSanitizer.RedactedPan, r["reason"]);
        Assert.DoesNotContain("4111", r["detail"]);
    }

    [Fact]
    public void Long_digit_runs_that_fail_luhn_are_kept()
    {
        var r = Make().Sanitize([new("detail", "serial 1234567890123456")]);
        Assert.Equal("serial 1234567890123456", r["detail"]);
    }

    [Fact]
    public void Values_are_cut_and_the_whole_set_fits_the_column()
    {
        var s = Make(o => o.AllowedAttributeKeys.UnionWith(Enumerable.Range(0, 100).Select(i => "k" + i)));
        var input = Enumerable.Range(0, 100).Select(i => new KeyValuePair<string, string>("k" + i, new string('x', 500)));
        var r = s.Sanitize(input);
        Assert.All(r.Values, v => Assert.True(v.Length <= 200));
        Assert.True(EventAttributeSanitizer.ToJson(r).Length <= 2000);
        Assert.Equal("true", r["truncated"]);
    }
}

public class ClassifierTests
{
    [Theory]
    [InlineData(DeviceNotificationKind.StatusChanged, EventClass.System, SeverityLevel.Info)]
    [InlineData(DeviceNotificationKind.HardwareError, EventClass.System, SeverityLevel.Major)]
    [InlineData(DeviceNotificationKind.SoftwareError, EventClass.System, SeverityLevel.Major)]
    [InlineData(DeviceNotificationKind.UserError, EventClass.System, SeverityLevel.Warning)]
    [InlineData(DeviceNotificationKind.VersionError, EventClass.System, SeverityLevel.Minor)]
    [InlineData(DeviceNotificationKind.FraudAttempt, EventClass.System, SeverityLevel.Critical)]
    [InlineData(DeviceNotificationKind.ApplicationDisconnected, EventClass.System, SeverityLevel.Major)]
    [InlineData(DeviceNotificationKind.SystemEvent, EventClass.System, SeverityLevel.Warning)]
    [InlineData(DeviceNotificationKind.ServiceEvent, EventClass.Service, SeverityLevel.Info)]
    [InlineData(DeviceNotificationKind.UserEvent, EventClass.User, SeverityLevel.Info)]
    [InlineData(DeviceNotificationKind.ExecuteEvent, EventClass.Execute, SeverityLevel.Info)]
    [InlineData(DeviceNotificationKind.LinkDiagnostic, EventClass.Agent, SeverityLevel.Major)]
    public void Default_mapping(DeviceNotificationKind kind, EventClass cls, SeverityLevel sev)
    {
        var c = new EventClassifier(new EventProcessingOptions()).Classify(N(kind, 1));
        Assert.Equal(cls, c.EventClass);
        Assert.Equal(sev, c.Severity);
    }

    [Fact]
    public void Catalog_overrides_type_and_severity_for_a_specific_raw_id_and_device_class()
    {
        var o = new EventProcessingOptions();
        o.Catalog.Add(new EventCatalogEntry { EventClass = EventClass.Service, RawEventId = 7, DeviceClass = DeviceClass.CashDispenser, EventType = "CashUnitThreshold", Severity = SeverityLevel.Warning });
        var c = new EventClassifier(o);
        Assert.Equal("CashUnitThreshold", c.Classify(N(DeviceNotificationKind.ServiceEvent, 7)).EventType);
        Assert.Equal(EventTypes.ServiceEvent, c.Classify(N(DeviceNotificationKind.ServiceEvent, 8)).EventType);
        Assert.Equal(EventTypes.ServiceEvent, c.Classify(N(DeviceNotificationKind.ServiceEvent, 7, DeviceClass.CardReader)).EventType);
    }

    internal static DeviceNotification N(DeviceNotificationKind kind, uint raw, DeviceClass dc = DeviceClass.CashDispenser) => new()
    {
        DeviceId = "CDM1",
        DeviceClass = dc,
        Vendor = VendorType.NCR,
        Kind = kind,
        RawEventId = raw,
        ObservedUtc = Harness.T0,
    };
}

public class IngestionTests
{
    [Fact]
    public void Ingestor_queues_a_classified_event_with_the_atm_id_from_the_descriptor()
    {
        using var h = new Harness();
        var ing = new EventIngestor(new EventClassifier(h.Options), h.Factory, h.Queue, h.Metrics);
        var d = new DeviceDescriptor { DeviceId = "CDM1", AtmId = "ATM9", DeviceClass = DeviceClass.CashDispenser, LogicalName = "CashDispenser1" };
        ing.OnNotification(d, ClassifierTests.N(DeviceNotificationKind.HardwareError, 3) with { Detail = "jam" });
        Assert.True(h.Queue.TryDequeue(out var e));
        Assert.Equal("ATM9", e.AtmId);
        Assert.Equal(EventTypes.HardwareError, e.EventType);
        Assert.Equal("jam", e.Attribute("detail"));
        Assert.Equal("3", e.Attribute("raw_event_id"));
        Assert.Equal(3u, e.RawEventId);
    }

    [Fact]
    public void Atm_id_falls_back_to_the_device_id()
    {
        using var h = new Harness();
        var ing = new EventIngestor(new EventClassifier(h.Options), h.Factory, h.Queue, h.Metrics);
        ing.OnNotification(new DeviceDescriptor { DeviceId = "CDM1", DeviceClass = DeviceClass.CashDispenser, LogicalName = "x" }, ClassifierTests.N(DeviceNotificationKind.UserError, 1));
        Assert.True(h.Queue.TryDequeue(out var e));
        Assert.Equal("CDM1", e.AtmId);
    }

    [Fact]
    public void Ingestor_never_throws_into_the_device_layer()
    {
        using var h = new Harness();
        var ing = new EventIngestor(new EventClassifier(h.Options), h.Factory, new Throwing(), h.Metrics);
        ing.OnNotification(new DeviceDescriptor { DeviceId = "CDM1", DeviceClass = DeviceClass.CashDispenser, LogicalName = "x" }, ClassifierTests.N(DeviceNotificationKind.UserError, 1));
        Assert.Equal(1, h.Metrics.Snapshot().IngestFailures);
    }

    private sealed class Throwing : IEventSubmitter
    {
        public bool Submit(AtmEvent e) => throw new InvalidOperationException("boom");
    }
}

public class MonitoringSourceTests
{
    private static (MonitoringEventSource Src, Harness H) Make()
    {
        var h = new Harness();
        var cache = new DeviceStateCache(new DeviceHealthCalculator(), _ => TimeSpan.FromMinutes(5));
        var tracker = new AtmStateTracker(cache, new AtmStateAggregator(new MonitoringOptions()));
        return (new MonitoringEventSource(cache, tracker, h.Factory, h.Queue, h.Metrics), h);
    }

    private static DeviceStateEntry Entry(DeviceLinkState link = DeviceLinkState.Connected, params ConditionFinding[] findings) => new()
    {
        Descriptor = new DeviceDescriptor { DeviceId = "CDM1", AtmId = "ATM1", DeviceClass = DeviceClass.CashDispenser, LogicalName = "x" },
        RegisteredUtc = Harness.T0,
        Link = link,
        Findings = findings,
        Health = new HealthScore(40),
    };

    [Fact]
    public void Raised_and_cleared_conditions_become_agent_events_with_the_finding_severity()
    {
        var (src, h) = Make();
        var cur = Entry(DeviceLinkState.Connected, new ConditionFinding(MonitoredCondition.CashEmpty, SeverityLevel.Major, "no cash"));
        var change = new DeviceStateChange(Entry(), cur, DeviceChangeKinds.Conditions, [MonitoredCondition.CashEmpty], [MonitoredCondition.PaperLow], Harness.T0);
        var events = src.Map(change).ToList();
        var raised = Assert.Single(events, e => e.EventType == EventTypes.ConditionRaised);
        Assert.Equal(SeverityLevel.Major, raised.Severity);
        Assert.Equal("CashEmpty", raised.Attribute("condition"));
        Assert.All(events, e => Assert.Equal(EventClass.Agent, e.EventClass));
        Assert.Contains(events, e => e.EventType == EventTypes.ConditionCleared && e.Attribute("condition") == "PaperLow");
    }

    [Theory]
    [InlineData(DeviceLinkState.Unreachable, SeverityLevel.Major)]
    [InlineData(DeviceLinkState.Recovering, SeverityLevel.Warning)]
    [InlineData(DeviceLinkState.Connected, SeverityLevel.Info)]
    public void Link_changes_are_severity_graded(DeviceLinkState link, SeverityLevel sev)
    {
        var (src, _) = Make();
        var e = Assert.Single(src.Map(new DeviceStateChange(Entry(DeviceLinkState.Connecting), Entry(link), DeviceChangeKinds.Link, [], [], Harness.T0)));
        Assert.Equal(EventTypes.LinkChanged, e.EventType);
        Assert.Equal(sev, e.Severity);
    }

    private static DeviceStateEntry CashEntry(int count, string? physical = null) => Entry() with
    {
        Status = new CashDispenserStatus
        {
            DeviceClass = DeviceClass.CashDispenser, State = DeviceState.Online, Vendor = VendorType.GenericXfs, ObservedUtc = Harness.T0, UnitsReported = true,
            Units = [new CashUnitSnapshot { Number = 1, UnitId = physical, Type = CassetteType.Dispense, Currency = "AED", Denomination = 100, Count = count, Maximum = 500, State = CashState.Ok }],
        },
    };

    [Fact] // CIM-CASH-007 / 008 end to end through the event source (SYNTHETIC data)
    public void A_cash_count_change_becomes_one_agent_event_with_the_delta_and_an_undetermined_cause()
    {
        var (src, _) = Make();
        Assert.True(DeviceStateCache.CashUnitChanges(CashEntry(100), CashEntry(70)).Count == 1);
        var e = Assert.Single(src.Map(new DeviceStateChange(CashEntry(100), CashEntry(70), DeviceChangeKinds.CashUnits, [], [], Harness.T0)));
        Assert.Equal(EventTypes.CashUnitChanged, e.EventType);
        Assert.Equal(EventClass.Agent, e.EventClass);
        Assert.Equal("CountDecreased", e.Attribute("kind"));
        Assert.Equal("-30", e.Attribute("observed_delta"));
        Assert.Equal("100", e.Attribute("previous_count"));
        Assert.Equal("70", e.Attribute("current_count"));
        Assert.Equal("Undetermined", e.Attribute("cause"));
        Assert.Equal("AED", e.Attribute("currency"));
    }

    private static DeviceStateEntry CimEntry(int count, int note265, string physical = "69737") => Entry() with
    {
        Descriptor = new DeviceDescriptor { DeviceId = "CIM1", AtmId = "ATM1", DeviceClass = DeviceClass.CashAcceptor, LogicalName = "DN_CimRm4V" },
        Status = new CashAcceptorStatus
        {
            DeviceClass = DeviceClass.CashAcceptor, State = DeviceState.Online, Vendor = VendorType.DieboldNixdorf, ObservedUtc = Harness.T0, CashUnitsReported = true,
            Units =
            [
                new CashAcceptorUnit
                {
                    LogicalNumber = 5, PhysicalUnitId = physical, UnitType = CassetteType.Deposit, NoteCount = count, Status = CashState.Ok, DataQuality = CashDataQuality.Reported,
                    Counters = [new DenominationCounter(265, null, null, note265, DenominationCounter.NoteNumberList)],
                },
            ],
        },
    };

    [Fact]
    public void A_cim_unit_change_is_keyed_by_logical_number_and_carries_the_note_id_without_inventing_a_denomination()
    {
        var (src, _) = Make();

        var events = src.Map(new DeviceStateChange(CimEntry(57, 27), CimEntry(56, 26), DeviceChangeKinds.CashUnits, [], [], Harness.T0)).ToList();

        var unit = Assert.Single(events, e => e.Attribute("kind") == "CountDecreased");
        Assert.Equal(("L5", "5", "69737", "CIM", "-1"), (unit.Attribute("cash_unit_id"), unit.Attribute("logical_number"), unit.Attribute("physical_unit_id"), unit.Attribute("service_class"), unit.Attribute("observed_delta")));
        var note = Assert.Single(events, e => e.Attribute("kind") == "NoteTypeCountChanged");
        Assert.Equal(("265", "-1"), (note.Attribute("note_id"), note.Attribute("observed_delta")));
        Assert.Null(note.Attribute("denomination"));
        Assert.All(events, e => Assert.Equal("Undetermined", e.Attribute("cause")));
    }

    [Fact]
    public void A_cim_physical_id_change_on_the_same_logical_unit_is_a_reconfiguration()
    {
        var changes = DeviceStateCache.CashUnitChanges(CimEntry(57, 27), CimEntry(57, 27, physical: "69799"));

        var c = Assert.Single(changes);
        Assert.Equal((CashUnitChangeKind.Reconfigured, "L5"), (c.Kind, c.CashUnitId));
    }

    [Fact]
    public void No_cash_event_is_produced_when_the_counts_did_not_change_or_were_not_read()
    {
        Assert.Empty(DeviceStateCache.CashUnitChanges(CashEntry(5), CashEntry(5)));
        Assert.Empty(DeviceStateCache.CashUnitChanges(null, CashEntry(5)));
        Assert.Empty(DeviceStateCache.CashUnitChanges(Entry(), CashEntry(5)));
    }

    [Fact]
    public void Health_band_change_is_reported_and_registration_alone_is_not()
    {
        var (src, _) = Make();
        var e = Assert.Single(src.Map(new DeviceStateChange(Entry(), Entry(), DeviceChangeKinds.HealthBand, [], [], Harness.T0)));
        Assert.Equal(EventTypes.HealthBandChanged, e.EventType);
        Assert.Empty(src.Map(new DeviceStateChange(null, Entry(), DeviceChangeKinds.Registered, [], [], Harness.T0)));
    }

    [Fact]
    public void A_device_state_change_is_reported_with_the_device_and_its_new_state_so_an_idle_atm_still_shows_device_status()
    {
        var (src, _) = Make();
        DeviceStateEntry WithState(DeviceState s) => Entry() with { Status = new CashDispenserStatus { DeviceClass = DeviceClass.CashDispenser, State = s, Vendor = VendorType.GenericXfs, ObservedUtc = Harness.T0 } };

        var first = Assert.Single(src.Map(new DeviceStateChange(Entry(), WithState(DeviceState.Online), DeviceChangeKinds.State, [], [], Harness.T0)));
        Assert.Equal(EventTypes.DeviceStatusChanged, first.EventType);
        Assert.Equal(SeverityLevel.Info, first.Severity);
        Assert.Equal(DeviceState.Online, first.DeviceState);
        Assert.NotNull(first.DeviceId);
        Assert.Equal("None", first.Attribute("previous"));
        Assert.Equal("Online", first.Attribute("current"));

        var down = Assert.Single(src.Map(new DeviceStateChange(WithState(DeviceState.Online), WithState(DeviceState.Offline), DeviceChangeKinds.State, [], [], Harness.T0)));
        Assert.Equal(SeverityLevel.Warning, down.Severity);
        Assert.Equal(DeviceState.Offline, down.DeviceState);
        Assert.Equal("Online", down.Attribute("previous"));

        // no state known yet, or a change that is not a state change: nothing is said
        Assert.Empty(src.Map(new DeviceStateChange(Entry(), Entry(), DeviceChangeKinds.State, [], [], Harness.T0)));
        Assert.Empty(src.Map(new DeviceStateChange(WithState(DeviceState.Online), WithState(DeviceState.Online), DeviceChangeKinds.Staleness, [], [], Harness.T0)));
    }

    [Fact]
    public void Atm_going_out_of_service_is_critical_and_an_unchanged_state_is_silent()
    {
        var (src, h) = Make();
        AtmOperationalSummary S(OperationalState s) => new() { AtmId = "ATM1", State = s, Reasons = [new OperationalReason(OperationalReasonCode.CannotDispense, "CDM1", "no cash")], ComputedUtc = Harness.T0 };
        src.OnAtmChange(new AtmStateChange(S(OperationalState.InService), S(OperationalState.OutOfService)));
        src.OnAtmChange(new AtmStateChange(S(OperationalState.OutOfService), S(OperationalState.OutOfService)));
        Assert.True(h.Queue.TryDequeue(out var e));
        Assert.Equal(EventTypes.AtmStateChanged, e.EventType);
        Assert.Equal(SeverityLevel.Critical, e.Severity);
        Assert.Equal("CannotDispense", e.Attribute("reason"));
        Assert.False(h.Queue.TryDequeue(out _));
    }
}
