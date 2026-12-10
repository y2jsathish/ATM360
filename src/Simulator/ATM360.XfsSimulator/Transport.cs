using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Devices;

namespace Atm360.XfsSimulator;

public interface IIngestTransport
{
    Task<IngestEventsResult?> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct);

    Task<bool> SendHeartbeatAsync(HeartbeatRequest heartbeat, CancellationToken ct);

    Task<bool> SendCashAsync(CashLevelReportRequest report, CancellationToken ct);
}

/// <summary>Accepts everything and sends nothing. For dry runs, demonstrations and unit tests.</summary>
public sealed class NullTransport : IIngestTransport
{
    public Task<IngestEventsResult?> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct) =>
        Task.FromResult<IngestEventsResult?>(new IngestEventsResult(events.Count, 0, 0, events.Count == 0 ? 0 : events.Max(e => e.Sequence)));

    public Task<bool> SendHeartbeatAsync(HeartbeatRequest heartbeat, CancellationToken ct) => Task.FromResult(true);

    public Task<bool> SendCashAsync(CashLevelReportRequest report, CancellationToken ct) => Task.FromResult(true);
}

/// <summary>
/// Posts to the real ingest API the way the agent does. <paramref name="clientFor"/> returns the HttpClient for a terminal: in a lab that is a client
/// holding that terminal's certificate (the server derives the terminal from the certificate), in tests a client that injects it.
/// </summary>
public sealed class HttpIngestTransport(Func<string, HttpClient> clientFor) : IIngestTransport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IngestEventsResult?> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct)
    {
        try
        {
            using var res = await clientFor(terminalId).PostAsJsonAsync("api/v1/ingest/events", new IngestEventsRequest { TerminalId = terminalId, Events = [.. events] }, Json, ct);
            return res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<IngestEventsResult>(Json, ct) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    public Task<bool> SendHeartbeatAsync(HeartbeatRequest heartbeat, CancellationToken ct) => PostAsync(heartbeat.TerminalId, "api/v1/ingest/heartbeat", heartbeat, ct);

    public Task<bool> SendCashAsync(CashLevelReportRequest report, CancellationToken ct) => PostAsync(report.TerminalId, "api/v1/ingest/cash", report, ct);

    private async Task<bool> PostAsync<T>(string terminalId, string url, T body, CancellationToken ct)
    {
        try
        {
            using var res = await clientFor(terminalId).PostAsJsonAsync(url, body, Json, ct);
            return res.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}

public sealed record MetricsSnapshot(
    long EventsSent,
    long EventsAccepted,
    long Duplicates,
    long Quarantined,
    long EventBatchFailures,
    long Heartbeats,
    long HeartbeatFailures,
    long CashReports,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs,
    double Seconds,
    double EventsPerSecond);

/// <summary>Thread-safe run counters and request latency. The latency of every ingest request is kept so percentiles are exact, not estimated.</summary>
public sealed class RunMetrics
{
    private readonly object _gate = new();
    private readonly List<double> _latencyMs = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _sent;
    private long _accepted;
    private long _dup;
    private long _quarantined;
    private long _batchFail;
    private long _hb;
    private long _hbFail;
    private long _cash;

    public void Latency(double ms)
    {
        lock (_gate)
        {
            _latencyMs.Add(ms);
        }
    }

    public void Batch(int sent, IngestEventsResult? r)
    {
        Interlocked.Add(ref _sent, sent);
        if (r is null)
        {
            Interlocked.Increment(ref _batchFail);
            return;
        }

        Interlocked.Add(ref _accepted, r.Accepted);
        Interlocked.Add(ref _dup, r.Duplicates);
        Interlocked.Add(ref _quarantined, r.Quarantined);
    }

    public void Heartbeat(bool ok)
    {
        Interlocked.Increment(ref _hb);
        if (!ok)
        {
            Interlocked.Increment(ref _hbFail);
        }
    }

    public void Cash() => Interlocked.Increment(ref _cash);

    public MetricsSnapshot Snapshot()
    {
        double[] l;
        lock (_gate)
        {
            l = [.. _latencyMs.Order()];
        }

        double P(double p) => l.Length == 0 ? 0 : l[Math.Clamp((int)Math.Ceiling(p / 100 * l.Length) - 1, 0, l.Length - 1)];
        var secs = Math.Max(_clock.Elapsed.TotalSeconds, 0.001);
        return new MetricsSnapshot(
            Interlocked.Read(ref _sent), Interlocked.Read(ref _accepted), Interlocked.Read(ref _dup), Interlocked.Read(ref _quarantined), Interlocked.Read(ref _batchFail),
            Interlocked.Read(ref _hb), Interlocked.Read(ref _hbFail), Interlocked.Read(ref _cash), P(50), P(95), P(99), l.Length == 0 ? 0 : l[^1], secs, Interlocked.Read(ref _sent) / secs);
    }
}

public static class AtmPump
{
    /// <summary>One delivery round for one ATM: heartbeat, then buffered events in batches, then (optionally) a cash report. A failed batch stays buffered and is retried next round.</summary>
    public static async Task PumpAsync(SimAtm atm, IIngestTransport transport, RunMetrics metrics, int batchSize = 100, bool cash = false, CancellationToken ct = default)
    {
        var hb = atm.NextHeartbeat();
        if (hb is not null)
        {
            var sw = Stopwatch.StartNew();
            var ok = await transport.SendHeartbeatAsync(hb, ct);
            metrics.Latency(sw.Elapsed.TotalMilliseconds);
            metrics.Heartbeat(ok);
        }

        while (true)
        {
            var batch = atm.TakeBatch(batchSize, out _);
            if (batch.Count == 0)
            {
                break;
            }

            var sw = Stopwatch.StartNew();
            var result = await transport.SendEventsAsync(atm.TerminalId, batch, ct);
            metrics.Latency(sw.Elapsed.TotalMilliseconds);
            metrics.Batch(batch.Count, result);
            if (result is null)
            {
                break;   // keep them buffered; the next round retries. Duplicates are harmless: the server de-duplicates on EventId.
            }

            atm.Acknowledge(batch.Count);
        }

        if (cash)
        {
            var report = atm.CashReport();
            if (report is not null && await transport.SendCashAsync(report, ct))
            {
                metrics.Cash();
            }
        }
    }
}

public sealed record ChaosOptions(double FaultsPerAtmPerHour = 0, int HoldRounds = 3, int Seed = 7)
{
    public static readonly SimFault[] Pool =
    [
        SimFault.CashLow, SimFault.CashEmpty, SimFault.PrinterPaperLow, SimFault.PrinterPaperOut, SimFault.PrinterJam, SimFault.CardJam,
        SimFault.SafeDoorOpen, SimFault.CabinetDoorOpen, SimFault.HighTemperature, SimFault.Tamper,
    ];
}

public sealed record FleetRunOptions(TimeSpan Interval, int Rounds, int Parallelism = 16, int BatchSize = 100, ChaosOptions? Chaos = null, int CashEveryRounds = 5);

public static class FleetRunner
{
    /// <summary>
    /// Runs the fleet for a number of rounds. Each round every ATM delivers what it has; with chaos on, faults are injected at the configured rate and cleared
    /// after a few rounds. The delay between rounds is taken from the clock: a <see cref="ManualClock"/> makes the run instant and reproducible.
    /// </summary>
    public static async Task RunAsync(IReadOnlyList<SimAtm> fleet, IIngestTransport transport, RunMetrics metrics, FleetRunOptions o, ISimClock clock, CancellationToken ct = default)
    {
        var rnd = new Random(o.Chaos?.Seed ?? 7);
        var active = new List<(SimAtm Atm, SimFault Fault, int ClearAtRound)>();
        for (var round = 1; round <= o.Rounds && !ct.IsCancellationRequested; round++)
        {
            if (o.Chaos is { FaultsPerAtmPerHour: > 0 } c)
            {
                foreach (var done in active.Where(a => a.ClearAtRound <= round).ToList())
                {
                    done.Atm.Clear(done.Fault);
                    active.Remove(done);
                }

                var p = c.FaultsPerAtmPerHour * o.Interval.TotalHours;
                foreach (var atm in fleet.Where(_ => rnd.NextDouble() < p))
                {
                    var fault = ChaosOptions.Pool[rnd.Next(ChaosOptions.Pool.Length)];
                    if (atm.ActiveFaults.Contains(fault) || (fault == SimFault.Tamper && atm.ActiveFaults.Contains(SimFault.Tamper)))
                    {
                        continue;
                    }

                    try
                    {
                        atm.Inject(fault);
                        active.Add((atm, fault, round + c.HoldRounds));
                    }
                    catch (InvalidOperationException)
                    {
                        // this ATM has no such device
                    }
                }
            }

            var cash = o.CashEveryRounds > 0 && round % o.CashEveryRounds == 0;
            await Parallel.ForEachAsync(fleet, new ParallelOptions { MaxDegreeOfParallelism = o.Parallelism, CancellationToken = ct }, async (atm, token) =>
                await AtmPump.PumpAsync(atm, transport, metrics, o.BatchSize, cash, token));

            if (clock is ManualClock m)
            {
                m.Advance(o.Interval);
            }
            else if (round < o.Rounds)
            {
                await Task.Delay(o.Interval, ct);
            }
        }
    }
}
