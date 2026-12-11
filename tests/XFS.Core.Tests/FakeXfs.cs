using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Atm360.Xfs;
using Atm360.Xfs.Native;

namespace XfsTests;

/// <summary>A scriptable stand-in for the XFS manager (msxfs.dll). Allocates real unmanaged WFSRESULT memory and tracks every free.</summary>
internal sealed class FakeXfsNativeApi : IXfsNativeApi
{
    private readonly object _gate = new();
    private readonly Dictionary<nint, nint> _allocations = []; // result -> buffer (0 if none)
    private int _active;
    private ushort _nextHandle = 100;
    private uint _nextRequestId = 1000;

    public List<string> Calls { get; } = [];

    public int StartUpResult { get; set; }

    public XfsVersionInfo ManagerVersion { get; set; } = new(new XfsVersion(3, 30), new XfsVersion(2, 0), new XfsVersion(3, 50), "Fake XFS manager", "OK");

    public int OpenResult { get; set; }

    public int DoubleFrees { get; private set; }

    public int MaxConcurrentCalls { get; private set; }

    public HashSet<int> CallThreads { get; } = [];

    public ManualResetEventSlim CancelRequested { get; } = new(false);

    /// <summary>Behaviour of WFSGetInfo. Default: success with the supplied buffer.</summary>
    public Func<ushort, uint, (int Rc, nint Result)>? GetInfoBehavior { get; set; }

    public Func<ushort, uint, uint, int>? AsyncGetInfoBehavior { get; set; }

    public int RegisterResult { get; set; }

    public int CloseResult { get; set; }

    public int OutstandingResults
    {
        get
        {
            lock (_gate)
            {
                return _allocations.Count;
            }
        }
    }

    public int CallCount(string name)
    {
        lock (_gate)
        {
            return Calls.Count(c => c == name);
        }
    }

    /// <summary>Builds a native WFSRESULT (and payload buffer) exactly as the XFS manager would hand it over.</summary>
    public nint AllocateResult(uint requestId, ushort service, int resultCode, uint commandOrEventId, byte[]? payload = null)
    {
        nint buffer = 0;
        if (payload is { Length: > 0 })
        {
            buffer = Marshal.AllocHGlobal(payload.Length);
            Marshal.Copy(payload, 0, buffer, payload.Length);
        }

        var native = new WfsResult
        {
            RequestId = requestId,
            Service = service,
            Timestamp = new WfsSystemTime { Year = 2026, Month = 12, Day = 9, Hour = 13, Minute = 30, Second = 5, Milliseconds = 250 },
            Result = resultCode,
            CommandOrEventId = commandOrEventId,
            Buffer = buffer,
        };
        var result = Marshal.AllocHGlobal(Marshal.SizeOf<WfsResult>());
        Marshal.StructureToPtr(native, result, false);
        lock (_gate)
        {
            _allocations[result] = buffer;
        }

        return result;
    }

    /// <summary>Ranges WFSStartUp was offered, in order.</summary>
    public List<XfsVersionRange> StartUpRanges { get; } = [];

    /// <summary>When set, a range without swapped words is answered with this code instead of <see cref="StartUpResult"/>.</summary>
    public int? StartUpResultForUnswapped { get; set; }

    public int StartUp(XfsVersionRange versions, out XfsVersionInfo? version)
    {
        Record("StartUp");
        StartUpRanges.Add(versions);
        var result = StartUpResultForUnswapped is { } r && !versions.WordsSwapped ? r : StartUpResult;
        version = result >= 0 || result == (int)XfsResultCode.AlreadyStarted ? ManagerVersion : null;
        return result;
    }

    public int CleanUp()
    {
        Record("CleanUp");
        return 0;
    }

    public int CreateAppHandle(out nint appHandle)
    {
        Record("CreateAppHandle");
        appHandle = 0x5000;
        return 0;
    }

    public int DestroyAppHandle(nint appHandle)
    {
        Record("DestroyAppHandle");
        return 0;
    }

    public int Open(string logicalName, nint appHandle, string appId, uint traceLevel, uint timeoutMs, XfsVersionRange serviceVersions,
        out XfsVersionInfo? serviceVersion, out XfsVersionInfo? spiVersion, out ushort serviceHandle)
    {
        Record("Open:" + logicalName);
        TrackThread();
        serviceVersion = spiVersion = null;
        serviceHandle = 0;
        if (OpenResult < 0)
        {
            return OpenResult;
        }

        lock (_gate)
        {
            serviceHandle = _nextHandle++;
        }

        serviceVersion = new XfsVersionInfo(new XfsVersion(3, 30), new XfsVersion(3, 0), new XfsVersion(3, 30), "Fake service", "OK");
        spiVersion = new XfsVersionInfo(new XfsVersion(3, 30), new XfsVersion(3, 0), new XfsVersion(3, 30), "Fake SPI", "OK");
        return 0;
    }

    public int Close(ushort serviceHandle)
    {
        Record("Close");
        return CloseResult;
    }

    public int Register(ushort serviceHandle, XfsEventClass classes, nint windowHandle)
    {
        Record("Register");
        return RegisterResult;
    }

    public int Deregister(ushort serviceHandle, XfsEventClass classes, nint windowHandle)
    {
        Record("Deregister");
        return 0;
    }

    public int GetInfo(ushort serviceHandle, uint category, nint queryDetails, uint timeoutMs, out nint result)
    {
        Record("GetInfo");
        TrackThread();
        var concurrent = Interlocked.Increment(ref _active);
        lock (_gate)
        {
            MaxConcurrentCalls = Math.Max(MaxConcurrentCalls, concurrent);
        }

        try
        {
            var (rc, r) = GetInfoBehavior?.Invoke(serviceHandle, category) ?? (0, AllocateResult(0, serviceHandle, 0, 0));
            result = r;
            return rc;
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public int AsyncGetInfo(ushort serviceHandle, uint category, nint queryDetails, uint timeoutMs, nint windowHandle, out uint requestId)
    {
        Record("AsyncGetInfo");
        uint id;
        lock (_gate)
        {
            id = _nextRequestId++;
        }

        requestId = id;
        return AsyncGetInfoBehavior?.Invoke(serviceHandle, category, id) ?? 0;
    }

    public int Execute(ushort serviceHandle, uint command, nint commandData, uint timeoutMs, out nint result)
    {
        Record("Execute");
        result = 0;
        return -1;
    }

    public int AsyncExecute(ushort serviceHandle, uint command, nint commandData, uint timeoutMs, nint windowHandle, out uint requestId)
    {
        Record("AsyncExecute");
        lock (_gate)
        {
            requestId = _nextRequestId++;
        }

        return 0;
    }

    public int FreeResult(nint result)
    {
        lock (_gate)
        {
            if (!_allocations.Remove(result, out var buffer))
            {
                DoubleFrees++;
                return -1;
            }

            if (buffer != 0)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        Marshal.FreeHGlobal(result);
        return 0;
    }

    public int CancelAsyncRequest(ushort serviceHandle, uint requestId)
    {
        Record("CancelAsyncRequest");
        return 0;
    }

    public int CancelBlockingCall(uint nativeThreadId)
    {
        Record("CancelBlockingCall");
        CancelRequested.Set();
        return 0;
    }

    public uint GetCurrentNativeThreadId() => (uint)Environment.CurrentManagedThreadId;

    public void Record(string call)
    {
        lock (_gate)
        {
            Calls.Add(call);
        }
    }

    private void TrackThread()
    {
        lock (_gate)
        {
            CallThreads.Add(Environment.CurrentManagedThreadId);
        }
    }
}

/// <summary>Stand-in for the Win32 message pump: delivers posted messages on one dedicated thread, like the real one.</summary>
internal sealed class FakeMessagePump : IXfsMessagePump
{
    private readonly BlockingCollection<XfsWindowMessage> _queue = [];
    private readonly FakeXfsNativeApi? _api;
    private Thread? _thread;
    private Action<XfsWindowMessage>? _handler;
    private int _pending;

    public FakeMessagePump(FakeXfsNativeApi? api = null)
    {
        _api = api;
    }

    public nint WindowHandle => 0x7777;

    public bool IsRunning { get; private set; }

    public bool Disposed { get; private set; }

    public int PumpThreadId { get; private set; }

    public event Action<Exception>? Faulted;

    public void Start(Action<XfsWindowMessage> handler)
    {
        _handler = handler;
        IsRunning = true;
        _thread = new Thread(() =>
        {
            PumpThreadId = Environment.CurrentManagedThreadId;
            foreach (var m in _queue.GetConsumingEnumerable())
            {
                try
                {
                    _handler!(m);
                }
                catch (Exception ex)
                {
                    Faulted?.Invoke(ex);
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }) { IsBackground = true };
        _thread.Start();
    }

    public void Post(uint message, nint lParam, nint wParam = 0)
    {
        Interlocked.Increment(ref _pending);
        _queue.Add(new XfsWindowMessage(message, wParam, lParam));
    }

    public void WaitUntilIdle()
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref _pending) > 0 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(5);
        }
    }

    public void Dispose()
    {
        Disposed = true;
        _api?.Record("PumpDispose");
        _queue.CompleteAdding();
        _thread?.Join(TimeSpan.FromSeconds(2));
        IsRunning = false;
    }
}
