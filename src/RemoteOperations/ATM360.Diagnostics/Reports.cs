using System.Net;
using System.Text;
using System.Text.Json;

namespace Atm360.Diagnostics;

public sealed record ReportSection(string Title, IReadOnlyList<KeyValuePair<string, string>> Facts, IReadOnlyList<string>? Header = null, IReadOnlyList<IReadOnlyList<string>>? Rows = null);

public sealed record DiagnosticReport(string Title, string TerminalId, Guid CommandId, DateTimeOffset CreatedUtc, IReadOnlyList<ReportSection> Sections, IReadOnlyList<string> Notes);

public static class ReportWriter
{
    public static byte[] ToJson(DiagnosticReport r) => JsonSerializer.SerializeToUtf8Bytes(r, BundleBuilder.Json);

    /// <summary>A single self-contained page: no script, no external resources, every value HTML-encoded.</summary>
    public static byte[] ToHtml(DiagnosticReport r)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">");
        sb.Append("<title>").Append(E(r.Title)).Append("</title><style>body{font-family:Segoe UI,Arial,sans-serif;margin:24px;color:#222}h1{font-size:20px}h2{font-size:16px;margin-top:24px}")
          .Append("table{border-collapse:collapse;margin:8px 0}td,th{border:1px solid #ccc;padding:4px 8px;text-align:left;font-size:13px}th{background:#f2f2f2}.n{color:#666;font-size:12px}</style></head><body>");
        sb.Append("<h1>").Append(E(r.Title)).Append("</h1><p class=\"n\">Terminal ").Append(E(r.TerminalId)).Append(" · command ").Append(r.CommandId).Append(" · ")
          .Append(r.CreatedUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)).Append(" UTC</p>");
        foreach (var s in r.Sections)
        {
            sb.Append("<h2>").Append(E(s.Title)).Append("</h2>");
            if (s.Facts.Count > 0)
            {
                sb.Append("<table>");
                foreach (var (k, v) in s.Facts)
                {
                    sb.Append("<tr><th>").Append(E(k)).Append("</th><td>").Append(E(v)).Append("</td></tr>");
                }

                sb.Append("</table>");
            }

            if (s.Rows is { Count: > 0 })
            {
                sb.Append("<table>");
                if (s.Header is { Count: > 0 })
                {
                    sb.Append("<tr>").Append(string.Concat(s.Header.Select(h => "<th>" + E(h) + "</th>"))).Append("</tr>");
                }

                foreach (var row in s.Rows)
                {
                    sb.Append("<tr>").Append(string.Concat(row.Select(c => "<td>" + E(c) + "</td>"))).Append("</tr>");
                }

                sb.Append("</table>");
            }
        }

        if (r.Notes.Count > 0)
        {
            sb.Append("<h2>Notes</h2><ul>").Append(string.Concat(r.Notes.Select(n => "<li>" + E(n) + "</li>"))).Append("</ul>");
        }

        sb.Append("</body></html>");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>A plain text PDF summary (Helvetica, A4, paginated). Characters outside basic Latin become '?'. Sections list facts and the first rows of each table.</summary>
    public static byte[] ToPdf(DiagnosticReport r, int maxTableRows = 25)
    {
        var lines = new List<string> { r.Title, $"Terminal {r.TerminalId}   Command {r.CommandId}", r.CreatedUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " UTC", string.Empty };
        foreach (var s in r.Sections)
        {
            lines.Add(s.Title.ToUpperInvariant());
            lines.AddRange(s.Facts.Select(f => $"  {f.Key}: {f.Value}"));
            if (s.Rows is not null)
            {
                lines.AddRange(s.Rows.Take(maxTableRows).Select(row => "  " + string.Join(" | ", row)));
                if (s.Rows.Count > maxTableRows)
                {
                    lines.Add($"  ... {s.Rows.Count - maxTableRows} more in the JSON report");
                }
            }

            lines.Add(string.Empty);
        }

        lines.AddRange(r.Notes.Select(n => "Note: " + n));
        var wrapped = lines.SelectMany(l => Wrap(Ascii(l), 100)).ToList();
        const int perPage = 56;
        var pages = wrapped.Chunk(perPage).ToList();
        if (pages.Count == 0)
        {
            pages.Add([string.Empty]);
        }

        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', pages.Select((_, i) => $"{4 + (i * 2)} 0 R"))}] /Count {pages.Count} >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };
        for (var i = 0; i < pages.Count; i++)
        {
            var sb = new StringBuilder("BT /F1 9 Tf 40 800 Td 14 TL\n");
            foreach (var l in pages[i])
            {
                sb.Append('(').Append(l.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")).Append(") Tj T*\n");
            }

            sb.Append("ET");
            var content = sb.ToString();
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents {5 + (i * 2)} 0 R >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append("xref\n0 ").Append(objects.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (var o in offsets)
        {
            pdf.Append(o.ToString("D10", System.Globalization.CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        pdf.Append("trailer\n<< /Size ").Append(objects.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    private static string Ascii(string s) => new(s.Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());

    private static IEnumerable<string> Wrap(string line, int width)
    {
        if (line.Length <= width)
        {
            yield return line;
            yield break;
        }

        for (var i = 0; i < line.Length; i += width)
        {
            yield return line.Substring(i, Math.Min(width, line.Length - i));
        }
    }
}
