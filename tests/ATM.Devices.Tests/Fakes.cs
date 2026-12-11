using Atm360.Xfs;
using Atm360.Xfs.Events;

namespace DeviceTests;

internal sealed class FakeSession(ushort handle, string logicalName, XfsServiceClass serviceClass, Wire wire, string serviceDescription = "Generic XFS service") : IXfsSession
{
    public Dictionary<uint, Func<nint>> Responses { get; } = [];

    public Dictionary<uint, Exception> Failures { get; } = [];

    public List<uint> Requested { get; } = [];

    public int CloseCount { get; private set; }

    public XfsEventClass Registered { get; private set; }

    public TimeSpan? LastTimeout { get; private set; }

    public ushort ServiceHandle => handle;

    public string LogicalName => logicalName;

    public XfsServiceClass ServiceClass => serviceClass;

    public XfsSessionState State => CloseCount > 0 ? XfsSessionState.Closed : XfsSessionState.Open;

    public XfsVersionInfo ServiceVersion { get; } = new(new XfsVersion(3, 30), new XfsVersion(2, 0), new XfsVersion(3, 50), serviceDescription, "OK");

    public XfsVersionInfo SpiVersion => ServiceVersion;

    public XfsEventClass RegisteredClasses => Registered;

    public ValueTask RegisterAsync(XfsEventClass classes, CancellationToken cancellationToken = default)
    {
        Registered |= classes;
        return ValueTask.CompletedTask;
    }

    public ValueTask DeregisterAsync(XfsEventClass classes, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public Task<T> GetInfoAsync<T>(uint category, XfsInput? query, XfsResultDecoder<T> decoder, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        Requested.Add(category);
        LastTimeout = timeout;
        if (Failures.TryGetValue(category, out var failure))
        {
            return Task.FromException<T>(failure);
        }

        if (!Responses.TryGetValue(category, out var respond))
        {
            return Task.FromException<T>(new XfsProtocolException($"No fake response for category {category}.", (int)XfsResultCode.UnsupportedCategory, "WFSGetInfo", handle));
        }

        try
        {
            var view = new XfsResultView(wire.Result(respond()));
            return Task.FromResult(decoder(view));
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    public Task<T> AsyncGetInfoAsync<T>(uint category, XfsInput? query, XfsResultDecoder<T> decoder, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<T> AsyncExecuteAsync<T>(uint command, XfsInput? data, XfsResultDecoder<T> decoder, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        CloseCount++;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => CloseAsync();
}

internal sealed class FakeManager(Wire wire, XfsEventDispatcher events) : IXfsManager
{
    public Dictionary<string, string> Descriptions { get; } = [];

    public HashSet<string> FailOpen { get; } = [];

    public List<FakeSession> Opened { get; } = [];

    /// <summary>Behaves like the DN manager: WFSOpen with the default (unswapped) version words answers -47.</summary>
    public bool RejectUnswappedWords { get; set; }

    public List<XfsVersionRange> Attempts { get; } = [];

    private ushort _next = 10;

    public bool IsStarted { get; private set; }

    public XfsVersionInfo? ManagerVersion => null;

    public IXfsEventSource Events => events;

    public ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        IsStarted = true;
        return ValueTask.CompletedTask;
    }

    public ValueTask<IXfsSession> OpenSessionAsync(XfsOpenOptions options, CancellationToken cancellationToken = default)
    {
        Attempts.Add(options.ServiceVersions);
        if (RejectUnswappedWords && !options.ServiceVersions.WordsSwapped)
        {
            throw new XfsConfigurationException("Service version too low.", (int)XfsResultCode.ServiceVersionTooLow, "WFSOpen");
        }

        if (FailOpen.Contains(options.LogicalName))
        {
            throw new XfsConfigurationException("Service not found.", (int)XfsResultCode.ServiceNotFound, "WFSOpen");
        }

        var session = new FakeSession(_next++, options.LogicalName, options.ServiceClass, wire,
            Descriptions.GetValueOrDefault(options.LogicalName, "Generic XFS service"));
        Opened.Add(session);
        return ValueTask.FromResult<IXfsSession>(session);
    }

    public XfsManagerStatistics GetStatistics() => throw new NotSupportedException();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
