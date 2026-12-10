using System.Globalization;
using System.Text;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.Reporting;

/// <summary>Everything a report is built from. Plain data, so reports can be rebuilt later from a stored session.</summary>
public sealed record ReportInput(
    EnvironmentSnapshot Environment,
    IReadOnlyList<ConnectionInfo> Connections,
    IReadOnlyList<StatusCapture> Statuses,
    IReadOnlyList<ExplorerEvent> Events,
    IReadOnlyList<SafetyAuditEntry> SafetyAudit,
    string ToolVersion);

/// <summary>One row of the capability matrix: what the Explorer could actually establish for each logical service.</summary>
public sealed record CapabilityRow(string LogicalName, DeviceClassId DeviceClass, bool Opened, bool StatusRead, bool StatusParsed, bool RawCaptured, string Health, string? Note);

public static class ReportBuilder
{
    private static string Ts(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    public static IReadOnlyList<CapabilityRow> CapabilityMatrix(ReportInput input)
    {
        var rows = new List<CapabilityRow>();
        foreach (var c in input.Connections.GroupBy(c => c.LogicalName, StringComparer.OrdinalIgnoreCase).Select(g => g.OrderBy(x => x.ChangedAt).Last()))
        {
            var statuses = input.Statuses.Where(s => string.Equals(s.LogicalName, c.LogicalName, StringComparison.OrdinalIgnoreCase)).ToList();
            var status = statuses.LastOrDefault();
            rows.Add(new CapabilityRow(c.LogicalName, c.DeviceClass, c.State == ConnectionState.Connected || statuses.Count > 0, status?.Success == true,
                status?.ParsedJson is not null, status?.Raw is { BufferBytesCaptured: > 0 }, (status?.Health ?? StateColors.For(c.State)).ToString(),
                c.State == ConnectionState.Error ? c.LastError : status?.ErrorText));
        }

        return rows;
    }

    public static string EnvironmentMarkdown(ReportInput i)
    {
        var e = i.Environment;
        var sb = new StringBuilder("# Environment summary\n\n");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Captured {Ts(e.CapturedAt)} by ATM360 XFS Explorer {i.ToolVersion}.").AppendLine();
        _ = sb.Append(Md.Table(["Item", "Value"],
        [
            ["Machine", e.MachineName], ["Operating system", $"{e.OsDescription} ({e.OsVersion})"],
            ["OS / process bitness", $"{(e.Is64BitOs ? "64" : "32")}-bit OS, {(e.Is64BitProcess ? "64" : "32")}-bit process"],
            ["XFS manager DLL", e.XfsManagerDllPath ?? "not found"], ["XFS manager DLL version", e.XfsManagerDllVersion ?? "unknown"],
            ["XFS manager loadable", e.XfsManagerLoadable ? "yes" : "no"], ["XFS API version (WFSStartUp)", e.XfsManagerVersion ?? "not started"],
            ["Detected vendor", e.DetectedVendor ?? "unknown (confirm manually)"], ["Detected model", e.DetectedModel ?? "unknown (confirm manually)"],
        ]));
        if (e.Warnings.Count > 0)
        {
            _ = sb.AppendLine().AppendLine("## Warnings").AppendLine();
            foreach (var w in e.Warnings)
            {
                _ = sb.AppendLine($"- {w}");
            }
        }

        return sb.ToString();
    }

    public static string InventoryMarkdown(ReportInput i)
    {
        var sb = new StringBuilder("# Device inventory\n\n");
        foreach (var view in i.Environment.Registry.Where(v => v.KeyPresent))
        {
            _ = sb.AppendLine($"## {view.Hive}").AppendLine();
            _ = sb.AppendLine(Md.Table(["Logical service", "Class", "Provider", "Provider DLL", "Version"],
                view.LogicalServices.Select(s => new string?[] { s.LogicalName, s.DeviceClass == DeviceClassId.Unknown ? $"? ({s.ClassText})" : DeviceClasses.ShortName(s.DeviceClass), s.ProviderName, s.ProviderDll, s.ProviderVersion })));
        }

        if (i.Environment.Registry.All(v => !v.KeyPresent))
        {
            _ = sb.AppendLine("No XFS configuration was found in the registry.");
        }

        return sb.ToString();
    }

    public static string StatusMarkdown(ReportInput i)
    {
        var sb = new StringBuilder("# Device status report\n\n");
        _ = sb.AppendLine(Md.Table(["Service", "Class", "Read at (UTC)", "Result", "Health", "State", "Signals"],
            i.Statuses.Select(s => new string?[] { s.LogicalName, DeviceClasses.ShortName(s.DeviceClass), Ts(s.CapturedAt), s.Success ? "ok" : $"error {s.ResultCode}",
                s.Health.ToString(), s.Fields.GetValueOrDefault("deviceState"), s.Fields.GetValueOrDefault("signals") })));
        return sb.ToString();
    }

    public static string EventsMarkdown(ReportInput i)
    {
        var bySeverity = i.Events.GroupBy(e => e.Severity).OrderByDescending(g => g.Key).Select(g => $"{g.Key}: {g.Count()}");
        return $"# Event report\n\n{i.Events.Count} events ({string.Join(", ", bySeverity)}).\n\n" + Md.Table(["Time (UTC)", "Service", "Event", "Severity", "Data"],
            i.Events.Select(e => new string?[] { Ts(e.Timestamp), e.Service, $"{e.EventName} ({e.EventCode})", e.Severity.ToString(), e.Data }));
    }

    public static string CapabilityCsv(ReportInput i) =>
        Csv.Build(["logicalName", "class", "opened", "statusRead", "statusParsed", "rawCaptured", "health", "note"],
            CapabilityMatrix(i).Select(r => new string?[] { r.LogicalName, DeviceClasses.ShortName(r.DeviceClass), YesNo(r.Opened), YesNo(r.StatusRead), YesNo(r.StatusParsed), YesNo(r.RawCaptured), r.Health, r.Note }));

    public static string SummaryMarkdown(ReportInput i)
    {
        var matrix = CapabilityMatrix(i);
        var sb = new StringBuilder("# ATM360 XFS Explorer report\n\n");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Machine **{i.Environment.MachineName}**, generated {Ts(i.Environment.CapturedAt)}.").AppendLine();
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"- Services opened: {matrix.Count(r => r.Opened)} of {matrix.Count}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"- Status reads succeeded: {matrix.Count(r => r.StatusRead)}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"- Events captured: {i.Events.Count}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"- Read-only guard: {i.SafetyAudit.Count(a => a.Allowed)} operations allowed, {i.SafetyAudit.Count(a => !a.Allowed)} blocked").AppendLine();
        _ = sb.AppendLine("This report describes what this tool observed on this machine at this time. It is not a certification of the device.");
        return sb.ToString();
    }

    /// <summary>The full evidence package: machine info, XFS configuration, device status, events, capability matrix, trace-ready summaries.</summary>
    public static byte[] Package(ReportInput i, IReadOnlyList<TraceEntry>? trace = null) => Zip.Build(
    [
        ("summary.md", SummaryMarkdown(i)),
        ("environment.md", EnvironmentMarkdown(i)),
        ("machine-info.json", Json.Serialize(i.Environment with { Registry = [] })),
        ("xfs-configuration.json", Json.Serialize(i.Environment.Registry)),
        ("device-inventory.md", InventoryMarkdown(i)),
        ("device-status.json", Json.Serialize(i.Statuses)),
        ("device-status.md", StatusMarkdown(i)),
        ("events.json", TraceExporter.EventsJson(i.Events)),
        ("events.md", EventsMarkdown(i)),
        ("capability-matrix.csv", CapabilityCsv(i)),
        ("connections.json", Json.Serialize(i.Connections)),
        ("safety-audit.json", Json.Serialize(i.SafetyAudit)),
        ("trace.json", TraceExporter.TraceJson(trace ?? [])),
    ]);

    private static string YesNo(bool b) => b ? "yes" : "no";
}
