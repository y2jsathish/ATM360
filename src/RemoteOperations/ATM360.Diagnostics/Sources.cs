using System.Runtime.Versioning;
using System.Text;

namespace Atm360.Diagnostics;

public sealed record LogQuery(DateTimeOffset SinceUtc, long MaxBytes);

public sealed record CollectedLog(string Name, byte[] Content, bool Truncated);

public sealed record SourceResult(IReadOnlyList<CollectedLog> Files, int Redactions, IReadOnlyList<string> Notes);

public interface ILogSource
{
    /// <summary>One of <c>CommandCatalogue.LogSources</c>.</summary>
    string SourceName { get; }

    Task<SourceResult> CollectAsync(LogQuery query, CancellationToken ct);
}

/// <summary>
/// Collects text log files from fixed directories named in the agent's own configuration (an operator cannot name a path). Only files changed since the
/// start of the window are read, only their end is taken when they are large, links are not followed, files that <see cref="LogFileGuard"/> refuses are
/// skipped and counted, binary files are skipped, and everything collected is passed through <see cref="Redactor"/>.
/// </summary>
public sealed class FileLogSource(string sourceName, IReadOnlyList<string> directories, IReadOnlyList<string> patterns) : ILogSource
{
    public string SourceName => sourceName;

    public async Task<SourceResult> CollectAsync(LogQuery query, CancellationToken ct)
    {
        var files = new List<CollectedLog>();
        var notes = new List<string>();
        var redactions = 0;
        var remaining = query.MaxBytes;
        var skippedGuard = 0;
        foreach (var dir in directories)
        {
            if (!Directory.Exists(dir))
            {
                notes.Add($"Directory not present: {Path.GetFileName(dir.TrimEnd('/', '\\'))}");
                continue;
            }

            var found = patterns.SelectMany(p => Directory.EnumerateFiles(dir, p, SearchOption.TopDirectoryOnly)).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(p => new FileInfo(p)).Where(f => f.LastWriteTimeUtc >= query.SinceUtc.UtcDateTime).OrderByDescending(f => f.LastWriteTimeUtc);
            foreach (var f in found)
            {
                ct.ThrowIfCancellationRequested();
                if (remaining <= 0)
                {
                    notes.Add("Size limit reached; older files were not collected.");
                    return new SourceResult(files, redactions, notes);
                }

                if (f.Attributes.HasFlag(FileAttributes.ReparsePoint) || f.LinkTarget is not null)
                {
                    continue;
                }

                if (!LogFileGuard.IsCollectable(f.Name))
                {
                    skippedGuard++;
                    continue;
                }

                var take = (int)Math.Min(remaining, Math.Min(f.Length, 20L * 1024 * 1024));
                var buffer = new byte[take];
                await using (var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Seek(Math.Max(0, fs.Length - take), SeekOrigin.Begin);
                    var read = await fs.ReadAtLeastAsync(buffer, take, throwOnEndOfStream: false, ct);
                    Array.Resize(ref buffer, read);
                }

                if (Array.IndexOf(buffer, (byte)0) >= 0)
                {
                    notes.Add($"Skipped binary file {f.Name}.");
                    continue;
                }

                var scrubbed = Redactor.ScrubUtf8(buffer, out var r);
                redactions += r;
                remaining -= scrubbed.Length;
                files.Add(new CollectedLog(sourceName + "/" + f.Name, scrubbed, f.Length > take));
            }
        }

        if (skippedGuard > 0)
        {
            notes.Add($"{skippedGuard} file(s) were not collected because their names suggest journals, cards, keys or transactions.");
        }

        return new SourceResult(files, redactions, notes);
    }
}

/// <summary>Windows event log (Application or System), newest entries first, within the window and size limit. Windows only; not tested on Windows in this repository's build environment.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsEventLogSource(string sourceName, string logName, int maxEvents = 5000) : ILogSource
{
    public string SourceName => sourceName;

    public Task<SourceResult> CollectAsync(LogQuery query, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var count = 0;
        var since = query.SinceUtc.UtcDateTime.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        var q = new System.Diagnostics.Eventing.Reader.EventLogQuery(logName, System.Diagnostics.Eventing.Reader.PathType.LogName, $"*[System[TimeCreated[@SystemTime>='{since}']]]") { ReverseDirection = true };
        using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(q);
        for (var e = reader.ReadEvent(); e is not null && count < maxEvents && sb.Length < query.MaxBytes; e = reader.ReadEvent())
        {
            ct.ThrowIfCancellationRequested();
            using (e)
            {
                string msg;
                try
                {
                    msg = (e.FormatDescription() ?? string.Empty).ReplaceLineEndings(" ");
                }
                catch (System.Diagnostics.Eventing.Reader.EventLogException)
                {
                    msg = "(message not available)";
                }

                sb.Append(e.TimeCreated?.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture)).Append(' ').Append(e.LevelDisplayName).Append(' ')
                    .Append(e.ProviderName).Append(" id=").Append(e.Id).Append(' ').AppendLine(msg);
                count++;
            }
        }

        var text = Redactor.Scrub(sb.ToString(), out var r);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > query.MaxBytes)
        {
            bytes = bytes[..(int)query.MaxBytes];
        }

        return Task.FromResult(new SourceResult([new CollectedLog($"{sourceName}/{logName}.log", bytes, count >= maxEvents)], r, []));
    }
}
