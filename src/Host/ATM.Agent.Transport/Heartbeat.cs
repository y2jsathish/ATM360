using Atm360.Api.Contracts;
using Atm360.EventProcessing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Agent.Transport;

/// <summary>
/// Tells the server the agent is alive, how many events are still waiting (the backlog) and how far its clock is from the server's. It runs
/// independently of the event sender, so an ATM that is busy catching up after an outage is still shown as connected.
/// </summary>
public sealed class HeartbeatSender(Func<IIngestClient?> client, IEventJournal journal, IOptions<TransportOptions> options, TransportStatus status, TimeProvider time, ILogger<HeartbeatSender> log) : BackgroundService
{
    private readonly Guid _session = Guid.NewGuid();
    private readonly long _startedTicks = time.GetTimestamp();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var o = options.Value;
        using var timer = new PeriodicTimer(o.HeartbeatInterval, time);
        do
        {
            try
            {
                await SendOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Heartbeat failed unexpectedly.");
            }
        }
        while (await WaitAsync(timer, ct));
    }

    internal async Task SendOnceAsync(CancellationToken ct)
    {
        var c = client();
        if (c is null)
        {
            return;
        }

        var snap = status.Snapshot();
        var req = new HeartbeatRequest
        {
            TerminalId = options.Value.TerminalId.Trim(),
            Sequence = journal.LastSequence,
            SessionId = _session,
            UptimeSeconds = (long)time.GetElapsedTime(_startedTicks).TotalSeconds,
            BufferedEventCount = (int)Math.Min(int.MaxValue, snap.Backlog),
            ClockOffsetMs = snap.ClockOffsetMs,
        };
        var sentAt = time.GetUtcNow();
        var r = await c.SendHeartbeatAsync(req, ct);
        var back = time.GetUtcNow();
        if (!r.Ok)
        {
            log.LogDebug("Heartbeat not delivered: {Message}", r.Message);
            return;
        }

        if (r.ServerUtc is { } server)
        {
            // The server stamped its answer about half-way through the round trip.
            var midpoint = sentAt + ((back - sentAt) / 2);
            var offset = (server - midpoint).TotalMilliseconds;
            status.Update(s => s with { ClockOffsetMs = (int)Math.Clamp(offset, int.MinValue, int.MaxValue) });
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
