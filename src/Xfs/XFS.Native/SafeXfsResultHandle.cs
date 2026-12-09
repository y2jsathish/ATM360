using Microsoft.Win32.SafeHandles;

namespace Atm360.Xfs.Native;

/// <summary>
/// Owns a WFSRESULT returned by a synchronous call and releases it exactly once with WFSFreeResult, even when
/// the owner forgets to dispose (finalizer) or disposes twice. This is the only way result memory is held.
/// </summary>
public sealed class SafeXfsResultHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly IXfsNativeApi _api;

    public SafeXfsResultHandle(IXfsNativeApi api, nint result)
        : base(ownsHandle: true)
    {
        ArgumentNullException.ThrowIfNull(api);
        _api = api;
        SetHandle(result);
    }

    protected override bool ReleaseHandle() => _api.FreeResult(handle) >= 0;
}
