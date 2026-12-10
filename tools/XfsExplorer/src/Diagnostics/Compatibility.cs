using Atm360.Devices;
using Atm360.Devices.Xfs;
using Atm360.Xfs;
using Atm360.Xfs.Events;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics.Tools;

namespace Atm360.XfsExplorer.Diagnostics.Certification;

public sealed record AgentExpectation(DeviceClassId Class, uint Category, bool AgentHasTranslator, string AgentUses);

public sealed record StatusObservation(string Service, DeviceClassId Class, uint Category, IReadOnlyList<ushort> LeadingWords, string Atm360State, string Signals, string? Issue);

public sealed record EventObservation(string Service, uint EventCode, string EventName, ExplorerEventClass Class, string Atm360Kind, string? Issue);

public sealed record CompatibilityReport(
    IReadOnlyList<AgentExpectation> Expectations,
    IReadOnlyList<StatusObservation> Statuses,
    IReadOnlyList<EventObservation> Events,
    IReadOnlyList<string> Issues)
{
    public bool Compatible => Issues.Count == 0;
}

/// <summary>
/// ATM360 compatibility check (Phase 9): compares what the machine actually returned with what ATM360.Agent expects, using the Agent's own
/// translators for the status mapping and its own NotificationTranslator for the event mapping, so the check cannot drift from the Agent.
/// </summary>
public static class CompatibilityChecker
{
    public static IReadOnlyList<AgentExpectation> Expectations { get; } =
    [
        new(DeviceClassId.Cdm, 301, true, "Dispenser status and, via category 303, the cash unit list."),
        new(DeviceClassId.Idc, 201, true, "Card reader status."),
        new(DeviceClassId.Ptr, 101, true, "Printer status."),
        new(DeviceClassId.Pin, 401, true, "PIN pad status only. No keys or PIN data are read."),
        new(DeviceClassId.Siu, 801, true, "Doors, indicators and sensors."),
        new(DeviceClassId.Cim, 1301, true, "Cash-in half of a recycler."),
        new(DeviceClassId.Dep, 601, false, "Not monitored; the Agent only needs to tolerate the device."),
        new(DeviceClassId.Cam, 1001, false, "Not monitored; the Agent only needs to tolerate the device."),
        new(DeviceClassId.Bcr, 1501, false, "Not monitored; the Agent only needs to tolerate the device."),
    ];

    public static CompatibilityReport Check(IReadOnlyList<StatusCapture> statuses, IReadOnlyList<ExplorerEvent> events)
    {
        var issues = new List<string>();
        var obs = new List<StatusObservation>();
        foreach (var s in statuses.Where(s => s.Category == DeviceClasses.StatusCategory(s.DeviceClass)))
        {
            var expect = Expectations.FirstOrDefault(e => e.Class == s.DeviceClass);
            var words = s.Raw is { BufferHex.Length: > 0 } r ? Words(HexParser.Parse(r.BufferHex)) : [];
            var state = s.Fields.GetValueOrDefault("deviceState") ?? "(not decoded)";
            var signals = s.Fields.GetValueOrDefault("signals") ?? string.Empty;
            string? issue = null;
            if (!s.Success)
            {
                issue = $"Status read failed ({s.ErrorText}).";
            }
            else if (expect is null)
            {
                issue = "ATM360 has no expectation for this device class.";
            }
            else if (expect.AgentHasTranslator && s.ParsedJson is null)
            {
                issue = "The Agent's translator could not decode this status: " + (s.ErrorText ?? "unknown reason") + ". Compare the raw words with the vendor header.";
            }
            else if (signals.Contains(nameof(DeviceSignal.UnrecognizedStatusCode), StringComparison.Ordinal))
            {
                issue = $"Unknown status code: the Agent maps at least one value to 'unrecognised'. Leading words: {string.Join(' ', words.Take(12).Select(w => w.ToString(System.Globalization.CultureInfo.InvariantCulture)))}.";
            }
            else if (state == nameof(DeviceState.Unknown))
            {
                issue = "Device state maps to Unknown, so the status projection cannot use this device.";
            }

            if (issue is not null)
            {
                issues.Add($"{s.LogicalName}: {issue}");
            }

            obs.Add(new StatusObservation(s.LogicalName, s.DeviceClass, s.Category, words, state, signals, issue));
        }

        var evObs = new List<EventObservation>();
        foreach (var e in events)
        {
            var (kind, issue) = MapEvent(e);
            if (issue is not null)
            {
                issues.Add($"{e.Service}: event {e.EventName} ({e.EventCode}): {issue}");
            }

            evObs.Add(new EventObservation(e.Service, e.EventCode, e.EventName, e.EventClass, kind, issue));
        }

        return new CompatibilityReport(Expectations, obs, evObs, issues);
    }

    private static (string Kind, string? Issue) MapEvent(ExplorerEvent e)
    {
        XfsEvent xfs = e.EventClass switch
        {
            ExplorerEventClass.System => new XfsSystemEvent { ServiceHandle = 0, ServiceClass = (XfsServiceClass)(int)e.DeviceClass, EventClass = XfsEventClass.System, EventId = e.EventCode, ReceivedUtc = e.Timestamp },
            ExplorerEventClass.User => new XfsUserEvent { ServiceHandle = 0, ServiceClass = (XfsServiceClass)(int)e.DeviceClass, EventClass = XfsEventClass.User, EventId = e.EventCode, ReceivedUtc = e.Timestamp },
            ExplorerEventClass.Execute => new XfsExecuteEvent { ServiceHandle = 0, ServiceClass = (XfsServiceClass)(int)e.DeviceClass, EventClass = XfsEventClass.Execute, EventId = e.EventCode, ReceivedUtc = e.Timestamp },
            ExplorerEventClass.Diagnostic => new XfsDiagnosticEvent { ServiceHandle = 0, ServiceClass = (XfsServiceClass)(int)e.DeviceClass, EventClass = XfsEventClass.System, EventId = e.EventCode, ReceivedUtc = e.Timestamp, Kind = XfsDiagnosticKind.DecoderFailed },
            _ => new XfsServiceEvent { ServiceHandle = 0, ServiceClass = (XfsServiceClass)(int)e.DeviceClass, EventClass = XfsEventClass.Service, EventId = e.EventCode, ReceivedUtc = e.Timestamp },
        };
        var descriptor = new DeviceDescriptor { DeviceId = e.Service, DeviceClass = DeviceClass.CardReader, LogicalName = e.Service };
        var kind = NotificationTranslator.Translate(xfs, descriptor, VendorType.GenericXfs).Kind;
        var issue = kind == DeviceNotificationKind.SystemEvent && e.EventClass == ExplorerEventClass.System
            ? "Unknown system event code: the Agent keeps it as a generic critical event with no specific meaning."
            : null;
        return (kind.ToString(), issue);
    }

    private static List<ushort> Words(byte[] bytes)
    {
        var words = new List<ushort>();
        for (var i = 0; i + 1 < bytes.Length && words.Count < 32; i += 2)
        {
            words.Add(BitConverter.ToUInt16(bytes, i));
        }

        return words;
    }

    public static string Markdown(CompatibilityReport r)
    {
        var sb = new System.Text.StringBuilder("# ATM360 compatibility report\n\n");
        _ = sb.AppendLine(r.Compatible ? "**No mapping issues found** in what was observed." : $"**{r.Issues.Count} mapping issue(s) found.**").AppendLine();
        _ = sb.AppendLine("## Status: actual response versus the Agent's mapping").AppendLine();
        _ = sb.AppendLine(Reporting.Md.Table(["Service", "Class", "Leading raw words", "ATM360 state", "Signals", "Issue"],
            r.Statuses.Select(s => new string?[] { s.Service, DeviceClasses.ShortName(s.Class), string.Join(' ', s.LeadingWords.Take(8)), s.Atm360State, s.Signals, s.Issue })));
        _ = sb.AppendLine("## Events").AppendLine();
        _ = sb.AppendLine(Reporting.Md.Table(["Service", "Event", "Code", "ATM360 kind", "Issue"],
            r.Events.Select(e => new string?[] { e.Service, e.EventName, e.EventCode.ToString(System.Globalization.CultureInfo.InvariantCulture), e.Atm360Kind, e.Issue })));
        _ = sb.AppendLine("The projection itself (device state to ATM state) is verified by the server test suite. This check only confirms the Agent will hand it usable device facts.");
        return sb.ToString();
    }
}
