using Atm360.Devices;

namespace DeviceTests;

/// <summary>
/// CIM-CASH-004, 007..010, 013, 018 and the reconciliation rules. ALL DATA HERE IS SYNTHETIC. These tests prove the comparison and reconciliation logic only;
/// they say nothing about what a DN200V reports.
/// </summary>
public class CashUnitModelTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CashUnitObservation Unit(int number, int? count = 100, string? physical = null, string? currency = "AED", long? den = 100, CashState status = CashState.Ok,
        CashDataQuality q = CashDataQuality.Reported, string device = "D1", DateTimeOffset? at = null) => new()
    {
        AtmId = "A1", DeviceId = device, ServiceClass = "CDM", LogicalServiceName = "SYNTH", CashUnitId = physical ?? $"#{number}", LogicalNumber = number, PhysicalUnitId = physical,
        UnitType = CassetteType.Dispense, Currency = currency, Denomination = den, NoteCount = count, Capacity = 500, Status = status, DataQuality = q, CapturedUtc = at ?? T0, Source = "synthetic fixture",
    };

    [Fact] // CIM-CASH-007 / 008
    public void Count_changes_report_the_observed_delta_and_never_a_cause()
    {
        var up = CashUnitComparer.Compare([Unit(1, 100)], [Unit(1, 130)]).Single();
        Assert.Equal(CashUnitChangeKind.CountIncreased, up.Kind);
        Assert.Equal(30, up.ObservedDelta);
        Assert.Equal("Undetermined", up.InferredCause);

        var down = CashUnitComparer.Compare([Unit(1, 100)], [Unit(1, 40)]).Single();
        Assert.Equal(CashUnitChangeKind.CountDecreased, down.Kind);
        Assert.Equal(-60, down.ObservedDelta);
        Assert.Equal("Undetermined", down.InferredCause);
    }

    [Fact] // CIM-CASH-013
    public void Identical_snapshots_produce_no_changes()
    {
        Assert.Empty(CashUnitComparer.Compare([Unit(1), Unit(2, 7)], [Unit(1), Unit(2, 7)]));
    }

    [Fact]
    public void A_count_that_was_not_reported_is_not_an_increase_when_it_appears()
    {
        Assert.Empty(CashUnitComparer.Compare([Unit(1, null, q: CashDataQuality.Unknown)], [Unit(1, 100)]));
        Assert.Empty(CashUnitComparer.Compare([Unit(1, 100)], [Unit(1, null, q: CashDataQuality.Unknown)]));
        Assert.Empty(CashUnitComparer.Compare([Unit(1, 100, q: CashDataQuality.Unsupported)], [Unit(1, 200, q: CashDataQuality.Unsupported)]));
    }

    [Fact] // CIM-CASH-009
    public void A_different_physical_unit_in_the_same_slot_is_a_replacement_not_a_count_change()
    {
        var change = CashUnitComparer.Compare([Unit(2, 100, "PU-OLD")], [Unit(2, 500, "PU-NEW")]).Single();
        Assert.Equal(CashUnitChangeKind.Replaced, change.Kind);
        Assert.Null(change.ObservedDelta);
    }

    [Fact]
    public void Units_are_matched_by_identity_not_by_position()
    {
        var before = new[] { Unit(1, 10, "A"), Unit(2, 20, "B") };
        var after = new[] { Unit(2, 20, "B"), Unit(1, 10, "A") }; // order swapped
        Assert.Empty(CashUnitComparer.Compare(before, after));
    }

    [Fact]
    public void Inserted_and_removed_units_are_reported()
    {
        var c = CashUnitComparer.Compare([Unit(1)], [Unit(1), Unit(3)]);
        Assert.Equal(CashUnitChangeKind.Inserted, Assert.Single(c).Kind);
        var r = CashUnitComparer.Compare([Unit(1), Unit(3)], [Unit(1)]);
        Assert.Equal(CashUnitChangeKind.Removed, Assert.Single(r).Kind);
    }

    [Fact]
    public void A_reconfigured_unit_is_not_compared_by_count()
    {
        var c = CashUnitComparer.Compare([Unit(1, 100, den: 100)], [Unit(1, 5, den: 500)]);
        Assert.Equal(CashUnitChangeKind.Reconfigured, Assert.Single(c).Kind);
    }

    [Fact] // CIM-CASH-010
    public void A_count_that_drops_to_zero_is_a_decrease_with_the_status_change_and_no_invented_reset_cause()
    {
        var c = CashUnitComparer.Compare([Unit(1, 100)], [Unit(1, 0, status: CashState.Empty)]);
        Assert.Contains(c, x => x.Kind == CashUnitChangeKind.CountDecreased && x.ObservedDelta == -100);
        Assert.Contains(c, x => x.Kind == CashUnitChangeKind.Empty);
        Assert.All(c, x => Assert.Equal("Undetermined", x.InferredCause));
    }

    [Fact]
    public void Status_changes_raise_the_matching_low_full_or_unavailable_kinds()
    {
        Assert.Contains(CashUnitComparer.Compare([Unit(1)], [Unit(1, status: CashState.Low)]), x => x.Kind == CashUnitChangeKind.Low);
        Assert.Contains(CashUnitComparer.Compare([Unit(1)], [Unit(1, status: CashState.Full)]), x => x.Kind == CashUnitChangeKind.Full);
        Assert.Contains(CashUnitComparer.Compare([Unit(1)], [Unit(1, status: CashState.Missing)]), x => x.Kind == CashUnitChangeKind.Unavailable);
    }

    [Fact] // CIM-CASH-004 / 018
    public void Missing_fields_stay_null_and_never_become_zero()
    {
        var d = new DeviceDescriptor { DeviceId = "D1", AtmId = "A1", DeviceClass = DeviceClass.CashDispenser, LogicalName = "L" };
        var unit = new CashUnitSnapshot { Number = 4, Type = CassetteType.Dispense, Count = 20, Maximum = 0, State = CashState.Ok };
        var o = CashUnitObservations.FromCdm(d, VendorType.GRG, [unit], T0).Single();
        Assert.Null(o.Denomination);
        Assert.Null(o.Currency);
        Assert.Null(o.Capacity);
        Assert.Null(o.Threshold);
        Assert.Null(o.RetractCount);
        Assert.Equal(CashDataQuality.Partial, o.DataQuality);
        Assert.Equal("#4", o.CashUnitId);
        Assert.Equal(VendorType.GRG, o.Vendor);
    }

    [Fact]
    public void A_physical_id_becomes_the_stable_identity()
    {
        var d = new DeviceDescriptor { DeviceId = "D1", DeviceClass = DeviceClass.CashDispenser, LogicalName = "L" };
        var unit = new CashUnitSnapshot { Number = 1, UnitId = "AB123", Type = CassetteType.Dispense, Count = 1, Maximum = 10, Currency = "aed", Denomination = 50 };
        var o = CashUnitObservations.FromCdm(d, VendorType.DieboldNixdorf, [unit], T0).Single();
        Assert.Equal("AB123", o.CashUnitId);
        Assert.Equal("AED", o.Currency);
        Assert.Equal(CashDataQuality.Reported, o.DataQuality);
        Assert.Equal("D1", o.AtmId); // falls back to the device id
    }

    [Fact]
    public void Reconciliation_reports_the_delta_and_leaves_the_outcome_not_verified()
    {
        var before = new[] { Unit(1, 100, den: 100), Unit(2, 50, den: 200) };
        var after = new[] { Unit(1, 80, den: 100), Unit(2, 50, den: 200) };
        var report = CashReconciler.Reconcile(before, after);
        var d = Assert.Single(report.Deltas);
        Assert.Equal(-20, d.Delta);
        Assert.Equal(-2000, d.ValueDelta);
        Assert.Equal(VerifiedTransactionOutcome.NotVerified, report.Outcome);
        Assert.NotEmpty(report.Caveats);
        Assert.Contains(report.Caveats, c => c.Contains("never netted", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Reconciliation_skips_units_it_cannot_compare_and_says_why()
    {
        var before = new[] { Unit(1, null, q: CashDataQuality.Unknown), Unit(2, 10, "OLD"), Unit(3, 5) };
        var after = new[] { Unit(1, 9), Unit(2, 10, "NEW") };
        var report = CashReconciler.Reconcile(before, after);
        Assert.Empty(report.Deltas);
        Assert.True(report.UnitsNotComparable.Count >= 3);
    }

    [Fact]
    public void A_value_delta_needs_both_currency_and_denomination()
    {
        Assert.Null(new ObservedCounterDelta("D", "U", null, 100, 1, 2, 1, CashDataQuality.Reported).ValueDelta);
        Assert.Null(new ObservedCounterDelta("D", "U", "AED", null, 1, 2, 1, CashDataQuality.Reported).ValueDelta);
    }
}
