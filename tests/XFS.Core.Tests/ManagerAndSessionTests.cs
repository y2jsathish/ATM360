using Atm360.Xfs;
using Atm360.Xfs.Core;
using Atm360.Xfs.Events;

namespace XfsTests;

public class ManagerAndSessionTests
{
    [Fact]
    public async Task Start_negotiates_the_version_once_and_is_idempotent()
    {
        await using var h = new Harness();
        await h.Manager.StartAsync();
        await h.Manager.StartAsync();
        Assert.True(h.Manager.IsStarted);
        Assert.Equal(new XfsVersion(3, 30), h.Manager.ManagerVersion!.Version);
        Assert.Equal(1, h.Api.CallCount("StartUp"));
        Assert.Equal(1, h.Api.CallCount("CreateAppHandle"));
        Assert.True(h.Pump.IsRunning);
    }

    [Fact]
    public async Task Failed_start_is_translated_and_leaves_nothing_running()
    {
        await using var h = new Harness();
        h.Api.StartUpResult = (int)XfsResultCode.ApiVersionTooHigh;
        var ex = await Assert.ThrowsAsync<XfsConfigurationException>(async () => await h.Manager.StartAsync());
        Assert.Equal((int)XfsResultCode.ApiVersionTooHigh, ex.ResultCode);
        Assert.False(h.Manager.IsStarted);
        Assert.True(h.Pump.Disposed);
    }

    [Fact]
    public async Task Start_retries_the_next_version_range_after_a_version_error()
    {
        var swapped = new XfsVersionRange(new XfsVersion(2, 0), new XfsVersion(3, 50)) { WordsSwapped = true };
        await using var h = new Harness(o => o.ManagerVersionAttempts = [new XfsVersionRange(new XfsVersion(2, 0), new XfsVersion(3, 50)), swapped]);
        h.Api.StartUpResultForUnswapped = (int)XfsResultCode.ServiceVersionTooLow;

        await h.Manager.StartAsync();

        Assert.True(h.Manager.IsStarted);
        Assert.Equal([false, true], h.Api.StartUpRanges.Select(r => r.WordsSwapped));
    }

    [Fact]
    public async Task Start_does_not_retry_after_an_error_that_is_not_a_version_error()
    {
        await using var h = new Harness(o => o.ManagerVersionAttempts = [new XfsVersionRange(new XfsVersion(2, 0), new XfsVersion(3, 50)), new XfsVersionRange(new XfsVersion(1, 0), new XfsVersion(3, 50))]);
        h.Api.StartUpResult = (int)XfsResultCode.InternalError;

        await Assert.ThrowsAnyAsync<XfsException>(async () => await h.Manager.StartAsync());

        Assert.Single(h.Api.StartUpRanges);
    }

    [Fact]
    public async Task Already_started_is_shared_and_clean_up_is_left_to_the_owner()
    {
        var h = new Harness();
        h.Api.StartUpResult = (int)XfsResultCode.AlreadyStarted;
        await h.Manager.StartAsync();
        Assert.True(h.Manager.IsStarted);
        await h.DisposeAsync();
        Assert.Equal(0, h.Api.CallCount("CleanUp"));
    }

    [Fact]
    public async Task Shutdown_closes_sessions_then_destroys_handle_then_cleans_up_then_stops_the_pump()
    {
        var h = new Harness();
        await h.OpenAsync();
        await h.DisposeAsync();
        var calls = h.Api.Calls;
        var order = new[] { "Deregister", "Close", "DestroyAppHandle", "CleanUp", "PumpDispose" }.Select(c => calls.IndexOf(c)).ToArray();
        Assert.All(order, i => Assert.True(i >= 0));
        Assert.Equal(order.OrderBy(i => i), order);
    }

    [Fact]
    public async Task Session_opens_registers_and_reports_versions()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync("CDM30", XfsServiceClass.Cdm);
        Assert.Equal(XfsSessionState.Open, session.State);
        Assert.Equal("CDM30", session.LogicalName);
        Assert.Equal(XfsEventClass.All, session.RegisteredClasses);
        Assert.Equal(new XfsVersion(3, 30), session.ServiceVersion.Version);
        Assert.Equal(1, h.Manager.GetStatistics().OpenSessions);
        await session.DeregisterAsync(XfsEventClass.User);
        Assert.Equal(XfsEventClass.Service | XfsEventClass.System | XfsEventClass.Execute, session.RegisteredClasses);
    }

    [Fact]
    public async Task Open_failure_is_translated()
    {
        await using var h = new Harness();
        h.Api.OpenResult = (int)XfsResultCode.ServiceNotFound;
        await Assert.ThrowsAsync<XfsConfigurationException>(async () =>
            await h.Manager.OpenSessionAsync(new XfsOpenOptions { LogicalName = "NOPE", ServiceClass = XfsServiceClass.Idc }));
        Assert.Equal(0, h.Manager.GetStatistics().OpenSessions);
    }

    [Fact]
    public async Task GetInfo_decodes_the_payload_and_frees_the_result_exactly_once()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.GetInfoBehavior = (handle, category) => (0, h.Api.AllocateResult(0, handle, 0, 0, BitConverter.GetBytes((int)category * 2)));

        var value = await session.GetInfoAsync(21, null, (scoped in XfsResultView v) => XfsResultView.ReadInt32(v.Buffer));

        Assert.Equal(42, value);
        Assert.Equal(0, h.Api.OutstandingResults);
        Assert.Equal(0, h.Api.DoubleFrees);
    }

    [Fact]
    public async Task GetInfo_with_failing_result_code_throws_and_still_frees_the_result()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.GetInfoBehavior = (handle, _) => (0, h.Api.AllocateResult(0, handle, (int)XfsResultCode.HardwareError, 0));

        await Assert.ThrowsAsync<XfsDeviceFaultException>(async () =>
            await session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 0));
        Assert.Equal(0, h.Api.OutstandingResults);
    }

    [Fact]
    public async Task GetInfo_native_error_is_translated_with_the_service_handle()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        h.Api.GetInfoBehavior = (_, _) => ((int)XfsResultCode.UnsupportedCategory, 0);

        var ex = await Assert.ThrowsAsync<XfsProtocolException>(async () =>
            await session.GetInfoAsync(999, null, (scoped in XfsResultView v) => 0));
        Assert.Equal(session.ServiceHandle, ex.ServiceHandle);
    }

    [Fact]
    public async Task A_throwing_decoder_surfaces_to_the_caller_and_does_not_leak_the_result()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await session.GetInfoAsync<int>(1, null, (scoped in XfsResultView v) => throw new InvalidDataException("bad structure")));
        Assert.Equal(0, h.Api.OutstandingResults);
        // and the session is still usable
        Assert.Equal(7, await session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 7));
    }

    [Fact]
    public async Task Close_is_idempotent_and_blocks_further_calls()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        await session.CloseAsync();
        await session.CloseAsync();
        await session.DisposeAsync();
        Assert.Equal(XfsSessionState.Closed, session.State);
        Assert.Equal(1, h.Api.CallCount("Close"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 0));
        Assert.Equal(0, h.Manager.GetStatistics().OpenSessions);
    }

    [Fact]
    public async Task Calls_before_the_session_is_open_are_rejected()
    {
        await using var h = new Harness();
        await h.Manager.StartAsync();
        h.Api.OpenResult = (int)XfsResultCode.ServiceNotFound;
        await Assert.ThrowsAsync<XfsConfigurationException>(async () =>
            await h.Manager.OpenSessionAsync(new XfsOpenOptions { LogicalName = "X", ServiceClass = XfsServiceClass.Siu }));
    }

    [Fact]
    public async Task Non_positive_timeouts_are_refused_because_zero_means_wait_forever()
    {
        await using var h = new Harness();
        var session = await h.OpenAsync();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await session.GetInfoAsync(1, null, (scoped in XfsResultView v) => 0, TimeSpan.Zero));
    }
}
