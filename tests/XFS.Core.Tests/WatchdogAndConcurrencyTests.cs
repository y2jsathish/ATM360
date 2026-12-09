using Atm360.Xfs;
using Atm360.Xfs.Core;
using Atm360.Xfs.Events;

namespace XfsTests;

public class WatchdogAndConcurrencyTests
{
    [Fact]
    public async Task Concurrent_callers_are_serialised_onto_one_native_thread()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.GetInfoBehavior = (handle, _) =>
        {
            Thread.Sleep(5);
            return (0, h.Api.AllocateResult(0, handle, 0, 0));
        };

        var tasks = Enumerable.Range(0, 30).Select(_ => session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 1)).ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(1, h.Api.MaxConcurrentCalls);
        Assert.Single(h.Api.CallThreads);
        Assert.Equal(0, h.Api.OutstandingResults);
    }

    [Fact]
    public async Task A_slow_call_that_honours_cancel_is_cancelled_and_the_session_recovers()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        var slow = true;
        h.Api.GetInfoBehavior = (handle, _) =>
        {
            if (slow)
            {
                h.Api.CancelRequested.Wait(TimeSpan.FromSeconds(5));
                return ((int)XfsResultCode.Canceled, 0);
            }

            return (0, h.Api.AllocateResult(0, handle, 0, 0));
        };

        await Assert.ThrowsAnyAsync<XfsException>(async () =>
            await session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 0, TimeSpan.FromMilliseconds(100)));
        Assert.True(h.Api.CallCount("CancelBlockingCall") >= 1);
        Assert.NotEqual(XfsSessionState.Faulted, session.State);

        slow = false;
        Assert.Equal(1, await session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 1));
    }

    [Fact]
    public async Task A_call_that_ignores_cancel_faults_the_session_and_publishes_service_hung()
    {
        using var release = new ManualResetEventSlim(false);
        await using var h = new Harness();
        var session = await h.OpenAsync();
        var diagnostics = new List<XfsDiagnosticEvent>();
        using var sub = h.Manager.Events.Subscribe(XfsEventFilter.Any, e => { if (e is XfsDiagnosticEvent d) { lock (diagnostics) { diagnostics.Add(d); } } });
        h.Api.GetInfoBehavior = (_, _) =>
        {
            release.Wait(TimeSpan.FromSeconds(10));
            return ((int)XfsResultCode.Canceled, 0);
        };

        try
        {
            await Assert.ThrowsAsync<XfsServiceHungException>(async () =>
                await session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 0, TimeSpan.FromMilliseconds(100)));
            Assert.Equal(XfsSessionState.Faulted, session.State);
            Assert.True(await Wait.UntilAsync(() => { lock (diagnostics) { return diagnostics.Any(d => d.Kind == XfsDiagnosticKind.ServiceHung); } }));

            // a faulted session refuses further work with a fatal error rather than queueing behind the hung call
            await Assert.ThrowsAsync<XfsFatalException>(async () =>
                await session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 0));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Faulted_session_fails_its_pending_async_requests()
    {
        using var release = new ManualResetEventSlim(false);
        await using var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.AsyncGetInfoBehavior = (_, _, _) => 0;
        h.Api.GetInfoBehavior = (_, _) => { release.Wait(TimeSpan.FromSeconds(10)); return (0, 0); };
        try
        {
            var pending = session.AsyncGetInfoAsync(1, null, (scoped in XfsResultView v) => 0, TimeSpan.FromSeconds(30));
            await Wait.UntilAsync(() => h.Api.CallCount("AsyncGetInfo") == 1);
            await Assert.ThrowsAsync<XfsServiceHungException>(async () =>
                await session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 0, TimeSpan.FromMilliseconds(100)));
            await Assert.ThrowsAsync<XfsServiceHungException>(async () => await pending);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Shutdown_completes_even_when_a_session_is_faulted()
    {
        using var release = new ManualResetEventSlim(false);
        var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.GetInfoBehavior = (_, _) => { release.Wait(TimeSpan.FromSeconds(10)); return (0, 0); };
        await Assert.ThrowsAsync<XfsServiceHungException>(async () =>
            await session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 0, TimeSpan.FromMilliseconds(100)));
        try
        {
            await h.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, h.Api.CallCount("CleanUp"));
        }
        finally
        {
            release.Set();
        }
    }
}
