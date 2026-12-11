using System.Runtime.InteropServices;
using Atm360.Xfs;
using Atm360.Xfs.Native;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.TestSupport;

/// <summary>Scriptable stand-in for msxfs.dll: real unmanaged WFSRESULT memory, call log, per-category payloads.</summary>
public sealed class FakeXfsNative : IXfsNativeApi
{
    private readonly Lock _gate = new();
    private readonly Dictionary<nint, nint> _allocations = [];
    private ushort _nextHandle = 100;

    public List<string> Calls { get; } = [];

    public int StartUpResult { get; set; }

    public int OpenResult { get; set; }

    /// <summary>Simulates a manager that reads the version range with the words exchanged: the default encoding gets -47.</summary>
    public bool RejectDefaultVersionEncoding { get; set; }

    /// <summary>Open results per logical name (overrides OpenResult).</summary>
    public Dictionary<string, int> OpenResultByName { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Payload per WFSGetInfo category. Missing category = success with an empty buffer.</summary>
    public Dictionary<uint, byte[]> Payloads { get; } = [];

    public Dictionary<uint, int> GetInfoErrors { get; } = [];

    public int ExecuteCalls { get; private set; }

    public int Outstanding
    {
        get
        {
            lock (_gate)
            {
                return _allocations.Count;
            }
        }
    }

    public int Count(string prefix)
    {
        lock (_gate)
        {
            return Calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    public int StartUp(XfsVersionRange versions, out XfsVersionInfo? version)
    {
        Record("StartUp");
        version = StartUpResult >= 0 ? new XfsVersionInfo(new XfsVersion(3, 30), new XfsVersion(2, 0), new XfsVersion(3, 50), "Fake XFS manager", "OK") : null;
        return StartUpResult;
    }

    public int CleanUp() { Record("CleanUp"); return 0; }

    public int CreateAppHandle(out nint appHandle) { Record("CreateAppHandle"); appHandle = 0x5000; return 0; }

    public int DestroyAppHandle(nint appHandle) { Record("DestroyAppHandle"); return 0; }

    public int Open(string logicalName, nint appHandle, string appId, uint traceLevel, uint timeoutMs, XfsVersionRange serviceVersions,
        out XfsVersionInfo? serviceVersion, out XfsVersionInfo? spiVersion, out ushort serviceHandle)
    {
        Record("Open:" + logicalName);
        serviceVersion = spiVersion = null;
        serviceHandle = 0;
        var rc = OpenResultByName.TryGetValue(logicalName, out var r) ? r : OpenResult;
        if (rc == 0 && RejectDefaultVersionEncoding && !serviceVersions.WordsSwapped)
        {
            rc = -47;
        }

        if (rc < 0)
        {
            return rc;
        }

        lock (_gate)
        {
            serviceHandle = _nextHandle++;
        }

        serviceVersion = new XfsVersionInfo(new XfsVersion(3, 30), new XfsVersion(3, 0), new XfsVersion(3, 30), "Fake service", "OK");
        spiVersion = new XfsVersionInfo(new XfsVersion(3, 20), new XfsVersion(3, 0), new XfsVersion(3, 30), "Fake SPI", "OK");
        return 0;
    }

    public int Close(ushort serviceHandle) { Record("Close"); return 0; }

    public int Register(ushort serviceHandle, XfsEventClass classes, nint windowHandle) { Record("Register"); return 0; }

    public int Deregister(ushort serviceHandle, XfsEventClass classes, nint windowHandle) { Record("Deregister"); return 0; }

    public int GetInfo(ushort serviceHandle, uint category, nint queryDetails, uint timeoutMs, out nint result)
    {
        Record("GetInfo:" + category);
        result = 0;
        if (GetInfoErrors.TryGetValue(category, out var err))
        {
            return err;
        }

        result = AllocateResult(serviceHandle, 0, Payloads.TryGetValue(category, out var p) ? p : null);
        return 0;
    }

    public int AsyncGetInfo(ushort serviceHandle, uint category, nint queryDetails, uint timeoutMs, nint windowHandle, out uint requestId)
    {
        Record("AsyncGetInfo");
        requestId = 1;
        return 0;
    }

    public int Execute(ushort serviceHandle, uint command, nint commandData, uint timeoutMs, out nint result)
    {
        ExecuteCalls++;
        Record("Execute");
        result = 0;
        return 0;
    }

    public int AsyncExecute(ushort serviceHandle, uint command, nint commandData, uint timeoutMs, nint windowHandle, out uint requestId)
    {
        ExecuteCalls++;
        Record("AsyncExecute");
        requestId = 0;
        return 0;
    }

    public int FreeResult(nint result)
    {
        lock (_gate)
        {
            if (_allocations.Remove(result, out var buffer))
            {
                if (buffer != 0)
                {
                    Marshal.FreeHGlobal(buffer);
                }

                Marshal.FreeHGlobal(result);
            }
        }

        return 0;
    }

    public int CancelAsyncRequest(ushort serviceHandle, uint requestId) { Record("CancelAsyncRequest"); return 0; }

    public int CancelBlockingCall(uint nativeThreadId) { Record("CancelBlockingCall"); return 0; }

    public uint GetCurrentNativeThreadId() => (uint)Environment.CurrentManagedThreadId;

    private nint AllocateResult(ushort service, int code, byte[]? payload)
    {
        nint buffer = 0;
        if (payload is { Length: > 0 })
        {
            buffer = Marshal.AllocHGlobal(payload.Length);
            Marshal.Copy(payload, 0, buffer, payload.Length);
        }

        // WFSRESULT, packed: RequestId u32 @0, hService u16 @4, SYSTEMTIME @6, hResult i32 @22, cmd/event @26, lpBuffer @30
        var size = 30 + nint.Size;
        var result = Marshal.AllocHGlobal(size);
        for (var i = 0; i < size; i++)
        {
            Marshal.WriteByte(result, i, 0);
        }

        Marshal.WriteInt32(result, 0, 7);
        Marshal.WriteInt16(result, 4, (short)service);
        Marshal.WriteInt16(result, 6, 2026);
        Marshal.WriteInt16(result, 8, 12);
        Marshal.WriteInt16(result, 12, 10);
        Marshal.WriteInt16(result, 14, 14);
        Marshal.WriteInt16(result, 16, 30);
        Marshal.WriteInt16(result, 18, 5);
        Marshal.WriteInt32(result, 22, code);
        Marshal.WriteIntPtr(result, 30, buffer);
        lock (_gate)
        {
            _allocations[result] = buffer;
        }

        return result;
    }

    private void Record(string call)
    {
        lock (_gate)
        {
            Calls.Add(call);
        }
    }
}

public sealed class FakePump : IXfsMessagePump
{
    public nint WindowHandle => 0x7777;

    public bool IsRunning { get; private set; }

    public event Action<Exception>? Faulted
    {
        add { }
        remove { }
    }

    public void Start(Action<XfsWindowMessage> handler) => IsRunning = true;

    public void Dispose() => IsRunning = false;
}

/// <summary>The first <see cref="Length"/> bytes are readable (the size of the smallest test payload). Stands in for VirtualQuery in tests.</summary>
public sealed class AllReadableProbe : IMemoryProbe
{
    public const int Length = 64;

    public int ReadableBytes(nint address, int max) => address == 0 ? 0 : Math.Min(max, Length);
}

/// <summary>Payload builders for status structures (the first fields are u16, then zero padding so any pointer field reads null).</summary>
public static class Payloads
{
    public static byte[] Words(params ushort[] words)
    {
        var bytes = new byte[Math.Max(64, (words.Length * 2) + 32)];
        for (var i = 0; i < words.Length; i++)
        {
            BitConverter.GetBytes(words[i]).CopyTo(bytes, i * 2);
        }

        return bytes;
    }
}
