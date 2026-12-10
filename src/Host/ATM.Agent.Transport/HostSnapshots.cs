using Atm360.Api.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Agent.Transport;

/// <summary>A snapshot ready to send. <see cref="Version"/> lets the source tell which one was delivered.</summary>
public sealed record HostReport(HostSnapshotDto Snapshot, long Version);

/// <summary>Where the sender gets host snapshots from. Implemented by the host monitor (Phase 13); the transport does not know how they are made.</summary>
public interface IHostSnapshotSource
{
    /// <summary>The snapshot to send now, or null when nothing is due.</summary>
    HostReport? NextReport(DateTimeOffset now);

    void Delivered(HostReport report);
}

/// <summary>Sends host snapshots. Implemented by the HTTP client; clients that do not implement it (test doubles) simply never get snapshots.</summary>
public interface IHostSnapshotClient
{
    Task<HostSnapshotSendResult> SendHostSnapshotAsync(string terminalId, HostSnapshotDto snapshot, CancellationToken ct);
}

/// <summary><paramref name="Permanent"/> is true when the server refused the snapshot itself (400): sending it again will not help, so the sender moves on to the next one.</summary>
public sealed record HostSnapshotSendResult(bool Ok, bool Permanent = false, string? Message = null);

/// <summary>
/// Offers the host monitor's snapshot to the server when one is due. Unlike events, snapshots are state, not history: if a send fails, the next one
/// simply replaces it, so nothing is queued and a long outage costs nothing but the gap.
/// </summary>
public sealed class HostSnapshotSender(Func<IIngestClient?> client, IHostSnapshotSource source, IOptions<TransportOptions> options, TimeProvider time, ILogger<HostSnapshotSender> log) : BackgroundService
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PollInterval, time);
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
                log.LogWarning(ex, "Sending the host snapshot failed unexpectedly.");
            }
        }
        while (await WaitAsync(timer, ct));
    }

    internal async Task SendOnceAsync(CancellationToken ct)
    {
        if (client() is not IHostSnapshotClient c)
        {
            return;
        }

        var report = source.NextReport(time.GetUtcNow());
        if (report is null)
        {
            return;
        }

        var r = await c.SendHostSnapshotAsync(options.Value.TerminalId.Trim(), report.Snapshot, ct);
        if (r.Ok || r.Permanent)
        {
            source.Delivered(report);
            if (!r.Ok)
            {
                log.LogWarning("The server refused the host snapshot: {Message}", r.Message);
            }
        }
        else
        {
            log.LogDebug("Host snapshot not delivered: {Message}", r.Message);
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
