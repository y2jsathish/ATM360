using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Atm360.Agent.Transport;
using Atm360.Api.Contracts;
using Atm360.Devices;
using Atm360.EventProcessing;
using Atm360.Monitoring;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Agent.Tests;

internal sealed class FakeIngestClient : IIngestClient
{
    public Queue<SendResult> Script { get; } = new();
    public List<IReadOnlyList<IngestEventDto>> Batches { get; } = [];
    public List<HeartbeatRequest> Heartbeats { get; } = [];
    public HeartbeatSendResult HeartbeatAnswer { get; set; } = new(true, null);

    public Task<SendResult> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct)
    {
        Batches.Add(events);
        var r = Script.Count > 0 ? Script.Dequeue() : new SendResult(SendOutcome.Ok, new IngestEventsResult(events.Count, 0, 0, events[^1].Sequence));
        if (r.Outcome == SendOutcome.Ok && r.Result is null)
        {
            r = r with { Result = new IngestEventsResult(events.Count, 0, 0, events[^1].Sequence) };
        }

        return Task.FromResult(r);
    }

    public Task<HeartbeatSendResult> SendHeartbeatAsync(HeartbeatRequest request, CancellationToken ct)
    {
        Heartbeats.Add(request);
        return Task.FromResult(HeartbeatAnswer);
    }
}

internal static class T
{
    public static AtmEvent Event(string type = "CashLow", SeverityLevel sev = SeverityLevel.Warning, DeviceState? state = null, string? device = "CashDispenser") => new()
    {
        EventId = Guid.NewGuid(),
        AtmId = "ATM1",
        DeviceId = device,
        DeviceClass = device is null ? null : DeviceClass.CashDispenser,
        EventClass = EventClass.Execute,
        EventType = type,
        Severity = sev,
        DeviceState = state,
        OccurredUtc = DateTimeOffset.UtcNow.AddSeconds(-5),
    };

    public static TransportOptions Options() => new()
    {
        Enabled = true, ServerUrl = "https://server/", TerminalId = "ATM1", CertificateThumbprint = new string('A', 40),
        BatchSize = 10, PollInterval = TimeSpan.FromMilliseconds(1), BackoffInitial = TimeSpan.FromMilliseconds(1), BackoffMax = TimeSpan.FromMilliseconds(4),
        RefusedRetryInterval = TimeSpan.FromMilliseconds(1), HeartbeatInterval = TimeSpan.FromMilliseconds(10),
    };

    public static OutboxService Outbox(IEventJournal j, ICheckpointStore c, IIngestClient? client, TransportStatus s, TransportOptions? o = null) =>
        new(j, c, () => client, Microsoft.Extensions.Options.Options.Create(o ?? Options()), s, TimeProvider.System, NullLogger<OutboxService>.Instance, () => 0.5);

    public static void Fill(IEventJournal j, int n)
    {
        for (var i = 0; i < n; i++)
        {
            j.Append(Event());
        }
    }
}

public class TransportOptionsTests
{
    [Fact]
    public void Disabled_options_need_nothing() => Assert.Empty(new TransportOptions().Validate());

    [Fact]
    public void A_complete_set_is_valid() => Assert.Empty(T.Options().Validate());

    [Theory]
    [InlineData("ServerUrl", "http://server/")]
    [InlineData("ServerUrl", "not a url")]
    [InlineData("ServerUrl", "")]
    [InlineData("TerminalId", "")]
    [InlineData("TerminalId", "THIS-TERMINAL-ID-IS-FAR-TOO-LONG-FOR-THE-SERVER")]
    [InlineData("CertificateThumbprint", "1234")]
    [InlineData("CertificateStoreLocation", "Nowhere")]
    [InlineData("CertificateStoreName", "Nothing")]
    [InlineData("BatchSize", "0")]
    [InlineData("BatchSize", "5000")]
    public void Each_bad_value_is_reported(string property, string value)
    {
        var o = T.Options();
        var p = typeof(TransportOptions).GetProperty(property)!;
        p.SetValue(o, p.PropertyType == typeof(int) ? int.Parse(value) : value);
        Assert.Single(o.Validate());
    }

    [Fact]
    public void Non_positive_intervals_and_inverted_backoff_are_reported()
    {
        var o = T.Options();
        o.PollInterval = TimeSpan.Zero;
        o.BackoffMax = TimeSpan.FromMilliseconds(0.5);
        o.BackoffInitial = TimeSpan.FromSeconds(1);
        Assert.Equal(2, o.Validate().Count);
    }

    [Fact]
    public void A_thumbprint_pasted_from_the_certificate_dialog_is_cleaned()
    {
        var pasted = "‎" + string.Join(" ", Enumerable.Repeat("ab12cd34ef", 4));
        Assert.Equal(40, TransportOptions.CleanThumbprint(pasted).Length);
        var o = T.Options();
        o.CertificateThumbprint = pasted;
        Assert.Empty(o.Validate());
    }
}

public class BackoffTests
{
    [Fact]
    public void The_ceiling_doubles_to_the_cap_and_resets()
    {
        var b = new Backoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8), () => 1.0);
        Assert.Equal([1, 2, 4, 8, 8], Enumerable.Range(0, 5).Select(_ => (int)b.Next().TotalSeconds).ToArray());
        b.Reset();
        Assert.Equal(1, (int)b.Next().TotalSeconds);
    }

    [Fact]
    public void Jitter_spreads_the_wait_between_zero_and_the_ceiling()
    {
        var low = new Backoff(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), () => 0.0).Next();
        var half = new Backoff(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), () => 0.5).Next();
        Assert.True(low <= TimeSpan.FromMilliseconds(1));
        Assert.Equal(5, (int)half.TotalSeconds);
    }

    [Fact]
    public void Real_randomness_stays_within_bounds()
    {
        var b = new Backoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        Assert.All(Enumerable.Range(0, 200), _ => Assert.InRange(b.Next(), TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(1)));
    }
}

public class CheckpointTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "atm360-cp-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Round_trip_replace_and_no_temporary_file_left()
    {
        var s = new FileCheckpointStore(Path.Combine(_dir, "sub", "cp"));
        Assert.Equal(0, s.Load());
        s.Save(41);
        s.Save(42);
        Assert.Equal(42, new FileCheckpointStore(Path.Combine(_dir, "sub", "cp")).Load());
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "sub")));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("-5")]
    [InlineData("")]
    public void A_damaged_file_means_start_from_the_beginning(string content)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "cp"), content);
        Assert.Equal(0, new FileCheckpointStore(Path.Combine(_dir, "cp")).Load());
    }
}

public class MapperTests
{
    [Fact]
    public void Fields_map_with_server_numbering()
    {
        var e = (T.Event("DoorOpened", SeverityLevel.Critical, DeviceState.HardwareError) with { Sequence = 7, IsReplay = true, CorrelationKey = "c1" });
        var d = EventMapper.ToDto(e);
        Assert.Equal((7L, "DoorOpened", 5, 5, (int)EventClass.Execute, true, "c1"), (d.Sequence, d.EventType, d.Severity, d.DeviceState, d.EventClass, d.IsReplay, d.CorrelationKey));
        Assert.Equal("CashDispenser", d.DeviceId);
        Assert.Equal("CashDispenser", d.DeviceClass);
        Assert.Null(d.Attributes);
    }

    [Fact]
    public void Severity_and_device_state_numbers_match_the_servers_reference_names()
    {
        foreach (SeverityLevel s in Enum.GetValues<SeverityLevel>())
        {
            Assert.Equal(s.ToString(), RefNames.SeverityLevel.Name((byte)EventMapper.ToDto(T.Event(sev: s)).Severity));
        }

        foreach (DeviceState s in Enum.GetValues<DeviceState>())
        {
            Assert.Equal(s.ToString(), RefNames.DeviceState.Name((byte)EventMapper.ToDto(T.Event(state: s)).DeviceState!.Value));
        }

        foreach (EventClass c in Enum.GetValues<EventClass>())
        {
            Assert.Equal(c.ToString(), RefNames.EventClass.Name((byte)(int)c));
        }
    }

    [Fact]
    public void Attributes_and_missing_device_are_carried()
    {
        var e = T.Event(device: null) with { Attributes = new Dictionary<string, string> { ["unit"] = "1" } };
        var d = EventMapper.ToDto(e);
        Assert.Equal("1", d.Attributes!["unit"]);
        Assert.Null(d.DeviceId);
        Assert.Null(d.DeviceClass);
    }
}

public class OutboxTests
{
    [Fact]
    public async Task A_good_send_advances_and_saves_the_checkpoint()
    {
        using var j = new InMemoryEventJournal();
        T.Fill(j, 25);
        var cp = new InMemoryCheckpointStore();
        var client = new FakeIngestClient();
        var s = new TransportStatus();
        var o = T.Outbox(j, cp, client, s);
        var acked = await o.StepAsync(0, default);
        Assert.Equal(10, acked);
        Assert.Equal(10, cp.Load());
        Assert.Equal([1L, 10L], [client.Batches[0][0].Sequence, client.Batches[0][^1].Sequence]);
        Assert.Equal(10, s.Snapshot().Sent);
        Assert.Equal(15, s.Snapshot().Backlog);
        acked = await o.StepAsync(acked, default);
        acked = await o.StepAsync(acked, default);
        Assert.Equal(25, acked);
        Assert.Equal(0, s.Snapshot().Backlog);
    }

    [Fact]
    public async Task A_transient_failure_resends_the_same_batch_and_never_advances()
    {
        using var j = new InMemoryEventJournal();
        T.Fill(j, 3);
        var cp = new InMemoryCheckpointStore();
        var client = new FakeIngestClient();
        client.Script.Enqueue(new SendResult(SendOutcome.Transient, Message: "503"));
        client.Script.Enqueue(new SendResult(SendOutcome.Transient, Message: "timeout"));
        var s = new TransportStatus();
        var o = T.Outbox(j, cp, client, s);
        var a = await o.StepAsync(0, default);
        Assert.Equal(0, a);
        Assert.Equal(TransportState.Backoff, s.Snapshot().State);
        a = await o.StepAsync(a, default);
        Assert.Equal(0, a);
        Assert.Equal(2, s.Snapshot().ConsecutiveFailures);
        a = await o.StepAsync(a, default);
        Assert.Equal(3, a);
        Assert.Equal(0, s.Snapshot().ConsecutiveFailures);
        Assert.All(client.Batches, b => Assert.Equal([1L, 2L, 3L], b.Select(x => x.Sequence).ToArray()));
    }

    [Fact]
    public async Task Duplicates_and_quarantined_events_still_count_as_delivered()
    {
        using var j = new InMemoryEventJournal();
        T.Fill(j, 4);
        var client = new FakeIngestClient();
        client.Script.Enqueue(new SendResult(SendOutcome.Ok, new IngestEventsResult(1, 2, 1, 4)));
        var s = new TransportStatus();
        var a = await T.Outbox(j, new InMemoryCheckpointStore(), client, s).StepAsync(0, default);
        Assert.Equal(4, a);
        var snap = s.Snapshot();
        Assert.Equal((1L, 2L, 1L), (snap.Sent, snap.Duplicates, snap.Quarantined));
    }

    [Fact]
    public async Task A_rejected_batch_is_halved_until_the_bad_event_is_found_and_skipped()
    {
        using var j = new InMemoryEventJournal();
        T.Fill(j, 8);
        var cp = new InMemoryCheckpointStore();
        var client = new RejectingClient(badSequence: 3);
        var s = new TransportStatus();
        var o = T.Outbox(j, cp, client, s, new TransportOptions { Enabled = true, BatchSize = 8, PollInterval = TimeSpan.FromMilliseconds(1), BackoffInitial = TimeSpan.FromMilliseconds(1), BackoffMax = TimeSpan.FromMilliseconds(2) });
        long a = 0;
        for (var i = 0; i < 30 && a < 8; i++)
        {
            a = await o.StepAsync(a, default);
        }

        Assert.Equal(8, a);
        Assert.Equal(1, s.Snapshot().Rejected);
        Assert.Equal([1L, 2L, 4L, 5L, 6L, 7L, 8L], client.Accepted.OrderBy(x => x).ToArray());   // everything except the bad one
    }

    private sealed class RejectingClient(long badSequence) : IIngestClient
    {
        public List<long> Accepted { get; } = [];

        public Task<SendResult> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct)
        {
            if (events.Any(e => e.Sequence == badSequence))
            {
                return Task.FromResult(new SendResult(SendOutcome.Rejected, Message: "400"));
            }

            Accepted.AddRange(events.Select(e => e.Sequence));
            return Task.FromResult(new SendResult(SendOutcome.Ok, new IngestEventsResult(events.Count, 0, 0, events[^1].Sequence)));
        }

        public Task<HeartbeatSendResult> SendHeartbeatAsync(HeartbeatRequest request, CancellationToken ct) => Task.FromResult(new HeartbeatSendResult(true, null));
    }

    [Fact]
    public async Task A_refusal_holds_position_reports_unhealthy_state_and_keeps_every_event()
    {
        using var j = new InMemoryEventJournal();
        T.Fill(j, 5);
        var client = new FakeIngestClient();
        client.Script.Enqueue(new SendResult(SendOutcome.Refused, Message: "403 Forbidden"));
        var s = new TransportStatus();
        var a = await T.Outbox(j, new InMemoryCheckpointStore(), client, s).StepAsync(0, default);
        Assert.Equal(0, a);
        Assert.Equal(TransportState.Refused, s.Snapshot().State);
        Assert.Equal(5, s.Snapshot().Backlog);
    }

    [Fact]
    public async Task A_missing_certificate_is_a_state_not_a_crash()
    {
        using var j = new InMemoryEventJournal();
        T.Fill(j, 2);
        var s = new TransportStatus();
        var a = await T.Outbox(j, new InMemoryCheckpointStore(), null, s).StepAsync(0, default);
        Assert.Equal(0, a);
        Assert.Equal(TransportState.CertificateProblem, s.Snapshot().State);
    }

    [Fact]
    public async Task Events_trimmed_from_the_journal_before_sending_are_counted_as_lost_and_the_sender_moves_on()
    {
        using var j = new InMemoryEventJournal(capacity: 20);
        T.Fill(j, 40);   // trimming is lazy (capacity plus slack): the first 17 events are gone
        var cp = new InMemoryCheckpointStore();
        var s = new TransportStatus();
        var client = new FakeIngestClient();
        var o = T.Outbox(j, cp, client, s);
        long a = 0;
        for (var i = 0; i < 5 && a < 40; i++)
        {
            a = await o.StepAsync(a, default);
        }

        Assert.Equal(40, a);
        Assert.Equal(17, s.Snapshot().Lost);
        Assert.Equal(18, client.Batches[0][0].Sequence);
        Assert.Equal(40, cp.Load());
    }

    [Fact]
    public async Task A_checkpoint_ahead_of_a_restarted_in_memory_journal_is_reset_so_new_events_are_not_skipped()
    {
        using var j = new InMemoryEventJournal();
        T.Fill(j, 3);   // journal restarted: last sequence 3, but we had acknowledged 500 before
        var cp = new InMemoryCheckpointStore(500);
        var client = new FakeIngestClient();
        var o = T.Outbox(j, cp, client, new TransportStatus());
        using var cts = new CancellationTokenSource();
        await o.StartAsync(cts.Token);
        await Eventually(() => client.Batches.Count > 0);
        await o.StopAsync(default);
        Assert.Equal([1L, 2L, 3L], client.Batches[0].Select(e => e.Sequence).ToArray());
        Assert.Equal(3, cp.Load());
    }

    [Fact]
    public async Task A_running_sender_resumes_from_the_saved_checkpoint_after_a_restart()
    {
        using var j = new InMemoryEventJournal();
        T.Fill(j, 6);
        var cp = new InMemoryCheckpointStore(4);
        var client = new FakeIngestClient();
        var o = T.Outbox(j, cp, client, new TransportStatus());
        await o.StartAsync(default);
        await Eventually(() => client.Batches.Count > 0);
        await o.StopAsync(default);
        Assert.Equal([5L, 6L], client.Batches[0].Select(e => e.Sequence).ToArray());
    }

    [Fact]
    public async Task New_events_appended_while_running_are_picked_up()
    {
        using var j = new InMemoryEventJournal();
        var client = new FakeIngestClient();
        var o = T.Outbox(j, new InMemoryCheckpointStore(), client, new TransportStatus());
        await o.StartAsync(default);
        await Task.Delay(30);
        T.Fill(j, 2);
        await Eventually(() => client.Batches.Sum(b => b.Count) >= 2);
        await o.StopAsync(default);
        Assert.Equal(2, client.Batches.Sum(b => b.Count));
    }

    internal static async Task Eventually(Func<bool> condition, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(5);
        }

        Assert.True(condition(), "condition not met in time");
    }
}

public class HeartbeatAndHealthTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task A_heartbeat_carries_sequence_backlog_and_session_and_measures_the_clock_offset()
    {
        using var j = new InMemoryEventJournal();
        T.Fill(j, 9);
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var client = new FakeIngestClient { HeartbeatAnswer = new HeartbeatSendResult(true, now.AddMilliseconds(250)) };
        var status = new TransportStatus();
        status.Update(s => s with { Backlog = 4 });
        var hb = new HeartbeatSender(() => client, j, Options.Create(T.Options()), status, new FixedClock(now), NullLogger<HeartbeatSender>.Instance);
        await hb.SendOnceAsync(default);
        var sent = Assert.Single(client.Heartbeats);
        Assert.Equal(("ATM1", 9L, 4), (sent.TerminalId, sent.Sequence, sent.BufferedEventCount));
        Assert.NotNull(sent.SessionId);
        Assert.Equal(250, status.Snapshot().ClockOffsetMs);
        await hb.SendOnceAsync(default);
        Assert.Equal(250, client.Heartbeats[1].ClockOffsetMs);
        Assert.Equal(client.Heartbeats[0].SessionId, client.Heartbeats[1].SessionId);
    }

    [Fact]
    public async Task A_failed_heartbeat_changes_nothing_and_does_not_throw()
    {
        using var j = new InMemoryEventJournal();
        var client = new FakeIngestClient { HeartbeatAnswer = new HeartbeatSendResult(false, null, "down") };
        var status = new TransportStatus();
        var hb = new HeartbeatSender(() => client, j, Options.Create(T.Options()), status, TimeProvider.System, NullLogger<HeartbeatSender>.Instance);
        await hb.SendOnceAsync(default);
        Assert.Null(status.Snapshot().ClockOffsetMs);
        var none = new HeartbeatSender(() => null, j, Options.Create(T.Options()), status, TimeProvider.System, NullLogger<HeartbeatSender>.Instance);
        await none.SendOnceAsync(default);
    }

    private static async Task<HealthCheckResult> Check(TransportSnapshot s, DateTimeOffset? now = null)
    {
        var status = new TransportStatus();
        status.Update(_ => s);
        var check = new TransportHealthCheck(status, Options.Create(T.Options()), new FixedClock(now ?? DateTimeOffset.UtcNow));
        return await check.CheckHealthAsync(new HealthCheckContext());
    }

    private static TransportSnapshot Snap(TransportState state = TransportState.Idle, long backlog = 0, DateTimeOffset? last = null, int fails = 0, string? err = null, long lost = 0, DateTimeOffset? cert = null) =>
        new(state, 0, backlog, last, fails, err, 0, 0, 0, 0, lost, cert, null);

    [Fact]
    public async Task Caught_up_is_healthy()
    {
        Assert.Equal(HealthStatus.Healthy, (await Check(Snap(last: DateTimeOffset.UtcNow))).Status);
        Assert.Equal(HealthStatus.Healthy, (await Check(Snap(backlog: 50, last: DateTimeOffset.UtcNow))).Status);   // draining normally
    }

    [Fact]
    public async Task An_outage_is_degraded_not_unhealthy_once_it_lasts()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(HealthStatus.Healthy, (await Check(Snap(TransportState.Backoff, 5, now.AddMinutes(-1), fails: 3, err: "x"), now)).Status);   // short blip
        Assert.Equal(HealthStatus.Degraded, (await Check(Snap(TransportState.Backoff, 5, now.AddMinutes(-30), fails: 40, err: "timeout"), now)).Status);
    }

    [Fact]
    public async Task A_refused_agent_and_a_bad_certificate_are_unhealthy()
    {
        Assert.Equal(HealthStatus.Unhealthy, (await Check(Snap(TransportState.Refused, 5, err: "403"))).Status);
        Assert.Equal(HealthStatus.Unhealthy, (await Check(Snap(TransportState.CertificateProblem, err: "expired"))).Status);
    }

    [Fact]
    public async Task Lost_events_and_an_expiring_certificate_are_degraded()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(HealthStatus.Degraded, (await Check(Snap(last: now, lost: 3), now)).Status);
        Assert.Equal(HealthStatus.Degraded, (await Check(Snap(last: now, cert: now.AddDays(10)), now)).Status);
        Assert.Equal(HealthStatus.Healthy, (await Check(Snap(last: now, cert: now.AddDays(200)), now)).Status);
    }
}

public sealed class CertificateTests : IDisposable
{
    private readonly List<X509Certificate2> _added = [];

    private X509Certificate2 Install(string cn, DateTimeOffset notBefore, DateTimeOffset notAfter, bool withKey = true)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = req.CreateSelfSigned(notBefore, notAfter);
        var stored = withKey ? X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.PersistKeySet) : X509CertificateLoader.LoadCertificate(created.Export(X509ContentType.Cert));
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(stored);
        _added.Add(stored);
        return stored;
    }

    public void Dispose()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        foreach (var c in _added)
        {
            store.Remove(c);
            c.Dispose();
        }
    }

    private static TransportOptions Opts(string thumb) => new() { Enabled = true, ServerUrl = "https://s/", TerminalId = "ATM1", CertificateThumbprint = thumb, CertificateStoreLocation = "CurrentUser" };

    [Fact]
    public void A_valid_certificate_is_found_by_a_thumbprint_pasted_with_spaces_and_the_invisible_mark()
    {
        var c = Install("ATM1", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(100));
        var pasted = "‎" + string.Join(" ", Enumerable.Range(0, c.Thumbprint.Length / 4).Select(i => c.Thumbprint.Substring(i * 4, 4))).ToLowerInvariant();
        var loaded = ClientCertificate.Load(Opts(pasted), TimeProvider.System);
        Assert.Equal(c.Thumbprint, loaded.Thumbprint);
        Assert.True(loaded.HasPrivateKey);
    }

    [Fact]
    public void Missing_expired_not_yet_valid_and_keyless_certificates_each_give_a_specific_message()
    {
        Assert.Contains("No certificate", Assert.Throws<CertificateProblem>(() => ClientCertificate.Load(Opts(new string('1', 40)), TimeProvider.System)).Message);
        var expired = Install("old", DateTimeOffset.UtcNow.AddDays(-100), DateTimeOffset.UtcNow.AddDays(-1));
        Assert.Contains("expired", Assert.Throws<CertificateProblem>(() => ClientCertificate.Load(Opts(expired.Thumbprint), TimeProvider.System)).Message);
        var future = Install("new", DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow.AddDays(100));
        Assert.Contains("not valid until", Assert.Throws<CertificateProblem>(() => ClientCertificate.Load(Opts(future.Thumbprint), TimeProvider.System)).Message);
        var keyless = Install("nokey", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(100), withKey: false);
        Assert.Contains("private key", Assert.Throws<CertificateProblem>(() => ClientCertificate.Load(Opts(keyless.Thumbprint), TimeProvider.System)).Message);
    }

    [Theory]
    [InlineData(null, X509RevocationMode.Online)]
    [InlineData("Online", X509RevocationMode.Online)]
    [InlineData("nocheck", X509RevocationMode.NoCheck)]
    [InlineData("Offline", X509RevocationMode.Offline)]
    [InlineData("nonsense", X509RevocationMode.Online)]
    public void Revocation_mode_defaults_to_online_and_unknown_values_stay_strict(string? value, X509RevocationMode expected) =>
        Assert.Equal(expected, ClientCertificate.ParseRevocationMode(value));

    [Fact]
    public void Revocation_check_is_validated_and_defaults_to_online()
    {
        var o = Opts("AB".PadRight(40, 'C'));
        Assert.Equal("Online", o.RevocationCheck);
        o.RevocationCheck = "NoCheck";
        Assert.DoesNotContain(o.Validate(), e => e.Contains("RevocationCheck"));
        o.RevocationCheck = "maybe";
        Assert.Contains(o.Validate(), e => e.Contains("RevocationCheck"));
    }

    [Fact]
    public void The_http_client_is_built_for_the_server_address_with_the_timeout()
    {
        var c = Install("ATM1", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(100));
        var o = Opts(c.Thumbprint);
        o.RequestTimeout = TimeSpan.FromSeconds(7);
        using var http = ClientCertificate.CreateHttpClient(o, c);
        Assert.Equal("https://s/", http.BaseAddress!.ToString());
        Assert.Equal(TimeSpan.FromSeconds(7), http.Timeout);
    }
}

public class TransportCompositionTests
{
    private static Microsoft.Extensions.Configuration.IConfiguration Config(params (string, string)[] kv) =>
        new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(kv.Select(k => new KeyValuePair<string, string?>(k.Item1, k.Item2))).Build();

    [Fact]
    public void Disabled_registers_nothing()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Assert.False(services.AddAtm360Transport(Config(), Path.GetTempPath()));
        Assert.Empty(services);
    }

    [Fact]
    public void Enabled_registers_the_sender_the_heartbeat_and_a_health_check()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var cfg = Config(("Transport:Enabled", "true"), ("Transport:ServerUrl", "https://s/"), ("Transport:TerminalId", "ATM1"), ("Transport:CertificateThumbprint", new string('a', 40)));
        Assert.True(services.AddAtm360Transport(cfg, Path.GetTempPath()));
        Assert.Contains(services, d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
        Assert.True(services.Count(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)) >= 2);
        Assert.Contains(services, d => d.ServiceType == typeof(ITransportStatus));
    }

    [Fact]
    public void The_agents_configuration_validator_reports_transport_problems()
    {
        var cfg = Config(("Transport:Enabled", "true"), ("Transport:ServerUrl", "http://insecure/"), ("Agent:DataDirectory", Path.GetTempPath()));
        var errors = Atm360.Agent.ConfigurationValidator.Validate(cfg);
        Assert.Contains(errors, e => e.Contains("Transport:ServerUrl"));
        Assert.Contains(errors, e => e.Contains("Transport:TerminalId"));
        Assert.Contains(errors, e => e.Contains("Transport:CertificateThumbprint"));
    }
}
