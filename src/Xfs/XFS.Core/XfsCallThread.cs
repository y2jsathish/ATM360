using System.Collections.Concurrent;
using Atm360.Xfs.Native;

namespace Atm360.Xfs.Core;

/// <summary>
/// One dedicated thread per XFS session. It gives three guarantees the framework relies on:
/// calls execute strictly one at a time, they always run on the same OS thread (XFS blocking-call rules are per thread),
/// and the OS thread id is known so WFSCancelBlockingCall can interrupt a hung call.
/// </summary>
internal sealed class XfsCallThread : IDisposable
{
    private readonly BlockingCollection<Action> _queue = [];
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new(false);
    private volatile bool _abandoned;
    private uint _nativeThreadId;

    public XfsCallThread(string name, IXfsNativeApi api)
    {
        _thread = new Thread(() => Run(api)) { IsBackground = true, Name = name };
        _thread.Start();
        _started.Wait();
    }

    public uint NativeThreadId => _nativeThreadId;

    public bool IsAbandoned => _abandoned;

    public Task<T> Post<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                try
                {
                    tcs.SetResult(work());
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });
        }
        catch (InvalidOperationException)
        {
            tcs.SetException(new ObjectDisposedException(nameof(XfsCallThread)));
        }

        return tcs.Task;
    }

    /// <summary>The thread is stuck in native code and cannot be reclaimed. It is left to exit if the call ever returns.</summary>
    public void Abandon()
    {
        _abandoned = true;
        _queue.CompleteAdding();
    }

    public void Dispose()
    {
        if (!_queue.IsAddingCompleted)
        {
            _queue.CompleteAdding();
        }

        if (!_abandoned && Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    private void Run(IXfsNativeApi api)
    {
        _nativeThreadId = api.GetCurrentNativeThreadId();
        _started.Set();
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            work();
        }
    }
}
