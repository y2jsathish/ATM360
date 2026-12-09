using Atm360.Devices;
using Atm360.Devices.Vendors;
using Atm360.Monitoring;
using Atm360.Xfs;
using Atm360.Xfs.Events;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ATM.Agent.Tests;

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "atm360-agent-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class Cfg
{
    public static IConfigurationRoot Of(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    public static IConfigurationRoot Valid(string dir, params (string Key, string? Value)[] extra) =>
        Of([("Agent:DataDirectory", dir), .. extra]);
}

internal sealed class FakeLifetime : IHostApplicationLifetime
{
    private readonly CancellationTokenSource _stopping = new();

    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => _stopping.Token;

    public CancellationToken ApplicationStopped => CancellationToken.None;

    public void StopApplication() => _stopping.Cancel();
}

internal sealed class FakeDeviceFactory : IDeviceFactory
{
    public Task<IATMDevice> CreateAsync(DeviceDescriptor descriptor, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("no devices in this test");
}

internal sealed class FakeXfs(XfsManagerStatistics? stats, Exception? throws = null) : IXfsManager
{
    public bool IsStarted => stats?.Started ?? false;

    public XfsVersionInfo? ManagerVersion => null;

    public IXfsEventSource Events => throw new NotSupportedException();

    public ValueTask StartAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask<IXfsSession> OpenSessionAsync(XfsOpenOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public XfsManagerStatistics GetStatistics() => throws is not null ? throw throws : stats!;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeDevices(params DeviceStateEntry[] entries) : IDeviceStateReader
{
    public bool TryGet(string deviceId, out DeviceStateEntry entry)
    {
        entry = entries.FirstOrDefault(e => e.DeviceId == deviceId)!;
        return entry is not null;
    }

    public IReadOnlyList<DeviceStateEntry> GetAll() => entries;

    public IReadOnlyList<DeviceStateEntry> GetByAtm(string atmId) => entries.Where(e => e.AtmId == atmId).ToList();

    public IObservable<DeviceStateChange> Changes => throw new NotSupportedException();

    public static DeviceStateEntry Entry(string id, DeviceLinkState link, bool stale = false) => new()
    {
        Descriptor = new DeviceDescriptor { DeviceId = id, DeviceClass = DeviceClass.CashDispenser, LogicalName = id },
        RegisteredUtc = DateTimeOffset.UtcNow,
        Link = link,
        IsStale = stale,
    };
}
