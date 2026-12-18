using Atm360.RemoteOperations;

namespace Atm360.FileTransfer;

public enum LibraryOutcome { Added, BadName, Exists, TooLarge, Empty, Failed }

public sealed record LibraryFile(string Name, long SizeBytes, string Sha256, DateTimeOffset ModifiedUtc);

public sealed record LibraryAddResult(LibraryOutcome Outcome, LibraryFile? File);

/// <summary>
/// The folder of files that <c>file.push</c> may send. Names are single, plain segments that pass <see cref="PathPolicy"/> and are not executable types.
/// A file is written to a temporary name and moved into place without overwriting, so a name is used once and a half-written file is never visible.
/// </summary>
public sealed class PushLibrary(string folder, long maxBytes)
{
    public const int MaxListed = 200;

    public static bool IsAcceptableName(string name) =>
        name.Length is > 0 and <= 150
        && name.IndexOfAny(['/', '\\', ':', '%']) < 0
        && PathPolicy.IsSafeTransferName("Outbound/" + name, out _, out var rel) && rel == name
        && !PathPolicy.IsExecutable(name)
        && !name.EndsWith(".upload", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<LibraryFile>> ListAsync(CancellationToken ct)
    {
        if (!Directory.Exists(folder)) { return []; }
        var list = new List<LibraryFile>();
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles().Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint) && !f.Name.EndsWith(".upload", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Take(MaxListed))
        {
            list.Add(new LibraryFile(f.Name, f.Length, await Hex.Sha256FileAsync(f.FullName, ct), new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero)));
        }

        return list;
    }

    public async Task<LibraryAddResult> AddAsync(string name, Stream content, CancellationToken ct)
    {
        if (!IsAcceptableName(name)) { return new(LibraryOutcome.BadName, null); }
        var check = PathPolicy.Resolve(folder, name);
        if (!check.Ok) { return new(LibraryOutcome.BadName, null); }
        Directory.CreateDirectory(folder);
        var final = check.FullPath!;
        if (File.Exists(final)) { return new(LibraryOutcome.Exists, null); }
        var tmp = final + "." + Guid.NewGuid().ToString("N") + ".upload";
        try
        {
            long written = 0;
            var tooLarge = false;
            await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var buf = new byte[81920];
                int n;
                while ((n = await content.ReadAsync(buf, ct)) > 0)
                {
                    written += n;
                    if (written > maxBytes) { tooLarge = true; break; }
                    await fs.WriteAsync(buf.AsMemory(0, n), ct);
                }
            }

            // The file handle is closed here, so Windows lets the temporary file be deleted.
            if (tooLarge) { return Abandon(tmp, LibraryOutcome.TooLarge); }
            if (written == 0) { return Abandon(tmp, LibraryOutcome.Empty); }
            var sha = await Hex.Sha256FileAsync(tmp, ct);
            File.Move(tmp, final, overwrite: false);
            return new(LibraryOutcome.Added, new LibraryFile(name, written, sha, DateTimeOffset.UtcNow));
        }
        catch (IOException) { return Abandon(tmp, File.Exists(final) ? LibraryOutcome.Exists : LibraryOutcome.Failed); }
        catch (OperationCanceledException) { Abandon(tmp, LibraryOutcome.Failed); throw; }
    }

    private static LibraryAddResult Abandon(string tmp, LibraryOutcome why)
    {
        try { File.Delete(tmp); } catch (IOException) { /* a leftover .upload file is never listed or sent */ }
        return new(why, null);
    }
}
