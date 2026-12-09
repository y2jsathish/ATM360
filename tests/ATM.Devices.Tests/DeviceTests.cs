using Atm360.Devices;
using Atm360.Devices.Xfs;
using Atm360.Xfs;
using Atm360.Xfs.Events;

namespace DeviceTests;

internal sealed class DeviceTestsFixture : IAsyncDisposable
{
    public Wire Wire { get; } = new();

    public XfsEventDispatcher Bus { get; } = new();

    public async ValueTask DisposeAsync()
    {
        await Bus.DisposeAsync();
        Wire.Dispose();
    }

    public FakeSession Session(XfsServiceClass cls, ushort handle = 10) => new(handle, cls + "01", cls, Wire);

    public XfsDeviceDependencies Deps(DeviceClass deviceClass, FakeSession session, FakeSession? cashIn = null, bool owns = false, TranslationContext? ctx = null, TimeSpan? timeout = null) =>
        new(new DeviceDescriptor { DeviceId = "D1", DeviceClass = deviceClass, LogicalName = session.LogicalName },
            VendorType.GenericXfs, session, Bus, ctx ?? TranslationContext.Generic, timeout, cashIn, owns);
}

public class DeviceBehaviourTests
{
    [Fact]
    public async Task Card_reader_reads_the_IDC_status_category_and_translates_it()
    {
        await using var f = new DeviceTestsFixture();
        var session = f.Session(XfsServiceClass.Idc);
        session.Responses[201] = () => f.Wire.Alloc(Payloads.Idc(0, media: 0, cards: 2).ToArray());
        await using var reader = new XfsCardReader(f.Deps(DeviceClass.CardReader, session, timeout: TimeSpan.FromSeconds(3)));

        var typed = await reader.ReadStatusAsync();
        var general = await ((IATMDevice)reader).GetStatusAsync();

        Assert.Equal(2, typed.RetainedCards);
        Assert.IsType<CardReaderStatus>(general);
        Assert.Equal([201u, 201u], session.Requested);
        Assert.Equal(TimeSpan.FromSeconds(3), session.LastTimeout);
        Assert.Equal(DeviceClass.CardReader, reader.DeviceClass);
    }

    [Fact]
    public async Task Each_simple_device_uses_its_own_status_category()
    {
        await using var f = new DeviceTestsFixture();
        var ptr = f.Session(XfsServiceClass.Ptr);
        ptr.Responses[101] = () => f.Wire.Alloc(Payloads.Ptr(0).ToArray());
        var pin = f.Session(XfsServiceClass.Pin);
        pin.Responses[401] = () => f.Wire.Alloc(Payloads.Pin(0).ToArray());
        var siu = f.Session(XfsServiceClass.Siu);
        siu.Responses[801] = () => f.Wire.Alloc(Payloads.Siu(0).ToArray());

        Assert.IsType<PrinterStatus>(await new XfsPrinter(f.Deps(DeviceClass.ReceiptPrinter, ptr)).ReadStatusAsync());
        Assert.IsType<PinPadStatus>(await new XfsPinPad(f.Deps(DeviceClass.PinPad, pin)).ReadStatusAsync());
        Assert.IsType<SiuStatus>(await new XfsSiuDevice(f.Deps(DeviceClass.Siu, siu)).ReadStatusAsync());
    }

    [Fact]
    public void A_descriptor_of_the_wrong_class_is_rejected_at_construction()
    {
        var f = new DeviceTestsFixture();
        var session = f.Session(XfsServiceClass.Idc);
        Assert.Throws<ArgumentException>(() => new XfsPrinter(f.Deps(DeviceClass.CardReader, session)));
    }

    private static void ScriptCdm(DeviceTestsFixture f, FakeSession s, int unitStatus = 0)
    {
        s.Responses[301] = () => f.Wire.Alloc(Payloads.Cdm(0).ToArray());
        s.Responses[303] = () => f.Wire.Alloc(Payloads.CashUnitInfo(f.Wire,
            Payloads.CashUnit(f.Wire, 1, 3, "A", "A", "EUR", 10, 1000, 900, 0, 100, 1000, unitStatus)).ToArray());
    }

    [Fact]
    public async Task Dispenser_reads_status_then_cash_units_and_exposes_them()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cdm);
        ScriptCdm(f, s, unitStatus: 3);
        await using var d = new XfsCashDispenser(f.Deps(DeviceClass.CashDispenser, s));

        var status = await d.ReadStatusAsync();
        var units = await d.GetCashUnitsAsync();

        Assert.True(status.UnitsReported);
        Assert.Single(units);
        Assert.Contains(DeviceSignal.CashLow, status.Signals);
        Assert.Equal([301u, 303u, 301u, 303u], s.Requested);
    }

    [Fact]
    public async Task A_failing_cash_unit_read_does_not_fail_the_status_but_says_cash_is_unknown()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cdm);
        s.Responses[301] = () => f.Wire.Alloc(Payloads.Cdm(0).ToArray());
        s.Failures[303] = new XfsProtocolException("unsupported", (int)XfsResultCode.UnsupportedCategory, "WFSGetInfo");
        await using var d = new XfsCashDispenser(f.Deps(DeviceClass.CashDispenser, s));

        var status = await d.ReadStatusAsync();
        Assert.False(status.UnitsReported);
        Assert.Contains(DeviceSignal.CashDataUnavailable, status.Signals);
        Assert.Equal(DeviceState.Online, status.State);
    }

    [Fact]
    public async Task A_corrupt_cash_unit_payload_is_reported_as_unavailable()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cdm);
        s.Responses[301] = () => f.Wire.Alloc(Payloads.Cdm(0).ToArray());
        s.Responses[303] = () => f.Wire.Alloc(new PayloadWriter().U16(0).U16(60000).Ptr(0).ToArray());
        await using var d = new XfsCashDispenser(f.Deps(DeviceClass.CashDispenser, s));
        Assert.False((await d.ReadStatusAsync()).UnitsReported);
    }

    [Fact]
    public async Task A_fatal_error_on_the_cash_unit_read_propagates_because_the_session_is_unusable()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cdm);
        s.Responses[301] = () => f.Wire.Alloc(Payloads.Cdm(0).ToArray());
        s.Failures[303] = new XfsServiceHungException("WFSGetInfo", 10, TimeSpan.FromSeconds(5));
        await using var d = new XfsCashDispenser(f.Deps(DeviceClass.CashDispenser, s));
        await Assert.ThrowsAsync<XfsServiceHungException>(() => d.ReadStatusAsync());
    }

    [Fact]
    public async Task Disabling_cash_unit_decoding_never_calls_the_cash_unit_category()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cdm);
        ScriptCdm(f, s);
        var ctx = TranslationContext.Generic with { Layout = new XfsLayoutOptions { DecodeCashUnits = false } };
        await using var d = new XfsCashDispenser(f.Deps(DeviceClass.CashDispenser, s, ctx: ctx));

        var status = await d.ReadStatusAsync();
        Assert.DoesNotContain(303u, s.Requested);
        Assert.False(status.UnitsReported);
    }

    [Fact]
    public async Task Recycler_adds_the_acceptor_from_the_cim_session_when_present()
    {
        await using var f = new DeviceTestsFixture();
        var cdm = f.Session(XfsServiceClass.Cdm);
        ScriptCdm(f, cdm);
        var cim = f.Session(XfsServiceClass.Cim, 11);
        cim.Responses[1301] = () => f.Wire.Alloc(Payloads.Cim(0, door: 3, acceptor: 1).ToArray());

        await using var withCim = new XfsCashRecycler(f.Deps(DeviceClass.CashRecycler, cdm, cim));
        var status = await withCim.ReadStatusAsync();
        Assert.True(status.AcceptorReported);
        Assert.Equal(ModuleState.NeedsAttention, status.Acceptor);
        Assert.Single(await withCim.GetCashUnitsAsync());

        await using var without = new XfsCashRecycler(f.Deps(DeviceClass.CashRecycler, cdm));
        Assert.False((await without.ReadStatusAsync()).AcceptorReported);
    }

    [Fact]
    public async Task Sessions_are_closed_on_dispose_only_when_the_device_owns_them_and_dispose_is_idempotent()
    {
        await using var f = new DeviceTestsFixture();
        var borrowed = f.Session(XfsServiceClass.Idc);
        await new XfsCardReader(f.Deps(DeviceClass.CardReader, borrowed, owns: false)).DisposeAsync();
        Assert.Equal(0, borrowed.CloseCount);

        var owned = f.Session(XfsServiceClass.Cdm);
        var cim = f.Session(XfsServiceClass.Cim, 11);
        var recycler = new XfsCashRecycler(f.Deps(DeviceClass.CashRecycler, owned, cim, owns: true));
        await recycler.DisposeAsync();
        await recycler.DisposeAsync();
        Assert.Equal(1, owned.CloseCount);
        Assert.Equal(1, cim.CloseCount);
    }

    [Fact]
    public async Task Device_notifications_flow_from_the_event_bus_and_stop_after_dispose()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Idc);
        var reader = new XfsCardReader(f.Deps(DeviceClass.CardReader, s));
        var received = new List<DeviceNotification>();
        using var sub = reader.Notifications.Subscribe(new Observer(n => { lock (received) { received.Add(n); } }));

        f.Bus.TryEnqueue(new XfsSystemEvent
        {
            ServiceHandle = s.ServiceHandle, ServiceClass = XfsServiceClass.Idc, EventClass = XfsEventClass.System,
            EventId = XfsSystemEventIds.HardwareError, ReceivedUtc = DateTimeOffset.UtcNow,
        });
        Assert.True(await Wait.UntilAsync(() => { lock (received) { return received.Count == 1; } }));
        Assert.Equal(DeviceNotificationKind.HardwareError, received[0].Kind);

        await reader.DisposeAsync();
        f.Bus.TryEnqueue(new XfsSystemEvent
        {
            ServiceHandle = s.ServiceHandle, ServiceClass = XfsServiceClass.Idc, EventClass = XfsEventClass.System,
            EventId = XfsSystemEventIds.HardwareError, ReceivedUtc = DateTimeOffset.UtcNow,
        });
        await Task.Delay(100);
        lock (received) { Assert.Single(received); }
    }

    private sealed class Observer(Action<DeviceNotification> onNext) : IObserver<DeviceNotification>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(DeviceNotification value) => onNext(value);
    }
}

internal static class Wait
{
    public static async Task<bool> UntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(10);
        }

        return condition();
    }
}
