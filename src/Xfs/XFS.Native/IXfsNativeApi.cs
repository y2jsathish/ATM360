namespace Atm360.Xfs.Native;

/// <summary>
/// Managed seam over the XFS manager API. Every method returns the raw XFS result code (negative = error);
/// translation into exceptions happens in XFS.Core. The seam exists so that the framework can be
/// tested without hardware or a vendor XFS manager.
/// </summary>
public interface IXfsNativeApi
{
    int StartUp(XfsVersionRange versions, out XfsVersionInfo? version);

    int CleanUp();

    int CreateAppHandle(out nint appHandle);

    int DestroyAppHandle(nint appHandle);

    int Open(string logicalName, nint appHandle, string appId, uint traceLevel, uint timeoutMs, XfsVersionRange serviceVersions,
        out XfsVersionInfo? serviceVersion, out XfsVersionInfo? spiVersion, out ushort serviceHandle);

    int Close(ushort serviceHandle);

    int Register(ushort serviceHandle, XfsEventClass classes, nint windowHandle);

    int Deregister(ushort serviceHandle, XfsEventClass classes, nint windowHandle);

    int GetInfo(ushort serviceHandle, uint category, nint queryDetails, uint timeoutMs, out nint result);

    int AsyncGetInfo(ushort serviceHandle, uint category, nint queryDetails, uint timeoutMs, nint windowHandle, out uint requestId);

    int Execute(ushort serviceHandle, uint command, nint commandData, uint timeoutMs, out nint result);

    int AsyncExecute(ushort serviceHandle, uint command, nint commandData, uint timeoutMs, nint windowHandle, out uint requestId);

    int FreeResult(nint result);

    int CancelAsyncRequest(ushort serviceHandle, uint requestId);

    /// <summary>WFSCancelBlockingCall for a thread blocked inside an XFS call.</summary>
    int CancelBlockingCall(uint nativeThreadId);

    /// <summary>Operating-system thread id of the calling thread (the id WFSCancelBlockingCall needs).</summary>
    uint GetCurrentNativeThreadId();
}
