using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Storage;

namespace Atm360.XfsExplorer.Tests;

public class StorageTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static StatusCapture Sample(string name = "IDC30", bool ok = true) => new(
        Now, name, DeviceClassId.Idc, 201, 12, ok, ok ? 0 : -14, ok ? null : "boom",
        new RawXfsResult(7, 5, 0, 0, null, 0x1000, 64, false, "0000  00 00 01 00\n", null),
        "{\"State\":\"Online\"}", new Dictionary<string, string> { ["deviceState"] = "Online" }, HealthColor.Green);

    [Fact]
    public void Schema_IsCreated_AtVersion1()
    {
        using var store = ExplorerStore.InMemory();
        Assert.Equal(1, store.SchemaVersion);
    }

    [Fact]
    public void Status_RoundTrips_WithCompressedRawBytes()
    {
        using var store = ExplorerStore.InMemory();
        var session = store.StartSession("ATM-1", "1.0", Now);
        _ = store.SaveStatus(session, Sample());
        _ = store.SaveStatus(session, Sample("CDM30", ok: false));

        var all = store.Statuses(session);
        var idc = Assert.Single(store.Statuses(session, "IDC30"));

        Assert.Equal(2, all.Count);
        Assert.Equal("0000  00 00 01 00\n", idc.RawBufferHex);
        Assert.Equal(201u, idc.Category);
        Assert.Equal("Green", idc.Health);
        Assert.False(all[1].Success);
        Assert.Equal(-14, all[1].ResultCode);
    }

    [Fact]
    public void Snapshot_RoundTrips()
    {
        using var store = ExplorerStore.InMemory();
        var session = store.StartSession("ATM-1", "1.0", Now);
        var snap = new EnvironmentSnapshot(Now, "ATM-1", "Win", "10", true, false, @"C:\x\msxfs.dll", "3.30", true, "3.30", "OKI", null, [], [], ["w"]);
        store.SaveSnapshot(session, snap);

        var loaded = store.LatestSnapshot(session);

        Assert.Equal("OKI", loaded!.DetectedVendor);
        Assert.Equal(["w"], loaded.Warnings);
    }

    [Fact]
    public void Connection_IsStored()
    {
        using var store = ExplorerStore.InMemory();
        var session = store.StartSession("ATM-1", "1.0", Now);
        store.SaveConnection(session, new ConnectionInfo("CDM30", DeviceClassId.Cdm, ConnectionState.Error, null, null, null, -43, "not found", Now, 5));
        Assert.Equal(1, store.Count("connections", session));
    }

    [Fact]
    public void Retention_RemovesOldAndExcessSessions_WithTheirRows()
    {
        using var store = ExplorerStore.InMemory();
        var old = store.StartSession("A", "1", Now.AddDays(-200));
        _ = store.SaveStatus(old, Sample());
        var keep = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            keep.Add(store.StartSession("A", "1", Now.AddDays(-i)));
        }

        var removed = store.ApplyRetention(new RetentionPolicy(MaxAgeDays: 90, MaxSessions: 3), Now);

        Assert.Equal(3, removed);          // 1 too old, 2 beyond the cap
        Assert.Equal(3, store.Sessions().Count);
        Assert.Equal(0, store.Count("status_captures", old));
    }

    [Fact]
    public void Count_RejectsUnknownTables() => Assert.Throws<ArgumentException>(() =>
    {
        using var store = ExplorerStore.InMemory();
        store.Count("sessions; DROP TABLE sessions", 1);
    });

    [Fact]
    public void FileDatabase_PersistsAcrossReopen()
    {
        var path = Path.Combine(Path.GetTempPath(), $"xfsexplorer-{Guid.NewGuid():N}.db");
        try
        {
            long session;
            using (var s = new ExplorerStore(path))
            {
                session = s.StartSession("ATM-9", "1.0", Now);
                _ = s.SaveStatus(session, Sample());
            }

            using var again = new ExplorerStore(path);
            Assert.Single(again.Statuses(session));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*"))
            {
                File.Delete(f);
            }
        }
    }
}
