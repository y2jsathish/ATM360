using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Atm360.Xfs.Native;

/// <summary>Hidden window (message-only by default) plus message loop on a dedicated thread.</summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class Win32MessagePump : IXfsMessagePump, IXfsPumpSelfTest, IXfsPumpDiagnostics
{
    private static readonly ConcurrentDictionary<nint, Win32MessagePump> Pumps = new();
    private static int _classCounter;

    private readonly string _className = $"Atm360XfsPump_{Environment.ProcessId}_{Interlocked.Increment(ref _classCounter)}";
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _thread;
    private Action<XfsWindowMessage>? _handler;
    private Exception? _startFailure;
    private nint _hwnd;
    private nint _instance;
    private nint _classNameMemory;
    private volatile bool _running;
    private int _disposed;

    /// <summary>Private message used by <see cref="SelfTest"/>; handled inside the window procedure and never forwarded.</summary>
    public const uint SelfTestMessage = Win32.WmUser + 0x3000;

    private readonly bool _messageOnly;
    private readonly ManualResetEventSlim _selfTestSeen = new(false);

    /// <param name="messageOnly">True (default): message-only window (HWND_MESSAGE parent). False: hidden top-level window, for XFS managers that do not post to message-only windows.</param>
    public Win32MessagePump(bool messageOnly = true) => _messageOnly = messageOnly;

    public bool IsMessageOnly => _messageOnly;

    private readonly ConcurrentDictionary<uint, long> _counts = new();

    /// <summary>How many messages of each id (WM_USER and above, the private self-test excluded) reached the window, whether or not anything handled them. Zero everywhere means the XFS manager never posted to this window.</summary>
    public IReadOnlyDictionary<uint, long> MessageCounts => _counts;

    public nint WindowHandle => _hwnd;

    /// <summary>Posts a private message to the pump window and waits until the pump thread has handled it. Proves the window and loop work, not that the XFS manager posts to it.</summary>
    public bool SelfTest(TimeSpan timeout)
    {
        if (_hwnd == 0 || !_running)
        {
            return false;
        }

        _selfTestSeen.Reset();
        return Win32.PostMessage(_hwnd, SelfTestMessage, 0, 0) && _selfTestSeen.Wait(timeout);
    }

    public bool IsRunning => _running;

    public event Action<Exception>? Faulted;

    public void Start(Action<XfsWindowMessage> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_thread is not null)
        {
            throw new InvalidOperationException("The message pump is already started.");
        }

        _handler = handler;
        _thread = new Thread(Run) { IsBackground = true, Name = "ATM360 XFS message pump" };
        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("The XFS message pump window was not created within 10 seconds.");
        }

        if (_startFailure is not null)
        {
            throw new InvalidOperationException("Creating the XFS message pump window failed.", _startFailure);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_hwnd != 0)
        {
            Win32.PostMessage(_hwnd, Win32.WmClose, 0, 0);
        }

        if (_thread is not null && !_thread.Join(TimeSpan.FromSeconds(5)))
        {
            Faulted?.Invoke(new TimeoutException("XFS message pump thread did not stop within 5 seconds."));
        }

        _ready.Dispose();
        _selfTestSeen.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint WindowProcedure(nint hwnd, uint message, nint wParam, nint lParam)
    {
        if (message >= Win32.WmUser && Pumps.TryGetValue(hwnd, out var pump))
        {
            if (message == SelfTestMessage)
            {
                pump._selfTestSeen.Set();
                return 0;
            }

            _ = pump._counts.AddOrUpdate(message, 1, static (_, n) => n + 1);
            pump.Deliver(new XfsWindowMessage(message, wParam, lParam));
            return 0;
        }

        if (message == Win32.WmDestroy)
        {
            Win32.PostQuitMessage(0);
            return 0;
        }

        return Win32.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void Deliver(XfsWindowMessage message)
    {
        try
        {
            _handler!(message);
        }
        catch (Exception ex)
        {
            // never let an exception cross the native boundary
            try
            {
                Faulted?.Invoke(ex);
            }
            catch (Exception)
            {
                // nothing more can be done on the pump thread
            }
        }
    }

    private void Run()
    {
        try
        {
            _instance = Win32.GetModuleHandle(null);
            _classNameMemory = Marshal.StringToHGlobalUni(_className);
            var windowClass = new Win32.WndClassEx
            {
                Size = (uint)sizeof(Win32.WndClassEx),
                WndProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint>)&WindowProcedure,
                Instance = _instance,
                ClassName = (char*)_classNameMemory,
            };
            if (Win32.RegisterClassEx(&windowClass) == 0)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            _hwnd = Win32.CreateWindowEx(0, _className, "ATM360 XFS", 0, 0, 0, 0, 0, _messageOnly ? Win32.HwndMessage : 0, 0, _instance, 0);
            if (_hwnd == 0)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            Pumps[_hwnd] = this;
            _running = true;
        }
        catch (Exception ex)
        {
            _startFailure = ex;
            _ready.Set();
            return;
        }

        _ready.Set();
        try
        {
            Win32.Msg msg;
            while (Win32.GetMessage(&msg, 0, 0, 0) > 0)
            {
                Win32.TranslateMessage(&msg);
                Win32.DispatchMessage(&msg);
            }
        }
        catch (Exception ex)
        {
            Faulted?.Invoke(ex);
        }
        finally
        {
            _running = false;
            Pumps.TryRemove(_hwnd, out _);
            Win32.UnregisterClass(_className, _instance);
            Marshal.FreeHGlobal(_classNameMemory);
        }
    }
}
