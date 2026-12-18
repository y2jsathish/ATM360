using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Atm360.RemoteOperations;

/// <summary>Remembers command ids the agent has accepted, so a replayed envelope is refused even after the agent restarts.</summary>
public interface IReplayStore
{
    /// <summary>Records the id. Returns false if it was already recorded. The entry may be forgotten after <paramref name="forgetAfterUtc"/>, because the envelope itself will have expired by then.</summary>
    bool TryAdd(Guid commandId, DateTimeOffset forgetAfterUtc);

    void Remove(Guid commandId);
}

public sealed class InMemoryReplayStore : IReplayStore
{
    private readonly Dictionary<Guid, DateTimeOffset> _seen = [];
    private readonly Lock _gate = new();

    public bool TryAdd(Guid commandId, DateTimeOffset forgetAfterUtc)
    {
        lock (_gate)
        {
            return _seen.TryAdd(commandId, forgetAfterUtc);
        }
    }

    public void Remove(Guid commandId)
    {
        lock (_gate)
        {
            _seen.Remove(commandId);
        }
    }
}

/// <summary>
/// Replay ids kept in a small append-only file under the agent's state folder. Each line is "id,expiry". On start the file is read, entries past their expiry
/// are dropped and the file is rewritten through a temporary file and a rename. An append is flushed to disk before <see cref="TryAdd"/> returns, so an id
/// that was accepted is still known after a crash or reboot. If the file cannot be read, the store starts empty and says so through <see cref="LoadWarning"/>:
/// the signed envelope's own expiry still limits what a replay could do.
/// </summary>
public sealed class FileReplayStore : IReplayStore, IDisposable
{
    private readonly Dictionary<Guid, DateTimeOffset> _seen = [];
    private readonly Lock _gate = new();
    private readonly string _path;
    private FileStream _log;

    public FileReplayStore(string path, TimeProvider time)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var now = time.GetUtcNow();
        try
        {
            if (File.Exists(path))
            {
                foreach (var line in File.ReadLines(path))
                {
                    var parts = line.Split(',');
                    if (parts.Length == 2 && Guid.TryParse(parts[0], out var id) && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
                    {
                        var until = new DateTimeOffset(ticks, TimeSpan.Zero);
                        if (until > now)
                        {
                            _seen[id] = until;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            LoadWarning = "The replay file could not be read: " + ex.Message;
            _seen.Clear();
        }

        var tmp = path + ".tmp";
        File.WriteAllLines(tmp, _seen.Select(kv => Line(kv.Key, kv.Value)));
        File.Move(tmp, path, overwrite: true);
        _log = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
    }

    public string? LoadWarning { get; }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _seen.Count;
            }
        }
    }

    private static string Line(Guid id, DateTimeOffset until) => id.ToString("N").Insert(8, "-").Insert(13, "-").Insert(18, "-").Insert(23, "-") + "," + until.UtcTicks.ToString(CultureInfo.InvariantCulture);

    public bool TryAdd(Guid commandId, DateTimeOffset forgetAfterUtc)
    {
        lock (_gate)
        {
            if (!_seen.TryAdd(commandId, forgetAfterUtc))
            {
                return false;
            }

            var bytes = System.Text.Encoding.ASCII.GetBytes(Line(commandId, forgetAfterUtc) + "\n");
            _log.Write(bytes);
            _log.Flush(true);
            return true;
        }
    }

    public void Remove(Guid commandId)
    {
        lock (_gate)
        {
            if (!_seen.Remove(commandId))
            {
                return;
            }

            // Rewrite without the id (rare: only when the server did not confirm a command that then never ran).
            _log.Dispose();
            var tmp = _path + ".tmp";
            File.WriteAllLines(tmp, _seen.Select(kv => Line(kv.Key, kv.Value)));
            File.Move(tmp, _path, overwrite: true);
            _log = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
        }
    }

    public void Dispose() => _log.Dispose();
}

/// <summary>What the agent can prove about the current start. <see cref="BootId"/> changes only when the operating system restarts; <see cref="InstanceId"/> changes every time the agent process starts.</summary>
public sealed record BootEvidence(string BootId, DateTimeOffset OsBootUtc, string InstanceId, bool IsNewBoot, string? PreviousBootId);

/// <summary>
/// Decides whether the operating system has restarted since the last agent start. The boot time is estimated as now minus uptime, which drifts by a few
/// milliseconds between reads, so two estimates within <see cref="Tolerance"/> are the same boot. A later boot time beyond the tolerance is a new boot and
/// gets a fresh random id. The state file is replaced atomically. An agent restart alone never changes the boot id, and a reboot always does, which is the
/// evidence the reboot workflow needs: a dropped connection proves nothing, a new boot id from the restarted agent does.
/// </summary>
public static class BootTracker
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(2);

    private sealed record State(string BootId, long OsBootTicks);

    public static BootEvidence Resolve(string stateFile, DateTimeOffset now, TimeSpan uptime)
    {
        var osBoot = now - uptime;
        State? prev = null;
        try
        {
            if (File.Exists(stateFile))
            {
                prev = JsonSerializer.Deserialize<State>(File.ReadAllText(stateFile));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            prev = null;
        }

        var same = prev is not null && prev.BootId.Length == 32 && Math.Abs((new DateTimeOffset(prev.OsBootTicks, TimeSpan.Zero) - osBoot).TotalSeconds) <= Tolerance.TotalSeconds;
        var bootId = same ? prev!.BootId : Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var bootTime = same ? new DateTimeOffset(prev!.OsBootTicks, TimeSpan.Zero) : osBoot;
        if (!same)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(stateFile))!);
            var tmp = stateFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new State(bootId, bootTime.UtcTicks)));
            File.Move(tmp, stateFile, overwrite: true);
        }

        return new BootEvidence(bootId, bootTime, Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(), !same, prev?.BootId);
    }

    /// <summary>True when the evidence shows a restart after <paramref name="bootIdBefore"/> was recorded (the reboot command's <c>RebootBootIdBefore</c>).</summary>
    public static bool ProvesRestart(string? bootIdBefore, BootEvidence now) =>
        !string.IsNullOrEmpty(bootIdBefore) && !string.Equals(bootIdBefore, now.BootId, StringComparison.Ordinal);
}
