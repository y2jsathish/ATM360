using Atm360.Xfs.Events;
using Atm360.Xfs.Native;

namespace Atm360.Xfs.Core;

/// <summary>What a session needs from the manager that owns it.</summary>
internal interface IXfsSessionHost
{
    IXfsNativeApi Api { get; }

    nint WindowHandle { get; }

    nint AppHandle { get; }

    XfsOptions Options { get; }

    TimeProvider Time { get; }

    XfsMetrics Metrics { get; }

    PendingRequestTracker Tracker { get; }

    void PublishDiagnostic(XfsDiagnosticKind kind, ushort serviceHandle, XfsServiceClass serviceClass, string detail);

    void OnSessionClosed(XfsSession session);
}
