namespace Atm360.Xfs.Core;

/// <summary>Decides which XFS Execute commands may be issued. Production monitoring ships with an empty allow-list (Phase 1 decision D7).</summary>
public interface IXfsExecutePolicy
{
    bool IsAllowed(XfsServiceClass serviceClass, uint command);
}

public sealed class DenyAllExecutePolicy : IXfsExecutePolicy
{
    public static DenyAllExecutePolicy Instance { get; } = new();

    public bool IsAllowed(XfsServiceClass serviceClass, uint command) => false;
}

public sealed class AllowListExecutePolicy(IEnumerable<(XfsServiceClass ServiceClass, uint Command)> allowed) : IXfsExecutePolicy
{
    private readonly HashSet<(XfsServiceClass, uint)> _allowed = [.. allowed];

    public bool IsAllowed(XfsServiceClass serviceClass, uint command) => _allowed.Contains((serviceClass, command));
}

public sealed class XfsOptions
{
    /// <summary>Application id passed to WFSOpen (appears in XFS traces).</summary>
    public string AppId { get; set; } = "ATM360";

    /// <summary>XFS trace level for opened services. 0 = none.</summary>
    public uint TraceLevel { get; set; }

    /// <summary>Range of XFS manager versions the application accepts at WFSStartUp.</summary>
    public XfsVersionRange ManagerVersions { get; set; } = new(new XfsVersion(2, 0), new XfsVersion(3, 50));

    /// <summary>Time limit passed to the XFS manager for calls that do not specify one.</summary>
    public TimeSpan DefaultCallTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Extra time allowed beyond the XFS time limit before the watchdog cancels the blocking call.</summary>
    public TimeSpan WatchdogGrace { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Time allowed after cancellation before the session is declared hung and faulted.</summary>
    public TimeSpan CancelGrace { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Time allowed for closing sessions at shutdown.</summary>
    public TimeSpan CloseTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Master switch for WFSAsyncExecute. Off by default; monitoring is read-only.</summary>
    public bool EnableExecute { get; set; }

    /// <summary>Second gate for execute commands: only allow-listed (class, command) pairs are permitted. Default denies everything.</summary>
    public IXfsExecutePolicy ExecutePolicy { get; set; } = DenyAllExecutePolicy.Instance;
}
