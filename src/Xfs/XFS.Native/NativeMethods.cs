using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Atm360.Xfs.Native;

/// <summary>
/// Raw P/Invoke surface of the CEN/XFS manager (msxfs.dll). Everything is blittable: no runtime marshalling,
/// no hidden allocations; strings are converted to ANSI by <see cref="XfsNativeApi"/>.
/// All functions use the WINAPI (stdcall) convention and return an HRESULT-style int where 0 or a positive value is success.
/// </summary>
internal static unsafe partial class NativeMethods
{
    internal const string Library = "msxfs.dll";

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSStartUp(uint dwVersionsRequired, WfsVersion* lpWFSVersion);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSCleanUp();

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSCreateAppHandle(nint* lphApp);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSDestroyAppHandle(nint hApp);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSOpen(
        byte* lpszLogicalName, nint hApp, byte* lpszAppId, uint dwTraceLevel, uint dwTimeOut,
        uint dwSrvcVersionsRequired, WfsVersion* lpSrvcVersion, WfsVersion* lpSpiVersion, ushort* lphService);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSClose(ushort hService);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSRegister(ushort hService, uint dwEventClass, nint hWndReg);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSDeregister(ushort hService, uint dwEventClass, nint hWndReg);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSGetInfo(ushort hService, uint dwCategory, nint lpQueryDetails, uint dwTimeOut, nint* lppResult);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSAsyncGetInfo(ushort hService, uint dwCategory, nint lpQueryDetails, uint dwTimeOut, nint hWnd, uint* lpRequestId);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSExecute(ushort hService, uint dwCommand, nint lpCmdData, uint dwTimeOut, nint* lppResult);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSAsyncExecute(ushort hService, uint dwCommand, nint lpCmdData, uint dwTimeOut, nint hWnd, uint* lpRequestId);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSFreeResult(nint lpResult);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSCancelAsyncRequest(ushort hService, uint requestId);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int WFSCancelBlockingCall(uint dwThreadId);
}
