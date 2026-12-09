using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Atm360.Xfs.Native;

/// <summary>Production implementation of <see cref="IXfsNativeApi"/> over msxfs.dll.</summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class XfsNativeApi : IXfsNativeApi
{
    public XfsNativeApi(XfsNativeOptions? options = null)
    {
        XfsLibraryResolver.Configure(options?.LibraryPath);
    }

    public int StartUp(XfsVersionRange versions, out XfsVersionInfo? version)
    {
        WfsVersion native = default;
        var rc = NativeMethods.WFSStartUp(versions.ToDword(), &native);
        version = rc >= 0 ? native.ToInfo() : null;
        return rc;
    }

    public int CleanUp() => NativeMethods.WFSCleanUp();

    public int CreateAppHandle(out nint appHandle)
    {
        nint h = 0;
        var rc = NativeMethods.WFSCreateAppHandle(&h);
        appHandle = h;
        return rc;
    }

    public int DestroyAppHandle(nint appHandle) => NativeMethods.WFSDestroyAppHandle(appHandle);

    public int Open(string logicalName, nint appHandle, string appId, uint traceLevel, uint timeoutMs, XfsVersionRange serviceVersions,
        out XfsVersionInfo? serviceVersion, out XfsVersionInfo? spiVersion, out ushort serviceHandle)
    {
        var name = ToAnsiZ(logicalName);
        var app = ToAnsiZ(appId);
        WfsVersion srvc = default;
        WfsVersion spi = default;
        ushort handle = 0;
        int rc;
        fixed (byte* pName = name)
        fixed (byte* pApp = app)
        {
            rc = NativeMethods.WFSOpen(pName, appHandle, pApp, traceLevel, timeoutMs, serviceVersions.ToDword(), &srvc, &spi, &handle);
        }

        serviceHandle = handle;
        serviceVersion = rc >= 0 ? srvc.ToInfo() : null;
        spiVersion = rc >= 0 ? spi.ToInfo() : null;
        return rc;
    }

    public int Close(ushort serviceHandle) => NativeMethods.WFSClose(serviceHandle);

    public int Register(ushort serviceHandle, XfsEventClass classes, nint windowHandle) =>
        NativeMethods.WFSRegister(serviceHandle, (uint)classes, windowHandle);

    public int Deregister(ushort serviceHandle, XfsEventClass classes, nint windowHandle) =>
        NativeMethods.WFSDeregister(serviceHandle, (uint)classes, windowHandle);

    public int GetInfo(ushort serviceHandle, uint category, nint queryDetails, uint timeoutMs, out nint result)
    {
        nint r = 0;
        var rc = NativeMethods.WFSGetInfo(serviceHandle, category, queryDetails, timeoutMs, &r);
        result = r;
        return rc;
    }

    public int AsyncGetInfo(ushort serviceHandle, uint category, nint queryDetails, uint timeoutMs, nint windowHandle, out uint requestId)
    {
        uint id = 0;
        var rc = NativeMethods.WFSAsyncGetInfo(serviceHandle, category, queryDetails, timeoutMs, windowHandle, &id);
        requestId = id;
        return rc;
    }

    public int Execute(ushort serviceHandle, uint command, nint commandData, uint timeoutMs, out nint result)
    {
        nint r = 0;
        var rc = NativeMethods.WFSExecute(serviceHandle, command, commandData, timeoutMs, &r);
        result = r;
        return rc;
    }

    public int AsyncExecute(ushort serviceHandle, uint command, nint commandData, uint timeoutMs, nint windowHandle, out uint requestId)
    {
        uint id = 0;
        var rc = NativeMethods.WFSAsyncExecute(serviceHandle, command, commandData, timeoutMs, windowHandle, &id);
        requestId = id;
        return rc;
    }

    public int FreeResult(nint result) => NativeMethods.WFSFreeResult(result);

    public int CancelAsyncRequest(ushort serviceHandle, uint requestId) => NativeMethods.WFSCancelAsyncRequest(serviceHandle, requestId);

    public int CancelBlockingCall(uint nativeThreadId) => NativeMethods.WFSCancelBlockingCall(nativeThreadId);

    public uint GetCurrentNativeThreadId() => Win32.GetCurrentThreadId();

    private static byte[] ToAnsiZ(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        foreach (var c in value)
        {
            if (c > 0x7F)
            {
                throw new ArgumentException($"XFS names must be ASCII: '{value}'.", nameof(value));
            }
        }

        var bytes = new byte[Encoding.ASCII.GetByteCount(value) + 1];
        Encoding.ASCII.GetBytes(value, 0, value.Length, bytes, 0);
        return bytes;
    }
}
