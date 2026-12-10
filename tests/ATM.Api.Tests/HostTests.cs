using System.Net;
using Atm360.Api.Contracts;

namespace Atm360.Api.Tests;

public class HostTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static HostSnapshotDto Snap(DateTimeOffset? at = null, string bios = "1.4.2", string xfs = "3.30", string os = "Windows 10") => new()
    {
        CapturedUtc = at ?? DateTimeOffset.UtcNow.AddSeconds(-5),
        Cpu = new CpuDto(42.4, 4),
        Memory = new MemoryDto(8000, 2000),
        Disks = [new DiskDto("C:", "Fixed", 100_000, 30_000), new DiskDto("D:", "Fixed", 100_000, 12_000), new DiskDto("E:", "Removable", 1000, 1)],
        Network = new NetworkDto([new NetworkAdapterDto("Ethernet", true, null), new NetworkAdapterDto("Wi-Fi", false, null)]),
        Bios = new BiosDto("Acme", bios, null, "Acme ATM", "PC285"),
        XfsManager = new XfsManagerDto(true, xfs, null),
        Amt = new AmtDto(true, "12.0.90", "Provisioned", true),
        Os = new OsDto(os.Split(' ')[0], os.Contains(' ') ? os.Split(' ')[1] : null, null, null, true),
        ActiveConditions = ["PendingReboot"],
    };

    private static Task<HttpResponseMessage> Post(HttpClient c, string terminal, HostSnapshotDto s) =>
        c.PostJsonAsync("/api/v1/ingest/host", new HostSnapshotRequest { TerminalId = terminal, Snapshot = s });

    [SqlFact]
    public async Task A_snapshot_is_stored_summarised_and_readable_back()
    {
        var atm = Db.SeedAtm("HR1");
        var r = await Post(f.AgentClient(atm.TerminalId), atm.TerminalId, Snap());
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.True((await r.ReadAsync<HostSnapshotResult>()).Stored);

        Assert.Equal((byte)42, Db.Scalar<byte>("SELECT CpuPercent FROM core.HostTelemetry WHERE AtmId = @a", ("@a", atm.AtmId)));
        Assert.Equal((byte)25, Db.Scalar<byte>("SELECT MemoryAvailPercent FROM core.HostTelemetry WHERE AtmId = @a", ("@a", atm.AtmId)));
        Assert.Equal((byte)12, Db.Scalar<byte>("SELECT MinDiskFreePercent FROM core.HostTelemetry WHERE AtmId = @a", ("@a", atm.AtmId)));   // removable media is ignored
        Assert.Equal((short)1, Db.Scalar<short>("SELECT NetworkAdaptersUp FROM core.HostTelemetry WHERE AtmId = @a", ("@a", atm.AtmId)));
        Assert.Equal("Windows 10", Db.Scalar<string>("SELECT OperatingSystem FROM core.ATM WHERE AtmId = @a", ("@a", atm.AtmId)));

        var host = await f.ClientFor("olivia", ["Operator"], ["HR1"]).GetAsync($"/api/v1/atms/{atm.TerminalId}/host");
        Assert.Equal(HttpStatusCode.OK, host.StatusCode);
        var dto = await host.ReadAsync<HostDto>();
        Assert.Equal("1.4.2", dto.Snapshot.Bios!.Version);
        Assert.Equal(["PendingReboot"], dto.Snapshot.ActiveConditions);
        Assert.Equal(3, dto.Snapshot.Disks!.Count);
    }

    [SqlFact]
    public async Task A_newer_snapshot_replaces_and_an_older_one_is_ignored()
    {
        var atm = Db.SeedAtm("HR2");
        var c = f.AgentClient(atm.TerminalId);
        var now = DateTimeOffset.UtcNow;
        Assert.True((await (await Post(c, atm.TerminalId, Snap(now.AddMinutes(-2), bios: "1.0"))).ReadAsync<HostSnapshotResult>()).Stored);
        Assert.True((await (await Post(c, atm.TerminalId, Snap(now.AddMinutes(-1), bios: "2.0"))).ReadAsync<HostSnapshotResult>()).Stored);
        Assert.False((await (await Post(c, atm.TerminalId, Snap(now.AddMinutes(-5), bios: "0.1"))).ReadAsync<HostSnapshotResult>()).Stored);
        Assert.Equal("2.0", Db.Scalar<string>("SELECT BiosVersion FROM core.HostTelemetry WHERE AtmId = @a", ("@a", atm.AtmId)));
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM core.HostTelemetry WHERE AtmId = @a", ("@a", atm.AtmId)));
    }

    [SqlFact]
    public async Task Another_terminals_certificate_an_unknown_atm_and_bad_values_are_refused()
    {
        var atm = Db.SeedAtm("HR3");
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(f.AgentClient("SOMEONE-ELSE"), atm.TerminalId, Snap())).StatusCode);
        var ghost = Db.Unique("G");
        Assert.Equal(HttpStatusCode.NotFound, (await Post(f.AgentClient(ghost), ghost, Snap())).StatusCode);

        var c = f.AgentClient(atm.TerminalId);
        var bad = new List<HostSnapshotDto>();
        var s = Snap(); s.Cpu = new CpuDto(140, 4); bad.Add(s);
        s = Snap(); s.Memory = new MemoryDto(100, 200); bad.Add(s);
        s = Snap(); s.Disks = [new DiskDto("C:", "Fixed", 10, 20)]; bad.Add(s);
        s = Snap(); s.Amt = new AmtDto(true, "1", "Maybe", null); bad.Add(s);
        s = Snap(DateTimeOffset.UtcNow.AddDays(-400)); bad.Add(s);
        s = Snap(DateTimeOffset.UtcNow.AddDays(2)); bad.Add(s);
        s = Snap(); s.Bios = new BiosDto("V", new string('x', 201), null, null, null); bad.Add(s);
        foreach (var b in bad)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(c, atm.TerminalId, b)).StatusCode);
        }

        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM core.HostTelemetry WHERE AtmId = @a", ("@a", atm.AtmId)));
    }

    [SqlFact]
    public async Task Reading_is_scoped_and_an_atm_that_never_reported_is_not_found()
    {
        var atm = Db.SeedAtm("HR4");
        Assert.Equal(HttpStatusCode.NotFound, (await f.ClientFor("olivia", ["Operator"], ["HR4"]).GetAsync($"/api/v1/atms/{atm.TerminalId}/host")).StatusCode);
        await Post(f.AgentClient(atm.TerminalId), atm.TerminalId, Snap());
        Assert.Equal(HttpStatusCode.OK, (await f.ClientFor("olivia", ["Operator"], ["HR4"]).GetAsync($"/api/v1/atms/{atm.TerminalId}/host")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.ClientFor("omar", ["Operator"], ["OTHER"]).GetAsync($"/api/v1/atms/{atm.TerminalId}/host")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync($"/api/v1/atms/{atm.TerminalId}/host")).StatusCode);
    }

    [SqlFact]
    public async Task Version_inventory_groups_counts_and_counts_those_not_reporting()
    {
        var region = Db.Unique("R");
        var a = Db.SeedAtm(region);
        var b = Db.SeedAtm(region);
        var c = Db.SeedAtm(region);
        var d = Db.SeedAtm(region);
        await Post(f.AgentClient(a.TerminalId), a.TerminalId, Snap(bios: "1.4.2"));
        await Post(f.AgentClient(b.TerminalId), b.TerminalId, Snap(bios: "1.4.2"));
        await Post(f.AgentClient(c.TerminalId), c.TerminalId, Snap(bios: "1.9.0"));
        // d never reports

        var ok = await f.ClientFor("olivia", ["Operator"], [region]).GetAsync("/api/v1/inventory/versions?kind=bios");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var inv = await ok.ReadAsync<VersionInventoryDto>();
        Assert.Equal(3, inv.AtmsReporting);
        Assert.Equal(1, inv.AtmsNotReporting);
        Assert.Equal(["1.4.2", "1.9.0"], inv.Versions.Select(v => v.Version));
        Assert.Equal([2, 1], inv.Versions.Select(v => v.AtmCount));
        Assert.Equal(new[] { a.TerminalId, b.TerminalId }.Order(StringComparer.Ordinal), inv.Versions[0].SampleTerminals);

        var xfs = await (await f.ClientFor("olivia", ["Operator"], [region]).GetAsync("/api/v1/inventory/versions?kind=xfs-manager")).ReadAsync<VersionInventoryDto>();
        Assert.Equal("3.30", Assert.Single(xfs.Versions).Version);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.ClientFor("olivia", ["Operator"], [region]).GetAsync("/api/v1/inventory/versions?kind=toaster")).StatusCode);
        var none = await (await f.ClientFor("omar", ["Operator"], ["NOWHERE"]).GetAsync("/api/v1/inventory/versions?kind=bios")).ReadAsync<VersionInventoryDto>();
        Assert.Equal(0, none.AtmsReporting + none.AtmsNotReporting);
    }

    [SqlFact]
    public void The_phase_13_alert_rules_are_seeded()
    {
        Assert.Equal(11, Db.Scalar<int>("SELECT COUNT(*) FROM alr.AlertRules WHERE AlertType IN ('CpuHigh','MemoryLow','DiskLow','DiskCritical','ServiceStopped','ApplicationDown','XfsManagerMissing','NetworkDown','PendingReboot','FirmwareBelowBaseline','RemoteManagementDown')"));
    }
}
