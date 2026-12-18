using System.Text.Json;
using Atm360.FileTransfer;

namespace Atm360.Ej;

/// <summary>An approved EJ folder for one vendor profile. The path comes from policy only; nothing in a request can name a path.</summary>
public sealed record EjRoot(string RootId, string Path, string Pattern);

public enum RecordBoundary : byte
{
    /// <summary>A record is one line.</summary>
    Line = 1,

    /// <summary>A record starts at a line that begins with a vendor marker and runs to the next marker.</summary>
    Marker = 2,
}

public sealed class EjProfile
{
    public required IReadOnlyList<EjRoot> Roots { get; init; }

    public RecordBoundary Boundary { get; init; } = RecordBoundary.Line;

    /// <summary>For <see cref="RecordBoundary.Marker"/>: the text a record's first line starts with.</summary>
    public string? RecordMarker { get; init; }

    /// <summary>How long a file must stay unchanged before its last, unfinished record is accepted as complete.</summary>
    public TimeSpan Quiet { get; init; } = TimeSpan.FromSeconds(60);

    public int MaxBatchBytes { get; init; } = 256 * 1024;

    /// <summary>Card numbers are masked on the ATM before anything is stored or sent. On unless a compliance owner turns it off.</summary>
    public bool MaskPan { get; init; } = true;
}

public sealed record EjSource(string RootId, string Name)
{
    public string Key => RootId + "|" + Name;
}

public sealed record EjFileInfo(EjSource Source, long Size, DateTimeOffset CreatedUtc, DateTimeOffset ModifiedUtc);

/// <summary>Where collection of one file has got to. Epoch counts rotations; Sequence never goes back, so the server can reject duplicates across rotations.</summary>
public sealed record EjCheckpoint(EjSource Source, long Epoch, long Sequence, long Offset, int PrefixLength, string PrefixHash)
{
    public static EjCheckpoint Start(EjSource s) => new(s, 1, 0, 0, 0, string.Empty);
}

public sealed record EjBatch(EjSource Source, long Epoch, long Sequence, long StartOffset, long EndOffset, byte[] Data, string Sha256, bool Masked, bool Rotated);

public interface ICheckpointStore
{
    EjCheckpoint? Get(EjSource source);

    void Save(EjCheckpoint checkpoint);
}

public sealed class InMemoryCheckpointStore : ICheckpointStore
{
    private readonly Dictionary<string, EjCheckpoint> _all = [];

    public EjCheckpoint? Get(EjSource source) => _all.GetValueOrDefault(source.Key);

    public void Save(EjCheckpoint checkpoint) => _all[checkpoint.Source.Key] = checkpoint;
}

/// <summary>Checkpoints in one small JSON file, replaced atomically, so collection resumes after an agent restart or a reboot.</summary>
public sealed class FileCheckpointStore : ICheckpointStore
{
    private readonly string _path;
    private readonly Dictionary<string, EjCheckpoint> _all = [];
    private readonly Lock _gate = new();

    public FileCheckpointStore(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path))
            {
                foreach (var c in JsonSerializer.Deserialize<List<EjCheckpoint>>(File.ReadAllText(path)) ?? [])
                {
                    _all[c.Source.Key] = c;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _all.Clear();   // unreadable: collection starts again from the beginning; the server rejects what it already has
        }
    }

    public EjCheckpoint? Get(EjSource source)
    {
        lock (_gate)
        {
            return _all.GetValueOrDefault(source.Key);
        }
    }

    public void Save(EjCheckpoint checkpoint)
    {
        lock (_gate)
        {
            _all[checkpoint.Source.Key] = checkpoint;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_all.Values.ToList()));
            File.Move(tmp, _path, overwrite: true);
        }
    }
}

public static class Hashing
{
    public static string Sha256(ReadOnlySpan<byte> data) => Hex.Sha256(data);
}
