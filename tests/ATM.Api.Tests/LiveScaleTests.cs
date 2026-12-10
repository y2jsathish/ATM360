using System.Net;
using Atm360.Api.Contracts;
using Atm360.Api.Hubs;
using Atm360.Api.Live;
using Atm360.Api.Security;
using Atm360.Api.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Tests;

public class LiveGroupsTests
{
    private static ScopeContext Scope(bool all = false, string[]? regions = null, byte[]? vendors = null) => new(all, regions ?? [], vendors ?? []);

    [Fact]
    public void An_event_goes_to_the_atm_region_vendor_region_and_vendor_and_fleet_groups()
    {
        Assert.Equal(["atm:T1", "region:DUBAI", "vendor:NCR", "rv:DUBAI|NCR", "fleet"], LiveGroups.ForEvent("t1", "Dubai", 2));
    }

    [Fact]
    public void An_alert_also_goes_to_the_alert_channels_and_a_critical_one_to_the_critical_channel()
    {
        var normal = LiveGroups.ForAlert("T1", "Dubai", 2, critical: false);
        Assert.Contains("alerts:fleet", normal);
        Assert.Contains("alerts:region:DUBAI", normal);
        Assert.Contains("alerts:vendor:NCR", normal);
        Assert.Contains("alerts:rv:DUBAI|NCR", normal);
        Assert.DoesNotContain("alerts:critical", normal);
        Assert.Contains("alerts:critical", LiveGroups.ForAlert("T1", "Dubai", 2, critical: true));
    }

    [Fact]
    public void Events_never_go_to_alert_channels()
    {
        Assert.DoesNotContain(LiveGroups.ForEvent("T1", "Dubai", 2), g => g.StartsWith("alerts:", StringComparison.Ordinal));
    }

    [Fact]
    public void Join_rules_follow_the_scope_so_no_group_carries_a_filter_it_cannot_apply()
    {
        var all = Scope(all: true);
        var region = Scope(regions: ["Dubai"]);
        var vendor = Scope(vendors: [2]);
        var both = Scope(regions: ["Dubai"], vendors: [2]);
        var none = Scope();

        Assert.True(LiveGroups.CanJoinFleet(all));
        Assert.All(new[] { region, vendor, both, none }, s => Assert.False(LiveGroups.CanJoinFleet(s)));

        Assert.True(LiveGroups.CanJoinRegion(all, "Anywhere"));
        Assert.True(LiveGroups.CanJoinRegion(region, "dubai"));
        Assert.False(LiveGroups.CanJoinRegion(region, "Abu Dhabi"));
        Assert.False(LiveGroups.CanJoinRegion(vendor, "Dubai"));      // a region group has no vendor filter
        Assert.False(LiveGroups.CanJoinRegion(both, "Dubai"));
        Assert.False(LiveGroups.CanJoinRegion(none, "Dubai"));

        Assert.True(LiveGroups.CanJoinVendor(all, 5));
        Assert.True(LiveGroups.CanJoinVendor(vendor, 2));
        Assert.False(LiveGroups.CanJoinVendor(vendor, 3));
        Assert.False(LiveGroups.CanJoinVendor(region, 2));            // a vendor group has no region filter
        Assert.False(LiveGroups.CanJoinVendor(both, 2));
        Assert.False(LiveGroups.CanJoinVendor(none, 2));

        Assert.True(LiveGroups.CanJoinRegionVendor(both, "Dubai", 2));
        Assert.False(LiveGroups.CanJoinRegionVendor(both, "Dubai", 3));
        Assert.False(LiveGroups.CanJoinRegionVendor(both, "Sharjah", 2));
        Assert.True(LiveGroups.CanJoinRegionVendor(region, "Dubai", 4));
        Assert.True(LiveGroups.CanJoinRegionVendor(vendor, "Sharjah", 2));
        Assert.False(LiveGroups.CanJoinRegionVendor(none, "Dubai", 2));
    }

    [Theory]
    [InlineData("fleet", true, "alerts:fleet")]
    [InlineData("critical", true, "alerts:critical")]
    [InlineData("region:Dubai", true, "alerts:region:DUBAI")]
    [InlineData("vendor:NCR", true, "alerts:vendor:NCR")]
    [InlineData("region:Dubai:vendor:DN", true, "alerts:rv:DUBAI|DIEBOLDNIXDORF")]
    [InlineData("region:Dubai:vendor:Nope", false, "")]
    [InlineData("region::vendor:NCR", false, "")]
    [InlineData("bogus", false, "")]
    [InlineData("", false, "")]
    public void Alert_channels_parse_and_are_authorised_against_an_unrestricted_scope(string channel, bool ok, string expected)
    {
        Assert.Equal(ok, LiveGroups.TryAlertChannel(Scope(all: true), channel, out var group));
        Assert.Equal(expected, group);
    }

    [Fact]
    public void A_restricted_scope_only_gets_the_channels_it_may_have()
    {
        var region = Scope(regions: ["Dubai"]);
        Assert.False(LiveGroups.TryAlertChannel(region, "fleet", out _));
        Assert.False(LiveGroups.TryAlertChannel(region, "critical", out _));
        Assert.False(LiveGroups.TryAlertChannel(region, "vendor:NCR", out _));
        Assert.True(LiveGroups.TryAlertChannel(region, "region:Dubai", out _));
        Assert.True(LiveGroups.TryAlertChannel(region, "region:Dubai:vendor:NCR", out _));
        Assert.False(LiveGroups.TryAlertChannel(region, "region:Sharjah", out _));
    }
}

public class LiveOptionsTests
{
    [Fact]
    public void The_defaults_are_a_valid_single_node_with_no_backplane()
    {
        var o = new LiveOptions();
        Assert.Equal(Backplane.None, o.Backplane);
        Assert.Empty(o.Validate());
    }

    [Fact]
    public void Each_backplane_names_what_it_is_missing()
    {
        Assert.Contains(new LiveOptions { Backplane = Backplane.Redis }.Validate(), m => m.Contains("Redis:ConnectionString", StringComparison.Ordinal));
        Assert.Contains(new LiveOptions { Backplane = Backplane.AzureSignalR }.Validate(), m => m.Contains("Azure:ConnectionString", StringComparison.Ordinal));
        Assert.Contains(new LiveOptions { Backplane = Backplane.RabbitMq }.Validate(), m => m.Contains("RabbitMq:Host", StringComparison.Ordinal));
        Assert.Empty(new LiveOptions { Backplane = Backplane.Redis, Redis = new RedisOptions { ConnectionString = "redis:6379" } }.Validate());
        Assert.Empty(new LiveOptions { Backplane = Backplane.RabbitMq, RabbitMq = new RabbitMqOptions { Host = "mq" } }.Validate());
    }

    [Fact]
    public void Presence_timing_is_bounded()
    {
        Assert.NotEmpty(new LiveOptions { Presence = new PresenceOptions { FlushInterval = TimeSpan.FromSeconds(1) } }.Validate());
        Assert.NotEmpty(new LiveOptions { Presence = new PresenceOptions { FlushInterval = TimeSpan.FromSeconds(30), StaleAfter = TimeSpan.FromSeconds(40) } }.Validate());
    }
}

public class ConnectionRegistryTests
{
    [Fact]
    public void It_tracks_connections_their_groups_and_removes_them_on_disconnect()
    {
        var r = new ConnectionRegistry(TimeProvider.System);
        r.Connected("c1", "olivia");
        r.Connected("c2", "omar");
        r.Joined("c1", "region:DUBAI");
        r.Joined("c1", "vendor:NCR");
        r.Joined("c2", "region:DUBAI");
        Assert.Equal(2, r.Count);
        Assert.Equal(2, r.GroupMembers("region:DUBAI"));
        r.Left("c2", "region:DUBAI");
        Assert.Equal(1, r.GroupMembers("region:DUBAI"));
        r.Disconnected("c1");
        Assert.Equal(1, r.Count);
        Assert.Equal(0, r.GroupMembers("vendor:NCR"));
        r.Joined("gone", "x");   // a late join for a connection that already left is ignored
        Assert.Equal(1, r.Count);
    }
}

/// <summary>The backplane switch builds the right SignalR machinery. Nothing connects: the Redis and Azure managers connect lazily.</summary>
public class BackplaneWiringTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static string Name(object o) => o.GetType().Name;

    [Fact]
    public void No_backplane_uses_the_default_in_process_manager()
    {
        using var scope = f.Services.CreateScope();
        Assert.Equal("DefaultHubLifetimeManager`1", Name(scope.ServiceProvider.GetRequiredService<HubLifetimeManager<DashboardHub>>()));
    }

    [Fact]
    public void The_redis_backplane_replaces_the_hub_lifetime_manager()
    {
        using var app = f.WithWebHostBuilder(b =>
        {
            b.UseSetting("Live:Backplane", "Redis");
            b.UseSetting("Live:Redis:ConnectionString", "localhost:6390,abortConnect=false");
        });
        Assert.Equal("RedisHubLifetimeManager`1", Name(app.Services.GetRequiredService<HubLifetimeManager<DashboardHub>>()));
    }

    [Fact]
    public void A_backplane_with_missing_settings_stops_the_host()
    {
        var ex = Assert.ThrowsAny<Exception>(() =>
        {
            using var app = f.WithWebHostBuilder(b => b.UseSetting("Live:Backplane", "Redis"));
            _ = app.Services;
        });
        Assert.Contains("Live:Redis:ConnectionString", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_rabbitmq_relay_is_registered_as_the_delivery_and_a_hosted_service()
    {
        using var app = f.WithWebHostBuilder(b =>
        {
            b.UseSetting("Live:Backplane", "RabbitMq");
            b.UseSetting("Live:RabbitMq:Host", "127.0.0.1");
            b.UseSetting("Live:RabbitMq:Port", "1");   // nothing listens: the relay must keep retrying without stopping the host
            b.UseSetting("Live:NodeName", "node-test");
        });
        Assert.IsType<RelayingDelivery>(app.Services.GetRequiredService<IHubDelivery>());
        Assert.Contains(app.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is RabbitMqRelay);
    }

    [Fact]
    public void Without_a_hub_on_the_node_a_backplane_still_gives_it_a_real_notifier()
    {
        using var none = f.WithWebHostBuilder(b => { b.UseSetting("Api:Features:DashboardHub", "false"); b.UseSetting("Api:Features:Ingest", "true"); });
        Assert.IsType<NullDashboardNotifier>(none.Services.GetRequiredService<IDashboardNotifier>());
        using var redis = f.WithWebHostBuilder(b =>
        {
            b.UseSetting("Api:Features:DashboardHub", "false");
            b.UseSetting("Live:Backplane", "Redis");
            b.UseSetting("Live:Redis:ConnectionString", "localhost:6390,abortConnect=false");
        });
        Assert.IsType<HubDashboardNotifier>(redis.Services.GetRequiredService<IDashboardNotifier>());
    }
}

public class LiveHubTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private HubConnection Connect(string token) => new HubConnectionBuilder()
        .WithUrl(new Uri(f.Server.BaseAddress, "/hubs/dashboard"), o =>
        {
            o.HttpMessageHandlerFactory = _ => f.Server.CreateHandler();
            o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
            o.AccessTokenProvider = () => Task.FromResult<string?>(token);
        })
        .Build();

    private static AlertDto Alert(string terminal, string severity) => new(Guid.NewGuid(), terminal, null, "CashLow", "Cash low", severity, "Open", null, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, null, null, null, "etag");

    private static async Task<bool> Got(TaskCompletionSource tcs, int ms = 1500) => await Task.WhenAny(tcs.Task, Task.Delay(ms)) == tcs.Task;

    [SqlFact]
    public async Task A_region_restricted_user_joins_the_region_and_vendor_group_but_not_the_vendor_group()
    {
        var atm = Db.SeedAtm(Db.Unique("L"), 2);
        await using var hub = Connect(ApiFactory.Token("v", ["Viewer"], regions: [atm.Region]));
        await hub.StartAsync();
        await hub.InvokeAsync("JoinRegionVendor", atm.Region, "NCR");
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinVendor", "NCR"));
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinRegionVendor", Db.Unique("OTHER"), "NCR"));
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinRegionVendor", atm.Region, "NoSuchVendor"));
    }

    [SqlFact]
    public async Task A_vendor_restricted_user_joins_the_vendor_group_for_all_regions_without_listing_atms()
    {
        var a = Db.SeedAtm(Db.Unique("L"), 2);
        var b = Db.SeedAtm(Db.Unique("L"), 2);
        var other = Db.SeedAtm(Db.Unique("L"), 3);
        var seen = new List<string>();
        var first = new TaskCompletionSource();
        await using var hub = Connect(ApiFactory.Token("v", ["Viewer"], vendors: ["NCR"]));
        hub.On<AtmStatusChangedDto>("AtmStatusChanged", c => { lock (seen) { seen.Add(c.TerminalId); } first.TrySetResult(); });
        await hub.StartAsync();
        await hub.InvokeAsync("JoinVendor", "NCR");
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinVendor", "Hyosung"));
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinRegion", a.Region));

        var notifier = f.Services.GetRequiredService<IDashboardNotifier>();
        AtmStatusChangedDto Change(string t, string r) => new(t, r, "Unknown", "Connected", "Unknown", "InService", null, null, DateTimeOffset.UtcNow);
        await notifier.AtmStatusChangedAsync(a.TerminalId, a.Region, 2, Change(a.TerminalId, a.Region), default);
        await notifier.AtmStatusChangedAsync(b.TerminalId, b.Region, 2, Change(b.TerminalId, b.Region), default);
        await notifier.AtmStatusChangedAsync(other.TerminalId, other.Region, 3, Change(other.TerminalId, other.Region), default);
        Assert.True(await Got(first));
        await Task.Delay(500);
        lock (seen)
        {
            Assert.Equal(new[] { a.TerminalId, b.TerminalId }.Order(), seen.Order());   // both NCR regions, never the Hyosung ATM
        }
    }

    [SqlFact]
    public async Task An_alert_channel_receives_alerts_but_not_events_or_status_changes()
    {
        var atm = Db.SeedAtm(Db.Unique("L"), 1);
        var alert = new TaskCompletionSource();
        var other = new TaskCompletionSource();
        await using var hub = Connect(ApiFactory.Token("s", ["Supervisor"], all: true));
        hub.On<AlertDto>("AlertChanged", _ => alert.TrySetResult());
        hub.On<List<EventDto>>("EventsAccepted", _ => other.TrySetResult());
        hub.On<AtmStatusChangedDto>("AtmStatusChanged", _ => other.TrySetResult());
        await hub.StartAsync();
        await hub.InvokeAsync("JoinAlertChannel", "critical");

        var notifier = f.Services.GetRequiredService<IDashboardNotifier>();
        await notifier.AlertChangedAsync(atm.TerminalId, atm.Region, 1, Alert(atm.TerminalId, "Minor"), default);
        Assert.False(await Got(alert, 700), "a minor alert is not on the critical channel");
        await notifier.EventsAcceptedAsync(atm.TerminalId, atm.Region, 1, [new EventDto(Guid.NewGuid(), atm.TerminalId, null, null, "DieboldNixdorf", "System", "X", "Info", null, DateTimeOffset.UtcNow, 1, false, null, null)], default);
        await notifier.AtmStatusChangedAsync(atm.TerminalId, atm.Region, 1, new AtmStatusChangedDto(atm.TerminalId, atm.Region, "Unknown", "Connected", "Unknown", "InService", null, null, DateTimeOffset.UtcNow), default);
        await notifier.AlertChangedAsync(atm.TerminalId, atm.Region, 1, Alert(atm.TerminalId, "Critical"), default);
        Assert.True(await Got(alert));
        Assert.False(await Got(other, 500), "events and status changes never go to an alert channel");
    }

    [SqlFact]
    public async Task A_restricted_user_cannot_join_the_fleet_critical_channel()
    {
        var atm = Db.SeedAtm(Db.Unique("L"));
        await using var hub = Connect(ApiFactory.Token("v", ["Viewer"], regions: [atm.Region]));
        await hub.StartAsync();
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinAlertChannel", "critical"));
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinAlertChannel", "fleet"));
        await hub.InvokeAsync("JoinAlertChannel", $"region:{atm.Region}");
    }

    [SqlFact]
    public async Task Presence_is_reported_to_the_database_and_served_to_a_supervisor_only()
    {
        var registry = f.Services.GetRequiredService<ConnectionRegistry>();
        var user = Db.Unique("pres");
        await using var hub = Connect(ApiFactory.Token(user, ["Viewer"], all: true));
        await hub.StartAsync();
        await hub.InvokeAsync("JoinFleet");
        Assert.Contains(registry.Snapshot(), c => c.User == user && c.Groups.Contains("fleet"));

        var reporter = new PresenceReporter(TestDb.ConnectionString!, registry, f.Services.GetRequiredService<IOptions<LiveOptions>>(), TimeProvider.System, NullLogger<PresenceReporter>.Instance);
        await reporter.ReportOnceAsync(default);
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM core.DashboardSession WHERE UserName = @u", ("@u", user)));

        var viewer = f.ClientFor("v", ["Viewer"], all: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/live/presence")).StatusCode);
        var sup = f.ClientFor("s", ["Supervisor"], all: true);
        var p = await (await sup.GetAsync("/api/v1/live/presence")).ReadAsync<PresenceDto>();
        Assert.Contains(user, p.Users);
        Assert.True(p.TotalConnections >= 1);

        await hub.StopAsync();
        await reporter.ReportOnceAsync(default);
        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM core.DashboardSession WHERE UserName = @u", ("@u", user)));
    }

    [SqlFact]
    public void The_session_procedure_replaces_a_nodes_rows_and_drops_stale_ones_from_any_node()
    {
        var node = Db.Unique("N");
        var crashed = Db.Unique("X");
        Db.Exec("INSERT core.DashboardSession (NodeName, ConnectionId, UserName, ConnectedUtc, LastSeenUtc, GroupCount) VALUES (@n, N'old', N'ghost', DATEADD(HOUR, -3, SYSUTCDATETIME()), DATEADD(HOUR, -2, SYSUTCDATETIME()), 0)", ("@n", crashed));
        Db.Exec("EXEC core.usp_ReportLiveSessions @NodeName = @n, @Json = @j", ("@n", node), ("@j", "[{\"i\":\"a\",\"u\":\"u1\",\"c\":\"2026-12-10T08:00:00Z\",\"g\":2},{\"i\":\"b\",\"u\":\"u2\",\"c\":\"2026-12-10T08:01:00Z\",\"g\":1}]"));
        Assert.Equal(2, Db.Scalar<int>("SELECT COUNT(*) FROM core.DashboardSession WHERE NodeName = @n", ("@n", node)));
        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM core.DashboardSession WHERE NodeName = @n", ("@n", crashed)));   // stale, removed by another node's report
        Db.Exec("EXEC core.usp_ReportLiveSessions @NodeName = @n, @Json = @j", ("@n", node), ("@j", "[{\"i\":\"b\",\"u\":\"u2\",\"c\":\"2026-12-10T08:01:00Z\",\"g\":4}]"));
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM core.DashboardSession WHERE NodeName = @n", ("@n", node)));
        Assert.Equal(4, Db.Scalar<int>("SELECT GroupCount FROM core.DashboardSession WHERE NodeName = @n", ("@n", node)));
        Db.Exec("EXEC core.usp_ReportLiveSessions @NodeName = @n, @Json = N'[]'", ("@n", node));
        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM core.DashboardSession WHERE NodeName = @n", ("@n", node)));
    }
}

/// <summary>Needs a RabbitMQ broker: set ATM360_TEST_RABBIT to host:port:user:password. Without it these skip.</summary>
public sealed class RabbitFactAttribute : FactAttribute
{
    public RabbitFactAttribute()
    {
        if (RabbitTestEnv.Options("x") is null)
        {
            Skip = "ATM360_TEST_RABBIT is not set.";
        }
    }
}

public static class RabbitTestEnv
{
    public static LiveOptions? Options(string node)
    {
        var v = Environment.GetEnvironmentVariable("ATM360_TEST_RABBIT");
        if (string.IsNullOrWhiteSpace(v))
        {
            return null;
        }

        var p = v.Split(':', 4);
        return new LiveOptions
        {
            Backplane = Backplane.RabbitMq,
            NodeName = node,
            RabbitMq = new RabbitMqOptions { Host = p[0], Port = int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture), UserName = p[2], Password = p[3], Exchange = "atm360.test." + Guid.NewGuid().ToString("N")[..8] },
        };
    }
}

public class RabbitRelayTests
{
    private sealed class Recorder : IHubDelivery
    {
        public List<(string Method, string[] Groups, string Json)> Got { get; } = [];

        public Task SendAsync(IReadOnlyList<string> groups, string method, object payload, CancellationToken ct)
        {
            lock (Got)
            {
                Got.Add((method, [.. groups], System.Text.Json.JsonSerializer.Serialize(payload)));
            }

            return Task.CompletedTask;
        }

        public int Count
        {
            get
            {
                lock (Got)
                {
                    return Got.Count;
                }
            }
        }
    }

    private static RabbitMqRelay Node(LiveOptions o, string name, Recorder rec, bool consume)
    {
        var copy = new LiveOptions { Backplane = o.Backplane, NodeName = name, RabbitMq = o.RabbitMq };
        return new RabbitMqRelay(Options.Create(copy), rec, consume, TimeProvider.System, NullLogger<RabbitMqRelay>.Instance);
    }

    private static async Task Until(Func<bool> condition, int ms = 8000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition() && DateTime.UtcNow < end)
        {
            await Task.Delay(50);
        }
    }

    [RabbitFact]
    public async Task A_message_published_on_one_node_is_delivered_once_on_every_other_node_and_never_back_to_its_sender()
    {
        var o = RabbitTestEnv.Options("a")!;
        var recA = new Recorder();
        var recB = new Recorder();
        var recC = new Recorder();
        using var a = Node(o, "node-a", recA, consume: true);
        using var b = Node(o, "node-b", recB, consume: true);
        using var c = Node(o, "node-c", recC, consume: true);
        await a.StartAsync(default);
        await b.StartAsync(default);
        await c.StartAsync(default);
        await Until(() => a.IsConnected && b.IsConnected && c.IsConnected);
        await Task.Delay(300);   // queues bound

        Assert.True(await a.PublishAsync(["region:DUBAI", "fleet"], "AlertChanged", new { terminalId = "T1", severity = "Critical" }, default));
        await Until(() => recB.Count == 1 && recC.Count == 1);

        Assert.Equal(1, recB.Count);
        Assert.Equal(1, recC.Count);
        Assert.Equal(0, recA.Count);   // the sender delivers locally, not through the relay
        Assert.Equal("AlertChanged", recB.Got[0].Method);
        Assert.Equal(["region:DUBAI", "fleet"], recB.Got[0].Groups);
        Assert.Contains("\"terminalId\":\"T1\"", recB.Got[0].Json, StringComparison.Ordinal);
        Assert.Equal(1, a.SkippedOwn);

        await a.StopAsync(default);
        await b.StopAsync(default);
        await c.StopAsync(default);
    }

    [RabbitFact]
    public async Task A_publish_only_node_such_as_the_agent_site_reaches_nodes_that_hold_the_clients()
    {
        var o = RabbitTestEnv.Options("a")!;
        var recUser = new Recorder();
        var recAgent = new Recorder();
        using var user = Node(o, "user-1", recUser, consume: true);
        using var agent = Node(o, "agent-1", recAgent, consume: false);
        await user.StartAsync(default);
        await agent.StartAsync(default);
        await Until(() => user.IsConnected && agent.IsConnected);
        await Task.Delay(300);

        await agent.PublishAsync(["atm:T9"], "EventsAccepted", new[] { new { eventType = "DoorOpened" } }, default);
        await Until(() => recUser.Count == 1);
        Assert.Equal(1, recUser.Count);
        Assert.Equal(0, recAgent.Count);
        Assert.Equal(0, agent.Received);

        await user.StopAsync(default);
        await agent.StopAsync(default);
    }

    [RabbitFact]
    public async Task Publishing_with_no_broker_fails_fast_and_never_throws()
    {
        var o = RabbitTestEnv.Options("a")!;
        o.RabbitMq.Port = 1;
        using var n = Node(o, "lonely", new Recorder(), consume: true);
        await n.StartAsync(default);
        var t0 = DateTime.UtcNow;
        Assert.False(await n.PublishAsync(["fleet"], "AlertChanged", new { }, default));
        Assert.True(DateTime.UtcNow - t0 < TimeSpan.FromSeconds(3));
        Assert.Equal(1, n.PublishFailures);
        await n.StopAsync(default);
    }

    /// <summary>
    /// Broker restart. Set ATM360_TEST_RABBIT_RESTART to a writable directory. The test publishes, writes "go" and waits for "back" (created after the broker has been
    /// restarted by the operator or a script), then checks that the relay recovered by itself and delivery works again.
    /// </summary>
    [RabbitFact]
    public async Task The_relay_recovers_by_itself_after_a_broker_restart()
    {
        var dir = Environment.GetEnvironmentVariable("ATM360_TEST_RABBIT_RESTART");
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        var o = RabbitTestEnv.Options("a")!;
        var recB = new Recorder();
        using var a = Node(o, "node-a", new Recorder(), consume: true);
        using var b = Node(o, "node-b", recB, consume: true);
        await a.StartAsync(default);
        await b.StartAsync(default);
        await Until(() => a.IsConnected && b.IsConnected);
        await Task.Delay(300);
        await a.PublishAsync(["fleet"], "AlertChanged", new { n = 1 }, default);
        await Until(() => recB.Count == 1);
        Assert.Equal(1, recB.Count);

        File.WriteAllText(Path.Combine(dir, "go"), "1");
        await Until(() => File.Exists(Path.Combine(dir, "back")), 120_000);
        Assert.True(File.Exists(Path.Combine(dir, "back")), "the broker restart marker never appeared");

        await Until(() => a.IsConnected && b.IsConnected, 60_000);
        Assert.True(a.IsConnected && b.IsConnected, "the relay did not reconnect");
        await Task.Delay(500);
        var before = recB.Count;
        var ok = false;
        for (var i = 0; i < 20 && !ok; i++)
        {
            await a.PublishAsync(["fleet"], "AlertChanged", new { n = 2 }, default);
            await Until(() => recB.Count > before, 1000);
            ok = recB.Count > before;
        }

        Assert.True(ok, "delivery did not resume after the broker came back");
        File.WriteAllText(Path.Combine(dir, "done"), "1");
        await a.StopAsync(default);
        await b.StopAsync(default);
    }
}

public class LiveLoadToolTests
{
    [Fact]
    public void Percentiles_use_the_nearest_rank()
    {
        double[] s = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];
        Assert.Equal(50, Atm360.LiveLoad.Stats.Percentile(s, 50));
        Assert.Equal(100, Atm360.LiveLoad.Stats.Percentile(s, 99));
        Assert.Equal(10, Atm360.LiveLoad.Stats.Percentile(s, 1));
        Assert.True(double.IsNaN(Atm360.LiveLoad.Stats.Percentile([], 50)));
        Assert.Equal("no samples", Atm360.LiveLoad.Stats.Summary([]));
    }

    [Fact]
    public void Arguments_parse_and_the_token_can_come_from_the_environment()
    {
        var a = Atm360.LiveLoad.LoadArgs.Parse(["--url", "https://h/hubs/dashboard", "--token", "t", "--connections", "5", "--group", "alerts:critical"]);
        Assert.Equal(5, a.Connections);
        Assert.Equal("alerts:critical", a.Group);
        Assert.Equal(50, a.RampPerSecond);
        Assert.Throws<ArgumentException>(() => Atm360.LiveLoad.LoadArgs.Parse(["--token", "t"]));
    }
}
