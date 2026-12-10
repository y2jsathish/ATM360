using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.Reporting;

public static class Json
{
    public static JsonSerializerOptions Options { get; } = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}

/// <summary>Trace and event exports: JSON, CSV, Markdown.</summary>
public static class TraceExporter
{
    private static string Ts(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public static string TraceJson(IReadOnlyList<TraceEntry> entries) => Json.Serialize(entries);

    public static string TraceCsv(IReadOnlyList<TraceEntry> entries) =>
        Csv.Build(["sequence", "timestampUtc", "kind", "service", "summary", "detail"],
            entries.Select(e => new string?[] { e.Sequence.ToString(CultureInfo.InvariantCulture), Ts(e.Timestamp), e.Kind.ToString(), e.Service, e.Summary, e.Detail }));

    public static string TraceMarkdown(IReadOnlyList<TraceEntry> entries)
    {
        var sb = new StringBuilder("# XFS trace\n\n");
        _ = sb.Append(CultureInfo.InvariantCulture, $"{entries.Count} entries.\n\n");
        _ = sb.Append(Md.Table(["#", "Time (UTC)", "Kind", "Service", "Summary"],
            entries.Select(e => new string?[] { e.Sequence.ToString(CultureInfo.InvariantCulture), Ts(e.Timestamp), e.Kind.ToString(), e.Service, e.Summary })));
        return sb.ToString();
    }

    public static string EventsJson(IReadOnlyList<ExplorerEvent> events) => Json.Serialize(events);

    public static string EventsCsv(IReadOnlyList<ExplorerEvent> events) =>
        Csv.Build(["sequence", "timestampUtc", "service", "class", "eventCode", "eventName", "severity", "data", "resultCode"],
            events.Select(e => new string?[] { e.Sequence.ToString(CultureInfo.InvariantCulture), Ts(e.Timestamp), e.Service, e.EventClass.ToString(), e.EventCode.ToString(CultureInfo.InvariantCulture),
                e.EventName, e.Severity.ToString(), e.Data, e.ResultCode.ToString(CultureInfo.InvariantCulture) }));

    public static string EventsMarkdown(IReadOnlyList<ExplorerEvent> events)
    {
        var sb = new StringBuilder("# XFS events\n\n");
        _ = sb.Append(CultureInfo.InvariantCulture, $"{events.Count} events.\n\n");
        _ = sb.Append(Md.Table(["Time (UTC)", "Service", "Class", "Event", "Severity", "Data"],
            events.Select(e => new string?[] { Ts(e.Timestamp), e.Service, e.EventClass.ToString(), $"{e.EventName} ({e.EventCode})", e.Severity.ToString(), e.Data })));
        return sb.ToString();
    }

    /// <summary>Trace bundle for a vendor: trace in all three formats plus events, zipped.</summary>
    public static byte[] TraceZip(IReadOnlyList<TraceEntry> trace, IReadOnlyList<ExplorerEvent> events, IReadOnlyList<SafetyAuditEntry>? audit = null)
    {
        var files = new List<(string, string)>
        {
            ("trace.json", TraceJson(trace)), ("trace.csv", TraceCsv(trace)), ("trace.md", TraceMarkdown(trace)),
            ("events.json", EventsJson(events)), ("events.csv", EventsCsv(events)),
        };
        if (audit is not null)
        {
            files.Add(("safety-audit.json", Json.Serialize(audit)));
        }

        return Zip.Build(files);
    }
}

public static class Zip
{
    public static byte[] Build(IEnumerable<(string Name, string Content)> files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var s = entry.Open();
                s.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        return ms.ToArray();
    }
}
