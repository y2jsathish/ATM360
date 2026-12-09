namespace Atm360.Xfs.Core;

/// <summary>Called on the message pump thread with a native result that is valid only for the duration of the call.</summary>
internal delegate void CompletionHandler(scoped in XfsResultView result);

internal sealed class PendingRequest(ushort serviceHandle, string operation, CompletionHandler onCompleted, Action<Exception> onFailed, XfsInput? input)
{
    public ushort ServiceHandle { get; } = serviceHandle;

    public string Operation { get; } = operation;

    public CompletionHandler OnCompleted { get; } = onCompleted;

    public Action<Exception> OnFailed { get; } = onFailed;

    public XfsInput? Input { get; } = input;
}

/// <summary>
/// Maps asynchronous XFS request ids to their completions. <see cref="Gate"/> must be held by the caller while it
/// issues the native async call and registers the request, and is taken by the pump thread before it looks a request up.
/// That closes the race in which the completion message arrives before the request id has been registered.
/// </summary>
internal sealed class PendingRequestTracker
{
    private readonly Dictionary<uint, PendingRequest> _pending = [];

    public Lock Gate { get; } = new();

    public int Count
    {
        get
        {
            lock (Gate)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>Caller must hold <see cref="Gate"/>.</summary>
    public void Add(uint requestId, PendingRequest request) => _pending[requestId] = request;

    public PendingRequest? Remove(uint requestId)
    {
        lock (Gate)
        {
            return _pending.Remove(requestId, out var request) ? request : null;
        }
    }

    /// <summary>Fails everything still pending for a service (service closed or faulted).</summary>
    public void FailAll(ushort serviceHandle, Exception reason)
    {
        List<PendingRequest> failed = [];
        lock (Gate)
        {
            foreach (var (id, request) in _pending.Where(p => p.Value.ServiceHandle == serviceHandle).ToArray())
            {
                _pending.Remove(id);
                failed.Add(request);
            }
        }

        foreach (var request in failed)
        {
            request.OnFailed(reason);
            request.Input?.Dispose();
        }
    }
}
