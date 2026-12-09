using Atm360.Devices;
using Atm360.Devices.Xfs;
using Atm360.Xfs;
using Atm360.Xfs.Events;

namespace DeviceTests;

public class NotificationTests
{
    private static readonly DeviceDescriptor Device = new() { DeviceId = "ATM1-CDM", DeviceClass = DeviceClass.CashDispenser, LogicalName = "CDM30" };

    private static XfsSystemEvent System(uint id, ushort handle = 10) => new()
    {
        ServiceHandle = handle, ServiceClass = XfsServiceClass.Cdm, EventClass = XfsEventClass.System, EventId = id, ReceivedUtc = DateTimeOffset.UtcNow, Sequence = 5,
    };

    [Theory]
    [InlineData(XfsSystemEventIds.HardwareError, DeviceNotificationKind.HardwareError)]
    [InlineData(XfsSystemEventIds.SoftwareError, DeviceNotificationKind.SoftwareError)]
    [InlineData(XfsSystemEventIds.UserError, DeviceNotificationKind.UserError)]
    [InlineData(XfsSystemEventIds.VersionError, DeviceNotificationKind.VersionError)]
    [InlineData(XfsSystemEventIds.DeviceStatus, DeviceNotificationKind.StatusChanged)]
    [InlineData(XfsSystemEventIds.ApplicationDisconnect, DeviceNotificationKind.ApplicationDisconnected)]
    [InlineData(XfsSystemEventIds.UndeliverableMessage, DeviceNotificationKind.MessageUndeliverable)]
    [InlineData(XfsSystemEventIds.LockRequested, DeviceNotificationKind.LockRequested)]
    [InlineData(XfsSystemEventIds.FraudAttempt, DeviceNotificationKind.FraudAttempt)]
    [InlineData(9999u, DeviceNotificationKind.SystemEvent)]
    public void System_events_map_by_id_and_are_always_critical(uint id, DeviceNotificationKind expected)
    {
        var n = NotificationTranslator.Translate(System(id), Device, VendorType.NCR);
        Assert.Equal(expected, n.Kind);
        Assert.Equal(id, n.RawEventId);
        Assert.Equal("ATM1-CDM", n.DeviceId);
        Assert.Equal(VendorType.NCR, n.Vendor);
        Assert.Equal(5, n.Sequence);
        Assert.True(n.IsCritical);
    }

    [Fact]
    public void User_and_execute_events_are_not_critical_while_service_events_and_diagnostics_are()
    {
        var svc = new XfsServiceEvent { ServiceHandle = 10, ServiceClass = XfsServiceClass.Cdm, EventClass = XfsEventClass.Service, EventId = 3, ReceivedUtc = DateTimeOffset.UtcNow };
        var usr = new XfsUserEvent { ServiceHandle = 10, ServiceClass = XfsServiceClass.Cdm, EventClass = XfsEventClass.User, EventId = 3, ReceivedUtc = DateTimeOffset.UtcNow };
        var exe = new XfsExecuteEvent { ServiceHandle = 10, ServiceClass = XfsServiceClass.Cdm, EventClass = XfsEventClass.Execute, EventId = 3, ReceivedUtc = DateTimeOffset.UtcNow };
        Assert.Equal(DeviceNotificationKind.ServiceEvent, NotificationTranslator.Translate(svc, Device, VendorType.OKI).Kind);
        Assert.Equal(DeviceNotificationKind.UserEvent, NotificationTranslator.Translate(usr, Device, VendorType.OKI).Kind);
        Assert.Equal(DeviceNotificationKind.ExecuteEvent, NotificationTranslator.Translate(exe, Device, VendorType.OKI).Kind);
        Assert.False(NotificationTranslator.Translate(usr, Device, VendorType.OKI).IsCritical);
        Assert.True(NotificationTranslator.Translate(svc, Device, VendorType.OKI).IsCritical); // service events are critical in the Phase 4 queues too

        var diag = new XfsDiagnosticEvent
        {
            ServiceHandle = 10, ServiceClass = XfsServiceClass.Cdm, EventClass = XfsEventClass.System, EventId = 0, ReceivedUtc = DateTimeOffset.UtcNow,
            Kind = XfsDiagnosticKind.ServiceHung, Detail = "GetInfo hung",
        };
        var n = NotificationTranslator.Translate(diag, Device, VendorType.GRG);
        Assert.Equal(DeviceNotificationKind.LinkDiagnostic, n.Kind);
        Assert.Contains("ServiceHung", n.Detail);
        Assert.True(n.IsCritical);
    }

    private sealed class Collector : IObserver<DeviceNotification>
    {
        public List<DeviceNotification> Items { get; } = [];

        public bool Completed { get; private set; }

        public void OnCompleted() => Completed = true;

        public void OnError(Exception error) { }

        public void OnNext(DeviceNotification value)
        {
            lock (Items) { Items.Add(value); }
        }

        public int Count { get { lock (Items) { return Items.Count; } } }
    }

    [Fact]
    public async Task Source_delivers_only_events_of_its_own_service_handles()
    {
        await using var bus = new XfsEventDispatcher();
        using var source = new DeviceNotificationSource(Device, VendorType.Hyosung, bus, [10, 11]);
        var c = new Collector();
        using var sub = source.Subscribe(c);

        bus.TryEnqueue(System(XfsSystemEventIds.HardwareError, 10));
        bus.TryEnqueue(System(XfsSystemEventIds.DeviceStatus, 99));
        bus.TryEnqueue(System(XfsSystemEventIds.DeviceStatus, 11));

        Assert.True(await Wait.UntilAsync(() => c.Count >= 2));
        await Task.Delay(100);
        Assert.Equal(2, c.Count);
        Assert.All(c.Items, n => Assert.Equal(VendorType.Hyosung, n.Vendor));
    }

    [Fact]
    public async Task A_throwing_observer_does_not_affect_others_and_unsubscribe_stops_delivery()
    {
        await using var bus = new XfsEventDispatcher();
        using var source = new DeviceNotificationSource(Device, VendorType.GRG, bus, [10]);
        var good = new Collector();
        using var bad = source.Subscribe(new ThrowingObserver());
        var goodSub = source.Subscribe(good);

        bus.TryEnqueue(System(XfsSystemEventIds.HardwareError));
        Assert.True(await Wait.UntilAsync(() => good.Count == 1));

        goodSub.Dispose();
        bus.TryEnqueue(System(XfsSystemEventIds.HardwareError));
        await Task.Delay(100);
        Assert.Equal(1, good.Count);
    }

    [Fact]
    public async Task Disposing_the_source_completes_observers_and_stops_the_upstream_subscription()
    {
        await using var bus = new XfsEventDispatcher();
        var source = new DeviceNotificationSource(Device, VendorType.DieboldNixdorf, bus, [10]);
        var c = new Collector();
        source.Subscribe(c);
        source.Dispose();
        source.Dispose();

        Assert.True(c.Completed);
        bus.TryEnqueue(System(XfsSystemEventIds.HardwareError));
        await Task.Delay(100);
        Assert.Equal(0, c.Count);
        Assert.Throws<ObjectDisposedException>(() => source.Subscribe(new Collector()));
    }

    private sealed class ThrowingObserver : IObserver<DeviceNotification>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(DeviceNotification value) => throw new InvalidOperationException("subscriber bug");
    }
}
