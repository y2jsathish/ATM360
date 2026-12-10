using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Atm360.Agent.Transport;

/// <summary>Remembers the last journal sequence the server acknowledged, so a restart resumes instead of resending (or skipping) events.</summary>
public interface ICheckpointStore
{
    long Load();

    void Save(long sequence);
}

public sealed class InMemoryCheckpointStore(long initial = 0) : ICheckpointStore
{
    private long _value = initial;

    public long Load() => Interlocked.Read(ref _value);

    public void Save(long sequence) => Interlocked.Exchange(ref _value, sequence);
}

/// <summary>
/// One number in a small file, replaced atomically (write a temporary file, then move it over). A crash leaves either the old or the new value,
/// never a half-written one. A missing or unreadable file means "start from the beginning", which is safe because the server absorbs duplicates.
/// </summary>
public sealed class FileCheckpointStore(string path, ILogger? logger = null) : ICheckpointStore
{
    public long Load()
    {
        try
        {
            return File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : 0;
        }
        catch (IOException ex)
        {
            logger?.LogWarning(ex, "Could not read the transport checkpoint {Path}; resending from the start of the journal.", path);
            return 0;
        }
    }

    public void Save(long sequence)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, sequence.ToString(CultureInfo.InvariantCulture));
        File.Move(tmp, path, overwrite: true);
    }
}
