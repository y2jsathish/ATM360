using Atm360.Xfs.Native;
using Atm360.Xfs;
using Atm360.Xfs.Core;
using Atm360.Xfs.Events;

namespace XfsTests;

public class AsyncAndEventTests
{
    private const uint GetInfoComplete = 0x0400 + 6;
    private const uint ExecuteComplete = 0x0400 + 7;
    private const uint ExecuteEvent = 0x0400 + 8;
    private const uint ServiceEvent = 0x0400 + 9;
    private const uint UserEvent = 0x0400 + 10;
    private const uint SystemEvent = 0x0400 + 11;

    private static XfsResultDecoder<int> IntDecoder => (scoped in XfsResultView v) => XfsResultView.ReadInt32(v.Buffer);

    [Fact]
    public async Task AsyncGetInfo_completes_from_the_pump_message_and_frees_the_result()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.AsyncGetInfoBehavior = (handle, _, id) =>
        {
            Task.Run(() => h.Pump.Post(GetInfoComplete, h.Api.AllocateResult(id, handle, 0, 0, BitConverter.GetBytes(99))));
            return 0;
        };

        Assert.Equal(99, await session.AsyncGetInfoAsync(5, null, IntDecoder));
        h.Pump.WaitUntilIdle();
        Assert.Equal(0, h.Api.OutstandingResults);
    }

    [Fact]
    public async Task Unrecognised_wm_user_message_is_reported_and_its_payload_is_not_freed_or_treated_as_an_event()
    {
        await using var h = new Harness();
        _ = await h.OpenAsync();
        var seen = new List<XfsWindowMessage>();
        h.Manager.UnrecognisedMessage += seen.Add;
        var events = 0;
        using var sub = h.Dispatcher.Subscribe(XfsEventFilter.Any, _ => Interlocked.Increment(ref events));
        var before = h.Api.OutstandingResults;

        h.Pump.Post(0x400 + 21, 0x1234, 7);
        h.Pump.WaitUntilIdle();

        var m = Assert.Single(seen);
        Assert.Equal(0x400u + 21, m.Message);
        Assert.Equal(0x1234, m.LParam);
        Assert.Equal(0, Volatile.Read(ref events));
        Assert.Equal(before, h.Api.OutstandingResults);
    }

    [Fact]
    public async Task Event_message_numbers_follow_the_configured_map()
    {
        await using var h = new Harness(o => o.EventMessages = XfsEventMessageMap.DieboldNixdorfObserved);
        var session = await h.OpenAsync();
        var got = new List<XfsEvent>();
        using var sub = h.Dispatcher.Subscribe(XfsEventFilter.Any, e => { lock (got) { got.Add(e); } });
        var handle = ((IXfsSession)session).ServiceHandle;

        h.Pump.Post(0x400 + 21, h.Api.AllocateResult(0, handle, 0, 301));
        h.Pump.Post(0x400 + 23, h.Api.AllocateResult(0, handle, 0, 4));
        h.Pump.Post(0x400 + 9, h.Api.AllocateResult(0, handle, 0, 999)); // the documented numbers are not used under this map
        h.Pump.WaitUntilIdle();

        Assert.True(await Wait.UntilAsync(() => { lock (got) { return got.Count >= 2; } }));
        lock (got)
        {
            Assert.Equal(2, got.Count);
            Assert.IsType<XfsServiceEvent>(got[0]);
            Assert.Equal(301u, got[0].EventId);
            Assert.IsType<XfsSystemEvent>(got[1]);
            Assert.Equal(4u, got[1].EventId);
        }
    }

    [Fact]
    public async Task Completion_that_arrives_before_the_call_returns_is_not_lost()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.AsyncGetInfoBehavior = (handle, _, id) =>
        {
            // posted synchronously from inside the native call, i.e. before the request id is registered
            h.Pump.Post(GetInfoComplete, h.Api.AllocateResult(id, handle, 0, 0, BitConverter.GetBytes(5)));
            Thread.Sleep(50);
            return 0;
        };

        Assert.Equal(5, await session.AsyncGetInfoAsync(1, null, IntDecoder));
    }

    [Fact]
    public async Task Completion_with_a_failure_code_becomes_a_typed_exception()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.AsyncGetInfoBehavior = (handle, _, id) =>
        {
            Task.Run(() => h.Pump.Post(GetInfoComplete, h.Api.AllocateResult(id, handle, (int)XfsResultCode.HardwareError, 0)));
            return 0;
        };

        await Assert.ThrowsAsync<XfsDeviceFaultException>(async () => await session.AsyncGetInfoAsync(1, null, IntDecoder));
        h.Pump.WaitUntilIdle();
        Assert.Equal(0, h.Api.OutstandingResults);
    }

    [Fact]
    public async Task Completion_for_an_unknown_request_is_freed_and_ignored()
    {
        await using var h = new Harness();
        await h.OpenAsync();
        h.Pump.Post(GetInfoComplete, h.Api.AllocateResult(424242, 1, 0, 0));
        h.Pump.WaitUntilIdle();
        Assert.Equal(0, h.Api.OutstandingResults);
        Assert.Equal(0, h.Api.DoubleFrees);
    }

    [Fact]
    public async Task Timed_out_async_request_is_cancelled_natively_and_reported_as_a_timeout()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.AsyncGetInfoBehavior = (_, _, _) => 0; // never completes

        await Assert.ThrowsAnyAsync<XfsException>(async () =>
            await session.AsyncGetInfoAsync(1, null, IntDecoder, TimeSpan.FromMilliseconds(100)));
        Assert.True(h.Api.CallCount("CancelAsyncRequest") >= 1);
    }

    [Fact]
    public async Task Caller_cancellation_cancels_the_native_request()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.AsyncGetInfoBehavior = (_, _, _) => 0;
        using var cts = new CancellationTokenSource(80);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await session.AsyncGetInfoAsync(1, null, IntDecoder, null, cts.Token));
        Assert.True(await Wait.UntilAsync(() => h.Api.CallCount("CancelAsyncRequest") >= 1));
    }

    [Fact]
    public async Task Execute_is_refused_by_default_and_never_reaches_the_native_layer()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        await Assert.ThrowsAsync<XfsCommandNotAllowedException>(async () => await session.AsyncExecuteAsync(301, null, IntDecoder));
        Assert.Equal(0, h.Api.CallCount("AsyncExecute"));
    }

    [Fact]
    public async Task Execute_enabled_but_not_allow_listed_is_still_refused()
    {
        await using var h = new Harness(o => o.EnableExecute = true);
        var session = await h.OpenAsync();
        await Assert.ThrowsAsync<XfsCommandNotAllowedException>(async () => await session.AsyncExecuteAsync(301, null, IntDecoder));
        Assert.Equal(0, h.Api.CallCount("AsyncExecute"));
    }

    [Fact]
    public async Task Execute_enabled_and_allow_listed_completes()
    {
        await using var h = new Harness(o =>
        {
            o.EnableExecute = true;
            o.ExecutePolicy = new AllowListExecutePolicy([(XfsServiceClass.Cdm, 301u)]);
        });
        var session = await h.OpenAsync();
        var task = session.AsyncExecuteAsync(301, null, IntDecoder);
        Assert.True(await Wait.UntilAsync(() => h.Api.CallCount("AsyncExecute") == 1));
        h.Pump.Post(ExecuteComplete, h.Api.AllocateResult(1000, session.ServiceHandle, 0, 301, BitConverter.GetBytes(3)));
        Assert.Equal(3, await task);
    }

    [Fact]
    public async Task System_service_user_and_execute_events_are_typed_and_routed()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        var received = new List<XfsEvent>();
        using var sub = h.Manager.Events.Subscribe(XfsEventFilter.Any, e => { lock (received) { received.Add(e); } });

        h.Pump.Post(SystemEvent, h.Api.AllocateResult(0, session.ServiceHandle, 0, XfsSystemEventIds.HardwareError));
        h.Pump.Post(ServiceEvent, h.Api.AllocateResult(0, session.ServiceHandle, 0, 11));
        h.Pump.Post(UserEvent, h.Api.AllocateResult(0, session.ServiceHandle, 0, 12));
        h.Pump.Post(ExecuteEvent, h.Api.AllocateResult(77, session.ServiceHandle, 0, 13));

        Assert.True(await Wait.UntilAsync(() => { lock (received) { return received.Count == 4; } }));
        h.Pump.WaitUntilIdle();
        lock (received)
        {
            Assert.Collection(received,
                e => Assert.IsType<XfsSystemEvent>(e),
                e => Assert.IsType<XfsServiceEvent>(e),
                e => Assert.IsType<XfsUserEvent>(e),
                e => Assert.Equal(77u, Assert.IsType<XfsExecuteEvent>(e).RequestId));
            Assert.All(received, e => Assert.Equal(XfsServiceClass.Cdm, e.ServiceClass));
            Assert.Equal(received.Select(e => e.Sequence).OrderBy(s => s), received.Select(e => e.Sequence));
        }

        Assert.Equal(0, h.Api.OutstandingResults);
    }

    [Fact]
    public async Task Registered_payload_decoder_populates_the_event_payload()
    {
        await using var h = new Harness();
        h.Decoders.Register(XfsServiceClass.Cdm, XfsEventClass.Service, 11, (scoped in XfsResultView v) => XfsResultView.ReadInt32(v.Buffer));
        var session = await h.OpenAsync();
        var tcs = new TaskCompletionSource<XfsEvent>();
        using var sub = h.Manager.Events.Subscribe(XfsEventFilter.Any, e => tcs.TrySetResult(e));

        h.Pump.Post(ServiceEvent, h.Api.AllocateResult(0, session.ServiceHandle, 0, 11, BitConverter.GetBytes(1234)));

        var evt = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1234, evt.Payload);
    }

    [Fact]
    public async Task A_throwing_payload_decoder_still_delivers_the_event_and_counts_the_failure()
    {
        await using var h = new Harness();
        h.Decoders.Register(XfsServiceClass.Cdm, XfsEventClass.Service, 11, (scoped in XfsResultView v) => throw new InvalidDataException("bad"));
        var session = await h.OpenAsync();
        var tcs = new TaskCompletionSource<XfsEvent>();
        using var sub = h.Manager.Events.Subscribe(XfsEventFilter.Any, e => { if (e is XfsServiceEvent) { tcs.TrySetResult(e); } });

        h.Pump.Post(ServiceEvent, h.Api.AllocateResult(0, session.ServiceHandle, 0, 11, [1, 2, 3, 4]));

        var evt = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(evt.Payload);
        Assert.Equal(1, h.Manager.GetStatistics().Events.DecoderFailures);
        Assert.Equal(0, h.Api.OutstandingResults);
    }

    [Fact]
    public async Task Event_for_an_unknown_service_handle_is_freed_without_crashing_the_pump()
    {
        await using var h = new Harness();
        await h.OpenAsync();
        h.Pump.Post(SystemEvent, h.Api.AllocateResult(0, 60000, 0, 2));
        h.Pump.WaitUntilIdle();
        Assert.Equal(0, h.Api.OutstandingResults);
        Assert.True(h.Pump.IsRunning);
    }
}
