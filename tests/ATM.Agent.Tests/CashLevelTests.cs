using Atm360.Agent;
using Atm360.Agent.Transport;
using Atm360.Api.Contracts;
using Atm360.Devices;
using Atm360.Monitoring;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ATM.Agent.Tests;

public class CashLevelTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private static CashUnitSnapshot Unit(int n, int count, int max = 2000, int min = 100, CashState state = CashState.Ok, string? cur = "AED", CassetteType type = CassetteType.Dispense) =>
        new() { Number = n, Type = type, Currency = cur, Denomination = 100, Count = count, Maximum = max, Minimum = min, State = state };

    private static DeviceStateEntry Entry(string id, DeviceClass cls, DeviceStatusSnapshot? status, bool stale = false) => new()
    {
        Descriptor = new DeviceDescriptor { DeviceId = id, LogicalName = "Dispenser1", DeviceClass = cls, AtmId = "ATM1" },
        Status = status,
        IsStale = stale,
        RegisteredUtc = T0,
    };

    private static CashDispenserStatus Status(bool reported, params CashUnitSnapshot[] units) =>
        new() { DeviceClass = DeviceClass.CashDispenser, State = DeviceState.Online, Vendor = VendorType.Unknown, ObservedUtc = T0, Units = units, UnitsReported = reported };

    [Fact]
    public void Units_are_reported_with_the_device_id_the_events_use()
    {
        var u = Assert.Single(CashLevelSource.Collect([Entry("CashDispenser", DeviceClass.CashDispenser, Status(true, Unit(1, 800)))]));
        Assert.Equal(("CashDispenser", 1, 800, 2000, 100, 2000, "AED", 100L), (u.LogicalName, u.UnitNumber, u.Count, u.Capacity, u.LowThreshold, u.HighThreshold, u.Currency, u.FaceValue));
        Assert.Equal((int)DeviceClass.CashDispenser, u.DeviceClass);
        Assert.Equal((int)CashState.Ok, u.CashState);
    }

    [Fact]
    public void Unknown_cash_is_never_reported_as_a_level()
    {
        Assert.Empty(CashLevelSource.Collect([Entry("D", DeviceClass.CashDispenser, Status(false, Unit(1, 0)))]));           // units could not be read
        Assert.Empty(CashLevelSource.Collect([Entry("D", DeviceClass.CashDispenser, Status(true, Unit(1, 500)), stale: true)]));   // old status
        Assert.Empty(CashLevelSource.Collect([Entry("D", DeviceClass.CashDispenser, null)]));
        Assert.Empty(CashLevelSource.Collect([Entry("P", DeviceClass.ReceiptPrinter, Status(true, Unit(1, 5)))]));
        Assert.Empty(CashLevelSource.Collect([Entry("D", DeviceClass.CashDispenser, Status(true, Unit(1, 5, max: 0), Unit(2, 5, state: CashState.NotConfigured)))]));
    }

    [Fact]
    public void A_bad_currency_is_dropped_and_the_low_threshold_stays_below_capacity()
    {
        var u = Assert.Single(CashLevelSource.Collect([Entry("D", DeviceClass.CashDispenser, Status(true, Unit(1, 50, max: 100, min: 500, cur: "dirham")))]));
        Assert.Null(u.Currency);
        Assert.True(u.LowThreshold < u.Capacity);
    }

    [Fact]
    public void Reports_are_offered_on_the_interval_and_not_again_once_delivered()
    {
        var clock = new ManualClock(T0);
        var reader = new FakeReader(Entry("D", DeviceClass.CashDispenser, Status(true, Unit(1, 800))));
        var src = new CashLevelSource(reader, Options.Create(new TransportOptions { CashReportInterval = TimeSpan.FromMinutes(5) }), clock);
        var first = src.NextReport(T0);
        Assert.NotNull(first);
        Assert.Null(src.NextReport(T0.AddSeconds(5)));                  // just offered: wait before offering it again
        Assert.NotNull(src.NextReport(T0.AddSeconds(31)));              // not delivered: offered again
        src.Delivered(first!);
        Assert.Null(src.NextReport(T0.AddMinutes(4)));
        Assert.NotNull(src.NextReport(T0.AddMinutes(5)));
        Assert.Null(new CashLevelSource(new FakeReader(), Options.Create(new TransportOptions()), clock).NextReport(T0));   // nothing readable: nothing offered
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeReader(params DeviceStateEntry[] entries) : IDeviceStateReader
    {
        public bool TryGet(string deviceId, out DeviceStateEntry entry)
        {
            entry = entries.FirstOrDefault(e => e.DeviceId == deviceId)!;
            return entry is not null;
        }

        public IReadOnlyList<DeviceStateEntry> GetAll() => entries;

        public IReadOnlyList<DeviceStateEntry> GetByAtm(string atmId) => entries;

        public IObservable<DeviceStateChange> Changes => throw new NotSupportedException();
    }

    private sealed class FakeClient : IIngestClient, ICashLevelClient
    {
        public Queue<HostSnapshotSendResult> Results { get; } = new();

        public List<(string Terminal, CashLevelReport Report)> Sent { get; } = [];

        public Task<HostSnapshotSendResult> SendCashLevelsAsync(string terminalId, CashLevelReport report, CancellationToken ct)
        {
            Sent.Add((terminalId, report));
            return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : new HostSnapshotSendResult(true));
        }

        public Task<SendResult> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct) => throw new NotSupportedException();

        public Task<HeartbeatSendResult> SendHeartbeatAsync(HeartbeatRequest request, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Source : ICashLevelSource
    {
        public CashLevelReport? Next { get; set; } = new(T0, [new CashUnitReportDto(2, "D", 1, 1, "AED", 100, 5, 10, 1, 10, 1)]);

        public int DeliveredCount { get; private set; }

        public CashLevelReport? NextReport(DateTimeOffset now) => Next;

        public void Delivered(CashLevelReport report) => DeliveredCount++;
    }

    private static CashLevelSender Sender(IIngestClient? c, Source s) =>
        new(() => c, s, Options.Create(new TransportOptions { TerminalId = " ATM1 " }), TimeProvider.System, NullLogger<CashLevelSender>.Instance);

    [Fact]
    public async Task The_sender_delivers_drops_refused_and_keeps_transient_failures()
    {
        var c = new FakeClient();
        var s = new Source();
        await Sender(c, s).SendOnceAsync(default);
        Assert.Equal("ATM1", Assert.Single(c.Sent).Terminal);
        Assert.Equal(1, s.DeliveredCount);
        c.Results.Enqueue(new HostSnapshotSendResult(false, true, "bad"));
        await Sender(c, s).SendOnceAsync(default);
        Assert.Equal(2, s.DeliveredCount);
        c.Results.Enqueue(new HostSnapshotSendResult(false, false, "503"));
        await Sender(c, s).SendOnceAsync(default);
        Assert.Equal(2, s.DeliveredCount);
        await Sender(c, new Source { Next = null }).SendOnceAsync(default);
        await Sender(new EventsOnlyClient(), s).SendOnceAsync(default);
        await Sender(null, s).SendOnceAsync(default);
        Assert.Equal(3, c.Sent.Count);
    }

    [Fact]
    public void Transport_options_reject_a_zero_cash_report_interval()
    {
        var o = new TransportOptions { Enabled = true, ServerUrl = "https://x", TerminalId = "T1", CertificateThumbprint = new string('A', 40), CashReportInterval = TimeSpan.Zero };
        Assert.Contains(o.Validate(), e => e.Contains("CashReportInterval", StringComparison.Ordinal));
    }
}
