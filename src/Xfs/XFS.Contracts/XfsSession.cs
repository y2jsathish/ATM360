using Atm360.Xfs.Events;

namespace Atm360.Xfs;

/// <summary>Options for opening a logical service.</summary>
public sealed record XfsOpenOptions
{
    /// <summary>XFS logical service name as configured in the XFS registry, e.g. "CDM30".</summary>
    public required string LogicalName { get; init; }

    /// <summary>Class of the logical service; decides how events are decoded.</summary>
    public required XfsServiceClass ServiceClass { get; init; }

    public XfsVersionRange ServiceVersions { get; init; } = new(new XfsVersion(2, 0), new XfsVersion(3, 50));

    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public uint TraceLevel { get; init; }
}

/// <summary>
/// One open logical service (hService). All native calls on a session are serialised and run on the
/// session's own call thread (Phase 1 section 7.5, rules 2 and 5). Members are safe to call from any thread.
/// </summary>
public interface IXfsSession : IAsyncDisposable
{
    ushort ServiceHandle { get; }

    string LogicalName { get; }

    XfsServiceClass ServiceClass { get; }

    XfsSessionState State { get; }

    XfsVersionInfo ServiceVersion { get; }

    XfsVersionInfo SpiVersion { get; }

    XfsEventClass RegisteredClasses { get; }

    ValueTask RegisterAsync(XfsEventClass classes, CancellationToken cancellationToken = default);

    ValueTask DeregisterAsync(XfsEventClass classes, CancellationToken cancellationToken = default);

    /// <summary>WFSGetInfo (blocking native call executed on the session thread with a watchdog).</summary>
    Task<T> GetInfoAsync<T>(uint category, XfsInput? query, XfsResultDecoder<T> decoder, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>WFSAsyncGetInfo (completion arrives as a window message and is decoded on the message pump thread).</summary>
    Task<T> AsyncGetInfoAsync<T>(uint category, XfsInput? query, XfsResultDecoder<T> decoder, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// WFSAsyncExecute. Disabled by policy in production monitoring: requires <c>XfsOptions.EnableExecute</c>
    /// and an allow-listed (class, command) pair; otherwise throws <see cref="XfsCommandNotAllowedException"/>.
    /// </summary>
    Task<T> AsyncExecuteAsync<T>(uint command, XfsInput? data, XfsResultDecoder<T> decoder, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>Deregisters all event classes and closes the service (WFSDeregister, WFSClose).</summary>
    ValueTask CloseAsync(CancellationToken cancellationToken = default);
}

public sealed record XfsManagerStatistics(
    bool Started,
    XfsVersionInfo? ManagerVersion,
    int OpenSessions,
    long CallsStarted,
    long CallsFailed,
    long WatchdogTrips,
    XfsEventStatistics Events,
    int RegisteredSessions = 0);

/// <summary>Process-level entry point: WFSStartUp / WFSCleanUp, session factory, event source.</summary>
public interface IXfsManager : IAsyncDisposable
{
    bool IsStarted { get; }

    XfsVersionInfo? ManagerVersion { get; }

    IXfsEventSource Events { get; }

    ValueTask StartAsync(CancellationToken cancellationToken = default);

    ValueTask<IXfsSession> OpenSessionAsync(XfsOpenOptions options, CancellationToken cancellationToken = default);

    XfsManagerStatistics GetStatistics();
}
