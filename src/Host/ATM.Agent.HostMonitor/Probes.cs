using Atm360.Api.Contracts;

namespace Atm360.Agent.HostMonitor;

public enum ProbeKind
{
    /// <summary>Taken every sample.</summary>
    Fast,

    /// <summary>Slow-changing facts, read again every inventory interval.</summary>
    Inventory,
}

/// <summary>
/// Reads one part of the computer into a snapshot. A probe that cannot read its part on this machine says so with
/// <c>Unavailable</c>; it never fills in a healthy-looking default.
/// </summary>
public interface IHostProbe
{
    string Name { get; }

    ProbeKind Kind { get; }

    Task CaptureAsync(HostSnapshotDto into, CancellationToken ct);
}

public static class ProbeExtensions
{
    public static void Unavailable(this HostSnapshotDto s, string section, string reason) =>
        s.Unavailable.Add(new UnavailableDto(section, reason.Length <= 200 ? reason : reason[..200]));
}

/// <summary>The operating system facilities the probes need, so a test can supply any machine.</summary>
public interface IHostEnvironment
{
    bool IsWindows { get; }

    bool IsLinux { get; }

    string? ReadFile(string path);

    bool FileExists(string path);

    string? FileVersion(string path);

    IReadOnlyList<DriveFacts> Drives();

    IReadOnlyList<AdapterFacts> Adapters();

    int ProcessCount(string processName);

    /// <summary>"Running", "Stopped" and so on, or "NotInstalled".</summary>
    (string State, string? StartType)? ServiceState(string name);

    string? RegistryString(string key, string value);

    bool RegistryKeyExists(string key);

    bool RegistryValueExists(string key, string value);

    /// <summary>Kernel times in 100 ns ticks: (idle, kernel including idle, user). Null when not readable.</summary>
    (ulong Idle, ulong Kernel, ulong User)? WindowsCpuTimes();

    (long TotalMb, long AvailableMb)? WindowsMemory();

    DateTimeOffset? LastBootUtc();

    string SystemDirectory { get; }

    Task<string?> RunToolAsync(string path, string arguments, TimeSpan timeout, CancellationToken ct);
}

public sealed record DriveFacts(string Name, string Kind, long TotalMb, long FreeMb);

public sealed record AdapterFacts(string Name, bool Up, long? SpeedMbps, bool IsLoopbackOrTunnel);
