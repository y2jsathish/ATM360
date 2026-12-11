using Atm360.AssetManagement;

namespace Atm360.Provisioning.Tests;

public class ChangeReleaseTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan t) => _now += t;
    }

    private sealed class Verifier : IReleaseItemVerifier
    {
        public Task<string?> VerifyAsync(ReleaseItem item, CancellationToken ct) => Task.FromResult<string?>(item.Reference == "bad" ? "not approved" : null);
    }

    private sealed record Env(ChangeService Changes, ReleaseService Releases, Clock Clock);

    private static Env Setup(bool enabled = true)
    {
        var clock = new Clock(T0);
        var o = new ProvisioningOptions { Enabled = enabled };
        var cs = new InMemoryChangeStore();
        var changes = new ChangeService(cs, o, clock);
        return new Env(changes, new ReleaseService(new InMemoryReleaseStore(), cs, changes, new Verifier(), o, clock), clock);
    }

    private static NewChange Chg(ChangeType type = ChangeType.Normal, int startHours = 1, int lengthHours = 24, string bank = "BANKA", string? region = "North", FleetVendor? vendor = FleetVendor.Ncr) =>
        new("Upgrade agents", "desc", type, ChangeRisk.Medium, bank, region, vendor, T0.AddHours(startHours), T0.AddHours(startHours + lengthHours));

    private static async Task<ChangeRequest> Approved(Env e, NewChange? n = null, string by = "alice", string approver = "bob")
    {
        var c = (await e.Changes.CreateAsync(n ?? Chg(), by, FleetScope.All, Ct)).Value!;
        c = (await e.Changes.SubmitAsync(c.Id, c.Revision, by, FleetScope.All, Ct)).Value!;
        var d = await e.Changes.DecideAsync(c.Id, true, n?.Type == ChangeType.Emergency ? "urgent" : null, c.Revision, approver, FleetScope.All, Ct);
        Assert.True(d.Ok, d.Message);
        return d.Value!;
    }

    private static NewRelease Rel(Guid changeId, string version = "1.0", params ReleaseRing[] rings) => new("Agent update", version, null, "BANKA", "North", FleetVendor.Ncr, changeId, [new ReleaseItem(ReleaseItemKind.Other, "agent 2.1", "")],
        rings.Length > 0 ? rings : new[] { new ReleaseRing(0, "Pilot", 24), new ReleaseRing(0, "Everyone", 0) });

    [Fact]
    public async Task Off_by_default()
    {
        var e = Setup(enabled: false);
        Assert.Equal(FleetError.Disabled, (await e.Changes.CreateAsync(Chg(), "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Disabled, (await e.Changes.CreateFreezeAsync("x", null, null, T0, T0.AddDays(1), "y", "alice", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task A_change_is_decided_by_someone_else_and_gets_a_reference()
    {
        var e = Setup();
        var c = (await e.Changes.CreateAsync(Chg(), "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal("CHG-000001", c.Reference);
        Assert.Equal(FleetError.NotAllowed, (await e.Changes.DecideAsync(c.Id, true, null, c.Revision, "bob", FleetScope.All, Ct)).Error);   // not submitted yet
        c = (await e.Changes.SubmitAsync(c.Id, c.Revision, "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.NeedsApproval, (await e.Changes.DecideAsync(c.Id, true, null, c.Revision, "ALICE", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Changes.DecideAsync(c.Id, false, null, c.Revision, "bob", FleetScope.All, Ct)).Error);   // a rejection needs a note
        var done = (await e.Changes.DecideAsync(c.Id, true, null, c.Revision, "bob", FleetScope.All, Ct)).Value!;
        Assert.Equal(ChangeState.Approved, done.State);
        Assert.Equal("bob", done.DecidedBy);
        Assert.Equal(FleetError.Invalid, (await e.Changes.CloseAsync(done.Id, true, " ", done.Revision, "alice", FleetScope.All, Ct)).Error);
        var closed = (await e.Changes.CloseAsync(done.Id, true, "Rolled out", done.Revision, "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(ChangeState.Implemented, closed.State);
        Assert.Equal(FleetError.NotAllowed, (await e.Changes.CancelAsync(done.Id, "late", closed.Revision, "alice", FleetScope.All, Ct)).Error);
        var events = (await e.Changes.EventsAsync(c.Id, FleetScope.All, Ct)).Value!;
        Assert.Equal(new[] { "Created", "Submitted", "Approved", "Implemented" }, events.Select(x => x.Action).ToArray());
    }

    [Fact]
    public async Task Validation_and_scope()
    {
        var e = Setup();
        Assert.Equal(FleetError.Invalid, (await e.Changes.CreateAsync(Chg() with { PlannedEndUtc = T0 }, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Changes.CreateAsync(Chg() with { Title = " " }, "alice", FleetScope.All, Ct)).Error);
        var other = new FleetScope(Banks: new HashSet<string> { "BANKB" });
        Assert.Equal(FleetError.NotAllowed, (await e.Changes.CreateAsync(Chg(), "alice", other, Ct)).Error);
        var c = (await e.Changes.CreateAsync(Chg(), "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.NotFound, (await e.Changes.GetAsync(c.Id, other, Ct)).Error);
        Assert.Empty((await e.Changes.ListAsync(new ChangeQuery(), other, Ct)).Items);
        // A change with no region or vendor needs an unrestricted scope for those.
        var regional = new FleetScope(Regions: new HashSet<string> { "North" });
        Assert.Equal(FleetError.NotAllowed, (await e.Changes.CreateAsync(Chg(region: null), "alice", regional, Ct)).Error);
        Assert.True((await e.Changes.CreateAsync(Chg(vendor: null), "alice", FleetScope.All, Ct)).Ok);
    }

    [Fact]
    public async Task A_freeze_blocks_normal_changes_but_an_emergency_change_is_approved_and_flagged()
    {
        var e = Setup();
        var f = await e.Changes.CreateFreezeAsync("Year end", "BANKA", null, T0, T0.AddDays(10), "Year end close", "root", FleetScope.All, Ct);
        Assert.True(f.Ok, f.Message);
        var normal = (await e.Changes.CreateAsync(Chg(), "alice", FleetScope.All, Ct)).Value!;
        normal = (await e.Changes.SubmitAsync(normal.Id, normal.Revision, "alice", FleetScope.All, Ct)).Value!;
        var blocked = await e.Changes.DecideAsync(normal.Id, true, null, normal.Revision, "bob", FleetScope.All, Ct);
        Assert.Equal(FleetError.NotAllowed, blocked.Error);
        Assert.Contains("Year end", blocked.Message);
        Assert.Equal(ChangeState.Rejected, (await e.Changes.DecideAsync(normal.Id, false, "frozen", normal.Revision, "bob", FleetScope.All, Ct)).Value!.State);

        var em = await Approved(e, Chg(ChangeType.Emergency));
        Assert.True(em.OverridesFreeze);
        // A different bank is not frozen.
        var other = await Approved(e, Chg(bank: "BANKB"), "carol", "dan");
        Assert.False(other.OverridesFreeze);

        // Emergency approval needs a note.
        var e2 = (await e.Changes.CreateAsync(Chg(ChangeType.Emergency), "alice", FleetScope.All, Ct)).Value!;
        e2 = (await e.Changes.SubmitAsync(e2.Id, e2.Revision, "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.Invalid, (await e.Changes.DecideAsync(e2.Id, true, null, e2.Revision, "bob", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task Freezes_validate_their_scope_and_can_be_cancelled_not_deleted()
    {
        var e = Setup();
        Assert.Equal(FleetError.Invalid, (await e.Changes.CreateFreezeAsync("x", null, "North", T0, T0.AddDays(1), "r", "root", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Changes.CreateFreezeAsync("x", null, null, T0, T0.AddDays(90), "r", "root", FleetScope.All, Ct)).Error);
        var bankOnly = new FleetScope(Banks: new HashSet<string> { "BANKA" });
        Assert.Equal(FleetError.NotAllowed, (await e.Changes.CreateFreezeAsync("all", null, null, T0, T0.AddDays(1), "r", "bob", bankOnly, Ct)).Error);
        var regional = new FleetScope(Banks: new HashSet<string> { "BANKA" }, Regions: new HashSet<string> { "North" });
        Assert.Equal(FleetError.NotAllowed, (await e.Changes.CreateFreezeAsync("whole bank", "BANKA", null, T0, T0.AddDays(1), "r", "bob", regional, Ct)).Error);
        var f = (await e.Changes.CreateFreezeAsync("north", "BANKA", "North", T0, T0.AddDays(1), "r", "bob", regional, Ct)).Value!;
        Assert.Single(await e.Changes.FreezesAsync(bankOnly, Ct));
        Assert.Equal(FleetError.Conflict, (await e.Changes.CancelFreezeAsync(f.Id, 9, "bob", regional, Ct)).Error);
        Assert.True((await e.Changes.CancelFreezeAsync(f.Id, f.Revision, "bob", regional, Ct)).Ok);
        Assert.Empty(await e.Changes.FreezesAsync(bankOnly, Ct));
    }

    [Fact]
    public async Task A_release_needs_an_approved_change_a_second_person_and_verified_items()
    {
        var e = Setup();
        var draftChange = (await e.Changes.CreateAsync(Chg(), "alice", FleetScope.All, Ct)).Value!;
        var r = (await e.Releases.CreateAsync(Rel(draftChange.Id), "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(2, r.Rings.Count);
        Assert.Equal(new[] { 1, 2 }, r.Rings.Select(x => x.No).ToArray());
        Assert.Equal(FleetError.NeedsApproval, (await e.Releases.ApproveAsync(r.Id, r.Revision, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.NotAllowed, (await e.Releases.ApproveAsync(r.Id, r.Revision, "bob", FleetScope.All, Ct)).Error);   // change is still a draft

        var change = await Approved(e);
        var bad = (await e.Releases.CreateAsync(Rel(change.Id, "2.0") with { Items = [new ReleaseItem(ReleaseItemKind.Firmware, "bad", "")] }, "alice", FleetScope.All, Ct)).Value!;
        var refused = await e.Releases.ApproveAsync(bad.Id, bad.Revision, "bob", FleetScope.All, Ct);
        Assert.Equal(FleetError.NotAllowed, refused.Error);
        Assert.Contains("not approved", refused.Message);

        var good = (await e.Releases.CreateAsync(Rel(change.Id, "3.0"), "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(ReleaseState.Approved, (await e.Releases.ApproveAsync(good.Id, good.Revision, "bob", FleetScope.All, Ct)).Value!.State);
        Assert.Equal(FleetError.Duplicate, (await e.Releases.CreateAsync(Rel(change.Id, "3.0"), "alice", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task Rings_run_in_order_with_soak_and_the_release_completes()
    {
        var e = Setup();
        var change = await Approved(e, Chg(lengthHours: 72));   // window opens at T0+1h
        var r = (await e.Releases.CreateAsync(Rel(change.Id), "alice", FleetScope.All, Ct)).Value!;
        r = (await e.Releases.ApproveAsync(r.Id, r.Revision, "bob", FleetScope.All, Ct)).Value!;

        // Before the window opens.
        Assert.Equal(FleetError.NotAllowed, (await e.Releases.StartRingAsync(r.Id, 1, r.Revision, "carol", FleetScope.All, Ct)).Error);
        e.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(FleetError.NotAllowed, (await e.Releases.StartRingAsync(r.Id, 2, r.Revision, "carol", FleetScope.All, Ct)).Error);   // ring 1 first
        r = (await e.Releases.StartRingAsync(r.Id, 1, r.Revision, "carol", FleetScope.All, Ct)).Value!;
        Assert.Equal(ReleaseState.InProgress, r.State);
        Assert.Equal(FleetError.NotAllowed, (await e.Releases.CancelAsync(r.Id, "stop", r.Revision, "carol", FleetScope.All, Ct)).Error);   // active ring
        r = (await e.Releases.CompleteRingAsync(r.Id, 1, "ok", r.Revision, "carol", FleetScope.All, Ct)).Value!;

        var soaking = await e.Releases.StartRingAsync(r.Id, 2, r.Revision, "carol", FleetScope.All, Ct);
        Assert.Equal(FleetError.NotAllowed, soaking.Error);
        Assert.Contains("soaking", soaking.Message);
        e.Clock.Advance(TimeSpan.FromHours(24));
        r = (await e.Releases.StartRingAsync(r.Id, 2, r.Revision, "carol", FleetScope.All, Ct)).Value!;
        r = (await e.Releases.CompleteRingAsync(r.Id, 2, null, r.Revision, "carol", FleetScope.All, Ct)).Value!;
        Assert.Equal(ReleaseState.Completed, r.State);
        Assert.All(r.Rings, x => Assert.Equal(RingState.Done, x.State));
    }

    [Fact]
    public async Task A_failed_ring_halts_the_release_and_a_freeze_or_a_closed_change_stops_new_rings()
    {
        var e = Setup();
        var change = await Approved(e);
        var r = (await e.Releases.CreateAsync(Rel(change.Id), "alice", FleetScope.All, Ct)).Value!;
        r = (await e.Releases.ApproveAsync(r.Id, r.Revision, "bob", FleetScope.All, Ct)).Value!;
        e.Clock.Advance(TimeSpan.FromHours(2));

        var freeze = (await e.Changes.CreateFreezeAsync("Incident", "BANKA", null, T0, T0.AddDays(5), "Incident", "root", FleetScope.All, Ct)).Value!;
        Assert.Contains("freeze", (await e.Releases.StartRingAsync(r.Id, 1, r.Revision, "carol", FleetScope.All, Ct)).Message, StringComparison.OrdinalIgnoreCase);
        await e.Changes.CancelFreezeAsync(freeze.Id, freeze.Revision, "root", FleetScope.All, Ct);

        r = (await e.Releases.StartRingAsync(r.Id, 1, r.Revision, "carol", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.Invalid, (await e.Releases.FailRingAsync(r.Id, 1, " ", r.Revision, "carol", FleetScope.All, Ct)).Error);
        r = (await e.Releases.FailRingAsync(r.Id, 1, "Agents did not report", r.Revision, "carol", FleetScope.All, Ct)).Value!;
        Assert.Equal(ReleaseState.Halted, r.State);
        Assert.Equal(FleetError.NotAllowed, (await e.Releases.StartRingAsync(r.Id, 2, r.Revision, "carol", FleetScope.All, Ct)).Error);
        Assert.Equal(ReleaseState.Cancelled, (await e.Releases.CancelAsync(r.Id, "abandoned", r.Revision, "carol", FleetScope.All, Ct)).Value!.State);

        // A release whose change was closed cannot start rings.
        var change2 = await Approved(e, Chg(), "alice", "bob");
        var r2 = (await e.Releases.CreateAsync(Rel(change2.Id, "9.0"), "alice", FleetScope.All, Ct)).Value!;
        r2 = (await e.Releases.ApproveAsync(r2.Id, r2.Revision, "bob", FleetScope.All, Ct)).Value!;
        await e.Changes.CloseAsync(change2.Id, true, "done", change2.Revision, "alice", FleetScope.All, Ct);
        Assert.Contains("Implemented", (await e.Releases.StartRingAsync(r2.Id, 1, r2.Revision, "carol", FleetScope.All, Ct)).Message);
    }

    [Fact]
    public async Task Release_validation_and_scope()
    {
        var e = Setup();
        var change = await Approved(e);
        Assert.Equal(FleetError.Invalid, (await e.Releases.CreateAsync(Rel(change.Id) with { Items = [] }, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Releases.CreateAsync(Rel(change.Id) with { Rings = [] }, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Releases.CreateAsync(Rel(change.Id, "1.1", new ReleaseRing(0, "x", 9999)), "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Releases.CreateAsync(Rel(Guid.NewGuid()), "alice", FleetScope.All, Ct)).Error);
        var r = (await e.Releases.CreateAsync(Rel(change.Id, "5.0"), "alice", FleetScope.All, Ct)).Value!;
        var other = new FleetScope(Banks: new HashSet<string> { "BANKB" });
        Assert.Equal(FleetError.NotFound, (await e.Releases.GetAsync(r.Id, other, Ct)).Error);
        Assert.Equal(FleetError.NotFound, (await e.Releases.ApproveAsync(r.Id, r.Revision, "bob", other, Ct)).Error);
        Assert.Empty((await e.Releases.ListAsync(new ReleaseQuery(), other, Ct)).Items);
        Assert.Single((await e.Releases.ListAsync(new ReleaseQuery { State = ReleaseState.Draft }, FleetScope.All, Ct)).Items);
    }

    [Fact]
    public async Task The_default_verifier_accepts_only_free_text_items()
    {
        var v = new FreeTextOnlyVerifier();
        Assert.Null(await v.VerifyAsync(new ReleaseItem(ReleaseItemKind.Other, "x", ""), Ct));
        Assert.NotNull(await v.VerifyAsync(new ReleaseItem(ReleaseItemKind.Firmware, "x", ""), Ct));
    }
}
