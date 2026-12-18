using Atm360.Agent;
using Atm360.Agent.Transport;
using Atm360.Api.Contracts;
using Atm360.Devices;
using Atm360.Monitoring;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ATM.Agent.Tests;

public class CashAcceptorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);

    private static CashAcceptorUnit Unit(int n, int? count = 5, long? denom = 20, string? cur = "EUR", CassetteType type = CassetteType.Deposit, bool decoded = true, string? pid = "P1", int? min = 2) =>
        new() { LogicalNumber = n, PhysicalUnitId = pid, UnitType = type, Currency = cur, Denomination = denom, NoteCount = count, Minimum = min, Status = CashState.Ok, Decoded = decoded };

    private static DeviceStateEntry Entry(string id, DeviceClass cls, DeviceStatusSnapshot? status, bool stale = false) => new()
    {
        Descriptor = new DeviceDescriptor { DeviceId = id, LogicalName = id, DeviceClass = cls, AtmId = "ATM1" },
        Status = status,
        IsStale = stale,
        RegisteredUtc = T0,
    };

    private static CashAcceptorStatus Status(bool reported, params CashAcceptorUnit[] units) =>
        new() { DeviceClass = DeviceClass.CashAcceptor, State = DeviceState.Online, Vendor = VendorType.Unknown, ObservedUtc = T0, CashUnitsReported = reported, Units = units };

    [Fact]
    public void Units_are_mapped_with_the_device_id_and_unreported_values_stay_null()
    {
        var u = Assert.Single(CashAcceptorSource.Collect([Entry("DN200V-CIM", DeviceClass.CashAcceptor, Status(true, Unit(1, count: null, denom: null, cur: null)))]));
        Assert.Equal(("DN200V-CIM", 1, "P1", "CashIn"), (u.LogicalName, u.LogicalUnitNumber, u.PhysicalUnitId, u.UnitType));
        Assert.Null(u.Count);
        Assert.Null(u.Denomination);
        Assert.Null(u.Currency);
        Assert.Null(u.Capacity);   // a CIM reports none: never invented
        Assert.Equal((int)CashState.Ok, u.CashState);
    }

    [Fact]
    public void Nothing_unknown_is_reported_and_nothing_is_reported_as_zero()
    {
        Assert.Empty(CashAcceptorSource.Collect([Entry("C", DeviceClass.CashAcceptor, Status(false, Unit(1, 0)))]));                    // units were not read
        Assert.Empty(CashAcceptorSource.Collect([Entry("C", DeviceClass.CashAcceptor, Status(true, Unit(1)), stale: true)]));           // old status
        Assert.Empty(CashAcceptorSource.Collect([Entry("C", DeviceClass.CashAcceptor, null)]));
        Assert.Empty(CashAcceptorSource.Collect([Entry("D", DeviceClass.CashDispenser, Status(true, Unit(1)))]));                       // not a CIM
        Assert.Empty(CashAcceptorSource.Collect([Entry("C", DeviceClass.CashAcceptor, Status(true, Unit(1, decoded: false)))]));       // failed decoding
    }

    [Fact]
    public void Duplicates_bad_values_and_over_long_ids_are_dropped_not_sent_to_be_refused_as_a_whole()
    {
        var units = CashAcceptorSource.Collect([Entry("C", DeviceClass.CashAcceptor, Status(true,
            Unit(1), Unit(1, count: 99), Unit(2, denom: 5_000_000, cur: "euro", pid: new string('x', 40)), Unit(3, count: -4)))]);
        Assert.Equal([1, 2, 3], units.Select(x => x.LogicalUnitNumber));
        Assert.Equal(5, units[0].Count);                    // first of a duplicated number wins
        Assert.Null(units[1].Denomination);
        Assert.Null(units[1].Currency);
        Assert.Null(units[1].PhysicalUnitId);
        Assert.Null(units[2].Count);
    }

    [Theory]
    [InlineData(CassetteType.Deposit, "CashIn")]
    [InlineData(CassetteType.Recycle, "Recycle")]
    [InlineData(CassetteType.Retract, "Retract")]
    [InlineData(CassetteType.Reject, "Reject")]
    [InlineData(CassetteType.Coin, "Unknown")]
    [InlineData(CassetteType.Unknown, "Unknown")]
    public void Unit_types_use_the_servers_words_and_unknown_types_are_not_guessed(CassetteType type, string expected) => Assert.Equal(expected, CashAcceptorSource.UnitTypeName(type));

    [Fact]
    public void Off_by_default_and_the_source_label_is_only_sent_when_asked()
    {
        var reader = new FakeReader(Entry("C", DeviceClass.CashAcceptor, Status(true, Unit(1))));
        var clock = new ManualClock(T0);
        Assert.False(new TransportOptions().PublishCashAcceptorUnits);
        Assert.False(new TransportOptions().SendCashSource);
        Assert.Null(new CashAcceptorSource(reader, Options.Create(new TransportOptions()), clock).NextReport(T0));
        Assert.Null(new CashAcceptorSource(reader, Options.Create(new TransportOptions { PublishCashAcceptorUnits = true }), clock).NextReport(T0)!.Source);
        Assert.Equal("Live", new CashAcceptorSource(reader, Options.Create(new TransportOptions { PublishCashAcceptorUnits = true, SendCashSource = true }), clock).NextReport(T0)!.Source);
        var levels = new FakeReader(Entry("D", DeviceClass.CashDispenser, new CashDispenserStatus { DeviceClass = DeviceClass.CashDispenser, State = DeviceState.Online, Vendor = VendorType.Unknown, ObservedUtc = T0, UnitsReported = true, Units = [new() { Number = 1, Type = CassetteType.Dispense, Currency = "AED", Denomination = 100, Count = 5, Maximum = 10, Minimum = 1, State = CashState.Ok }] }));
        Assert.Null(new CashLevelSource(levels, Options.Create(new TransportOptions()), clock).NextReport(T0)!.Source);
        Assert.Equal("Live", new CashLevelSource(levels, Options.Create(new TransportOptions { SendCashSource = true }), clock).NextReport(T0)!.Source);
    }

    [Fact]
    public void Reports_follow_the_interval_and_are_offered_again_until_delivered()
    {
        var reader = new FakeReader(Entry("C", DeviceClass.CashAcceptor, Status(true, Unit(1))));
        var src = new CashAcceptorSource(reader, Options.Create(new TransportOptions { PublishCashAcceptorUnits = true, CashReportInterval = TimeSpan.FromMinutes(5) }), new ManualClock(T0));
        var first = src.NextReport(T0);
        Assert.NotNull(first);
        Assert.Null(src.NextReport(T0.AddSeconds(5)));
        Assert.NotNull(src.NextReport(T0.AddSeconds(31)));
        src.Delivered(first!);
        Assert.Null(src.NextReport(T0.AddMinutes(4)));
        Assert.NotNull(src.NextReport(T0.AddMinutes(5)));
    }

    private sealed class FakeClient : IIngestClient, ICashAcceptorClient
    {
        public Queue<HostSnapshotSendResult> Results { get; } = new();

        public List<(string Terminal, CashAcceptorReport Report)> Sent { get; } = [];

        public Task<HostSnapshotSendResult> SendCashAcceptorUnitsAsync(string terminalId, CashAcceptorReport report, CancellationToken ct)
        {
            Sent.Add((terminalId, report));
            return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : new HostSnapshotSendResult(true));
        }

        public Task<SendResult> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct) => throw new NotSupportedException();

        public Task<HeartbeatSendResult> SendHeartbeatAsync(HeartbeatRequest request, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Source : ICashAcceptorSource
    {
        public CashAcceptorReport? Next { get; set; } = new(T0, [new CashAcceptorUnitDto("C", 1, null, "CashIn", null, null, null, null, null, 1)]);

        public int DeliveredCount { get; private set; }

        public CashAcceptorReport? NextReport(DateTimeOffset now) => Next;

        public void Delivered(CashAcceptorReport report) => DeliveredCount++;
    }

    private static CashAcceptorSender Sender(IIngestClient? c, Source s, bool enabled = true) =>
        new(() => c, s, Options.Create(new TransportOptions { TerminalId = " ATM1 ", PublishCashAcceptorUnits = enabled }), TimeProvider.System, NullLogger<CashAcceptorSender>.Instance);

    [Fact]
    public async Task The_sender_sends_nothing_when_the_feature_is_off_and_handles_refusals_like_cash_levels()
    {
        var c = new FakeClient();
        var s = new Source();
        await Sender(c, s, enabled: false).SendOnceAsync(default);
        Assert.Empty(c.Sent);
        await Sender(c, s).SendOnceAsync(default);
        Assert.Equal("ATM1", Assert.Single(c.Sent).Terminal);
        Assert.Equal(1, s.DeliveredCount);
        c.Results.Enqueue(new HostSnapshotSendResult(false, true, "400"));
        await Sender(c, s).SendOnceAsync(default);
        Assert.Equal(2, s.DeliveredCount);                  // refused for good: dropped, the next report replaces it
        c.Results.Enqueue(new HostSnapshotSendResult(false, false, "503"));
        await Sender(c, s).SendOnceAsync(default);
        Assert.Equal(2, s.DeliveredCount);                  // transient: offered again
        await Sender(null, s).SendOnceAsync(default);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string? Path { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.AbsolutePath;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task The_http_client_posts_units_and_source_to_the_cash_unit_endpoint_and_omits_a_missing_source()
    {
        var h = new CaptureHandler();
        var client = new HttpIngestClient(new HttpClient(h) { BaseAddress = new Uri("https://server.example/") });
        var units = new[] { new CashAcceptorUnitDto("C", 1, null, "CashIn", null, null, 5, null, null, 1) };
        Assert.True((await client.SendCashAcceptorUnitsAsync("ATM1", new CashAcceptorReport(T0, units, "Live"), default)).Ok);
        Assert.Equal("/api/v1/ingest/cash-units", h.Path);
        Assert.Contains("\"source\":\"Live\"", h.Body);
        Assert.Contains("\"terminalId\":\"ATM1\"", h.Body);
        await client.SendCashAcceptorUnitsAsync("ATM1", new CashAcceptorReport(T0, units), default);
        Assert.DoesNotContain("\"source\":\"", h.Body);   // an agent with the flag off sends exactly what 0.3.x would have sent (null is omitted or null, never a value)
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
}
