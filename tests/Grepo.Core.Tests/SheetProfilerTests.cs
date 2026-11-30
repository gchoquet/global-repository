using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Grepo.Core.Content;

namespace Grepo.Core.Tests;

public class SheetProfilerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "grepo-sheet-" + Guid.NewGuid().ToString("N")[..8]);
    public SheetProfilerTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    /// <summary>
    /// Sheet "Tests": a title row, a header (shared strings, units), then <paramref name="data"/> rows: an id, a pressure, a
    /// date (date-styled number) and a sparse text column (every other row empty, so Excel omits the cell).
    /// </summary>
    private string Xlsx(int data, bool dimension = true)
    {
        var p = Path.Combine(_dir, $"t{data}{dimension}.xlsx");
        using var doc = SpreadsheetDocument.Create(p, SpreadsheetDocumentType.Workbook);
        var wb = doc.AddWorkbookPart();
        wb.Workbook = new Workbook();
        var styles = wb.AddNewPart<WorkbookStylesPart>();
        styles.Stylesheet = new Stylesheet(
            new Fonts(new Font()), new Fills(new Fill()), new Borders(new Border()),
            new CellFormats(new CellFormat(), new CellFormat { NumberFormatId = 14, ApplyNumberFormat = true }));
        var sst = wb.AddNewPart<SharedStringTablePart>();
        sst.SharedStringTable = new SharedStringTable(
            new SharedStringItem(new Text("Hydrotest results")), new SharedStringItem(new Text("Test ID")),
            new SharedStringItem(new Text("Pressure (psig)")), new SharedStringItem(new Text("Test date")),
            new SharedStringItem(new Text("Remarks")), new SharedStringItem(new Text("ok")));
        var ws = wb.AddNewPart<WorksheetPart>();
        var sd = new SheetData();
        Cell S(string r, int i) => new(new CellValue(i.ToString())) { CellReference = r, DataType = CellValues.SharedString };
        sd.Append(new Row(S("A1", 0)) { RowIndex = 1 });
        sd.Append(new Row(S("A2", 1), S("B2", 2), S("C2", 3), S("D2", 4)) { RowIndex = 2 });
        for (uint r = 3; r < 3 + data; r++)
        {
            var row = new Row { RowIndex = r };
            row.Append(new Cell(new CellValue(r.ToString())) { CellReference = $"A{r}" },
                new Cell(new CellValue((1000.5 + r).ToString(System.Globalization.CultureInfo.InvariantCulture))) { CellReference = $"B{r}" },
                new Cell(new CellValue((45000 + r % 300).ToString())) { CellReference = $"C{r}", StyleIndex = 1 });
            if (r % 2 == 0) row.Append(S($"D{r}", 5));
            sd.Append(row);
        }
        ws.Worksheet = dimension ? new Worksheet(new SheetDimension { Reference = $"A1:D{2 + data}" }, sd) : new Worksheet(sd);
        wb.Workbook.AppendChild(new Sheets(new Sheet { Id = wb.GetIdOfPart(ws), SheetId = 1, Name = "Tests" }));
        return p;
    }

    [Fact]
    public void Small_sheet_exact_rows_header_types_units_and_dates()
    {
        var pr = SheetProfiler.Profile(Xlsx(11));
        Assert.Null(pr.Err);
        var sh = Assert.Single(pr.Sheets);
        Assert.Equal(("Tests", 11, (int?)2, false), (sh.Name, sh.Rows, sh.HeaderRow, sh.RowsEstimated));
        Assert.Equal(new[] { "Test ID", "Pressure (psig)", "Test date", "Remarks" }, sh.Columns.Select(c => c.Name));
        Assert.Equal(new[] { "integer", "number", "date", "text" }, sh.Columns.Select(c => c.Type));
        Assert.Equal("psig", sh.Columns[1].Unit);
        Assert.Equal(5, sh.Columns[3].Filled);                    // sparse: only even rows
        Assert.Equal(DateTime.FromOADate(45003), sh.Columns[2].From);
    }

    [Fact]
    public void A_large_sheet_counts_every_row()
    {
        var exact = Assert.Single(SheetProfiler.Profile(Xlsx(7000, dimension: false)).Sheets);
        Assert.Equal((7000, false), (exact.Rows, exact.RowsEstimated));     // no used range: counted to the end
        var est = Assert.Single(SheetProfiler.Profile(Xlsx(7000)).Sheets);
        Assert.Equal((7000, true), (est.Rows, est.RowsEstimated));          // used range: the rest from the range
    }

    [Fact]
    public void Csv_delimiter_header_and_types()
    {
        var p = Path.Combine(_dir, "flow.csv");
        File.WriteAllLines(p, new[] { "Station;Flow, MMSCFD;Date", "A;12,5;2024-01-02", "B;13;2024-03-04", "C;9.5;2024-05-06" });
        var sh = Assert.Single(SheetProfiler.Profile(p).Sheets);
        Assert.Equal((3, (int?)1), (sh.Rows, sh.HeaderRow));
        Assert.Equal(new[] { "Station", "Flow, MMSCFD", "Date" }, sh.Columns.Select(c => c.Name));
        Assert.Equal("MMSCFD", sh.Columns[1].Unit);
        Assert.Equal("date", sh.Columns[2].Type);
    }

    [Fact]
    public void The_summary_says_what_the_workbook_holds_and_whether_its_title_does()
    {
        var pr = SheetProfiler.Profile(Xlsx(11));
        Assert.Equal("Hydrotest results", pr.Title);                       // the title line at the top of the sheet
        Assert.Equal("good", pr.SummaryQuality);
        Assert.StartsWith("Hydrotest results: data: 11 rows · columns: Test ID, Pressure (psig), Test date, Remarks", pr.Summary);
        var csv = Path.Combine(_dir, "plain.csv");
        File.WriteAllLines(csv, new[] { "Station,Flow", "A,1", "B,2" });
        Assert.Equal(("data: 2 rows · columns: Station, Flow", "weak"), (SheetProfiler.Profile(csv).Summary, SheetProfiler.Profile(csv).SummaryQuality));
    }

    [Theory]
    [InlineData("Burst Pressure Calculator for Crack-like Flaws", true)]
    [InlineData("Hourly Data File", true)]
    [InlineData("(C) Copyright 1991,1993 Microsoft Corporation. All rights reserved.", false)]
    [InlineData("password to unprotect worksheets to edit embedded equations", false)]
    [InlineData("DO NOT USE - LINK SHARED EXTERNALLY.", false)]
    [InlineData("with one or multiples analyzers:", false)]
    [InlineData("Note: this sheet MUST be saved with VALUES displayed!", false)]
    [InlineData("https://www.example.org/151159.aspx", false)]
    public void Titles_are_titles_not_notices(string text, bool title) => Assert.Equal(title, SheetProfiler.LooksLikeTitle(text));

    [Theory]
    [InlineData("Tracks travel expenses by date, provider, and cost.", "Tracks travel expenses by date, provider, and cost.")]
    [InlineData("<think>hmm</think>\n\"Lists documents with metadata\"", "Lists documents with metadata.")]
    [InlineData("Unclear", null)]
    [InlineData("sure! here it is", null)]
    public void Model_answers_are_cleaned(string raw, string? clean) => Assert.Equal(clean, LocalModel.Clean(raw));

    [Fact]
    public void The_model_is_told_names_and_labels_never_values()
    {
        var pr = SheetProfiler.Profile(Xlsx(11));
        var facts = Grepo.Core.Store.CatalogStore.SpreadsheetFacts(@"D:\Data\Hydro\t11True.xlsx", pr.Title, pr.Summary,
            System.Text.Json.JsonSerializer.Serialize(pr.Sheets, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        Assert.Contains("File: t11True.xlsx", facts);
        Assert.Contains("Folder: Hydro", facts);
        Assert.Contains("columns Test ID, Pressure (psig), Test date, Remarks", facts);
        Assert.DoesNotContain("1003.5", facts);                                // a pressure value from row 3
    }

    [Theory]
    [InlineData("Pressure (psig)", "psig")]
    [InlineData("Wall thickness [in]", "in")]
    [InlineData("Length, ft", "ft")]
    [InlineData("Station name", null)]
    public void Units_from_headers(string header, string? unit) => Assert.Equal(unit, SheetProfiler.Unit(header));
}
