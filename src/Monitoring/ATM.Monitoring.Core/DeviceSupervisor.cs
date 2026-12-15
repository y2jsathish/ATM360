using Atm360.Devices;
using Atm360.Devices.Vendors;
using Microsoft.Extensions.Logging;

namespace Atm360.Monitoring;

/// <summary>
/// One supervisor per device: owns the device (and so its XFS sessions), polls it, refreshes it early when it raises an event, and
/// rebuilds it when it fails. Everything about one device happens on one loop, so reads never overlap and recovery cannot race polling.
/// </summary>
internal sealed class DeviceSupervisor : IAsyncDisposable
{
    private readonly DeviceDescriptor _descriptor;
    private readonly IDeviceFactory _factory;
    private readonly DeviceStateCache _cache;
    private readonly MonitoringOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Func<double> _random;
    private readonly IReadOnlyList<IDeviceNotificationSink> _sinks;
    private readonly BackoffPolicy _backoff;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _refresh = new(0, 1);
    private Task? _loop;
    private volatile bool _forceRecreate;
    private int _disposed;

    public DeviceSupervisor(DeviceDescriptor descriptor, IDeviceFactory factory, DeviceStateCache cache, MonitoringOptions options, TimeProvider time, ILogger logger, Func<double>? random = null, IReadOnlyList<IDeviceNotificationSink>? sinks = null)
    {
        _descriptor = descriptor;
        _factory = factory;
        _cache = cache;
        _options = options;
        _time = time;
        _logger = logger;
        _random = random ?? Random.Shared.NextDouble;
        _sinks = sinks ?? [];
        _backoff = BackoffPolicy.From(options);
    }

    public string DeviceId => _descriptor.DeviceId;

    public void Start() => _loop = Task.Run(() => RunAsync(_stop.Token));

    /// <summary>Asks for an early read. Requests that arrive while one is already pending are merged.</summary>
    public void RequestRefresh()
    {
        if (_refresh.CurrentCount == 0)
        {
            try
            {
                _refresh.Release();
            }
            catch (SemaphoreFullException)
            {
                // already pending: that is the point of the merge
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(_options.StopTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Supervisor for {DeviceId} did not stop within {Timeout}; abandoning it.", DeviceId, _options.StopTimeout);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stop.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        IATMDevice? device = null;
        IDisposable? subscription = null;
        var failures = 0;
        var recoveryFailures = 0;
        var needRecreate = false;
        string? lastUnsupported = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (needRecreate || _forceRecreate)
                    {
                        _forceRecreate = false;
                        needRecreate = false;
                        await DropAsync(device, subscription).ConfigureAwait(false);
                        device = null;
                        subscription = null;
                    }

                    if (device is null)
                    {
                        if (recoveryFailures > 0)
                        {
                            await DelayAsync(_backoff.Delay(recoveryFailures, _random()), false, ct).ConfigureAwait(false);
                        }

                        device = await _factory.CreateAsync(_descriptor, ct).ConfigureAwait(false);
                        subscription = device.Notifications.Subscribe(new NotificationObserver(this));
                    }

                    var status = await device.GetStatusAsync(ct).ConfigureAwait(false);
                    _cache.ApplyStatus(DeviceId, status);
                    if (failures > 0 || recoveryFailures > 0)
                    {
                        _logger.LogInformation("Device {DeviceId} recovered after {Failures} failed reads and {Recoveries} failed recoveries.", DeviceId, failures, recoveryFailures);
                    }

                    failures = 0;
                    recoveryFailures = 0;
                    lastUnsupported = null;
                    await DelayAsync(_options.PollIntervalFor(_descriptor.DeviceClass), true, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    var action = RecoveryClassifier.Classify(ex);
                    failures++;
                    // a failure while there is no device is a failed connect: there is no session to retry, so it counts as a failed recovery
                    var recreating = action == RecoveryAction.Recreate || (action == RecoveryAction.Retry && (failures >= _options.FailuresBeforeRecovery || device is null));

                    if (action == RecoveryAction.Unsupported)
                    {
                        // Keep the session: it is fine, the query is wrong for this service. Say so once at Error, then quietly at the slow interval.
                        var reason = $"{ex.Message} The service does not support this information category; check that DeviceClass matches the XFS service class of '{_descriptor.LogicalName}'. The session was kept and the query is retried every {_options.MisconfiguredRetryInterval}.";
                        if (!string.Equals(lastUnsupported, ex.Message, StringComparison.Ordinal))
                        {
                            _logger.LogError(ex, "Device {DeviceId}: {Reason}", DeviceId, reason);
                            lastUnsupported = ex.Message;
                        }
                        else
                        {
                            _logger.LogDebug("Device {DeviceId}: unsupported category again; session kept.", DeviceId);
                        }

                        _cache.ApplyFailure(DeviceId, DeviceLinkState.Misconfigured, reason);
                        recoveryFailures = 0;
                        failures = 0;
                        await DelayAsync(_options.MisconfiguredRetryInterval, false, ct).ConfigureAwait(false);
                    }
                    else if (action == RecoveryAction.Misconfigured)
                    {
                        _logger.LogError(ex, "Device {DeviceId} is misconfigured for XFS; retrying every {Interval}.", DeviceId, _options.MisconfiguredRetryInterval);
                        _cache.ApplyFailure(DeviceId, DeviceLinkState.Misconfigured, ex.Message);
                        needRecreate = true;
                        recoveryFailures = 0;
                        failures = 0;
                        await DelayAsync(_options.MisconfiguredRetryInterval, false, ct).ConfigureAwait(false);
                    }
                    else if (recreating)
                    {
                        recoveryFailures++;
                        var link = recoveryFailures >= _options.UnreachableAfterRecoveryFailures ? DeviceLinkState.Unreachable : DeviceLinkState.Recovering;
                        _logger.LogWarning(ex, "Device {DeviceId} failed ({Action}); rebuilding session, attempt {Attempt}, link {Link}.", DeviceId, action, recoveryFailures, link);
                        _cache.ApplyFailure(DeviceId, link, ex.Message);
                        needRecreate = true;
                        failures = 0;
                    }
                    else
                    {
                        _logger.LogWarning(ex, "Read of device {DeviceId} failed ({Failures}/{Limit}); retrying.", DeviceId, failures, _options.FailuresBeforeRecovery);
                        _cache.ApplyFailure(DeviceId, DeviceLinkState.Recovering, ex.Message);
                        await DelayAsync(_options.FailureRetryInterval, false, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
        finally
        {
            await DropAsync(device, subscription).ConfigureAwait(false);
        }
    }

    private async Task DropAsync(IATMDevice? device, IDisposable? subscription)
    {
        subscription?.Dispose();
        if (device is null)
        {
            return;
        }

        try
        {
            await device.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Disposing the device {DeviceId} failed; ignoring because it is being replaced or stopped.", DeviceId);
        }
    }

    /// <summary>Waits the interval (with jitter), returning early when a refresh is requested and <paramref name="interruptible"/> is set.</summary>
    private async Task DelayAsync(TimeSpan interval, bool interruptible, CancellationToken ct)
    {
        var jittered = TimeSpan.FromMilliseconds(Math.Max(0, interval.TotalMilliseconds * (1 + (_options.PollJitter * ((_random() * 2) - 1)))));
        using var local = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(jittered, _time, local.Token);
        if (!interruptible)
        {
            await delay.ConfigureAwait(false);
            return;
        }

        var signal = _refresh.WaitAsync(local.Token);
        var first = await Task.WhenAny(delay, signal).ConfigureAwait(false);
        await local.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (first == signal)
        {
            // coalesce the burst of events that usually accompanies a fault into one read
            await Task.Delay(_options.RefreshDebounce, _time, ct).ConfigureAwait(false);
            while (_refresh.CurrentCount > 0 && _refresh.Wait(0))
            {
            }
        }
    }

    private sealed class NotificationObserver(DeviceSupervisor owner) : IObserver<DeviceNotification>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(DeviceNotification value)
        {
            foreach (var sink in owner._sinks)
            {
                try
                {
                    sink.OnNotification(owner._descriptor, value);
                }
                catch (Exception ex)
                {
                    owner._logger.LogWarning(ex, "A notification sink failed for device {DeviceId}; continuing.", owner.DeviceId);
                }
            }

            if (value.Kind == DeviceNotificationKind.ApplicationDisconnected)
            {
                owner._forceRecreate = true;
            }

            if (value.IsCritical)
            {
                owner.RequestRefresh();
            }
            else if (value.Kind is DeviceNotificationKind.ServiceEvent or DeviceNotificationKind.UserEvent
                     && owner._descriptor.DeviceClass is DeviceClass.CashDispenser or DeviceClass.CashRecycler or DeviceClass.CashAcceptor)
            {
                // A cash device announced something (cash-unit information, threshold, door...). Whatever its id means, the cheap, correct reaction is one
                // coalesced read-only status read: requests merge while one is pending and the debounce bounds the rate.
                owner.RequestRefresh();
            }
        }
    }
}
