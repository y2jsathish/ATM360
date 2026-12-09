namespace Atm360.Xfs.Native;

/// <summary>A window message delivered to the pump window.</summary>
public readonly record struct XfsWindowMessage(uint Message, nint WParam, nint LParam);

/// <summary>
/// Owns the window that receives WFS_* messages and the thread that dispatches them. XFS offers no other
/// delivery mechanism, so every event and every asynchronous completion goes through here. The handler runs on
/// the pump thread and must only decode, copy and enqueue (Phase 1 section 7.5, rule 1).
/// </summary>
public interface IXfsMessagePump : IDisposable
{
    /// <summary>HWND to pass to WFSRegister / WFSAsyncGetInfo. Valid after <see cref="Start"/>.</summary>
    nint WindowHandle { get; }

    bool IsRunning { get; }

    /// <summary>Raised on the pump thread when the handler throws, so the framework can surface a diagnostic.</summary>
    event Action<Exception>? Faulted;

    /// <summary>Creates the window and starts the loop; returns when the window exists. Throws if that fails.</summary>
    void Start(Action<XfsWindowMessage> handler);
}
