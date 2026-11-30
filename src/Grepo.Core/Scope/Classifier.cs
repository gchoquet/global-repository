namespace Grepo.Core.Scope;

/// <summary>Kind / format facets derived from a file extension (spec 3b). Deterministic, table-driven.</summary>
public static class Classifier
{
    private static readonly Dictionary<string, (string Kind, string Format)> Map = Build();

    public static (string Kind, string? Format) Classify(string extension)
    {
        var ext = extension.ToLowerInvariant();
        return Map.TryGetValue(ext, out var v) ? (v.Kind, v.Format) : ("other", ext.Length > 1 ? ext.TrimStart('.') : null);
    }

    private static Dictionary<string, (string, string)> Build()
    {
        var d = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        void Add(string kind, string format, params string[] exts) { foreach (var e in exts) d[e] = (kind, format); }

        Add("code", "C#", ".cs", ".csx");
        Add("code", "VB.NET", ".vb");
        Add("code", "VB6", ".bas", ".frm", ".cls", ".vbp");
        Add("code", "Python", ".py", ".pyw", ".ipynb");
        Add("code", "TypeScript", ".ts", ".tsx");
        Add("code", "JavaScript", ".js", ".jsx", ".mjs", ".cjs");
        Add("code", "C/C++", ".c", ".h", ".cpp", ".hpp", ".cc", ".cxx", ".hh");
        Add("code", "Arduino", ".ino");
        Add("code", "PowerShell", ".ps1", ".psm1", ".psd1");
        Add("code", "SQL", ".sql");
        Add("code", "Razor", ".razor", ".cshtml", ".vbhtml");
        Add("code", "F#", ".fs", ".fsx");
        Add("code", "Java", ".java");
        Add("code", "Fortran", ".f", ".for", ".f90", ".f95");
        Add("code", "Go", ".go");
        Add("code", "Rust", ".rs");
        Add("code", "R", ".r");
        Add("code", "MATLAB", ".m");
        Add("code", "Shell", ".sh", ".bash");
        Add("code", "Batch", ".bat", ".cmd");
        Add("code", "HTML", ".html", ".htm");
        Add("code", "CSS", ".css", ".scss", ".less");
        Add("code", "XAML", ".xaml", ".axaml");

        Add("project", "Visual Studio", ".sln", ".slnx", ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".props", ".targets");

        Add("document", "Word", ".docx", ".doc", ".docm", ".dotx", ".rtf", ".odt");
        Add("document", "PDF", ".pdf");
        Add("document", "Markdown", ".md", ".markdown");
        Add("document", "Text", ".txt");
        Add("document", "PowerPoint", ".pptx", ".ppt", ".pptm");
        Add("document", "Visio", ".vsdx", ".vsd");

        Add("spreadsheet", "Excel", ".xlsx", ".xlsm", ".xls", ".xlsb", ".ods");
        Add("spreadsheet", "CSV", ".csv", ".tsv");

        Add("data file", "JSON", ".json", ".jsonl", ".geojson");
        Add("data file", "XML", ".xml");
        Add("data file", "Parquet", ".parquet");
        Add("data file", "HDF5", ".h5", ".hdf5");
        Add("data file", "MATLAB data", ".mat");

        Add("database", "SQLite", ".sqlite", ".sqlite3", ".db");
        Add("database", "SQL Server", ".mdf", ".ldf");
        Add("database", "Access", ".accdb", ".mdb");
        Add("database", "Backup", ".bak");

        Add("config", "config", ".config", ".yml", ".yaml", ".ini", ".toml", ".editorconfig", ".env");

        Add("image", "image", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".svg", ".tif", ".tiff", ".webp", ".ico");
        Add("media", "media", ".mp4", ".mp3", ".wav", ".avi", ".mov", ".mkv", ".m4a");
        Add("archive", "archive", ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".nupkg");
        Add("model", "model weights", ".safetensors", ".onnx", ".pt", ".pth", ".ckpt", ".gguf");
        Add("binary", "binary", ".dll", ".exe", ".pdb", ".so", ".lib", ".obj", ".msi");
        Add("shortcut", "shortcut", ".lnk", ".url");
        return d;
    }
}
