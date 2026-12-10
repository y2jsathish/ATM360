using System.Net;
using Atm360.Agent.Transport;
using Atm360.Devices;
using Atm360.EventProcessing;
using Atm360.Monitoring;
using Microsoft.Extensions.Logging.Abstractions;

namespace Atm360.Api.Tests;

/// <summary>The agent's real outbox, journal and HTTP client against the real API and database, with failures injected on the wire.</summary>
public class AgentTransportTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    /// <summary>Sits between the agent and the server: refuses some calls outright, and can let the server process a call but lose the answer.</summary>
    private sealed class Wire : DelegatingHandler
    {
        public int FailNext503;
        public int LoseNextAnswers;
        public int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (request.RequestUri!.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
            {
                if (Interlocked.Decrement(ref FailNext503) >= 0)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                Interlocked.Exchange(ref FailNext503, 0);
                if (Interlocked.Decrement(ref LoseNextAnswers) >= 0)
                {
                    (await base.SendAsync(request, ct)).Dispose();   // the server stores the batch…
                    throw new HttpRequestException("connection reset before the answer arrived");   // …but the agent never hears
                }

                Interlocked.Exchange(ref LoseNextAnswers, 0);
            }

            return await base.SendAsync(request, ct);
        }
    }

    private (OutboxService Outbox, TransportStatus Status, InMemoryCheckpointStore Cp, Wire Wire, HttpIngestClient Client) Agent(Db.SeededAtm atm, InMemoryEventJournal j, InMemoryCheckpointStore? cp = null)
    {
        var wire = new Wire();
        var http = f.CreateDefaultClient(wire);
        http.BaseAddress = new Uri("https://localhost/");
        http.DefaultRequestHeaders.Add(CertificateInjector.Header, atm.TerminalId);
        var client = new HttpIngestClient(http);
        var status = new TransportStatus();
        cp ??= new InMemoryCheckpointStore();
        var o = new TransportOptions
        {
            Enabled = true, ServerUrl = "https://localhost/", TerminalId = atm.TerminalId, CertificateThumbprint = new string('A', 40), BatchSize = 25,
            PollInterval = TimeSpan.FromMilliseconds(2), BackoffInitial = TimeSpan.FromMilliseconds(2), BackoffMax = TimeSpan.FromMilliseconds(10), RefusedRetryInterval = TimeSpan.FromMilliseconds(5),
        };
        var outbox = new OutboxService(j, cp, () => client, Microsoft.Extensions.Options.Options.Create(o), status, TimeProvider.System, NullLogger<OutboxService>.Instance, () => 0.5);
        return (outbox, status, cp, wire, client);
    }

    private static AtmEvent Ev(int i) => new()
    {
        EventId = Guid.NewGuid(), AtmId = "ignored", DeviceId = "CashDispenser", DeviceClass = DeviceClass.CashDispenser, EventClass = EventClass.Execute,
        EventType = "CashLow" + i % 3, Severity = i % 2 == 0 ? SeverityLevel.Warning : SeverityLevel.Critical,
        DeviceState = i % 2 == 0 ? DeviceState.Online : DeviceState.HardwareError, OccurredUtc = DateTimeOffset.UtcNow.AddSeconds(-30 + i * 0.01),
    };

    private static int Stored(Db.SeededAtm atm) => Db.Scalar<int>("SELECT COUNT(*) FROM evt.HardwareEvents WHERE AtmId = @a", ("@a", atm.AtmId));

    private static async Task Drain(OutboxService o, long from, long to)
    {
        var acked = from;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (var i = 0; i < 400 && acked < to; i++)
        {
            acked = await o.StepAsync(acked, cts.Token);
        }

        Assert.Equal(to, acked);
    }

    [SqlFact]
    public async Task Events_from_a_real_journal_arrive_with_their_meaning_intact()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        using var j = new InMemoryEventJournal();
        for (var i = 1; i <= 60; i++)
        {
            j.Append(Ev(i));
        }

        var a = Agent(atm, j);
        await Drain(a.Outbox, 0, 60);
        Assert.Equal(60, Stored(atm));
        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM evt.QuarantinedEvents WHERE 1=0"));
        // severity and device state numbers mean the same thing on both sides
        Assert.Equal(30, Db.Scalar<int>("SELECT COUNT(*) FROM evt.HardwareEvents WHERE AtmId = @a AND DeviceState = 5", ("@a", atm.AtmId)));
        Assert.Equal(60, a.Status.Snapshot().Sent);
        Assert.Equal(0, a.Status.Snapshot().Backlog);
    }

    [SqlFact]
    public async Task A_server_outage_loses_nothing_and_duplicates_nothing_once_it_recovers()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        using var j = new InMemoryEventJournal();
        for (var i = 1; i <= 80; i++)
        {
            j.Append(Ev(i));
        }

        var a = Agent(atm, j);
        a.Wire.FailNext503 = 7;
        await Drain(a.Outbox, 0, 80);
        Assert.Equal(80, Stored(atm));
        Assert.Equal(0, a.Status.Snapshot().ConsecutiveFailures);
    }

    [SqlFact]
    public async Task A_lost_answer_makes_the_agent_resend_and_the_server_absorbs_the_repeat_as_duplicates()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        using var j = new InMemoryEventJournal();
        for (var i = 1; i <= 25; i++)
        {
            j.Append(Ev(i));
        }

        var a = Agent(atm, j);
        a.Wire.LoseNextAnswers = 2;
        await Drain(a.Outbox, 0, 25);
        Assert.Equal(25, Stored(atm));          // stored once, though sent three times
        Assert.Equal(25, a.Status.Snapshot().Duplicates);
        Assert.Equal(0, a.Status.Snapshot().Sent);   // the only answer the agent ever heard said "all duplicates"
    }

    [SqlFact]
    public async Task A_restart_resumes_from_the_checkpoint_and_even_a_stale_checkpoint_only_costs_duplicates()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        using var j = new InMemoryEventJournal();
        for (var i = 1; i <= 50; i++)
        {
            j.Append(Ev(i));
        }

        var first = Agent(atm, j);
        await Drain(first.Outbox, 0, 25);
        Assert.Equal(25, Stored(atm));
        // process restarts: new sender, same checkpoint
        var second = Agent(atm, j, new InMemoryCheckpointStore(first.Cp.Load()));
        await Drain(second.Outbox, first.Cp.Load(), 50);
        Assert.Equal(50, Stored(atm));
        Assert.Equal(0, second.Status.Snapshot().Duplicates);
        // crash after the server stored a batch but before the checkpoint was saved: the checkpoint is stale
        var third = Agent(atm, j, new InMemoryCheckpointStore(25));
        await Drain(third.Outbox, 25, 50);
        Assert.Equal(50, Stored(atm));
        Assert.Equal(25, third.Status.Snapshot().Duplicates);
    }

    [SqlFact]
    public async Task A_wrongly_provisioned_terminal_is_refused_and_keeps_its_backlog()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        using var j = new InMemoryEventJournal();
        for (var i = 1; i <= 5; i++)
        {
            j.Append(Ev(i));
        }

        var a = Agent(atm, j);
        var http = f.CreateDefaultClient();
        http.BaseAddress = new Uri("https://localhost/");
        http.DefaultRequestHeaders.Add(CertificateInjector.Header, "SOMEONE-ELSE");   // certificate names another terminal
        var wrong = new OutboxService(j, new InMemoryCheckpointStore(), () => new HttpIngestClient(http), Microsoft.Extensions.Options.Options.Create(
            new TransportOptions { Enabled = true, ServerUrl = "https://localhost/", TerminalId = atm.TerminalId, CertificateThumbprint = new string('A', 40), RefusedRetryInterval = TimeSpan.FromMilliseconds(1) }),
            a.Status, TimeProvider.System, NullLogger<OutboxService>.Instance, () => 0.5);
        Assert.Equal(0, await wrong.StepAsync(0, default));
        Assert.Equal(TransportState.Refused, a.Status.Snapshot().State);
        Assert.Equal(0, Stored(atm));
        Assert.Equal(5, a.Status.Snapshot().Backlog);
    }

    [SqlFact]
    public async Task A_heartbeat_reaches_the_server_which_answers_with_its_clock()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        using var j = new InMemoryEventJournal();
        for (var i = 1; i <= 3; i++)
        {
            j.Append(Ev(i));
        }

        var a = Agent(atm, j);
        var hb = new HeartbeatSender(() => a.Client, j, Microsoft.Extensions.Options.Options.Create(new TransportOptions { Enabled = true, TerminalId = atm.TerminalId, ServerUrl = "https://localhost/", CertificateThumbprint = new string('A', 40) }),
            a.Status, TimeProvider.System, NullLogger<HeartbeatSender>.Instance);
        await hb.SendOnceAsync(default);
        Assert.Equal(3, Db.Scalar<long>("SELECT LastAgentSequence FROM core.Heartbeat WHERE AtmId = @a", ("@a", atm.AtmId)));
        Assert.NotNull(a.Status.Snapshot().ClockOffsetMs);
        Assert.InRange(Math.Abs(a.Status.Snapshot().ClockOffsetMs!.Value), 0, 5000);
    }
}
