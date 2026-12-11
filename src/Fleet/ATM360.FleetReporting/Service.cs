using Atm360.AssetManagement;
using Atm360.Provisioning;

namespace Atm360.FleetReporting;

public interface IReportStore
{
    Task<ReportSchedule?> GetScheduleAsync(Guid id, CancellationToken ct);

    /// <summary>Duplicate when the name is already used for that bank.</summary>
    Task<CaseStoreOutcome> AddScheduleAsync(ReportSchedule s, CancellationToken ct);

    Task<CaseStoreOutcome> ReplaceScheduleAsync(ReportSchedule s, long expectedRevision, CancellationToken ct);

    Task<IReadOnlyList<ReportSchedule>> SchedulesAsync(ScheduleQuery q, FleetScope scope, int limit, CancellationToken ct);

    Task<int> CountSchedulesAsync(string? bank, CancellationToken ct);

    /// <summary>Enabled schedules whose next time has come, oldest first.</summary>
    Task<IReadOnlyList<ReportSchedule>> DueAsync(DateTimeOffset now, int limit, CancellationToken ct);

    Task AddRunAsync(ReportRun run, CancellationToken ct);

    /// <summary>Runs without their content.</summary>
    Task<IReadOnlyList<ReportRun>> RunsAsync(RunQuery q, FleetScope scope, int limit, CancellationToken ct);

    /// <summary>One run with its content.</summary>
    Task<ReportRun?> GetRunAsync(Guid id, CancellationToken ct);
}

public sealed class InMemoryReportStore : IReportStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ReportSchedule> _schedules = [];
    private readonly List<ReportRun> _runs = [];
    private long _seq;

    private static bool BankVisible(FleetScope scope, string? bank) => scope.Banks is null || (bank is not null && scope.Banks.Contains(bank, StringComparer.OrdinalIgnoreCase));

    public Task<ReportSchedule?> GetScheduleAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_schedules.GetValueOrDefault(id));
        }
    }

    public Task<CaseStoreOutcome> AddScheduleAsync(ReportSchedule s, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_schedules.Values.Any(x => string.Equals(x.BankCode, s.BankCode, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Name, s.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(CaseStoreOutcome.Duplicate);
            }

            _schedules[s.Id] = s with { Seq = ++_seq };
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<CaseStoreOutcome> ReplaceScheduleAsync(ReportSchedule s, long expectedRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_schedules.TryGetValue(s.Id, out var cur))
            {
                return Task.FromResult(CaseStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CaseStoreOutcome.VersionConflict);
            }

            _schedules[s.Id] = s with { Seq = cur.Seq };
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<IReadOnlyList<ReportSchedule>> SchedulesAsync(ScheduleQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<ReportSchedule>>([.. _schedules.Values
                .Where(s => s.Seq > q.AfterSeq && BankVisible(scope, s.BankCode) && (q.BankCode is null || string.Equals(s.BankCode, q.BankCode, StringComparison.OrdinalIgnoreCase)) && (q.Enabled is null || s.Enabled == q.Enabled))
                .OrderBy(s => s.Seq).Take(limit)]);
        }
    }

    public Task<int> CountSchedulesAsync(string? bank, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_schedules.Values.Count(s => string.Equals(s.BankCode, bank, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public Task<IReadOnlyList<ReportSchedule>> DueAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<ReportSchedule>>([.. _schedules.Values.Where(s => s.Enabled && s.NextDueUtc <= now).OrderBy(s => s.NextDueUtc).Take(limit)]);
        }
    }

    public Task AddRunAsync(ReportRun run, CancellationToken ct)
    {
        lock (_gate)
        {
            _runs.Add(run with { Seq = ++_seq });
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ReportRun>> RunsAsync(RunQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<ReportRun>>([.. _runs
                .Where(r => r.Seq > q.AfterSeq && BankVisible(scope, r.BankCode) && (q.BankCode is null || string.Equals(r.BankCode, q.BankCode, StringComparison.OrdinalIgnoreCase)) && (q.ScheduleId is null || r.ScheduleId == q.ScheduleId))
                .OrderBy(r => r.Seq).Take(limit).Select(r => r with { Content = null })]);
        }
    }

    public Task<ReportRun?> GetRunAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_runs.FirstOrDefault(r => r.Id == id));
        }
    }
}

/// <summary>Fleet reporting (18O): a catalogue of reports, on-demand runs, saved schedules and run history. A report only shows what the caller's scope allows, and nothing here sends a report anywhere: output is kept and fetched through the API.</summary>
public sealed class ReportService(IEnumerable<IReportProvider> providers, IReportStore store, ReportingOptions options, TimeProvider time)
{
    private readonly Dictionary<string, IReportProvider> _providers = providers.ToDictionary(p => p.Definition.Id, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ReportDefinition> Catalogue() => [.. _providers.Values.Select(p => p.Definition).OrderBy(d => d.Id, StringComparer.Ordinal)];

    private IReportProvider? Find(string id) => _providers.TryGetValue(id ?? string.Empty, out var p) ? p : null;

    /// <summary>Runs a report for the caller. The run is recorded without its output.</summary>
    public async Task<FleetResult<ReportTable>> RunAsync(ReportRequest request, ReportFormat format, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<ReportTable>.Fail(FleetError.Disabled, "Reporting is not enabled.");
        }

        var text = AssetValidation.CheckText(actor, "actor", 128, true);
        if (text is not null)
        {
            return FleetResult<ReportTable>.Fail(FleetError.Invalid, text);
        }

        if (Find(request.ReportId) is not { } found)
        {
            return FleetResult<ReportTable>.Fail(FleetError.NotFound, "Unknown report.");
        }

        if (request.Bank is not null && scope.Banks is not null && !scope.Banks.Contains(request.Bank, StringComparer.OrdinalIgnoreCase))
        {
            return FleetResult<ReportTable>.Fail(FleetError.NotAllowed, "The bank is outside your scope.");
        }

        var table = await found.RunAsync(request, scope, options.MaxRows, ct);
        var output = ReportRenderer.Render(table, format);
        await store.AddRunAsync(new ReportRun
        {
            Id = Guid.NewGuid(), ReportId = found.Definition.Id, BankCode = request.Bank?.ToUpperInvariant() ?? (scope.Banks is { Count: 1 } one ? one.First().ToUpperInvariant() : null), Format = format, AtUtc = time.GetUtcNow(), RequestedBy = actor.Trim(), Rows = table.Rows.Count,
            Chars = output.Length, Truncated = table.Truncated,
        }, ct);
        return FleetResult<ReportTable>.Success(table);
    }

    public async Task<FleetResult<ReportSchedule>> CreateScheduleAsync(string reportId, string name, string? bank, string? region, FleetVendor? vendor, ReportFormat format, int everyHours, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<ReportSchedule>.Fail(FleetError.Disabled, "Reporting is not enabled.");
        }

        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(name, "Name", 100, true) ?? AssetValidation.CheckText(region, "RegionCode", 50, false) ?? AssetValidation.CheckText(bank, "BankCode", 20, false);
        if (text is not null)
        {
            return FleetResult<ReportSchedule>.Fail(FleetError.Invalid, text);
        }

        if (Find(reportId) is not { } found)
        {
            return FleetResult<ReportSchedule>.Fail(FleetError.NotFound, "Unknown report.");
        }

        if (everyHours is < 1 or > 24 * 31 || !Enum.IsDefined(format) || (vendor is { } v && !Enum.IsDefined(v)))
        {
            return FleetResult<ReportSchedule>.Fail(FleetError.Invalid, "Give an interval from 1 hour to 31 days, a known format and a known vendor.");
        }

        var b = string.IsNullOrWhiteSpace(bank) ? null : bank.Trim().ToUpperInvariant();
        var rg = string.IsNullOrWhiteSpace(region) ? null : region.Trim();

        // The schedule may not read more than its creator may: every limit the creator has must appear on the schedule.
        if (scope.Banks is not null && (b is null || !scope.Banks.Contains(b, StringComparer.OrdinalIgnoreCase)))
        {
            return FleetResult<ReportSchedule>.Fail(FleetError.NotAllowed, b is null ? "A schedule for every bank needs an all-bank scope." : "The bank is outside your scope.");
        }

        if (scope.Regions is not null && (rg is null || !scope.Regions.Contains(rg, StringComparer.OrdinalIgnoreCase)))
        {
            return FleetResult<ReportSchedule>.Fail(FleetError.NotAllowed, "Your scope is limited to regions: name one of them.");
        }

        if (scope.Vendors is not null && (vendor is null || !scope.Vendors.Contains(vendor.Value)))
        {
            return FleetResult<ReportSchedule>.Fail(FleetError.NotAllowed, "Your scope is limited to vendors: name one of them.");
        }

        if (await store.CountSchedulesAsync(b, ct) >= options.MaxSchedulesPerBank)
        {
            return FleetResult<ReportSchedule>.Fail(FleetError.Invalid, $"A bank may have at most {options.MaxSchedulesPerBank} schedules.");
        }

        var now = time.GetUtcNow();
        var s = new ReportSchedule
        {
            Id = Guid.NewGuid(), ReportId = found.Definition.Id, Name = name.Trim(), BankCode = b, RegionCode = rg, Vendor = vendor, Format = format, EveryHours = everyHours, NextDueUtc = now.AddHours(everyHours),
            CreatedBy = actor.Trim(), CreatedUtc = now,
        };
        return await store.AddScheduleAsync(s, ct) == CaseStoreOutcome.Ok ? FleetResult<ReportSchedule>.Success(s) : FleetResult<ReportSchedule>.Fail(FleetError.Duplicate, "A schedule with that name already exists for this bank.");
    }

    public async Task<FleetResult<ReportSchedule>> SetEnabledAsync(Guid id, bool enabled, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var cur = await store.GetScheduleAsync(id, ct);
        if (cur is null || (scope.Banks is not null && (cur.BankCode is null || !scope.Banks.Contains(cur.BankCode, StringComparer.OrdinalIgnoreCase))))
        {
            return FleetResult<ReportSchedule>.Fail(FleetError.NotFound, "Schedule not found.");
        }

        if (AssetValidation.CheckText(actor, "actor", 128, true) is { } e)
        {
            return FleetResult<ReportSchedule>.Fail(FleetError.Invalid, e);
        }

        var now = time.GetUtcNow();
        var next = cur with { Enabled = enabled, NextDueUtc = enabled && !cur.Enabled ? now.AddHours(cur.EveryHours) : cur.NextDueUtc, Revision = expectedRevision + 1 };
        return await store.ReplaceScheduleAsync(next, expectedRevision, ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<ReportSchedule>.Success(next),
            CaseStoreOutcome.NotFound => FleetResult<ReportSchedule>.Fail(FleetError.NotFound, "Schedule not found."),
            _ => FleetResult<ReportSchedule>.Fail(FleetError.Conflict, "The schedule was changed by someone else. Reload and try again."),
        };
    }

    public async Task<(IReadOnlyList<ReportSchedule> Items, long? Next)> SchedulesAsync(ScheduleQuery q, FleetScope scope, CancellationToken ct)
    {
        var size = Math.Clamp(q.PageSize, 1, 500);
        var rows = await store.SchedulesAsync(q, scope, size + 1, ct);
        var items = rows.Take(size).ToList();
        return (items, rows.Count > size ? items[^1].Seq : null);
    }

    public async Task<(IReadOnlyList<ReportRun> Items, long? Next)> RunsAsync(RunQuery q, FleetScope scope, CancellationToken ct)
    {
        var size = Math.Clamp(q.PageSize, 1, 500);
        var rows = await store.RunsAsync(q, scope, size + 1, ct);
        var items = rows.Take(size).ToList();
        return (items, rows.Count > size ? items[^1].Seq : null);
    }

    /// <summary>The kept output of one run, if the caller may see it. A manual run keeps no output.</summary>
    public async Task<FleetResult<ReportRun>> RunContentAsync(Guid id, FleetScope scope, CancellationToken ct)
    {
        var run = await store.GetRunAsync(id, ct);
        if (run is null || (scope.Banks is not null && (run.BankCode is null || !scope.Banks.Contains(run.BankCode, StringComparer.OrdinalIgnoreCase))))
        {
            return FleetResult<ReportRun>.Fail(FleetError.NotFound, "Run not found.");
        }

        return run.Content is null ? FleetResult<ReportRun>.Fail(FleetError.NotFound, "This run kept no output. Run the report again.") : FleetResult<ReportRun>.Success(run);
    }

    /// <summary>Runs every schedule that is due, each within its own scope, and moves its next time forward. A failure in one does not stop the others. Returns how many ran.</summary>
    public async Task<int> RunDueAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var ran = 0;
        foreach (var s in await store.DueAsync(now, 50, ct))
        {
            ct.ThrowIfCancellationRequested();
            var run = new ReportRun { Id = Guid.NewGuid(), ScheduleId = s.Id, ReportId = s.ReportId, BankCode = s.BankCode, Format = s.Format, AtUtc = now, RequestedBy = "schedule:" + s.Name };
            try
            {
                if (Find(s.ReportId) is not { } found)
                {
                    throw new InvalidOperationException("The report is no longer available.");
                }

                var table = await found.RunAsync(new ReportRequest(s.ReportId, s.BankCode, s.RegionCode, s.Vendor), s.RunScope(), options.MaxRows, ct);
                var output = ReportRenderer.Render(table, s.Format);
                var tooBig = output.Length > options.MaxOutputChars;
                run = run with { Rows = table.Rows.Count, Chars = output.Length, Truncated = table.Truncated || tooBig, Content = tooBig ? output[..options.MaxOutputChars] : output };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                run = run with { Status = RunStatus.Failed, Error = ex.Message.Length > 300 ? ex.Message[..300] : ex.Message };
            }

            await store.AddRunAsync(run, ct);
            var next = s.NextDueUtc.AddHours(s.EveryHours);
            if (next <= now)
            {
                next = now.AddHours(s.EveryHours);   // after a long outage, do not catch up with a burst of runs
            }

            await store.ReplaceScheduleAsync(s with { LastRunUtc = now, NextDueUtc = next, Revision = s.Revision + 1 }, s.Revision, ct);
            ran++;
        }

        return ran;
    }
}
