namespace Grepo.Core.Code;

/// <summary>
/// One library that reads or writes a file type (spec 3 Must 3a, spike S5's hand-made table, rule 1a "adopt").
/// Names are the package ids per ecosystem; <c>Imports</c> are the namespaces/modules a file imports to use it;
/// <c>Calls</c> the type or function names whose use marks an entry point. Licences are as recorded here (the local
/// list of spec 3 Must 8, refreshed only on request): verify before adopting a library not yet on the drive.
/// </summary>
public sealed record Capability(string Package, string Ecosystem, string[] Formats, string Role, string License,
    string[] Imports, string[] Calls, string[]? Aliases = null, string[]? CallsWord = null, string[]? CallsExcel = null)
{
    public IEnumerable<string> Names => new[] { Package }.Concat(Aliases ?? Array.Empty<string>());

    /// <summary>Entry-point names for one format (a multi-format package: a Word call is not .xlsx evidence).</summary>
    public string[] CallsFor(string format) => format switch
    {
        ".docx" when CallsWord != null => CallsWord,
        ".xlsx" when CallsExcel != null => CallsExcel,
        _ => Calls,
    };
}

public static class Capabilities
{
    public static readonly IReadOnlyList<Capability> All = new Capability[]
    {
        // .NET
        new("DocumentFormat.OpenXml", "nuget", new[] { ".docx", ".xlsx", ".pptx" }, "read/write (low-level Open XML SDK)", "MIT",
            new[] { "DocumentFormat.OpenXml" }, new[] { "WordprocessingDocument", "SpreadsheetDocument", "PresentationDocument" },
            CallsWord: new[] { "WordprocessingDocument" }, CallsExcel: new[] { "SpreadsheetDocument" }),
        new("ClosedXML", "nuget", new[] { ".xlsx" }, "read/write", "MIT", new[] { "ClosedXML" }, new[] { "XLWorkbook" }),
        new("EPPlus", "nuget", new[] { ".xlsx" }, "read/write", "Polyform Noncommercial (v5+; commercial use needs a licence)",
            new[] { "OfficeOpenXml" }, new[] { "ExcelPackage" }),
        new("NPOI", "nuget", new[] { ".xls", ".xlsx", ".doc", ".docx" }, "read/write", "Apache-2.0",
            new[] { "NPOI" }, new[] { "XSSFWorkbook", "HSSFWorkbook", "XWPFDocument" }),
        new("ExcelDataReader", "nuget", new[] { ".xls", ".xlsx" }, "read", "MIT", new[] { "ExcelDataReader" }, new[] { "ExcelReaderFactory" }),
        new("DocX", "nuget", new[] { ".docx" }, "read/write (Xceed DocX)", "Xceed Community License (v2+, non-commercial)",
            new[] { "Xceed.Words", "Xceed.Document" }, new[] { "DocX" }),
        new("QuestPDF", "nuget", new[] { ".pdf" }, "generate", "QuestPDF Community (free below a revenue threshold, else commercial)",
            new[] { "QuestPDF" }, new[] { "GeneratePdf", "Document" }),
        new("PdfPig", "nuget", new[] { ".pdf" }, "read/extract text", "Apache-2.0", new[] { "UglyToad.PdfPig" }, new[] { "PdfDocument" }),
        new("itext7", "nuget", new[] { ".pdf" }, "read/write", "AGPL-3.0 (or commercial)", new[] { "iText" }, new[] { "PdfDocument", "PdfReader", "PdfWriter" }, new[] { "itext", "itext.kernel" }),
        new("iTextSharp", "nuget", new[] { ".pdf" }, "read/write (old)", "AGPL (5.x) / LGPL (4.1.6)", new[] { "iTextSharp" }, new[] { "PdfReader", "PdfStamper" }),
        new("PdfSharp", "nuget", new[] { ".pdf" }, "write", "MIT", new[] { "PdfSharp" }, new[] { "PdfDocument" }, new[] { "PdfSharpCore", "PDFsharp-MigraDoc", "PdfSharp-GDI" }),
        new("CsvHelper", "nuget", new[] { ".csv" }, "read/write", "MS-PL or Apache-2.0", new[] { "CsvHelper" }, new[] { "CsvReader", "CsvWriter" }),
        new("ExcelDna.Integration", "nuget", new[] { "excel-host" }, "Excel add-in host (worksheet functions), not file I/O", "zlib",
            new[] { "ExcelDna.Integration" }, new[] { "ExcelFunction" }, new[] { "ExcelDna.AddIn" }),
        // Python
        new("python-docx", "pip", new[] { ".docx" }, "read/write", "MIT", new[] { "docx" }, new[] { "Document" }),
        new("openpyxl", "pip", new[] { ".xlsx" }, "read/write", "MIT", new[] { "openpyxl" }, new[] { "load_workbook", "Workbook" }),
        new("XlsxWriter", "pip", new[] { ".xlsx" }, "write", "BSD-2-Clause", new[] { "xlsxwriter" }, new[] { "Workbook" }),
        new("xlrd", "pip", new[] { ".xls" }, "read", "BSD-3-Clause", new[] { "xlrd" }, new[] { "open_workbook" }),
        new("pyxlsb", "pip", new[] { ".xlsb" }, "read", "LGPL-3.0", new[] { "pyxlsb" }, new[] { "open_workbook" }),
        new("reportlab", "pip", new[] { ".pdf" }, "generate", "BSD", new[] { "reportlab" }, new[] { "SimpleDocTemplate", "Canvas" }),
        new("pypdf", "pip", new[] { ".pdf" }, "read/write", "BSD-3-Clause", new[] { "pypdf" }, new[] { "PdfReader", "PdfWriter" }),
        new("PyPDF2", "pip", new[] { ".pdf" }, "read/write (superseded by pypdf)", "BSD-3-Clause", new[] { "PyPDF2" }, new[] { "PdfReader", "PdfFileReader" }),
        new("pdfplumber", "pip", new[] { ".pdf" }, "read/extract text and tables", "MIT", new[] { "pdfplumber" }, new[] { "open" }),
        new("PyMuPDF", "pip", new[] { ".pdf" }, "read/render", "AGPL-3.0 (or commercial)", new[] { "fitz", "pymupdf" }, new[] { "open" }, new[] { "pymupdf", "fitz" }),
        new("pdfminer.six", "pip", new[] { ".pdf" }, "read/extract text", "MIT", new[] { "pdfminer" }, new[] { "extract_text" }),
        new("pandas", "pip", new[] { ".csv", ".xlsx" }, "read/write tables (needs openpyxl for .xlsx)", "BSD-3-Clause", new[] { "pandas" }, new[] { "read_csv", "read_excel", "to_excel" }),
        // npm
        new("exceljs", "npm", new[] { ".xlsx" }, "read/write", "MIT", new[] { "exceljs" }, new[] { "Workbook" }),
        new("xlsx", "npm", new[] { ".xlsx", ".xls" }, "read/write (SheetJS)", "Apache-2.0", new[] { "xlsx" }, new[] { "read", "readFile", "writeFile" }),
        new("pdf-lib", "npm", new[] { ".pdf" }, "read/write", "MIT", new[] { "pdf-lib" }, new[] { "PDFDocument" }),
        new("docx", "npm", new[] { ".docx" }, "write", "MIT", new[] { "docx" }, new[] { "Document", "Packer" }),
        new("@types/office-js", "npm", new[] { ".docx", ".xlsx" }, "Office add-in host API (edits the open document), not file I/O", "MIT",
            Array.Empty<string>(), new[] { "run" }, CallsWord: new[] { "Word" }, CallsExcel: new[] { "Excel" }),
    };

    /// <summary>Python import name → package name where they differ (an import is evidence of the package).</summary>
    public static readonly IReadOnlyDictionary<string, string> PyImportToPackage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["docx"] = "python-docx", ["fitz"] = "PyMuPDF", ["pymupdf"] = "PyMuPDF", ["xlsxwriter"] = "XlsxWriter", ["PIL"] = "Pillow",
        ["yaml"] = "PyYAML", ["cv2"] = "opencv-python", ["sklearn"] = "scikit-learn", ["bs4"] = "beautifulsoup4",
        ["dateutil"] = "python-dateutil", ["pdfminer"] = "pdfminer.six", ["dotenv"] = "python-dotenv", ["jwt"] = "PyJWT",
        ["win32com"] = "pywin32", ["pythoncom"] = "pywin32",
    };

    /// <summary>
    /// Which capabilities a question is about: a format (".docx", "docx", "word", "excel", "pdf", "csv") or words
    /// ("read pdf text"), matched against formats and roles.
    /// </summary>
    public static IReadOnlyList<(Capability Cap, string Format)> Match(string question)
    {
        var q = question.Trim().ToLowerInvariant();
        var words = q.Split(new[] { ' ', ',', '/', '-' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        var formats = new HashSet<string>();
        foreach (var w in words)
        {
            var f = w.StartsWith('.') ? w : "." + w;
            if (All.Any(c => c.Formats.Contains(f))) formats.Add(f);
            if (w is "word" or "docx") formats.Add(".docx");
            if (w is "excel" or "spreadsheet" or "workbook") { formats.Add(".xlsx"); formats.Add(".xls"); }
            if (w is "pdf") formats.Add(".pdf");
            if (w is "csv") formats.Add(".csv");
            if (w is "powerpoint" or "slides") formats.Add(".pptx");
        }
        var verbs = words.Where(w => w is "read" or "write" or "generate" or "extract" or "render" or "edit" or "create").ToList();
        var hits = new List<(Capability, string)>();
        foreach (var c in All)
            foreach (var f in c.Formats.Where(formats.Contains))
                if (verbs.Count == 0 || verbs.Any(v => c.Role.Contains(v) || v is "create" && c.Role.Contains("generate")
                                                        || v is "edit" && c.Role.Contains("write")))
                    hits.Add((c, f));
        return hits;
    }
}
