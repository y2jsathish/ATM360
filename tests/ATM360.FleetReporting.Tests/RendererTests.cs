using System.Text.Json;

namespace Atm360.FleetReporting.Tests;

public class RendererTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static ReportTable Table(params string[][] rows) => new("r", "Title", T0, ["A", "B"], [.. rows.Select(r => (IReadOnlyList<string>)r)], false, ["note"]);

    [Fact]
    public void Csv_quotes_every_field_and_doubles_quotes()
    {
        var csv = ReportRenderer.ToCsv(Table(new[] { "x", "he said \"hi\", twice" }));
        Assert.Equal("\"A\",\"B\"\r\n\"x\",\"he said \"\"hi\"\", twice\"\r\n", csv);
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+cmd|' /C calc'!A0", "'+cmd|' /C calc'!A0")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("-1+1", "'-1+1")]
    [InlineData("\tx", "'\tx")]
    [InlineData("-30", "-30")]
    [InlineData("+4.5", "+4.5")]
    [InlineData("plain", "plain")]
    [InlineData("", "")]
    public void Spreadsheet_formulas_are_defused_but_plain_numbers_are_kept(string input, string expected) => Assert.Equal(expected, ReportRenderer.Safe(input));

    [Fact]
    public void Json_has_columns_rows_by_name_and_the_notes()
    {
        var doc = JsonDocument.Parse(ReportRenderer.ToJson(Table(new[] { "1", "2" }, new[] { "3" })));
        var root = doc.RootElement;
        Assert.Equal("r", root.GetProperty("reportId").GetString());
        Assert.Equal("note", root.GetProperty("notes")[0].GetString());
        Assert.Equal("2", root.GetProperty("rows")[0].GetProperty("B").GetString());
        Assert.Equal(string.Empty, root.GetProperty("rows")[1].GetProperty("B").GetString());   // a short row is padded
    }

    [Fact]
    public void Format_decides_the_renderer_and_content_type()
    {
        Assert.StartsWith("{", ReportRenderer.Render(Table(new[] { "1", "2" }), ReportFormat.Json), StringComparison.Ordinal);
        Assert.StartsWith("\"A\"", ReportRenderer.Render(Table(new[] { "1", "2" }), ReportFormat.Csv), StringComparison.Ordinal);
        Assert.Equal("text/csv", ReportRenderer.ContentType(ReportFormat.Csv));
        Assert.Equal("application/json", ReportRenderer.ContentType(ReportFormat.Json));
        Assert.Equal(new byte[] { 1, 2 }, Enum.GetValues<ReportFormat>().Select(v => (byte)v).ToArray());
        Assert.Equal(new byte[] { 1, 2 }, Enum.GetValues<RunStatus>().Select(v => (byte)v).ToArray());
    }
}
