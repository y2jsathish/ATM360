using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Atm360.Devices;
using ClosedXML.Excel;

namespace Atm360.VendorCertification;

public sealed record LabState(VendorType Vendor, IReadOnlyList<TestCase> Cases, VendorResults Results, PilotResult? Pilot, VendorVerdict Verdict);

public static class Reports
{
    public static IReadOnlyList<LabState> Load(Lab lab, bool blank = false)
    {
        var criteria = lab.LoadCriteria();
        var states = new List<LabState>();
        foreach (var v in Vendors.All)
        {
            var cases = Catalog.For(v);
            var results = blank ? Lab.Template(v) : lab.LoadResults(v) ?? Lab.Template(v);
            var pilot = blank ? null : lab.LoadPilot(v);
            var issues = blank ? [] : Evidence.Verify(lab.VendorDir(v), results);
            var verdict = blank
                ? Evaluator.Evaluate(v, cases, results, pilot, criteria, issues)
                : new CertificationRunner(CertificationProvider.Default).Run(new CertificationContext(v, cases, results, pilot, criteria, lab.VendorDir(v)));
            states.Add(new LabState(v, cases, results, pilot, verdict));
        }

        return states;
    }

    public static void WriteWorkbook(IReadOnlyList<LabState> states, string path, string title)
    {
        using var wb = new XLWorkbook();

        var sum = wb.AddWorksheet("Summary");
        sum.Cell(1, 1).Value = title;
        sum.Cell(1, 1).Style.Font.Bold = true;
        sum.Cell(1, 1).Style.Font.FontSize = 14;
        string[] head = ["Vendor", "Verdict", "Applicable", "Pass", "Pass rate", "Mandatory", "Mandatory open", "Blockers", "Conditions", "Issues"];
        for (var i = 0; i < head.Length; i++)
        {
            sum.Cell(3, i + 1).Value = head[i];
        }

        var row = 4;
        foreach (var s in states)
        {
            var v = s.Verdict;
            sum.Cell(row, 1).Value = Vendors.Display(s.Vendor);
            sum.Cell(row, 2).Value = v.Verdict.ToString();
            sum.Cell(row, 3).Value = v.Applicable;
            sum.Cell(row, 4).Value = v.Pass;
            sum.Cell(row, 5).Value = v.PassRate;
            sum.Cell(row, 5).Style.NumberFormat.Format = "0.0%";
            sum.Cell(row, 6).Value = v.MandatoryTotal;
            sum.Cell(row, 7).Value = v.MandatoryOpen;
            sum.Cell(row, 8).Value = v.Blockers.Count;
            sum.Cell(row, 9).Value = v.Conditions.Count;
            sum.Cell(row, 10).Value = v.DataIssues.Count;
            sum.Cell(row, 2).Style.Fill.BackgroundColor = Fill(v.Verdict);
            row++;
        }

        Style(sum, 3, head.Length);

        var cap = wb.AddWorksheet("Capability matrix");
        string[] capHead = ["Device", "XFS class", "Capability", "ATM360 behaviour", "ATM360 monitoring", .. Vendors.All.Select(Vendors.Display)];
        for (var i = 0; i < capHead.Length; i++)
        {
            cap.Cell(1, i + 1).Value = capHead[i];
        }

        row = 2;
        foreach (var c in Matrices.Capability)
        {
            cap.Cell(row, 1).Value = c.Device.ToString();
            cap.Cell(row, 2).Value = c.XfsClass;
            cap.Cell(row, 3).Value = c.Capability;
            cap.Cell(row, 4).Value = c.Atm360Behaviour;
            cap.Cell(row, 5).Value = c.Support.ToString();
            for (var i = 0; i < states.Count; i++)
            {
                var rec = states[i].Results.Capabilities.FirstOrDefault(x => x.Device == c.Device && x.Capability == c.Capability);
                cap.Cell(row, 6 + i).Value = (rec?.State ?? CapabilityState.Unconfirmed).ToString();
            }

            row++;
        }

        Style(cap, 1, capHead.Length);

        var map = wb.AddWorksheet("Mapping matrix");
        string[] mapHead = ["Mapper", "XFS class", "Field", "Raw value", "XFS name", "ATM360 value", "Signal"];
        for (var i = 0; i < mapHead.Length; i++)
        {
            map.Cell(1, i + 1).Value = mapHead[i];
        }

        row = 2;
        foreach (var m in Matrices.Mapping)
        {
            map.Cell(row, 1).Value = m.Mapper;
            map.Cell(row, 2).Value = m.XfsClass;
            map.Cell(row, 3).Value = m.Field;
            map.Cell(row, 4).Value = m.Raw;
            map.Cell(row, 5).Value = m.XfsName;
            map.Cell(row, 6).Value = m.Atm360Value;
            map.Cell(row, 7).Value = m.Signal ?? string.Empty;
            row++;
        }

        Style(map, 1, mapHead.Length);

        var compat = wb.AddWorksheet("XFS compatibility");
        string[] compatHead = ["XFS class", "Device", "Minimum spec version", "Notes", .. Vendors.All.Select(v => Vendors.Display(v) + " SP version verified")];
        for (var i = 0; i < compatHead.Length; i++)
        {
            compat.Cell(1, i + 1).Value = compatHead[i];
        }

        row = 2;
        foreach (var c in Matrices.Compatibility)
        {
            compat.Cell(row, 1).Value = c.XfsClass;
            compat.Cell(row, 2).Value = c.Device;
            compat.Cell(row, 3).Value = c.MinSpecVersion;
            compat.Cell(row, 4).Value = c.Notes;
            for (var i = 0; i < states.Count; i++)
            {
                var env = states[i].Results.Environment;
                compat.Cell(row, 5 + i).Value = string.IsNullOrWhiteSpace(env.ServiceProviderVersion) ? "Unconfirmed" : env.ServiceProviderVersion;
            }

            row++;
        }

        Style(compat, 1, compatHead.Length);

        var cases = wb.AddWorksheet("Test cases");
        string[] caseHead = ["Case", "Vendor", "Device", "Category", "Title", "Mandatory", "Severity", "ATM360 monitoring", "Steps", "Expected", "Pass criteria", "Evidence required", "Outcome", "Tester", "Executed (UTC)", "Defect", "Notes"];
        for (var i = 0; i < caseHead.Length; i++)
        {
            cases.Cell(1, i + 1).Value = caseHead[i];
        }

        row = 2;
        foreach (var s in states)
        {
            var byId = s.Results.Results.ToDictionary(r => r.CaseId, StringComparer.Ordinal);
            foreach (var c in s.Cases)
            {
                byId.TryGetValue(c.Id, out var r);
                cases.Cell(row, 1).Value = c.Id;
                cases.Cell(row, 2).Value = Vendors.Display(s.Vendor);
                cases.Cell(row, 3).Value = c.Device?.ToString() ?? "Vendor level";
                cases.Cell(row, 4).Value = c.Category;
                cases.Cell(row, 5).Value = c.Title;
                cases.Cell(row, 6).Value = c.Mandatory ? "Yes" : "No";
                cases.Cell(row, 7).Value = c.Severity.ToString();
                cases.Cell(row, 8).Value = c.Support.ToString();
                cases.Cell(row, 9).Value = string.Join("\n", c.Steps.Select((x, i) => $"{i + 1}. {x}"));
                cases.Cell(row, 10).Value = c.Expected;
                cases.Cell(row, 11).Value = c.PassCriteria;
                cases.Cell(row, 12).Value = string.Join(", ", c.Evidence);
                cases.Cell(row, 13).Value = (r?.Outcome ?? Outcome.NotRun).ToString();
                cases.Cell(row, 14).Value = r?.Tester ?? string.Empty;
                cases.Cell(row, 15).Value = r?.ExecutedUtc?.UtcDateTime.ToString("u", CultureInfo.InvariantCulture) ?? string.Empty;
                cases.Cell(row, 16).Value = r?.DefectRef ?? string.Empty;
                cases.Cell(row, 17).Value = r?.Notes ?? string.Empty;
                row++;
            }
        }

        Style(cases, 1, caseHead.Length);
        cases.Columns(9, 11).Width = 50;
        cases.Rows().Style.Alignment.WrapText = true;
        cases.Range(1, 1, 1, caseHead.Length).SetAutoFilter();

        var pilot = wb.AddWorksheet("Pilot");
        string[] pilotHead = ["Vendor", "ATMs", "Days", "ATM-days", "Status mismatches", "False alerts", "Missed faults", "Notes"];
        for (var i = 0; i < pilotHead.Length; i++)
        {
            pilot.Cell(1, i + 1).Value = pilotHead[i];
        }

        row = 2;
        foreach (var s in states)
        {
            var p = s.Pilot;
            pilot.Cell(row, 1).Value = Vendors.Display(s.Vendor);
            pilot.Cell(row, 2).Value = p?.AtmCount ?? 0;
            pilot.Cell(row, 3).Value = p?.Days ?? 0;
            pilot.Cell(row, 4).Value = p?.AtmDays ?? 0;
            pilot.Cell(row, 5).Value = p?.StatusMismatches ?? 0;
            pilot.Cell(row, 6).Value = p?.FalseAlerts ?? 0;
            pilot.Cell(row, 7).Value = p?.MissedFaults ?? 0;
            pilot.Cell(row, 8).Value = p?.Notes ?? string.Empty;
            row++;
        }

        Style(pilot, 1, pilotHead.Length);

        var accept = wb.AddWorksheet("Acceptance criteria");
        var crit = new AcceptanceCriteria();
        string[][] rules =
        [
            ["Every applicable mandatory case", "Pass"],
            ["Any failed Critical case", "Blocks certification"],
            ["Lab environment (6 fields)", "All filled"],
            ["Evidence", "Every Pass and Fail has all required kinds; files exist; SHA-256 matches"],
            ["Overall pass rate", string.Create(CultureInfo.InvariantCulture, $"at least {crit.MinPassRate:P0} for Certified (below: Conditional)")],
            ["Pilot ATMs", $"at least {crit.PilotMinAtms}"],
            ["Pilot duration", string.Create(CultureInfo.InvariantCulture, $"at least {crit.PilotMinDays:F0} days")],
            ["Status mismatches", string.Create(CultureInfo.InvariantCulture, $"at most {crit.PilotMaxMismatchesPerAtmDay} per ATM-day")],
            ["False alerts", string.Create(CultureInfo.InvariantCulture, $"at most {crit.PilotMaxFalseAlertsPerAtmDay} per ATM-day")],
            ["Missed real faults", $"at most {crit.PilotMaxMissedFaults}"],
        ];
        accept.Cell(1, 1).Value = "Criterion";
        accept.Cell(1, 2).Value = "Requirement (defaults; the lab's acceptance-criteria.json overrides)";
        row = 2;
        foreach (var r in rules)
        {
            accept.Cell(row, 1).Value = r[0];
            accept.Cell(row, 2).Value = r[1];
            row++;
        }

        Style(accept, 1, 2);

        var issues = wb.AddWorksheet("Open items");
        issues.Cell(1, 1).Value = "Vendor";
        issues.Cell(1, 2).Value = "Kind";
        issues.Cell(1, 3).Value = "Item";
        row = 2;
        foreach (var s in states)
        {
            foreach (var (kind, list) in new[] { ("Blocker", s.Verdict.Blockers), ("Condition", s.Verdict.Conditions), ("Data issue", s.Verdict.DataIssues) })
            {
                foreach (var item in list)
                {
                    issues.Cell(row, 1).Value = Vendors.Display(s.Vendor);
                    issues.Cell(row, 2).Value = kind;
                    issues.Cell(row, 3).Value = item;
                    row++;
                }
            }
        }

        Style(issues, 1, 3);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        wb.SaveAs(path);
    }

    private static void Style(IXLWorksheet ws, int headerRow, int cols)
    {
        var h = ws.Range(headerRow, 1, headerRow, cols);
        h.Style.Font.Bold = true;
        h.Style.Fill.BackgroundColor = XLColor.FromHtml("#1F3A5F");
        h.Style.Font.FontColor = XLColor.White;
        ws.SheetView.FreezeRows(headerRow);
        ws.Columns().AdjustToContents(1, 200);
        foreach (var c in ws.ColumnsUsed())
        {
            if (c.Width > 60)
            {
                c.Width = 60;
            }
        }
    }

    private static XLColor Fill(Verdict v) => v switch
    {
        Verdict.Certified => XLColor.FromHtml("#C6EFCE"),
        Verdict.Conditional => XLColor.FromHtml("#FFEB9C"),
        _ => XLColor.FromHtml("#FFC7CE"),
    };

    public static string SummaryJson(IReadOnlyList<LabState> states) => JsonSerializer.Serialize(
        states.Select(s => new { vendor = Vendors.Display(s.Vendor), verdict = s.Verdict.Verdict, s.Verdict.Applicable, s.Verdict.Pass, s.Verdict.PassRate, s.Verdict.MandatoryTotal, s.Verdict.MandatoryOpen, s.Verdict.Blockers, s.Verdict.Conditions, s.Verdict.DataIssues }),
        Json.Options);

    /// <summary>One self-contained HTML file: no scripts, no external requests. Vendor by device grid plus verdicts and open items.</summary>
    public static string Dashboard(IReadOnlyList<LabState> states, DateTimeOffset generatedUtc)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var devices = Enum.GetValues<CertDevice>();
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>ATM360 vendor certification</title><style>")
          .Append("body{font:14px/1.4 system-ui,Segoe UI,sans-serif;margin:24px;color:#1b1f23}h1{font-size:20px}table{border-collapse:collapse;margin:12px 0}")
          .Append("th,td{border:1px solid #c8ccd0;padding:6px 10px;text-align:center}th{background:#1f3a5f;color:#fff}td.l{text-align:left}")
          .Append(".Certified{background:#c6efce}.Conditional{background:#ffeb9c}.NotCertified{background:#ffc7ce}.na{color:#777;background:#f3f4f6}")
          .Append("small{color:#555}</style></head><body>");
        sb.Append("<h1>ATM360 multi-vendor certification</h1><small>Generated ").Append(generatedUtc.UtcDateTime.ToString("u", CultureInfo.InvariantCulture)).Append(". Counts are pass / applicable cases per device.</small>");

        sb.Append("<h2>Verdicts</h2><table><tr><th>Vendor</th><th>Verdict</th><th>Pass rate</th><th>Mandatory open</th><th>Blockers</th><th>Conditions</th><th>Data issues</th></tr>");
        foreach (var s in states)
        {
            var v = s.Verdict;
            sb.Append("<tr><td class=\"l\">").Append(E(Vendors.Display(s.Vendor))).Append("</td><td class=\"").Append(v.Verdict).Append("\">").Append(v.Verdict)
              .Append("</td><td>").Append(v.PassRate.ToString("P0", CultureInfo.InvariantCulture)).Append("</td><td>").Append(v.MandatoryOpen).Append("</td><td>").Append(v.Blockers.Count)
              .Append("</td><td>").Append(v.Conditions.Count).Append("</td><td>").Append(v.DataIssues.Count).Append("</td></tr>");
        }

        sb.Append("</table><h2>Vendor by device</h2><table><tr><th>Vendor</th><th>Vendor level</th>");
        foreach (var d in devices)
        {
            sb.Append("<th>").Append(d).Append("</th>");
        }

        sb.Append("</tr>");
        foreach (var s in states)
        {
            sb.Append("<tr><td class=\"l\">").Append(E(Vendors.Display(s.Vendor))).Append("</td>");
            foreach (var d in new CertDevice?[] { null }.Concat(devices.Select(x => (CertDevice?)x)))
            {
                var ds = s.Verdict.Devices.FirstOrDefault(x => x.Device == d);
                if (ds is null || ds.Total == ds.NotApplicable)
                {
                    sb.Append("<td class=\"na\">n/a</td>");
                    continue;
                }

                var applicable = ds.Total - ds.NotApplicable;
                var cls = ds.Fail > 0 || ds.MandatoryOpen > 0 ? "NotCertified" : ds.Pass == applicable ? "Certified" : "Conditional";
                sb.Append("<td class=\"").Append(cls).Append("\">").Append(ds.Pass).Append(" / ").Append(applicable).Append("</td>");
            }

            sb.Append("</tr>");
        }

        sb.Append("</table><h2>Open items</h2>");
        foreach (var s in states)
        {
            var items = s.Verdict.Blockers.Concat(s.Verdict.Conditions).Concat(s.Verdict.DataIssues).ToList();
            sb.Append("<h3>").Append(E(Vendors.Display(s.Vendor))).Append(" (").Append(items.Count).Append(")</h3>");
            if (items.Count == 0)
            {
                sb.Append("<p>None.</p>");
                continue;
            }

            sb.Append("<ul>");
            foreach (var i in items.Take(25))
            {
                sb.Append("<li>").Append(E(i)).Append("</li>");
            }

            if (items.Count > 25)
            {
                sb.Append("<li>… and ").Append(items.Count - 25).Append(" more (see the workbook, sheet Open items).</li>");
            }

            sb.Append("</ul>");
        }

        sb.Append("</body></html>");
        return sb.ToString();
    }
}
