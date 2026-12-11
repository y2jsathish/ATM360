namespace Atm360.AssetManagement.Tests;

internal sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal static class Repo
{
    /// <summary>Finds the repository root by walking up to ATM360.sln.</summary>
    public static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ATM360.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("ATM360.sln was not found above the test output folder.");
    }
}

internal static class Make
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    public static (AssetService Service, InMemoryAssetStore Store, FakeClock Clock) Service(bool enabled = true, Action<FleetManagementOptions>? tweak = null)
    {
        var o = new FleetManagementOptions { Enabled = enabled };
        tweak?.Invoke(o);
        var store = new InMemoryAssetStore();
        var clock = new FakeClock(T0);
        return (new AssetService(store, o, clock), store, clock);
    }

    public static RegisterAssetRequest Request(string tag = "ATM-0001", string serial = "SN0001", FleetVendor vendor = FleetVendor.Ncr, string bank = "BANKA", string region = "North") => new()
    {
        BankCode = bank,
        RegionCode = region,
        AssetTag = tag,
        Vendor = vendor,
        Model = "SelfServ 84",
        SerialNumber = serial,
    };

    public static async Task<Asset> Registered(AssetService s, string tag = "ATM-0001", string serial = "SN0001", FleetVendor vendor = FleetVendor.Ncr, string bank = "BANKA", string region = "North")
    {
        var r = await s.RegisterAsync(Request(tag, serial, vendor, bank, region), "alice", FleetScope.All, CancellationToken.None);
        Assert.True(r.Ok, r.Message);
        return r.Value!;
    }

    /// <summary>Walks an asset to the given state using allowed moves, with an approver where one is needed.</summary>
    public static async Task<Asset> MoveTo(AssetService s, Asset a, params AssetState[] path)
    {
        foreach (var to in path)
        {
            if (to == AssetState.Active && a.TerminalId is null)
            {
                var l = await s.LinkTerminalAsync(a.Id, "T" + a.SerialNumber, null, a.Version, "alice", FleetScope.All, CancellationToken.None);
                Assert.True(l.Ok, l.Message);
                a = l.Value!;
            }

            var r = await s.ChangeStateAsync(a.Id, to, a.Version, "alice", "bob", "test", null, FleetScope.All, CancellationToken.None);
            Assert.True(r.Ok, $"{a.State} -> {to}: {r.Message}");
            a = r.Value!;
        }

        return a;
    }
}
