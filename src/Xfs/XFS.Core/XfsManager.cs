using System.Collections.Concurrent;
using Atm360.Xfs.Events;
using Atm360.Xfs.Native;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Atm360.Xfs.Core;

/// <summary>
/// Process-level XFS entry point. Owns WFSStartUp / WFSCleanUp, the application handle, the message pump and the routing of
/// every window message (asynchronous completions and events). Lifecycle calls are serialised; sessions are independent.
/// </summary>
public sealed class XfsManager : IXfsManager, IXfsSessionHost
{
    private readonly IXfsNativeApi _api;
    private readonly IXfsMessagePump _pump;
    private readonly XfsEventDispatcher _dispatcher;
    private readonly XfsEventDecoderRegistry _decoders;
    private readonly XfsOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<XfsManager> _logger;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly ConcurrentDictionary<ushort, XfsSession> _sessions = new();
    private readonly PendingRequestTracker _tracker = new();
    private readonly XfsMetrics _metrics = new();
    private bool _started;
    private bool _ownsStartUp;
    private bool _pumpStarted;
    private nint _appHandle;
    private int _disposed;

    public XfsManager(
        IXfsNativeApi api,
        IXfsMessagePump pump,
        XfsEventDispatcher dispatcher,
        XfsEventDecoderRegistry decoders,
        XfsOptions? options = null,
        TimeProvider? timeProvider = null,
        ILogger<XfsManager>? logger = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _pump = pump ?? throw new ArgumentNullException(nameof(pump));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _decoders = decoders ?? throw new ArgumentNullException(nameof(decoders));
        _options = options ?? new XfsOptions();
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<XfsManager>.Instance;
    }

    public bool IsStarted => Volatile.Read(ref _started);

    public XfsVersionInfo? ManagerVersion { get; private set; }

    public IXfsEventSource Events => _dispatcher;

    IXfsNativeApi IXfsSessionHost.Api => _api;

    nint IXfsSessionHost.WindowHandle => _pump.WindowHandle;

    nint IXfsSessionHost.AppHandle => _appHandle;

    XfsOptions IXfsSessionHost.Options => _options;

    TimeProvider IXfsSessionHost.Time => _time;

    XfsMetrics IXfsSessionHost.Metrics => _metrics;

    PendingRequestTracker IXfsSessionHost.Tracker => _tracker;

    public async ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                return;
            }

            _pump.Faulted += OnPumpFaulted;
            _pump.Start(OnWindowMessage);
            _pumpStarted = true;

            try
            {
                var rc = await RunBlockingAsync("WFSStartUp", () =>
                {
                    IReadOnlyList<XfsVersionRange> attempts = _options.ManagerVersionAttempts.Count > 0 ? _options.ManagerVersionAttempts : [_options.ManagerVersions];
                    var code = 0;
                    for (var i = 0; i < attempts.Count; i++)
                    {
                        code = _api.StartUp(attempts[i], out var version);
                        ManagerVersion = version;
                        if (!XfsResultCodes.IsVersionError(code) || i == attempts.Count - 1)
                        {
                            break;
                        }

                        _logger.LogWarning("WFSStartUp with versions {Range} answered {Code}; trying {Next}.", attempts[i], code, attempts[i + 1]);
                    }

                    return code;
                }, cancellationToken).ConfigureAwait(false);

                if (rc == (int)XfsResultCode.AlreadyStarted)
                {
                    // Another component in this process already started the manager; we use it but do not own its clean-up.
                    _logger.LogWarning("WFSStartUp reported 'already started'; sharing the existing XFS manager and leaving WFSCleanUp to its owner.");
                    _ownsStartUp = false;
                }
                else
                {
                    XfsErrorTranslator.ThrowIfFailed(rc, "WFSStartUp");
                    _ownsStartUp = true;
                }

                var appRc = _api.CreateAppHandle(out _appHandle);
                if (appRc < 0)
                {
                    _logger.LogWarning("WFSCreateAppHandle failed with {Code}; using the default application handle.", appRc);
                    _appHandle = 0;
                }

                _started = true;
                _logger.LogInformation("XFS manager started. Version {Version}: {Description}", ManagerVersion?.Version, ManagerVersion?.Description);
            }
            catch
            {
                await TearDownAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async ValueTask<IXfsSession> OpenSessionAsync(XfsOpenOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await StartAsync(cancellationToken).ConfigureAwait(false);

        var session = new XfsSession(this, options, _logger);
        await session.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!_sessions.TryAdd(session.ServiceHandle, session))
        {
            await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            throw new XfsFatalException($"The XFS manager returned service handle {session.ServiceHandle} twice.", (int)XfsResultCode.InternalError, "WFSOpen", session.ServiceHandle);
        }

        _logger.LogInformation("Opened XFS service {Service} (handle {Handle}, class {Class}, version {Version}).",
            options.LogicalName, session.ServiceHandle, options.ServiceClass, session.ServiceVersion.Version);
        return session;
    }

    public XfsManagerStatistics GetStatistics() => new(
        IsStarted, ManagerVersion, _sessions.Count, _metrics.CallsStarted, _metrics.CallsFailed, _metrics.WatchdogTrips, _dispatcher.GetStatistics(),
        _sessions.Values.Count(s => s.RegisteredClasses != XfsEventClass.None));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var session in _sessions.Values.ToArray())
            {
                try
                {
                    await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Closing XFS service {Service} during shutdown failed.", session.LogicalName);
                }
            }

            await TearDownAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    void IXfsSessionHost.PublishDiagnostic(XfsDiagnosticKind kind, ushort serviceHandle, XfsServiceClass serviceClass, string detail)
    {
        _dispatcher.TryEnqueue(new XfsDiagnosticEvent
        {
            ServiceHandle = serviceHandle,
            ServiceClass = serviceClass,
            EventClass = XfsEventClass.None,
            EventId = 0,
            ReceivedUtc = _time.GetUtcNow(),
            Kind = kind,
            Detail = detail,
        });
    }

    void IXfsSessionHost.OnSessionClosed(XfsSession session)
    {
        if (session.ServiceHandle != 0)
        {
            _sessions.TryRemove(session.ServiceHandle, out _);
        }
    }

    /// <summary>Shutdown order matters: sessions are closed first, then application handle, then WFSCleanUp, then the pump (no messages can arrive after clean-up).</summary>
    private async Task TearDownAsync()
    {
        try
        {
            if (_appHandle != 0)
            {
                _api.DestroyAppHandle(_appHandle);
                _appHandle = 0;
            }

            if (_ownsStartUp)
            {
                var rc = await RunBlockingAsync("WFSCleanUp", () => _api.CleanUp(), CancellationToken.None).ConfigureAwait(false);
                if (rc < 0)
                {
                    _logger.LogWarning("WFSCleanUp returned {Code}.", rc);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "XFS tear-down reported an error.");
        }
        finally
        {
            _started = false;
            _ownsStartUp = false;
            if (_pumpStarted)
            {
                _pump.Faulted -= OnPumpFaulted;
                _pump.Dispose();
                _pumpStarted = false;
            }
        }
    }

    private async Task<int> RunBlockingAsync(string operation, Func<int> call, CancellationToken cancellationToken)
    {
        _metrics.CallStarted();
        var task = Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            return await task.WaitAsync(_options.DefaultCallTimeout + _options.WatchdogGrace, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _metrics.WatchdogTrip();
            throw new XfsServiceHungException(operation, null, _options.DefaultCallTimeout + _options.WatchdogGrace);
        }
    }

    private void OnPumpFaulted(Exception ex)
    {
        _logger.LogError(ex, "The XFS message pump reported a fault.");
        ((IXfsSessionHost)this).PublishDiagnostic(XfsDiagnosticKind.MessagePumpFaulted, 0, XfsServiceClass.Unknown, ex.Message);
    }

    /// <summary>
    /// Raised on the pump thread for a WM_USER-range message that is neither a completion (WM_USER+0 to +7) nor one of the configured event messages.
    /// While a handler is subscribed the payload is left untouched and is not freed, because it may not be a WFSRESULT; with no handler the previous behaviour (free it) applies. Diagnostic tools use this to see what a
    /// vendor's manager really posts.
    /// </summary>
    public event Action<XfsWindowMessage>? UnrecognisedMessage;

    /// <summary>Runs on the message pump thread. Decode, copy, enqueue, free. Nothing else (Phase 1 section 7.5 rule 1).</summary>
    private void OnWindowMessage(XfsWindowMessage message)
    {
        if (message.Message < XfsMessageIds.WmUser)
        {
            return;
        }

        if (UnrecognisedMessage is not null && !XfsMessageIds.IsCompletion(message.Message) && EventClassOf(message.Message) == XfsEventClass.None)
        {
            try
            {
                UnrecognisedMessage?.Invoke(message);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Inspecting unrecognised window message 0x{Message:X} failed.", message.Message);
            }

            return;
        }

        if (message.LParam == 0)
        {
            return;
        }

        var native = message.LParam;
        try
        {
            var view = new XfsResultView(native);
            if (XfsMessageIds.IsCompletion(message.Message))
            {
                CompleteRequest(in view);
            }
            else
            {
                RaiseEvent(message.Message, in view);
            }
        }
        catch (Exception ex)
        {
            _dispatcher.RecordDecoderFailure();
            _logger.LogError(ex, "Handling XFS message {Message:X} failed.", message.Message);
            ((IXfsSessionHost)this).PublishDiagnostic(XfsDiagnosticKind.DecoderFailed, 0, XfsServiceClass.Unknown, $"Message 0x{message.Message:X}: {ex.Message}");
        }
        finally
        {
            _api.FreeResult(native);
        }
    }

    private void CompleteRequest(scoped in XfsResultView view)
    {
        PendingRequest? request;
        lock (_tracker.Gate)
        {
            request = _tracker.Remove(view.RequestId);
        }

        if (request is null)
        {
            _logger.LogDebug("Completion for unknown or already cancelled XFS request {RequestId} ignored.", view.RequestId);
            return;
        }

        try
        {
            request.OnCompleted(in view);
        }
        finally
        {
            request.Input?.Dispose();
        }
    }

    private XfsEventClass EventClassOf(uint message)
    {
        var map = _options.EventMessages;
        var offset = message - XfsMessageIds.WmUser;
        return offset == map.Execute ? XfsEventClass.Execute
            : offset == map.Service ? XfsEventClass.Service
            : offset == map.User ? XfsEventClass.User
            : offset == map.System ? XfsEventClass.System
            : XfsEventClass.None;
    }

    private void RaiseEvent(uint message, scoped in XfsResultView view)
    {
        var eventClass = EventClassOf(message);
        if (eventClass == XfsEventClass.None)
        {
            return; // timer and unknown messages are not events
        }

        var handle = view.ServiceHandle;
        var serviceClass = _sessions.TryGetValue(handle, out var session) ? session.ServiceClass : XfsServiceClass.Unknown;
        var id = view.CommandOrEventId;

        object? payload = null;
        try
        {
            _decoders.TryDecode(serviceClass, eventClass, id, in view, out payload);
        }
        catch (Exception ex)
        {
            _dispatcher.RecordDecoderFailure();
            _logger.LogWarning(ex, "Decoding {EventClass} event {EventId} of service class {Class} failed; delivering it without payload.", eventClass, id, serviceClass);
        }

        var received = _time.GetUtcNow();
        var stamp = view.TimestampLocal;
        var rc = view.ResultCode;
        XfsEvent e = eventClass switch
        {
            XfsEventClass.Execute => new XfsExecuteEvent { ServiceHandle = handle, ServiceClass = serviceClass, EventClass = eventClass, EventId = id, ReceivedUtc = received, DeviceTimestampLocal = stamp, ResultCode = rc, Payload = payload, RequestId = view.RequestId },
            XfsEventClass.Service => new XfsServiceEvent { ServiceHandle = handle, ServiceClass = serviceClass, EventClass = eventClass, EventId = id, ReceivedUtc = received, DeviceTimestampLocal = stamp, ResultCode = rc, Payload = payload },
            XfsEventClass.User => new XfsUserEvent { ServiceHandle = handle, ServiceClass = serviceClass, EventClass = eventClass, EventId = id, ReceivedUtc = received, DeviceTimestampLocal = stamp, ResultCode = rc, Payload = payload },
            _ => new XfsSystemEvent { ServiceHandle = handle, ServiceClass = serviceClass, EventClass = eventClass, EventId = id, ReceivedUtc = received, DeviceTimestampLocal = stamp, ResultCode = rc, Payload = payload },
        };
        _dispatcher.TryEnqueue(e);
    }
}
