using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Alerting.Engine;

/// <summary>
/// Sends queued notifications. Safe to run on every node: rows are claimed with a lease, so a notification is sent by one node at a time. A failure
/// schedules a retry with growing, jittered delay; permanent failures and exhausted retries end in Dead status and an audit record. The outbox row
/// stays as the delivery record.
/// </summary>
public sealed class NotificationDispatcher(AlertStore store, IEnumerable<INotificationSender> senders, IOptions<AlertingOptions> options, TimeProvider time, ILogger<NotificationDispatcher> log, Func<double>? random = null) : BackgroundService
{
    private readonly DispatchOptions _o = options.Value.Dispatch;
    private readonly Dictionary<string, INotificationSender> _senders = senders.ToDictionary(s => s.ChannelType, StringComparer.OrdinalIgnoreCase);
    private readonly RetryPolicy _retry = new(options.Value.Dispatch.MaxAttempts, options.Value.Dispatch.InitialDelay, options.Value.Dispatch.MaxDelay);
    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;
    private IReadOnlyDictionary<int, ChannelDef> _channels = new Dictionary<int, ChannelDef>();
    private DateTime _channelsLoaded = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var n = await RunOnceAsync(ct);
                if (n < _o.BatchSize)
                {
                    await Task.Delay(_o.PollInterval, time, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "The notification dispatcher hit an error and will try again.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), time, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>Claims and sends one batch. Returns how many were claimed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (now - _channelsLoaded > TimeSpan.FromSeconds(30))
        {
            _channels = (await store.LoadChannelsAsync(ct)).ToDictionary(c => c.ChannelId);
            _channelsLoaded = now;
        }

        var claimed = await store.ClaimAsync(_o.BatchSize, now, _o.Lease, ct);
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = _o.Parallelism, CancellationToken = ct }, async (n, token) => await DeliverAsync(n, token));
        return claimed.Count;
    }

    private async Task DeliverAsync(ClaimedNotification n, CancellationToken ct)
    {
        SendOutcome outcome;
        if (!_channels.TryGetValue(n.ChannelId, out var channel) || !channel.Enabled)
        {
            outcome = SendOutcome.Fail("The channel was removed or disabled.");
        }
        else if (!_senders.TryGetValue(channel.Type, out var sender))
        {
            outcome = SendOutcome.Fail($"No sender for channel type {channel.Type}.");
        }
        else if (PayloadCodec.Deserialize(n.Payload) is not { } payload)
        {
            outcome = SendOutcome.Fail("The stored payload cannot be read.");
        }
        else
        {
            try
            {
                outcome = await sender.SendAsync(channel, payload, n.NotificationId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = SendOutcome.Retry(ex.Message);
            }
        }

        var now = time.GetUtcNow().UtcDateTime;
        if (outcome.Ok)
        {
            await store.MarkSentAsync(n.NotificationId, now, ct);
            return;
        }

        var error = outcome.Error ?? "unknown error";
        if (_retry.GiveUp(n.Attempts, outcome.Permanent))
        {
            log.LogError("Notification {Id} (alert {AlertId}, {Kind}) was not delivered after {Attempts} attempts: {Error}", n.NotificationId, n.AlertId, n.Kind, n.Attempts, error);
            await store.MarkDeadAsync(n, error, ct);
        }
        else
        {
            var delay = _retry.Delay(n.Attempts, _random());
            log.LogWarning("Notification {Id} failed ({Error}); retry {Attempts} in {Delay:0} s.", n.NotificationId, error, n.Attempts, delay.TotalSeconds);
            await store.MarkRetryAsync(n.NotificationId, now + delay, error, ct);
        }
    }
}
