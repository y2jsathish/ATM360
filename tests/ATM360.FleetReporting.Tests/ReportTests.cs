using Atm360.AssetManagement;

namespace Atm360.FleetReporting.Tests;

public class ReportTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan t) => _now += t;
    }

    /// <summary>A provider that returns one row per asset in scope, so scope handling can be seen without the other modules.</summary>
    private sealed class CountingProvider : IReportProvider
    {
        private readonly AssetService _assets;
        private readonly bool _fail;

        public CountingProvider(AssetService assets, string id = "asset-count", bool fail = false)
        {
            _assets = assets;
            _fail = fail;
            Definition = new ReportDefinition(id, "Count", "Counts assets", ["bank"]);
        }

        public ReportDefinition Definition { get; }

        public async Task<ReportTable> RunAsync(ReportRequest request, FleetScope scope, int maxRows, CancellationToken ct)
        {
            if (_fail)
            {
                throw new InvalidOperationException("boom");
            }

            var (items, truncated) = await Atm360.CapacityPlanning.AssetLoader.LoadAsync(_assets, scope, request.Bank?.ToUpperInvariant(), request.Region, request.Vendor, maxRows, false, ct);
            var rows = items.Select(a => (IReadOnlyList<string>)new[] { a.AssetTag, a.BankCode }).ToList();
            return new ReportTable(Definition.Id, "Count", T0, ["Tag", "Bank"], rows, truncated, []);
        }
    }

    private static async Task<(ReportService Svc, InMemoryReportStore Store, Clock Clock, AssetService Assets)> Setup(bool enabled = true, bool fail = false, ReportingOptions? options = null)
    {
        var clock = new Clock(T0);
        var assetStore = new InMemoryAssetStore();
        var assets = new AssetService(assetStore, new FleetManagementOptions { Enabled = true }, clock);
        foreach (var (bank, tag) in new[] { ("BANKA", "A1"), ("BANKA", "A2"), ("BANKB", "B1") })
        {
            var a = new Asset { Id = Guid.NewGuid(), BankCode = bank, RegionCode = "North", AssetTag = tag + "-TAG", Vendor = FleetVendor.Ncr, Model = "M", SerialNumber = "S" + tag, State = AssetState.Active, CreatedUtc = T0, CreatedBy = "t", ModifiedUtc = T0 };
            await assetStore.AddAsync(a, new AssetStateChange(a.Id, null, AssetState.Active, T0, "t", null, null, null), Ct);
        }

        var store = new InMemoryReportStore();
        var opt = options ?? new ReportingOptions { Enabled = enabled };
        return (new ReportService([new CountingProvider(assets, fail: fail)], store, opt, clock), store, clock, assets);
    }

    private static FleetScope Banks(params string[] banks) => new(Banks: new HashSet<string>(banks, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public async Task A_report_shows_only_what_the_scope_allows_and_the_run_is_recorded_without_output()
    {
        var (svc, store, _, _) = await Setup();
        var all = (await svc.RunAsync(new ReportRequest("asset-count", null, null, null), ReportFormat.Csv, "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(3, all.Rows.Count);
        var a = (await svc.RunAsync(new ReportRequest("ASSET-COUNT", null, null, null), ReportFormat.Json, "bob", Banks("BANKA"), Ct)).Value!;
        Assert.Equal(2, a.Rows.Count);
        Assert.Equal(FleetError.NotAllowed, (await svc.RunAsync(new ReportRequest("asset-count", "BANKB", null, null), ReportFormat.Csv, "bob", Banks("BANKA"), Ct)).Error);
        Assert.Equal(FleetError.NotFound, (await svc.RunAsync(new ReportRequest("nope", null, null, null), ReportFormat.Csv, "bob", FleetScope.All, Ct)).Error);
        var runs = (await svc.RunsAsync(new RunQuery(), FleetScope.All, Ct)).Items;
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Null(r.Content));
        Assert.Equal("BANKA", runs[1].BankCode);   // a one-bank scope names its bank on the run
        Assert.Single((await svc.RunsAsync(new RunQuery(), Banks("BANKA"), Ct)).Items);
    }

    [Fact]
    public async Task Rows_are_cut_at_the_limit_and_the_report_says_so()
    {
        var (svc, _, _, _) = await Setup(options: new ReportingOptions { Enabled = true, MaxRows = 2 });
        var t = (await svc.RunAsync(new ReportRequest("asset-count", null, null, null), ReportFormat.Csv, "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(2, t.Rows.Count);
        Assert.True(t.Truncated);
    }

    [Fact]
    public async Task Schedules_cannot_read_more_than_their_creator_could()
    {
        var (svc, _, _, _) = await Setup();
        Assert.Equal(FleetError.NotAllowed, (await svc.CreateScheduleAsync("asset-count", "All banks", null, null, null, ReportFormat.Csv, 24, "alice", Banks("BANKA"), Ct)).Error);
        Assert.Equal(FleetError.NotAllowed, (await svc.CreateScheduleAsync("asset-count", "B", "BANKB", null, null, ReportFormat.Csv, 24, "alice", Banks("BANKA"), Ct)).Error);
        var regionLimited = new FleetScope(new HashSet<string> { "BANKA" }, new HashSet<string> { "North" }, null);
        Assert.Equal(FleetError.NotAllowed, (await svc.CreateScheduleAsync("asset-count", "A", "BANKA", null, null, ReportFormat.Csv, 24, "alice", regionLimited, Ct)).Error);
        var s = (await svc.CreateScheduleAsync("asset-count", "A daily", "banka", "North", null, ReportFormat.Csv, 24, "alice", regionLimited, Ct)).Value!;
        Assert.Equal("BANKA", s.BankCode);
        Assert.True((await svc.CreateScheduleAsync("asset-count", "Everything", null, null, null, ReportFormat.Json, 24, "alice", FleetScope.All, Ct)).Ok);
    }

    [Fact]
    public async Task Schedule_input_is_validated_and_names_are_unique_per_bank()
    {
        var (svc, _, _, _) = await Setup(options: new ReportingOptions { Enabled = true, MaxSchedulesPerBank = 2 });
        Assert.Equal(FleetError.NotFound, (await svc.CreateScheduleAsync("nope", "x", null, null, null, ReportFormat.Csv, 24, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await svc.CreateScheduleAsync("asset-count", "x", null, null, null, ReportFormat.Csv, 0, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await svc.CreateScheduleAsync("asset-count", " ", null, null, null, ReportFormat.Csv, 24, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await svc.CreateScheduleAsync("asset-count", "x", null, null, null, (ReportFormat)9, 24, "alice", FleetScope.All, Ct)).Error);
        Assert.True((await svc.CreateScheduleAsync("asset-count", "Daily", "BANKA", null, null, ReportFormat.Csv, 24, "alice", FleetScope.All, Ct)).Ok);
        Assert.Equal(FleetError.Duplicate, (await svc.CreateScheduleAsync("asset-count", "daily", "BANKA", null, null, ReportFormat.Csv, 24, "alice", FleetScope.All, Ct)).Error);
        Assert.True((await svc.CreateScheduleAsync("asset-count", "Weekly", "BANKA", null, null, ReportFormat.Csv, 168, "alice", FleetScope.All, Ct)).Ok);
        Assert.Equal(FleetError.Invalid, (await svc.CreateScheduleAsync("asset-count", "Third", "BANKA", null, null, ReportFormat.Csv, 24, "alice", FleetScope.All, Ct)).Error);
        Assert.True((await svc.CreateScheduleAsync("asset-count", "Daily", "BANKB", null, null, ReportFormat.Csv, 24, "alice", FleetScope.All, Ct)).Ok);   // same name, other bank
    }

    [Fact]
    public async Task A_due_schedule_runs_with_its_own_scope_keeps_its_output_and_moves_forward()
    {
        var (svc, store, clock, _) = await Setup();
        var s = (await svc.CreateScheduleAsync("asset-count", "A daily", "BANKA", null, null, ReportFormat.Csv, 24, "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(0, await svc.RunDueAsync(Ct));   // not due yet
        clock.Advance(TimeSpan.FromHours(25));
        Assert.Equal(1, await svc.RunDueAsync(Ct));
        var run = (await store.RunsAsync(new RunQuery(), FleetScope.All, 10, Ct)).Single();
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(2, run.Rows);
        var content = (await svc.RunContentAsync(run.Id, FleetScope.All, Ct)).Value!.Content!;
        Assert.Contains("A1-TAG", content);
        Assert.DoesNotContain("B1-TAG", content);   // the schedule's scope is one bank
        var after = (await store.GetScheduleAsync(s.Id, Ct))!;
        Assert.True(after.NextDueUtc > clock.GetUtcNow());
        Assert.Equal(clock.GetUtcNow(), after.LastRunUtc);
        Assert.Equal(0, await svc.RunDueAsync(Ct));
        clock.Advance(TimeSpan.FromDays(10));   // a long outage runs once, not ten times
        Assert.Equal(1, await svc.RunDueAsync(Ct));
        Assert.Equal(0, await svc.RunDueAsync(Ct));
    }

    [Fact]
    public async Task A_failing_schedule_is_recorded_and_does_not_stop_the_others()
    {
        var clock = new Clock(T0);
        var assets = new AssetService(new InMemoryAssetStore(), new FleetManagementOptions { Enabled = true }, clock);
        var store = new InMemoryReportStore();
        var svc = new ReportService([new CountingProvider(assets, "good"), new CountingProvider(assets, "bad", fail: true)], store, new ReportingOptions { Enabled = true }, clock);
        await svc.CreateScheduleAsync("bad", "Broken", "BANKA", null, null, ReportFormat.Csv, 1, "alice", FleetScope.All, Ct);
        await svc.CreateScheduleAsync("good", "Fine", "BANKA", null, null, ReportFormat.Csv, 1, "alice", FleetScope.All, Ct);
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(2, await svc.RunDueAsync(Ct));
        var runs = await store.RunsAsync(new RunQuery(), FleetScope.All, 10, Ct);
        Assert.Equal(new[] { RunStatus.Failed, RunStatus.Succeeded }, runs.OrderBy(r => r.Seq).Select(r => r.Status).ToArray());
        Assert.Equal("boom", runs.Single(r => r.Status == RunStatus.Failed).Error);
    }

    [Fact]
    public async Task Enable_and_disable_use_revisions_and_scope_and_a_disabled_schedule_does_not_run()
    {
        var (svc, _, clock, _) = await Setup();
        var s = (await svc.CreateScheduleAsync("asset-count", "A daily", "BANKA", null, null, ReportFormat.Csv, 24, "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.NotFound, (await svc.SetEnabledAsync(s.Id, false, 1, "bob", Banks("BANKB"), Ct)).Error);
        Assert.Equal(FleetError.Conflict, (await svc.SetEnabledAsync(s.Id, false, 9, "bob", Banks("BANKA"), Ct)).Error);
        var off = (await svc.SetEnabledAsync(s.Id, false, 1, "bob", Banks("BANKA"), Ct)).Value!;
        Assert.False(off.Enabled);
        clock.Advance(TimeSpan.FromDays(3));
        Assert.Equal(0, await svc.RunDueAsync(Ct));
        var on = (await svc.SetEnabledAsync(s.Id, true, off.Revision, "bob", Banks("BANKA"), Ct)).Value!;
        Assert.True(on.NextDueUtc > clock.GetUtcNow());   // re-enabling does not run at once for the time it was off
    }

    [Fact]
    public async Task Run_content_respects_scope_and_manual_runs_keep_none()
    {
        var (svc, store, clock, _) = await Setup();
        await svc.CreateScheduleAsync("asset-count", "A daily", "BANKA", null, null, ReportFormat.Csv, 1, "alice", FleetScope.All, Ct);
        await svc.RunAsync(new ReportRequest("asset-count", null, null, null), ReportFormat.Csv, "alice", FleetScope.All, Ct);
        clock.Advance(TimeSpan.FromHours(2));
        await svc.RunDueAsync(Ct);
        var runs = await store.RunsAsync(new RunQuery(), FleetScope.All, 10, Ct);
        var manual = runs.Single(r => r.ScheduleId is null);
        var scheduled = runs.Single(r => r.ScheduleId is not null);
        Assert.Equal(FleetError.NotFound, (await svc.RunContentAsync(manual.Id, FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.NotFound, (await svc.RunContentAsync(scheduled.Id, Banks("BANKB"), Ct)).Error);
        Assert.True((await svc.RunContentAsync(scheduled.Id, Banks("BANKA"), Ct)).Ok);
    }

    [Fact]
    public async Task Off_by_default()
    {
        var (svc, _, _, _) = await Setup(enabled: false);
        Assert.Equal(FleetError.Disabled, (await svc.RunAsync(new ReportRequest("asset-count", null, null, null), ReportFormat.Csv, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Disabled, (await svc.CreateScheduleAsync("asset-count", "x", null, null, null, ReportFormat.Csv, 24, "alice", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public void Options_validate()
    {
        Assert.Empty(new ReportingOptions { Enabled = true }.Validate());
        Assert.Equal(4, new ReportingOptions { MaxRows = 1, MaxOutputChars = 1, MaxSchedulesPerBank = 0, SchedulerInterval = TimeSpan.FromSeconds(1) }.Validate().Count());
    }
}
