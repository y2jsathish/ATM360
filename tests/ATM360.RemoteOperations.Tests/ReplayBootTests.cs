using Atm360.RemoteOperations;

namespace Atm360.RemoteOperations.Tests;

public sealed class ReplayBootTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("atm360-state-").FullName;
    private readonly TimeProvider _time = TimeProvider.System;

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void A_replayed_id_is_refused_after_the_agent_restarts()
    {
        var path = Path.Combine(_dir, "replay.log");
        var id = Guid.NewGuid();
        using (var a = new FileReplayStore(path, _time))
        {
            Assert.True(a.TryAdd(id, DateTimeOffset.UtcNow.AddHours(1)));
            Assert.False(a.TryAdd(id, DateTimeOffset.UtcNow.AddHours(1)));
        }

        using var b = new FileReplayStore(path, _time);
        Assert.False(b.TryAdd(id, DateTimeOffset.UtcNow.AddHours(1)));   // remembered across the restart
    }

    [Fact]
    public void Expired_entries_are_dropped_on_start_and_removed_ids_can_be_used_again()
    {
        var path = Path.Combine(_dir, "replay.log");
        var old = Guid.NewGuid();
        var keep = Guid.NewGuid();
        using (var a = new FileReplayStore(path, _time))
        {
            a.TryAdd(old, DateTimeOffset.UtcNow.AddSeconds(-1));
            a.TryAdd(keep, DateTimeOffset.UtcNow.AddHours(1));
        }

        using var b = new FileReplayStore(path, _time);
        Assert.Equal(1, b.Count);
        b.Remove(keep);
        Assert.True(b.TryAdd(keep, DateTimeOffset.UtcNow.AddHours(1)));
        b.Dispose();
        using var c = new FileReplayStore(path, _time);
        Assert.False(c.TryAdd(keep, DateTimeOffset.UtcNow.AddHours(1)));
    }

    [Fact]
    public void A_damaged_replay_file_starts_empty_without_failing_the_agent()
    {
        var path = Path.Combine(_dir, "replay.log");
        File.WriteAllText(path, "not a guid,abc\n\u0000\u0000\n");
        using var s = new FileReplayStore(path, _time);
        Assert.Equal(0, s.Count);
    }

    [Fact]
    public void Same_boot_keeps_the_id_and_a_new_boot_changes_it()
    {
        var file = Path.Combine(_dir, "boot.json");
        var t0 = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        var first = BootTracker.Resolve(file, t0, TimeSpan.FromHours(5));
        Assert.True(first.IsNewBoot);

        // Agent restart one hour later, uptime six hours (estimate differs by milliseconds): same boot.
        var again = BootTracker.Resolve(file, t0.AddHours(1).AddMilliseconds(40), TimeSpan.FromHours(6));
        Assert.False(again.IsNewBoot);
        Assert.Equal(first.BootId, again.BootId);
        Assert.NotEqual(first.InstanceId, again.InstanceId);   // a new agent process, but the same operating-system boot
        Assert.False(BootTracker.ProvesRestart(first.BootId, again));

        // The operating system restarted: uptime is small now.
        var rebooted = BootTracker.Resolve(file, t0.AddHours(2), TimeSpan.FromMinutes(3));
        Assert.True(rebooted.IsNewBoot);
        Assert.NotEqual(first.BootId, rebooted.BootId);
        Assert.Equal(first.BootId, rebooted.PreviousBootId);
        Assert.True(BootTracker.ProvesRestart(first.BootId, rebooted));
        Assert.False(BootTracker.ProvesRestart(null, rebooted));
    }

    [Fact]
    public void A_corrupt_state_file_is_treated_as_a_new_boot()
    {
        var file = Path.Combine(_dir, "boot.json");
        File.WriteAllText(file, "{ nonsense");
        Assert.True(BootTracker.Resolve(file, DateTimeOffset.UtcNow, TimeSpan.FromHours(1)).IsNewBoot);
    }
}
