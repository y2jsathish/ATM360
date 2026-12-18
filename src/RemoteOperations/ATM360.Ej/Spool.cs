using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Atm360.Ej;

/// <summary>
/// Batches waiting to be sent, one file each, so records survive a lost connection, an agent restart or a reboot. Files are written to a temporary name and
/// renamed, so a crash never leaves half a batch under a real name. When the folder grows past its size cap the oldest batch is dropped and counted; the server then
/// sees a gap in the sequence, which is reported rather than hidden. The source EJ file is never touched.
/// </summary>
public sealed class FileBatchSpool(string directory, long maxBytes)
{
    private sealed record Header(string RootId, string Name, long Epoch, long Sequence, long StartOffset, long EndOffset, string Sha256, bool Masked, bool Rotated, int Length);

    public long Dropped { get; private set; }

    private static string SourceTag(EjSource s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.Key)))[..12].ToLowerInvariant();

    private string FileFor(EjSource s, long seq) => Path.Combine(directory, $"{SourceTag(s)}-{seq.ToString("D20", CultureInfo.InvariantCulture)}.ejb");

    public void Enqueue(EjBatch b)
    {
        Directory.CreateDirectory(directory);
        var header = JsonSerializer.SerializeToUtf8Bytes(new Header(b.Source.RootId, b.Source.Name, b.Epoch, b.Sequence, b.StartOffset, b.EndOffset, b.Sha256, b.Masked, b.Rotated, b.Data.Length));
        var path = FileFor(b.Source, b.Sequence);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(BitConverter.GetBytes(header.Length));
            fs.Write(header);
            fs.Write(b.Data);
        }

        File.Move(tmp, path, overwrite: true);
        Trim();
    }

    /// <summary>All queued batches, in the order they must be sent: by source, then sequence. A damaged file is skipped and set aside as .bad.</summary>
    public IReadOnlyList<EjBatch> Pending()
    {
        var list = new List<EjBatch>();
        if (!Directory.Exists(directory))
        {
            return list;
        }

        foreach (var f in Directory.EnumerateFiles(directory, "*.ejb").Order(StringComparer.Ordinal))
        {
            var b = Read(f);
            if (b is null)
            {
                File.Move(f, f + ".bad", overwrite: true);
                continue;
            }

            list.Add(b);
        }

        return list;
    }

    public void Remove(EjSource s, long sequence)
    {
        var path = FileFor(s, sequence);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public long Bytes => Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.ejb").Sum(f => new FileInfo(f).Length) : 0;

    private void Trim()
    {
        while (Bytes > maxBytes)
        {
            var oldest = Directory.EnumerateFiles(directory, "*.ejb").OrderBy(f => new FileInfo(f).CreationTimeUtc).ThenBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            if (oldest is null)
            {
                return;
            }

            File.Delete(oldest);
            Dropped++;
        }
    }

    private static EjBatch? Read(string path)
    {
        try
        {
            var all = File.ReadAllBytes(path);
            var hl = BitConverter.ToInt32(all, 0);
            var h = JsonSerializer.Deserialize<Header>(all.AsSpan(4, hl));
            if (h is null || all.Length != 4 + hl + h.Length)
            {
                return null;
            }

            var data = all.AsSpan(4 + hl, h.Length).ToArray();
            return Hashing.Sha256(data) == h.Sha256 ? new EjBatch(new EjSource(h.RootId, h.Name), h.Epoch, h.Sequence, h.StartOffset, h.EndOffset, data, h.Sha256, h.Masked, h.Rotated) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException)
        {
            return null;
        }
    }
}
