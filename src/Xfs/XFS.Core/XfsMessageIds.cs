namespace Atm360.Xfs.Core;

/// <summary>Window message numbers used by the XFS manager (offsets from WM_USER).</summary>
internal static class XfsMessageIds
{
    public const uint WmUser = 0x0400;
    public const uint OpenComplete = WmUser + 0;
    public const uint CloseComplete = WmUser + 1;
    public const uint LockComplete = WmUser + 2;
    public const uint UnlockComplete = WmUser + 3;
    public const uint RegisterComplete = WmUser + 4;
    public const uint DeregisterComplete = WmUser + 5;
    public const uint GetInfoComplete = WmUser + 6;
    public const uint ExecuteComplete = WmUser + 7;
    public const uint ExecuteEvent = WmUser + 8;
    public const uint ServiceEvent = WmUser + 9;
    public const uint UserEvent = WmUser + 10;
    public const uint SystemEvent = WmUser + 11;

    public static bool IsCompletion(uint message) => message is >= OpenComplete and <= ExecuteComplete;
}
