using Atm360.Api.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Agent.Transport;

/// <summary>Source is "Live" when <see cref="TransportOptions.SendCashSource"/> is on, otherwise null (the server then records the values as Unknown).</summary>
public sealed record CashLevelReport(DateTimeOffset ObservedUtc, IReadOnlyList<CashUnitReportDto> Units, string? Source = null);

/// <summary>Where the sender gets cash levels from. Implemented in the agent host, which can see the device state; the transport does not know about devices.</summary>
public interface ICashLevelSource
{
    /// <summary>The report to send now, or null when nothing is due (or no cash unit could be read: cash is never reported as zero when it is unknown).</summary>
    CashLevelReport? NextReport(DateTimeOffset now);

    void Delivered(CashLevelReport report);
}

public interface ICashLevelClient
{
    Task<HostSnapshotSendResult> SendCashLevelsAsync(string terminalId, CashLevelReport report, CancellationToken ct);
}

/// <summary>Like host snapshots, cash levels are state: a missed report is replaced by the next, so nothing is queued.</summary>
public sealed class CashLevelSender(Func<IIngestClient?> client, ICashLevelSource source, IOptions<TransportOptions> options, TimeProvider time, ILogger<CashLevelSender> log) : BackgroundService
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
                log.LogWarning(ex, "Sending cash levels failed unexpectedly.");
            }
        }
        while (await WaitAsync(timer, ct));
    }

    internal async Task SendOnceAsync(CancellationToken ct)
    {
        if (client() is not ICashLevelClient c)
        {
            return;
        }

        var report = source.NextReport(time.GetUtcNow());
        if (report is null)
        {
            return;
        }

        var r = await c.SendCashLevelsAsync(options.Value.TerminalId.Trim(), report, ct);
        if (r.Ok || r.Permanent)
        {
            source.Delivered(report);
            if (!r.Ok)
            {
                log.LogWarning("The server refused the cash level report: {Message}", r.Message);
            }
        }
        else
        {
            log.LogDebug("Cash levels not delivered: {Message}", r.Message);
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

/// <summary>The cash units of the cash-in modules (CIM), offered to the transport like <see cref="CashLevelReport"/>.</summary>
public sealed record CashAcceptorReport(DateTimeOffset ObservedUtc, IReadOnlyList<CashAcceptorUnitDto> Units, string? Source = null);

public interface ICashAcceptorSource
{
    /// <summary>The report to send now, or null when nothing is due, the feature is off, or no unit could be read (a unit that was not read is never reported as empty).</summary>
    CashAcceptorReport? NextReport(DateTimeOffset now);

    void Delivered(CashAcceptorReport report);
}

public interface ICashAcceptorClient
{
    Task<HostSnapshotSendResult> SendCashAcceptorUnitsAsync(string terminalId, CashAcceptorReport report, CancellationToken ct);
}

/// <summary>State, not events: a missed report is replaced by the next one, so nothing is queued or replayed (which is also why the source is never Replay).</summary>
public sealed class CashAcceptorSender(Func<IIngestClient?> client, ICashAcceptorSource source, IOptions<TransportOptions> options, TimeProvider time, ILogger<CashAcceptorSender> log) : BackgroundService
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
                log.LogWarning(ex, "Sending cash acceptor units failed unexpectedly.");
            }
        }
        while (await WaitAsync(timer, ct));
    }

    internal async Task SendOnceAsync(CancellationToken ct)
    {
        if (!options.Value.PublishCashAcceptorUnits || client() is not ICashAcceptorClient c)
        {
            return;
        }

        var report = source.NextReport(time.GetUtcNow());
        if (report is null)
        {
            return;
        }

        var r = await c.SendCashAcceptorUnitsAsync(options.Value.TerminalId.Trim(), report, ct);
        if (r.Ok || r.Permanent)
        {
            source.Delivered(report);
            if (!r.Ok)
            {
                log.LogWarning("The server refused the cash acceptor report: {Message}", r.Message);
            }
        }
        else
        {
            log.LogDebug("Cash acceptor units not delivered: {Message}", r.Message);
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
