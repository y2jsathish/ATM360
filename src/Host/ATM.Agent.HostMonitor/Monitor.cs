using Atm360.Agent.Transport;
using Atm360.Api.Contracts;
using Atm360.EventProcessing;
using Atm360.Monitoring;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Agent.HostMonitor;

/// <summary>Runs the probes and assembles one snapshot. A probe that fails is reported as unavailable; it never stops the others.</summary>
public sealed class HostSnapshotCollector(IEnumerable<IHostProbe> probes, HostMonitorOptions options, TimeProvider time, ILogger<HostSnapshotCollector>? log = null)
{
    private readonly IHostProbe[] _probes = [.. probes];
    private HostSnapshotDto? _inventory;
    private DateTimeOffset _inventoryAt = DateTimeOffset.MinValue;

    public async Task<HostSnapshotDto> CaptureAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var snap = new HostSnapshotDto { CapturedUtc = now };
        foreach (var p in _probes.Where(p => p.Kind == ProbeKind.Fast))
        {
            await RunAsync(p, snap, ct);
        }

        if (_inventory is null || now - _inventoryAt >= options.InventoryInterval)
        {
            var inv = new HostSnapshotDto();
            foreach (var p in _probes.Where(p => p.Kind == ProbeKind.Inventory))
            {
                await RunAsync(p, inv, ct);
            }

            _inventory = inv;
            _inventoryAt = now;
        }

        snap.Bios = _inventory.Bios;
        snap.Amt = _inventory.Amt;
        snap.Unavailable.AddRange(_inventory.Unavailable);
        snap.Firmware = Firmware(snap);
        return snap;
    }

    private async Task RunAsync(IHostProbe p, HostSnapshotDto into, CancellationToken ct)
    {
        try
        {
            await p.CaptureAsync(into, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "The {Probe} probe failed.", p.Name);
            into.Unavailable(p.Name, ex.GetBaseException().Message);
        }
    }

    private static List<FirmwareDto>? Firmware(HostSnapshotDto s)
    {
        var list = new List<FirmwareDto>();
        if (!string.IsNullOrWhiteSpace(s.Bios?.Version))
        {
            list.Add(new FirmwareDto("Bios", s.Bios.Version));
        }

        if (!string.IsNullOrWhiteSpace(s.Amt?.FirmwareVersion))
        {
            list.Add(new FirmwareDto("AmtFirmware", s.Amt.FirmwareVersion));
        }

        return list.Count == 0 ? null : list;
    }
}

public sealed class HostMonitorStatus
{
    private readonly object _gate = new();
    private DateTimeOffset? _lastSample;
    private string? _lastError;
    private IReadOnlyList<string> _active = [];
    private int _unavailable;

    public (DateTimeOffset? LastSample, string? LastError, IReadOnlyList<string> Active, int Unavailable) Snapshot()
    {
        lock (_gate)
        {
            return (_lastSample, _lastError, _active, _unavailable);
        }
    }

    public void Sampled(DateTimeOffset at, IReadOnlyList<string> active, int unavailable)
    {
        lock (_gate)
        {
            (_lastSample, _lastError, _active, _unavailable) = (at, null, active, unavailable);
        }
    }

    public void Failed(string error)
    {
        lock (_gate)
        {
            _lastError = error;
        }
    }
}

/// <summary>
/// Samples the computer, raises and clears conditions as events (through the same journal as device events, so they survive an outage and are
/// delivered in order) and offers the latest snapshot to the transport.
/// </summary>
public sealed class HostMonitorService(
    string atmId, HostSnapshotCollector collector, IOptions<HostMonitorOptions> options, AtmEventFactory factory, IEventSubmitter submitter,
    HostMonitorStatus status, TimeProvider time, ILogger<HostMonitorService> log) : BackgroundService, IHostSnapshotSource
{
    private readonly HostMonitorOptions _o = options.Value;
    private readonly ConditionTracker _tracker = new(options.Value);
    private readonly object _gate = new();
    private HostSnapshotDto? _latest;
    private long _version;
    private long _deliveredVersion;
    private DateTimeOffset _lastOffered = DateTimeOffset.MinValue;
    private bool _changed;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_o.SampleInterval, time);
        do
        {
            try
            {
                await SampleOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Sampling the host failed.");
                status.Failed(ex.GetBaseException().Message);
            }
        }
        while (await WaitAsync(timer, ct));
    }

    internal async Task SampleOnceAsync(CancellationToken ct)
    {
        var snap = await collector.CaptureAsync(ct);
        var now = snap.CapturedUtc;
        var changes = _tracker.Update(HostConditionEvaluator.Evaluate(snap, _o), now);
        foreach (var c in changes)
        {
            submitter.Submit(factory.Create(
                atmId, EventClass.Agent, c.Raised ? EventTypes.ConditionRaised : EventTypes.ConditionCleared, c.Severity, now,
                attributes: [new("condition", c.Name), new("detail", c.Detail)]));
            log.LogInformation("Host condition {Condition} {Change}: {Detail}", c.Name, c.Raised ? "raised" : "cleared", c.Detail);
        }

        snap.ActiveConditions = [.. _tracker.Active];
        status.Sampled(now, snap.ActiveConditions, snap.Unavailable.Count);
        lock (_gate)
        {
            _latest = snap;
            _version++;
            _changed |= changes.Count > 0;
        }
    }

    /// <summary>A report is due when a condition has changed since the last one (at most every 15 s) or the report interval has passed.</summary>
    public HostReport? NextReport(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_latest is null || _version == _deliveredVersion)
            {
                return null;
            }

            var due = now - _lastOffered >= _o.ReportInterval || (_changed && now - _lastOffered >= TimeSpan.FromSeconds(15));
            if (!due)
            {
                return null;
            }

            _lastOffered = now;
            return new HostReport(_latest, _version);
        }
    }

    public void Delivered(HostReport report)
    {
        lock (_gate)
        {
            _deliveredVersion = Math.Max(_deliveredVersion, report.Version);
            _changed = false;
        }
    }

    /// <summary>The latest snapshot, for diagnostics and tests.</summary>
    public HostSnapshotDto? Latest
    {
        get
        {
            lock (_gate)
            {
                return _latest;
            }
        }
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
