using Atm360.XfsExplorer.Core;
using Atm360.Xfs;
using Atm360.Xfs.Native;

namespace Atm360.XfsExplorer.XFS;

/// <summary>
/// Technical enforcement of the READ-ONLY rule. Wraps the real <see cref="IXfsNativeApi"/> and is the only native seam the Explorer hands to
/// the XFS manager. WFSExecute and WFSAsyncExecute never reach the inner API: they throw <see cref="ReadOnlyViolationException"/>
/// and the attempt is audited. Operations not on the allow-list are denied the same way.
/// </summary>
public sealed class ReadOnlyNativeApi(IXfsNativeApi inner, SafetyAuditLog audit) : IXfsNativeApi
{
    private readonly IXfsNativeApi _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly SafetyAuditLog _audit = audit ?? throw new ArgumentNullException(nameof(audit));

    public SafetyAuditLog Audit => _audit;

    public int StartUp(XfsVersionRange versions, out XfsVersionInfo? version)
    {
        Guard(XfsOperation.StartUp, "WFSStartUp");
        return _inner.StartUp(versions, out version);
    }

    public int CleanUp()
    {
        Guard(XfsOperation.CleanUp, "WFSCleanUp");
        return _inner.CleanUp();
    }

    public int CreateAppHandle(out nint appHandle)
    {
        Guard(XfsOperation.CreateAppHandle, "WFSCreateAppHandle");
        return _inner.CreateAppHandle(out appHandle);
    }

    public int DestroyAppHandle(nint appHandle)
    {
        Guard(XfsOperation.DestroyAppHandle, "WFSDestroyAppHandle");
        return _inner.DestroyAppHandle(appHandle);
    }

    public int Open(string logicalName, nint appHandle, string appId, uint traceLevel, uint timeoutMs, XfsVersionRange serviceVersions,
        out XfsVersionInfo? serviceVersion, out XfsVersionInfo? spiVersion, out ushort serviceHandle)
    {
        Guard(XfsOperation.Open, $"WFSOpen {logicalName} versions {serviceVersions}");
        return _inner.Open(logicalName, appHandle, appId, traceLevel, timeoutMs, serviceVersions, out serviceVersion, out spiVersion, out serviceHandle);
    }

    public int Close(ushort serviceHandle)
    {
        Guard(XfsOperation.Close, $"WFSClose h={serviceHandle}");
        return _inner.Close(serviceHandle);
    }

    public int Register(ushort serviceHandle, XfsEventClass classes, nint windowHandle)
    {
        Guard(XfsOperation.Register, $"WFSRegister h={serviceHandle} classes={classes}");
        return _inner.Register(serviceHandle, classes, windowHandle);
    }

    public int Deregister(ushort serviceHandle, XfsEventClass classes, nint windowHandle)
    {
        Guard(XfsOperation.Deregister, $"WFSDeregister h={serviceHandle}");
        return _inner.Deregister(serviceHandle, classes, windowHandle);
    }

    public int GetInfo(ushort serviceHandle, uint category, nint queryDetails, uint timeoutMs, out nint result)
    {
        Guard(XfsOperation.GetInfo, $"WFSGetInfo h={serviceHandle} cat={category}");
        return _inner.GetInfo(serviceHandle, category, queryDetails, timeoutMs, out result);
    }

    public int AsyncGetInfo(ushort serviceHandle, uint category, nint queryDetails, uint timeoutMs, nint windowHandle, out uint requestId)
    {
        Guard(XfsOperation.AsyncGetInfo, $"WFSAsyncGetInfo h={serviceHandle} cat={category}");
        return _inner.AsyncGetInfo(serviceHandle, category, queryDetails, timeoutMs, windowHandle, out requestId);
    }

    public int Execute(ushort serviceHandle, uint command, nint commandData, uint timeoutMs, out nint result)
    {
        Deny(XfsOperation.Execute, $"WFSExecute h={serviceHandle} cmd={command}");
        result = 0;
        return 0;
    }

    public int AsyncExecute(ushort serviceHandle, uint command, nint commandData, uint timeoutMs, nint windowHandle, out uint requestId)
    {
        Deny(XfsOperation.AsyncExecute, $"WFSAsyncExecute h={serviceHandle} cmd={command}");
        requestId = 0;
        return 0;
    }

    public int FreeResult(nint result)
    {
        Guard(XfsOperation.FreeResult, "WFSFreeResult");
        return _inner.FreeResult(result);
    }

    public int CancelAsyncRequest(ushort serviceHandle, uint requestId)
    {
        Guard(XfsOperation.CancelAsyncRequest, $"WFSCancelAsyncRequest h={serviceHandle}");
        return _inner.CancelAsyncRequest(serviceHandle, requestId);
    }

    public int CancelBlockingCall(uint nativeThreadId)
    {
        Guard(XfsOperation.CancelBlockingCall, "WFSCancelBlockingCall");
        return _inner.CancelBlockingCall(nativeThreadId);
    }

    public uint GetCurrentNativeThreadId() => _inner.GetCurrentNativeThreadId();

    private void Guard(XfsOperation operation, string detail)
    {
        if (!ReadOnlyPolicy.IsAllowed(operation))
        {
            Deny(operation, detail);
        }

        _audit.Record(operation, true, detail);
    }

    private void Deny(XfsOperation operation, string detail)
    {
        _audit.Record(operation, false, detail);
        throw new ReadOnlyViolationException(operation, $"ATM360 XFS Explorer is read-only: {detail} was blocked.");
    }
}
