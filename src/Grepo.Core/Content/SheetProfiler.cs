using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace Grepo.Core.Content;

/// <summary>A column of a sheet, CSV or database table. Key: "pk" or "fk → table.column" (databases); Nullable: databases only.</summary>
public sealed record ColumnProfile(string Name, string Type, string? Unit, int Filled, DateTime? From = null, DateTime? To = null,
    string? Key = null, bool? Nullable = null);

public sealed record SheetProfile(string Name, int Rows, int? HeaderRow, IReadOnlyList<ColumnProfile> Columns, bool RowsEstimated = false);

/// <summary>
/// Summary: one line saying what the workbook is for, built from its own title and labels (owner 2026-11-29: "Calculates
/// burst pressure for cracking"); SummaryQuality "good" when it has a real title or named results, else "weak" (a
/// candidate for a sentence written by the local model later).
/// </summary>
public sealed record DataProfile(IReadOnlyList<SheetProfile> Sheets, IReadOnlyList<string> NamedRanges, string? Err,
    string? Title = null, string? Summary = null, string? SummaryQuality = null);

/// <summary>
/// What a spreadsheet or CSV holds, without its values (spec 4d): sheets, the header row, column names with inferred
/// types and units (from the header: "Pressure (psig)", "[in]"), filled counts, row counts, and the date range of date
/// columns. Read-only and offline. .xlsx/.xlsm with the OpenXml SDK only, streaming (the approach of Contoso-Report-Tools'
/// XlsxTableReader: shared strings resolved, columns from each cell's reference because Excel leaves empty cells out),
/// .csv/.tsv with delimiter and encoding sniffed. Legacy .xls and binary .xlsb are not read.
/// </summary>
public static partial class SheetProfiler
{
    public const int Version = 2;                         // 2: title, calculator inputs/results, summary
    public const long MaxBytes = 200L * 1024 * 1024;
    public const int SampleRows = 5000;      // types inferred from the first rows after the header; all rows counted
    public const int MaxColumns = 200, MaxSheets = 100, HeaderScan = 12;

    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".xlsx", ".xlsm", ".csv", ".tsv" };

    public static DataProfile Profile(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxBytes) return Fail("too-big");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            return Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".xlsx" or ".xlsm" => Workbook(fs),
                ".csv" => Delimited(fs, null),
                ".tsv" => Delimited(fs, '\t'),
                _ => Fail("format not profiled"),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Fail("read: " + e.Message); }
        catch (Exception e) { return Fail("parse: " + e.GetType().Name + (e.TargetSite is { } m ? " in " + m.Name : "")); }
    }

    private static DataProfile Fail(string err) => new(Array.Empty<SheetProfile>(), Array.Empty<string>(), err);

    // ---------- cells: text, number or date ----------

    private readonly record struct Cell(string Text, bool Number, bool Date, DateTime? When, bool Formula = false);

    // ---------- Excel ----------

    private static DataProfile Workbook(Stream s)
    {
        using var doc = SpreadsheetDocument.Open(s, false);
        var wb = doc.WorkbookPart ?? throw new InvalidDataException("no workbook part");
        var shared = wb.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().Select(i => i.InnerText).ToList() ?? new List<string>();
        var dateStyles = DateStyles(wb);
        var sheets = new List<SheetProfile>();
        var samples = new List<(string Sheet, List<Cell[]> Rows)>();
        foreach (var sh in wb.Workbook?.Sheets?.Elements<Sheet>().Take(MaxSheets) ?? Enumerable.Empty<Sheet>())
        {
            if (sh.Id?.Value is not { } rid || !wb.TryGetPartById(rid, out var part) || part is not WorksheetPart wp) continue;   // chart sheets, broken links
            var rows = new List<Cell[]>();
            int count = 0;
            int? lastRow = null;                       // the sheet's used range (<dimension ref="A1:Z1379700"/>)
            uint lastSeen = 0;
            bool estimated = false;
            // Only Read() moves the cursor in this loop; a row is read from the DOM of its own element, never by
            // LoadCurrentElement/Skip (whose cursor movement made the first version count every other row).
            using (var reader = OpenXmlReader.Create(wp))
                while (reader.Read())
                {
                    if (!reader.IsStartElement) continue;
                    if (reader.ElementType == typeof(SheetDimension))
                    {
                        var dim = reader.Attributes.FirstOrDefault(a => a.LocalName == "ref").Value;
                        if (dim?.Split(':').LastOrDefault() is { } end && int.TryParse(new string(end.SkipWhile(char.IsLetter).ToArray()), out var lr)) lastRow = lr;
                        continue;
                    }
                    if (reader.ElementType != typeof(Row)) continue;
                    if (rows.Count >= SampleRows + HeaderScan)
                    {
                        // past the sample: the rest of a large sheet is not parsed. With a used range the count is
                        // the rows seen plus the range below the last one seen (an estimate: blank rows inside it count);
                        // without one, rows are counted to the end.
                        if (lastRow is int lr2 && lr2 > lastSeen) { count += lr2 - (int)lastSeen; estimated = true; break; }
                        count++;
                        continue;
                    }
                    var row = (Row)reader.LoadCurrentElement()!;
                    lastSeen = row.RowIndex?.Value ?? lastSeen + 1;
                    var cells = new List<Cell>();
                    int fallback = 0;
                    foreach (var c in row.Elements<DocumentFormat.OpenXml.Spreadsheet.Cell>())
                    {
                        int col = ColumnIndex(c.CellReference?.Value) ?? fallback;
                        fallback = col + 1;
                        if (col >= MaxColumns) break;
                        while (cells.Count <= col) cells.Add(Empty);           // Excel leaves empty cells out
                        cells[col] = Read(c, shared, dateStyles) with { Formula = c.CellFormula != null };
                    }
                    if (cells.All(x => string.IsNullOrWhiteSpace(x.Text))) continue;
                    count++;
                    rows.Add(cells.ToArray());
                }
            sheets.Add(Summarise(sh.Name?.Value ?? "", rows, count) with { RowsEstimated = estimated });
            samples.Add((sh.Name?.Value ?? "", rows));
        }
        var names = wb.Workbook?.DefinedNames?.Elements<DefinedName>().Select(d => d.Name?.Value ?? "")
            .Where(n => n.Length > 0 && !n.StartsWith("_xlnm", StringComparison.Ordinal)).Take(200).ToList() ?? new List<string>();
        var props = doc.PackageProperties;
        var (title, summary, quality) = Describe(props.Title ?? props.Subject, samples, sheets);
        return new DataProfile(sheets, names, sheets.Count == 0 ? "no worksheets" : null, title, summary, quality);
    }

    // ---------- what the workbook is for ----------

    private static readonly HashSet<string> GenericTitles = new(StringComparer.OrdinalIgnoreCase)
        { "book1", "sheet1", "workbook", "untitled", "microsoft excel worksheet", "excel", "title", "data" };

    /// <summary>
    /// "Burst Pressure of Cracked Pipe: calculator (412 formulas) · inputs: OD, wall thickness, crack depth · results:
    /// failure pressure". The title: the file's own title property, else the title line at the top of the first sheet;
    /// inputs and results: labels with a typed-in number beside them (input) or a formula (result), the common layout
    /// of engineering calculators.
    /// </summary>
    private static (string? Title, string? Summary, string Quality) Describe(string? propTitle, List<(string Sheet, List<Cell[]> Rows)> samples, List<SheetProfile> sheets)
    {
        string? title = Tidy(propTitle) is { } pt && LooksLikeTitle(pt) ? pt : null;
        if (title == null && samples.Count > 0)
            foreach (var row in samples[0].Rows.Take(6))
            {
                var texts = row.Where(c => !c.Number && !c.Date && !c.Formula && (c.Text ?? "").Count(char.IsLetter) >= 6).ToList();
                if (texts.Count is 1 or 2 && row.Count(c => !string.IsNullOrWhiteSpace(c.Text)) <= 3)
                {
                    var best = texts.MaxBy(c => c.Text.Length).Text.Trim();
                    if (LooksLikeTitle(best)) { title = Tidy(best); break; }
                }
            }
        int formulas = samples.Sum(x => x.Rows.Sum(r => r.Count(c => c.Formula)));
        var inputs = new List<string>();
        var results = new List<string>();
        foreach (var (_, rows) in samples)
            foreach (var row in rows.Take(300))
            {
                // a calculator row holds a label, its value and perhaps a unit; a table row (many values) is data
                if (row.Count(c => !string.IsNullOrWhiteSpace(c.Text)) is < 2 or > 3) continue;
                for (int i = 0; i < row.Length - 1; i++)
                {
                    var label = row[i];
                    if (label.Number || label.Date || label.Formula || (label.Text ?? "").Count(char.IsLetter) < 2 || label.Text!.Length > 60
                        || label.Text.Contains("://", StringComparison.Ordinal)) continue;
                    // the value: the next filled cell within two columns (a unit column may sit between)
                    var value = row.Skip(i + 1).Take(2).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Text));
                    if (value.Text == null) continue;
                    var name = Tidy(label.Text.TrimEnd(':', '=', ' '))!;
                    if (value.Formula) { if (!results.Contains(name, StringComparer.OrdinalIgnoreCase)) results.Add(name); }
                    else if (value.Number && !inputs.Contains(name, StringComparer.OrdinalIgnoreCase)) inputs.Add(name);
                }
            }
        bool calculator = formulas >= 10 && results.Count > 0;
        var parts = new List<string>();
        if (calculator)
        {
            parts.Add($"calculator ({formulas} formulas)");
            if (inputs.Count > 0) parts.Add("inputs: " + Join(inputs, 5));
            parts.Add("results: " + Join(results, 5));
        }
        else
        {
            var data = sheets.Where(x => x.Columns.Count > 0).OrderByDescending(x => x.Rows).FirstOrDefault();
            if (data != null)
            {
                var cols = data.Columns.Where(c => !c.Name.StartsWith("column ", StringComparison.Ordinal)).Select(c => c.Name).ToList();
                parts.Add($"data: {data.Rows:N0} rows{(sheets.Count > 1 ? $" on '{data.Name}'" : "")}" + (cols.Count > 0 ? " · columns: " + Join(cols, 6) : ""));
            }
            if (formulas > 0) parts.Add($"{formulas} formulas");
        }
        var summary = (title != null ? title + ": " : "") + string.Join(" · ", parts.Where(x => x.Length > 0));
        // "good" only with a real title: labels alone rarely say what a workbook is for (the local model's job, later)
        bool good = title != null;
        return (title, summary.Length == 0 ? null : summary.TrimEnd(':', ' '), good ? "good" : "weak");
    }

    /// <summary>
    /// A title says what the workbook is: words, starting with a capital or a digit, not a notice ("(C) Copyright…",
    /// "password to unprotect…", "DO NOT USE…"), not a link, not a fragment ending in a colon.
    /// </summary>
    public static bool LooksLikeTitle(string? t)
    {
        if (string.IsNullOrWhiteSpace(t)) return false;
        t = t.Trim();
        if (t.Length is < 6 or > 150 || !t.Contains(' ') && t.Length < 12 || GenericTitles.Contains(t)) return false;
        if (!(char.IsUpper(t[0]) || char.IsDigit(t[0])) || t.EndsWith(':') || t.Contains("://", StringComparison.Ordinal)) return false;
        return !NoticeWords().IsMatch(t);
    }

    private static string Join(List<string> items, int max) =>
        items.Count == 0 ? "" : string.Join(", ", items.Take(max)) + (items.Count > max ? $" +{items.Count - max} more" : "");

    private static string? Tidy(string? s) => string.IsNullOrWhiteSpace(s) ? null : Spaces().Replace(s.Trim(), " ");

    private static Cell Read(DocumentFormat.OpenXml.Spreadsheet.Cell c, List<string> shared, HashSet<uint> dateStyles)
    {
        var raw = c.CellValue?.InnerText;
        var type = c.DataType?.Value;
        if (type == CellValues.SharedString)
            return Text(int.TryParse(raw, out var ix) && ix >= 0 && ix < shared.Count ? shared[ix] : "");
        if (type == CellValues.InlineString) return Text(c.InlineString?.InnerText ?? "");
        if (type == CellValues.String || type == CellValues.Error) return Text(raw ?? "");
        if (type == CellValues.Boolean) return new Cell(raw == "1" ? "TRUE" : "FALSE", false, false, null);
        if (raw != null && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            if (c.StyleIndex?.Value is uint st && dateStyles.Contains(st) && d is > 0 and < 2958466)
                return new Cell(raw, false, true, DateTime.FromOADate(d));
            return new Cell(raw, true, false, null);
        }
        return Text(raw ?? "");
    }

    /// <summary>Cell styles whose number format shows a date (built-in 14-22, 45-47, or a custom code with d, m, y).</summary>
    private static HashSet<uint> DateStyles(WorkbookPart wb)
    {
        var set = new HashSet<uint>();
        var ss = wb.WorkbookStylesPart?.Stylesheet;
        if (ss?.CellFormats == null) return set;
        var custom = ss.NumberingFormats?.Elements<NumberingFormat>()
            .Where(n => n.NumberFormatId?.Value != null && DateCode().IsMatch(QuotedOrBracketed().Replace(n.FormatCode?.Value ?? "", "")))
            .Select(n => n.NumberFormatId!.Value).ToHashSet() ?? new HashSet<uint>();
        uint i = 0;
        foreach (var cf in ss.CellFormats.Elements<CellFormat>())
        {
            var id = cf.NumberFormatId?.Value ?? 0;
            if (id is >= 14 and <= 22 or >= 45 and <= 47 || custom.Contains(id)) set.Add(i);
            i++;
        }
        return set;
    }

    private static int? ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        int col = 0, n = 0;
        foreach (var ch in reference)
        {
            if (ch is >= 'A' and <= 'Z') { col = col * 26 + (ch - 'A' + 1); n++; }
            else if (ch is >= 'a' and <= 'z') { col = col * 26 + (ch - 'a' + 1); n++; }
            else break;
        }
        return n == 0 ? null : col - 1;
    }

    // ---------- CSV / TSV ----------

    private static DataProfile Delimited(Stream s, char? delimiter)
    {
        var head = new byte[64 * 1024];
        int n = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        Encoding enc;
        try { new UTF8Encoding(false, true).GetString(head, 0, Math.Max(0, n - 4)); enc = new UTF8Encoding(false); }
        catch (DecoderFallbackException) { enc = Encoding.Latin1; }
        s.Position = 0;
        using var reader = new StreamReader(s, enc, detectEncodingFromByteOrderMarks: true);
        var first = new List<string>();
        for (int i = 0; i < 20 && reader.ReadLine() is { } l; i++) first.Add(l);
        char d = delimiter ?? Sniff(first);
        s.Position = 0;
        reader.DiscardBufferedData();
        var rows = new List<Cell[]>();
        int count = 0;
        while (reader.ReadLine() is { } line)
        {
            if (line.Trim().Length == 0) continue;
            count++;
            if (rows.Count < SampleRows + HeaderScan)
                rows.Add(Split(line, d).Take(MaxColumns).Select(TextOrNumber).ToArray());
        }
        var sheet = Summarise("", rows, count);
        var cols = sheet.Columns.Where(c => !c.Name.StartsWith("column ", StringComparison.Ordinal)).Select(c => c.Name).ToList();
        var summary = $"data: {sheet.Rows:N0} rows" + (cols.Count > 0 ? " · columns: " + Join(cols, 6) : "");
        return new DataProfile(new[] { sheet }, Array.Empty<string>(), count == 0 ? "empty" : null, null, summary, "weak");
    }

    /// <summary>The delimiter that splits the first lines into the most columns, most consistently.</summary>
    private static char Sniff(List<string> lines)
    {
        char best = ',';
        double bestScore = 0;
        foreach (var d in new[] { ',', ';', '\t', '|' })
        {
            var counts = lines.Where(l => l.Length > 0).Select(l => Split(l, d).Count).ToList();
            if (counts.Count == 0) continue;
            var mode = counts.GroupBy(x => x).OrderByDescending(g => g.Count()).First();
            double score = mode.Key > 1 ? mode.Key * (double)mode.Count() / counts.Count : 0;
            if (score > bestScore) { bestScore = score; best = d; }
        }
        return best;
    }

    private static List<string> Split(string line, char d)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else sb.Append(ch);
            }
            else if (ch == '"' && sb.Length == 0) quoted = true;
            else if (ch == d) { parts.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        parts.Add(sb.ToString());
        return parts;
    }

    private static Cell Text(string t) => new(t, false, false, null);
    private static readonly Cell Empty = Text("");

    private static readonly string[] DateFormats = { "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "M/d/yyyy", "M/d/yyyy H:mm", "M/d/yyyy h:mm:ss tt", "MM/dd/yyyy", "d-MMM-yyyy", "yyyy/MM/dd" };

    private static Cell TextOrNumber(string raw)
    {
        var t = raw.Trim();
        if (t.Length == 0) return Text("");
        if (double.TryParse(t, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _)) return new Cell(t, true, false, null);
        if (t.Length >= 6 && DateTime.TryParseExact(t, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var when))
            return new Cell(t, false, true, when);
        return Text(t);
    }

    // ---------- header, types, units ----------

    /// <summary>
    /// The header is the first of the first rows with two or more filled cells, mostly text, followed by a row that is
    /// not (a number or a date in it); none when the data starts at once. Types come from the rows below it.
    /// </summary>
    private static SheetProfile Summarise(string name, List<Cell[]> rows, int count)
    {
        int? header = null;
        for (int i = 0; i < Math.Min(HeaderScan, rows.Count - 1); i++)
        {
            var filled = rows[i].Where(c => !string.IsNullOrWhiteSpace(c.Text)).ToList();
            if (filled.Count < 2 || filled.Count(c => !c.Number && !c.Date) < 0.8 * filled.Count) continue;
            if (rows.Skip(i + 1).Take(3).Any(r => r.Any(c => c.Number || c.Date))) { header = i; break; }
        }
        var data = rows.Skip(header is int h ? h + 1 : 0).Take(SampleRows).ToList();
        int width = Math.Min(MaxColumns, Math.Max(header is int hh ? rows[hh].Length : 0, data.Count == 0 ? 0 : data.Max(r => r.Length)));
        var cols = new List<ColumnProfile>();
        for (int c = 0; c < width; c++)
        {
            var title = header is int hx && c < rows[hx].Length ? (rows[hx][c].Text ?? "").Trim() : "";
            var cells = data.Select(r => c < r.Length ? r[c] : Empty).Where(x => !string.IsNullOrWhiteSpace(x.Text)).ToList();
            if (title.Length == 0 && cells.Count == 0) continue;
            string type = cells.Count == 0 ? "empty"
                : Share(cells, x => x.Date) >= 0.9 ? "date"
                : Share(cells, x => x.Number) >= 0.9 ? (cells.Where(x => x.Number).All(x => IsInteger(x.Text)) ? "integer" : "number")
                : Share(cells, x => x.Text is "TRUE" or "FALSE") >= 0.9 ? "boolean"
                : Share(cells, x => !x.Number && !x.Date) >= 0.9 ? "text" : "mixed";
            var dates = type == "date" ? cells.Where(x => x.When != null).Select(x => x.When!.Value).ToList() : null;
            cols.Add(new ColumnProfile(title.Length > 0 ? Clip(title) : $"column {Letters(c)}", type, Unit(title), cells.Count,
                dates?.Count > 0 ? dates.Min() : null, dates?.Count > 0 ? dates.Max() : null));
        }
        return new SheetProfile(name, header is int hr ? count - hr - 1 : count, header is int h1 ? h1 + 1 : null, cols);
    }

    private static double Share(List<Cell> cells, Func<Cell, bool> f) => cells.Count(f) / (double)cells.Count;
    private static bool IsInteger(string t) => double.TryParse(t, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var v) && Math.Abs(v - Math.Round(v)) < 1e-9 && !t.Contains('.') && !t.Contains('E') && !t.Contains('e');

    /// <summary>"Pressure (psig)" → psig, "Wall [in]" → in, "Length, ft" → ft (S3: units in 142 of ~1,100 columns).</summary>
    public static string? Unit(string header)
    {
        var m = UnitInBrackets().Match(header);
        if (m.Success) return m.Groups[1].Value.Trim();
        m = UnitAfterComma().Match(header);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string Letters(int c) { var s = ""; for (c++; c > 0; c = (c - 1) / 26) s = (char)('A' + (c - 1) % 26) + s; return s; }
    private static string Clip(string s) => s.Length <= 120 ? s : s[..119] + "…";

    [GeneratedRegex(@"[\(\[]\s*([^\(\)\[\]]{1,16}?)\s*[\)\]]\s*$")] private static partial Regex UnitInBrackets();
    [GeneratedRegex(@",\s*([A-Za-z°%µ/\^\-0-9\.]{1,10})\s*$")] private static partial Regex UnitAfterComma();
    [GeneratedRegex(@"[dmyDMY]")] private static partial Regex DateCode();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"copyright|\(c\)|all rights reserved|password|do not (use|edit|delete|change)|confidential|draft only|instructions?:|^note\b|must be saved", RegexOptions.IgnoreCase)] private static partial Regex NoticeWords();
    [GeneratedRegex("\"[^\"]*\"|\\[[^\\]]*\\]")] private static partial Regex QuotedOrBracketed();
}
