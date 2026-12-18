using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Health.Engine;

public sealed record HealthSnapshot
{
    public bool IsLeader { get; init; }

    public DateTime? LastCycleUtc { get; init; }

    public TimeSpan LastCycleDuration { get; init; }

    public int AtmsScored { get; init; }

    public int RowsWritten { get; init; }

    public int Healthy { get; init; }

    public int Degraded { get; init; }

    public int Critical { get; init; }

    public int Unknown { get; init; }

    public string? LastError { get; init; }
}

/// <summary>A stored health score that differs from the previous one. The scorer is the only author of these values; consumers never recompute them.</summary>
public sealed record HealthChange(int AtmId, int? Overall, HealthState State, HealthState? PreviousState, string AlgorithmVersion, DateTime CalculatedUtc);

/// <summary>Optional hook for pushing committed health changes (the API registers one that feeds the dashboard hub).</summary>
public interface IHealthChangeSink
{
    Task PublishAsync(IReadOnlyList<HealthChange> changes, CancellationToken ct);
}

public sealed class HealthStatus
{
    private readonly object _gate = new();
    private HealthSnapshot _s = new();

    public HealthSnapshot Snapshot()
    {
        lock (_gate)
        {
            return _s;
        }
    }

    public void Update(Func<HealthSnapshot, HealthSnapshot> f)
    {
        lock (_gate)
        {
            _s = f(_s);
        }
    }
}

/// <summary>One scoring cycle: read every active ATM a page at a time, score it, and write only what changed (or is due for confirmation).</summary>
public sealed class HealthProcessor(HealthStore store, IOptions<HealthScoringOptions> options, TimeProvider time, HealthStatus status, ILogger<HealthProcessor> log, IEnumerable<IHealthChangeSink>? sinks = null)
{
    private readonly IReadOnlyList<IHealthChangeSink> _sinks = sinks?.ToList() ?? [];
    private readonly HealthScoringOptions _o = options.Value;
    private readonly HealthScorer _scorer = new(options.Value.Scoring);
    private readonly Dictionary<int, DateTime> _lastHistory = [];

    public async Task<int> RunCycleAsync(CancellationToken ct)
    {
        var started = time.GetUtcNow().UtcDateTime;
        var now = started;
        int scored = 0, written = 0, healthy = 0, degraded = 0, critical = 0, unknown = 0;
        var after = 0;
        while (true)
        {
            var page = await store.ReadPageAsync(after, _o.PageSize, now, ct);
            if (page.Count == 0)
            {
                break;
            }

            var writes = new List<(int, HealthResult, string, DateTime, bool)>();
            foreach (var row in page)
            {
                HealthResult result;
                try
                {
                    result = _scorer.Score(row.Input);
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Scoring ATM {AtmId} failed; its stored score is left as it was.", row.Input.AtmId);
                    continue;
                }

                scored++;
                switch (result.State)
                {
                    case HealthState.Healthy: healthy++; break;
                    case HealthState.Degraded: degraded++; break;
                    case HealthState.Critical: critical++; break;
                    default: unknown++; break;
                }

                if (Decide(row, result, now, out var history))
                {
                    writes.Add((row.Input.AtmId, result, _o.Scoring.AlgorithmVersion, now, history));
                }
            }

            await store.WriteAsync(writes, ct);
            written += writes.Count;
            await PublishChangesAsync(page, writes, ct);
            foreach (var w in writes.Where(w => w.Item5))
            {
                _lastHistory[w.Item1] = now;
            }

            after = page[^1].Input.AtmId;
            if (page.Count < _o.PageSize)
            {
                break;
            }
        }

        var end = time.GetUtcNow().UtcDateTime;
        status.Update(s => s with { LastCycleUtc = end, LastCycleDuration = end - started, AtmsScored = scored, RowsWritten = written, Healthy = healthy, Degraded = degraded, Critical = critical, Unknown = unknown, LastError = null });
        return scored;
    }

    /// <summary>After the scores are stored: tell the sinks about ATMs whose score or state actually moved. A sink failure is logged and never fails the cycle.</summary>
    private async Task PublishChangesAsync(IReadOnlyList<AtmRow> page, List<(int AtmId, HealthResult Result, string Algorithm, DateTime NowUtc, bool History)> writes, CancellationToken ct)
    {
        if (_sinks.Count == 0 || writes.Count == 0)
        {
            return;
        }

        var stored = page.ToDictionary(r => r.Input.AtmId, r => r.Stored);
        var changes = new List<HealthChange>();
        foreach (var w in writes)
        {
            stored.TryGetValue(w.AtmId, out var before);
            if (before is null || before.Overall != w.Result.Overall || before.State != w.Result.State)
            {
                changes.Add(new HealthChange(w.AtmId, w.Result.Overall, w.Result.State, before?.State, w.Algorithm, w.NowUtc));
            }
        }

        if (changes.Count == 0)
        {
            return;
        }

        foreach (var sink in _sinks)
        {
            try
            {
                await sink.PublishAsync(changes, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "A health change sink failed; the stored scores are not affected.");
            }
        }
    }

    private bool Decide(AtmRow row, HealthResult r, DateTime now, out bool history)
    {
        var st = row.Stored;
        var id = row.Input.AtmId;
        if (st is null)
        {
            history = true;   // first score of this ATM
            return true;
        }

        var sameScores = st.Overall == r.Overall && st.State == r.State && st.AlgorithmVersion == _o.Scoring.AlgorithmVersion
            && Enum.GetValues<HealthCategory>().All(c => st.Scores.GetValueOrDefault(c) == r.Score(c));
        if (!_lastHistory.TryGetValue(id, out var lastHist))
        {
            _lastHistory[id] = lastHist = now;   // first time this node sees the ATM: no history row just because the service restarted
        }

        var delta = st.Overall is { } a && r.Overall is { } b ? Math.Abs(a - b) : (st.Overall is null) != (r.Overall is null) ? int.MaxValue : 0;
        history = st.State != r.State || delta >= _o.HistoryMinDelta || now - lastHist >= _o.HistoryInterval;
        return history || !sameScores || now - st.CalculatedUtc >= _o.RefreshInterval;
    }
}
