using System.Text;

namespace Atm360.XfsExplorer.Reporting;

public static class Csv
{
    /// <summary>RFC 4180 quoting plus spreadsheet formula-injection protection (device strings are untrusted).</summary>
    public static string Cell(string? value)
    {
        var v = value ?? string.Empty;
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            v = "'" + v;
        }

        return v.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : v;
    }

    public static string Row(params string?[] cells) => string.Join(',', cells.Select(Cell));

    public static string Build(string[] header, IEnumerable<string?[]> rows)
    {
        var sb = new StringBuilder();
        _ = sb.Append(Row(header)).Append("\r\n");
        foreach (var r in rows)
        {
            _ = sb.Append(Row(r)).Append("\r\n");
        }

        return sb.ToString();
    }
}

public static class Md
{
    /// <summary>Escapes a value for a Markdown table cell.</summary>
    public static string Cell(string? value) =>
        (value ?? string.Empty).Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    public static string Table(string[] header, IEnumerable<string?[]> rows)
    {
        var sb = new StringBuilder();
        _ = sb.Append("| ").Append(string.Join(" | ", header)).AppendLine(" |");
        _ = sb.Append('|').Append(string.Concat(header.Select(_ => " --- |"))).AppendLine();
        foreach (var r in rows)
        {
            _ = sb.Append("| ").Append(string.Join(" | ", r.Select(Cell))).AppendLine(" |");
        }

        return sb.ToString();
    }
}
