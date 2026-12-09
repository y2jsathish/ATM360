using Atm360.Xfs.Events;
using Atm360.Xfs.Native;
using Microsoft.Extensions.Logging;

namespace Atm360.Xfs.Core;

/// <summary>
/// An open logical service. Concurrency model: any thread may call any member; calls are queued on a per-session gate and
/// executed one at a time on a dedicated OS thread. A watchdog bounds every native call.
/// </summary>
internal sealed class XfsSession : IXfsSession
{
    private enum Allow
    {
        Open,
        Opening,
        OpenOrClosing,
    }

    private readonly IXfsSessionHost _host;
    private readonly XfsOpenOptions _options;
    private readonly ILogger _logger;
    private readonly XfsCallThread _thread;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _state = (int)XfsSessionState.Created;
    private ushort _handle;
    private XfsVersionInfo? _serviceVersion;
    private XfsVersionInfo? _spiVersion;
    private uint _registered;

    public XfsSession(IXfsSessionHost host, XfsOpenOptions options, ILogger logger)
    {
        _host = host;
        _options = options;
        _logger = logger;
        _thread = new XfsCallThread($"XFS session {options.LogicalName}", host.Api);
    }

    public ushort ServiceHandle => _handle;

    public string LogicalName => _options.LogicalName;

    public XfsServiceClass ServiceClass => _options.ServiceClass;

    public XfsSessionState State => (XfsSessionState)Volatile.Read(ref _state);

    public XfsVersionInfo ServiceVersion => _serviceVersion ?? throw new InvalidOperationException("The session is not open.");

    public XfsVersionInfo SpiVersion => _spiVersion ?? throw new InvalidOperationException("The session is not open.");

    public XfsEventClass RegisteredClasses => (XfsEventClass)Volatile.Read(ref _registered);

    public async Task OpenAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _state, (int)XfsSessionState.Opening, (int)XfsSessionState.Created) != (int)XfsSessionState.Created)
        {
            throw new InvalidOperationException("A session can only be opened once.");
        }

        try
        {
            await RunGuardedAsync("WFSOpen", _options.OpenTimeout, () =>
            {
                var rc = _host.Api.Open(_options.LogicalName, _host.AppHandle, _host.Options.AppId, _options.TraceLevel,
                    ToMilliseconds(_options.OpenTimeout), _options.ServiceVersions,
                    out var service, out var spi, out var handle);
                XfsErrorTranslator.ThrowIfFailed(rc, "WFSOpen");
                _handle = handle;
                _serviceVersion = service;
                _spiVersion = spi;
                return true;
            }, cancellationToken, Allow.Opening).ConfigureAwait(false);
            Interlocked.CompareExchange(ref _state, (int)XfsSessionState.Open, (int)XfsSessionState.Opening);
        }
        catch
        {
            Interlocked.CompareExchange(ref _state, (int)XfsSessionState.Faulted, (int)XfsSessionState.Opening);
            _thread.Dispose();
            throw;
        }
    }

    public async ValueTask RegisterAsync(XfsEventClass classes, CancellationToken cancellationToken = default)
    {
        if (classes == XfsEventClass.None)
        {
            return;
        }

        await RunGuardedAsync("WFSRegister", _host.Options.DefaultCallTimeout, () =>
        {
            var rc = _host.Api.Register(_handle, classes, _host.WindowHandle);
            XfsErrorTranslator.ThrowIfFailed(rc, "WFSRegister", _handle);
            return true;
        }, cancellationToken, Allow.Open).ConfigureAwait(false);
        Interlocked.Or(ref _registered, (uint)classes);
    }

    public async ValueTask DeregisterAsync(XfsEventClass classes, CancellationToken cancellationToken = default)
    {
        if (classes == XfsEventClass.None)
        {
            return;
        }

        await RunGuardedAsync("WFSDeregister", _host.Options.DefaultCallTimeout, () =>
        {
            var rc = _host.Api.Deregister(_handle, classes, _host.WindowHandle);
            XfsErrorTranslator.ThrowIfFailed(rc, "WFSDeregister", _handle);
            return true;
        }, cancellationToken, Allow.OpenOrClosing).ConfigureAwait(false);
        Interlocked.And(ref _registered, ~(uint)classes);
    }

    public async Task<T> GetInfoAsync<T>(uint category, XfsInput? query, XfsResultDecoder<T> decoder, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        var limit = timeout ?? _host.Options.DefaultCallTimeout;
        var ms = ToMilliseconds(limit);
        try
        {
            return await RunGuardedAsync("WFSGetInfo", limit, () =>
            {
                var rc = _host.Api.GetInfo(_handle, category, query?.Pointer ?? 0, ms, out var result);
                if (rc < 0)
                {
                    if (result != 0)
                    {
                        _host.Api.FreeResult(result);
                    }

                    throw XfsErrorTranslator.Translate(rc, "WFSGetInfo", _handle);
                }

                if (result == 0)
                {
                    throw new XfsProtocolException("WFSGetInfo succeeded but returned no result.", rc, "WFSGetInfo", _handle);
                }

                using var owner = new Native.SafeXfsResultHandle(_host.Api, result);
                var view = new XfsResultView(result);
                if (!XfsResultCodes.IsSuccess(view.ResultCode))
                {
                    throw XfsErrorTranslator.Translate(view.ResultCode, "WFSGetInfo", _handle);
                }

                return decoder(in view);
            }, cancellationToken, Allow.Open).ConfigureAwait(false);
        }
        finally
        {
            DisposeInput(query);
        }
    }

    public Task<T> AsyncGetInfoAsync<T>(uint category, XfsInput? query, XfsResultDecoder<T> decoder, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        AsyncRequestAsync("WFSAsyncGetInfo", query, decoder, timeout, cancellationToken,
            (IXfsNativeApi api, nint input, uint ms, out uint id) => api.AsyncGetInfo(_handle, category, input, ms, _host.WindowHandle, out id));

    public Task<T> AsyncExecuteAsync<T>(uint command, XfsInput? data, XfsResultDecoder<T> decoder, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (!_host.Options.EnableExecute)
        {
            DisposeInput(data);
            throw new XfsCommandNotAllowedException(ServiceClass, command, "execute is disabled (XfsOptions.EnableExecute = false); monitoring is read-only.");
        }

        if (!_host.Options.ExecutePolicy.IsAllowed(ServiceClass, command))
        {
            DisposeInput(data);
            throw new XfsCommandNotAllowedException(ServiceClass, command, "the command is not on the execute allow-list.");
        }

        return AsyncRequestAsync("WFSAsyncExecute", data, decoder, timeout, cancellationToken,
            (IXfsNativeApi api, nint input, uint ms, out uint id) => api.AsyncExecute(_handle, command, input, ms, _host.WindowHandle, out id));
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        var previous = (XfsSessionState)Interlocked.Exchange(ref _state, (int)XfsSessionState.Closing);
        if (previous is XfsSessionState.Closing or XfsSessionState.Closed)
        {
            Interlocked.Exchange(ref _state, (int)previous);
            return;
        }

        try
        {
            if (previous == XfsSessionState.Open)
            {
                var registered = RegisteredClasses;
                if (registered != XfsEventClass.None)
                {
                    try
                    {
                        await DeregisterAsync(registered, cancellationToken).ConfigureAwait(false);
                    }
                    catch (XfsException ex)
                    {
                        _logger.LogWarning(ex, "Deregistering events of XFS service {Service} failed during close; continuing with WFSClose.", LogicalName);
                    }
                }

                await RunGuardedAsync("WFSClose", _host.Options.CloseTimeout, () =>
                {
                    var rc = _host.Api.Close(_handle);
                    XfsErrorTranslator.ThrowIfFailed(rc, "WFSClose", _handle);
                    return true;
                }, cancellationToken, Allow.OpenOrClosing).ConfigureAwait(false);
            }
            else if (previous == XfsSessionState.Faulted && _handle != 0)
            {
                await BestEffortCloseAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _state, (int)XfsSessionState.Closed);
            _host.Tracker.FailAll(_handle, new XfsCancelledException($"XFS session '{LogicalName}' was closed.", "Close", _handle));
            _host.OnSessionClosed(this);
            _thread.Dispose();
        }
    }

    public ValueTask DisposeAsync() => CloseAsync(CancellationToken.None);

    private static uint ToMilliseconds(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "XFS time limits must be positive (zero would mean wait forever).");
        }

        return (uint)Math.Min(timeout.TotalMilliseconds, uint.MaxValue - 1);
    }

    private static void DisposeInput(XfsInput? input) => input?.Dispose();

    private async Task BestEffortCloseAsync()
    {
        try
        {
            await Task.Run(() => _host.Api.Close(_handle)).WaitAsync(_host.Options.CloseTimeout, _host.Time).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Best-effort WFSClose of faulted XFS service {Service} did not complete.", LogicalName);
        }
    }

    private async Task<T> AsyncRequestAsync<T>(string operation, XfsInput? input, XfsResultDecoder<T> decoder, TimeSpan? timeout,
        CancellationToken cancellationToken, AsyncStarter starter)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        var limit = timeout ?? _host.Options.DefaultCallTimeout;
        var ms = ToMilliseconds(limit);
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = _handle;
        var pending = new PendingRequest(
            handle,
            operation,
            (scoped in XfsResultView view) =>
            {
                try
                {
                    if (!XfsResultCodes.IsSuccess(view.ResultCode))
                    {
                        tcs.TrySetException(XfsErrorTranslator.Translate(view.ResultCode, operation, handle));
                    }
                    else
                    {
                        tcs.TrySetResult(decoder(in view));
                    }
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            },
            ex => tcs.TrySetException(ex),
            input);

        uint requestId;
        try
        {
            requestId = await RunGuardedAsync(operation, _host.Options.DefaultCallTimeout, () =>
            {
                // The tracker gate closes the race between "native call returned the request id" and "completion message arrives".
                lock (_host.Tracker.Gate)
                {
                    var rc = starter(_host.Api, input?.Pointer ?? 0, ms, out var id);
                    XfsErrorTranslator.ThrowIfFailed(rc, operation, handle);
                    _host.Tracker.Add(id, pending);
                    return id;
                }
            }, cancellationToken, Allow.Open).ConfigureAwait(false);
        }
        catch (XfsServiceHungException)
        {
            throw; // native code may still reference the input: leak it deliberately rather than free it under the call
        }
        catch
        {
            DisposeInput(input);
            throw;
        }

        try
        {
            return await tcs.Task.WaitAsync(limit + _host.Options.WatchdogGrace, _host.Time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await TryCancelRequestAsync(requestId).ConfigureAwait(false);
            throw new XfsTransientException($"XFS {operation} did not complete within {limit.TotalSeconds:0.#} s.", (int)XfsResultCode.Timeout, operation, handle);
        }
        catch (OperationCanceledException)
        {
            await TryCancelRequestAsync(requestId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task TryCancelRequestAsync(uint requestId)
    {
        // The pending entry stays registered: the (cancelled) completion message arrives later and releases the input memory.
        try
        {
            await RunGuardedAsync("WFSCancelAsyncRequest", _host.Options.DefaultCallTimeout, () => _host.Api.CancelAsyncRequest(_handle, requestId) >= 0,
                CancellationToken.None, Allow.OpenOrClosing).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cancelling XFS request {RequestId} on {Service} failed.", requestId, LogicalName);
        }
    }

    private void CheckUsable(string operation, Allow allow)
    {
        var state = State;
        var ok = allow switch
        {
            Allow.Opening => state == XfsSessionState.Opening,
            Allow.Open => state == XfsSessionState.Open,
            _ => state is XfsSessionState.Open or XfsSessionState.Closing,
        };
        if (ok)
        {
            return;
        }

        if (state == XfsSessionState.Faulted)
        {
            throw new XfsFatalException($"XFS session '{LogicalName}' is faulted and must be recycled.", (int)XfsResultCode.InternalError, operation, _handle);
        }

        throw new InvalidOperationException($"XFS {operation} is not valid while the session is {state}.");
    }

    private async Task<T> RunGuardedAsync<T>(string operation, TimeSpan xfsTimeout, Func<T> work, CancellationToken cancellationToken, Allow allow)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckUsable(operation, allow);
            _host.Metrics.CallStarted();
            var call = _thread.Post(work);
            var limit = xfsTimeout + _host.Options.WatchdogGrace;

            using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var finished = await Task.WhenAny(call, Task.Delay(limit, _host.Time, delayCts.Token)).ConfigureAwait(false);
                await delayCts.CancelAsync().ConfigureAwait(false);
                if (ReferenceEquals(finished, call))
                {
                    return await ObserveAsync(call).ConfigureAwait(false);
                }
            }

            // Either the caller gave up or the watchdog expired; the native call is still running on the session thread.
            var cancelledByCaller = cancellationToken.IsCancellationRequested;
            if (!cancelledByCaller)
            {
                _host.Metrics.WatchdogTrip();
                _logger.LogWarning("XFS {Operation} on {Service} exceeded {Limit} s; cancelling the blocking call.", operation, LogicalName, limit.TotalSeconds);
            }

            _host.Api.CancelBlockingCall(_thread.NativeThreadId);
            var second = await Task.WhenAny(call, Task.Delay(_host.Options.CancelGrace, _host.Time)).ConfigureAwait(false);
            if (!ReferenceEquals(second, call))
            {
                var waited = limit + _host.Options.CancelGrace;
                Fault(operation, waited);
                _ = call.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
                throw new XfsServiceHungException(operation, _handle, waited);
            }

            if (cancelledByCaller)
            {
                _ = call.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
                cancellationToken.ThrowIfCancellationRequested();
            }

            try
            {
                return await call.ConfigureAwait(false);
            }
            catch (XfsCancelledException)
            {
                _host.Metrics.CallFailed();
                throw new XfsTransientException($"XFS {operation} did not finish within {limit.TotalSeconds:0.#} s and was cancelled by the watchdog.",
                    (int)XfsResultCode.Timeout, operation, _handle);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> ObserveAsync<T>(Task<T> call)
    {
        try
        {
            return await call.ConfigureAwait(false);
        }
        catch (XfsException)
        {
            _host.Metrics.CallFailed();
            throw;
        }
    }

    private void Fault(string operation, TimeSpan waited)
    {
        var previous = (XfsSessionState)Interlocked.Exchange(ref _state, (int)XfsSessionState.Faulted);
        if (previous == XfsSessionState.Closed)
        {
            Interlocked.Exchange(ref _state, (int)XfsSessionState.Closed);
            return;
        }

        _thread.Abandon();
        _logger.LogError("XFS {Operation} on {Service} did not return after {Waited} s; the session is faulted and its thread abandoned.", operation, LogicalName, waited.TotalSeconds);
        _host.Tracker.FailAll(_handle, new XfsServiceHungException(operation, _handle, waited));
        _host.PublishDiagnostic(XfsDiagnosticKind.ServiceHung, _handle, ServiceClass, $"{operation} on '{LogicalName}' did not return within {waited.TotalSeconds:0.#} s.");
    }

    private delegate int AsyncStarter(IXfsNativeApi api, nint input, uint timeoutMs, out uint requestId);
}
