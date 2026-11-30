using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Grepo.Core.Code;

/// <summary>A path one file points at (spec 3f "path literals"): where (line, 0 in documents), what kind, as written, and
/// the absolute path it means (null when it cannot be made absolute, e.g. a relative literal in code).</summary>
public sealed record LinkFound(int Line, string Kind, string Literal, string? Target, bool Relative);

/// <summary>
/// Reads the paths a file points at, without running anything and without network (spec 3 Must 8):
/// path literals in code, config and scripts; <c>.lnk</c> shortcut targets; external relationships in Office Open XML
/// files (Excel external links, Word/PowerPoint hyperlinks, attached templates, linked objects). Callers decide which
/// files may be read (full layer, not cloud-only, not secret, not restricted).
/// </summary>
public static class LinkExtractor
{
    public const string KindCode = "path literal", KindShortcut = "shortcut", KindExcel = "excel link",
        KindHyperlink = "hyperlink", KindTemplate = "template", KindObject = "linked object";

    /// <summary>Text files whose string literals are read for paths. Project and solution files are not: their
    /// references are code edges already (project / path kinds).</summary>
    public static readonly HashSet<string> CodeExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".vb", ".py", ".ps1", ".psm1", ".bat", ".cmd", ".sh", ".js", ".mjs", ".cjs", ".ts", ".json", ".config",
        ".xml", ".yml", ".yaml", ".ini", ".toml", ".sql", ".r", ".bas", ".cls", ".frm",
    };

    public static readonly HashSet<string> OfficeExts = new(StringComparer.OrdinalIgnoreCase)
        { ".docx", ".docm", ".dotx", ".dotm", ".xlsx", ".xlsm", ".xltx", ".xltm", ".pptx", ".pptm" };

    /// <summary>Documents whose hyperlinks are read (owner 2026-11-30: dependencies for documents with internal hyperlinks).</summary>
    public static readonly HashSet<string> MarkupExts = new(StringComparer.OrdinalIgnoreCase) { ".md", ".markdown", ".htm", ".html" };

    public const long MaxTextBytes = 2_000_000;

    /// <summary>Package and tool caches whose files are never read for links (owner 2026-11-30): third-party documentation
    /// nobody edits; .gradle alone was 443k of 544k links.</summary>
    public static readonly HashSet<string> ToolCacheDirs = new(StringComparer.OrdinalIgnoreCase)
        { ".gradle", ".julia", ".nuget", ".dotnet", ".platformio", ".m2", ".cargo", ".rustup", ".npm" };

    /// <summary>True when a folder of the path is a tool cache (<see cref="ToolCacheDirs"/>).</summary>
    public static bool InToolCache(string path) =>
        path.Split('\\', '/').SkipLast(1).Any(ToolCacheDirs.Contains);

    /// <summary>Bump when extraction rules change: every source is read again on the next refresh (2: SharePoint links; 3: apostrophes
    /// in href, template placeholders, Markdown links to built .html).</summary>
    public const int Version = 3;

    // A quoted string starting with a drive (C:\ C:/ C:\\), a UNC share (\\server\ or escaped \\\\server\\) or a
    // parent-relative path (..\ ../ ..\\), up to the closing quote.
    private static readonly Regex Literal = new(
        @"(?<=[""'`])(?<p>(?:[A-Za-z]:(?:\\\\|\\|/)|\\\\\\\\[\w.$-]+\\\\|\\\\[\w.$-]+\\|\.\.(?:\\\\|\\|/))[^""'`<>|*?\r\n\t]*)(?=[""'`])",
        RegexOptions.Compiled);

    public static IEnumerable<LinkFound> FromText(string text, string file)
    {
        var dir = Path.GetDirectoryName(file)!;
        int line = 1, pos = 0;
        foreach (Match m in Literal.Matches(text))
        {
            for (; pos < m.Index; pos++) if (text[pos] == '\n') line++;
            var raw = m.Groups["p"].Value.TrimEnd();
            if (raw.Length < 4 || raw.Contains('{') || raw.Contains('%') || raw.Contains("$(") || raw.Contains('#')) continue;   // templates, format strings
            var p = Unescape(raw);
            bool rel = p.StartsWith("..");
            var target = Absolute(rel ? Path.Combine(dir, p) : p);
            if (target == null || (!rel && target.Length <= 3)) continue;                                            // "C:\" alone
            yield return new LinkFound(line, KindCode, raw, target, rel);
        }
    }

    // Markdown [text](target "title"), reference definitions [id]: target, and HTML href="target"
    private static readonly Regex MarkupLink = new(
        @"\]\(\s*(?:<(?<t>[^>\r\n]+)>|(?<t>[^)\s<>]+))(?:\s+[""'(][^)]*)?\s*\)|^[ \t]{0,3}\[[^\]\r\n]+\]:[ \t]*<?(?<t>[^\s>]+)|\bhref\s*=\s*(?:""(?<t>[^""]+)""|'(?<t>[^']+)')",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

    // template variables, not paths: pandoc $css$, Jinja/Handlebars {{ x }}, {% x %}
    private static readonly Regex Placeholder = new(@"\$\w+\$|\{\{|\{%", RegexOptions.Compiled);

    /// <summary>
    /// Hyperlinks in a Markdown or HTML document that lead to files (relative, drive, UNC or file: links); web, mail and
    /// in-page links are not paths. Same target rules as Office hyperlinks (<see cref="OfficeTarget"/>).
    /// </summary>
    public static IEnumerable<LinkFound> FromMarkup(string text, string file)
    {
        var dir = Path.GetDirectoryName(file)!;
        var md = !file.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
        int line = 1, pos = 0;
        foreach (Match m in MarkupLink.Matches(text))
        {
            for (; pos < m.Index; pos++) if (text[pos] == '\n') line++;
            var raw = m.Groups["t"].Value;
            if (Placeholder.IsMatch(raw)) continue;                                                   // $css$, {{ url }}
            var (target, rel) = OfficeTarget(raw, dir);
            if (target == null || target.Length <= 3) continue;
            // docfx, mkdocs and the like: a Markdown page links to the .html built from a sibling .md
            if (md && target.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && !File.Exists(target)
                && Path.ChangeExtension(target, ".md") is var src && File.Exists(src)) target = src;
            yield return new LinkFound(line, KindHyperlink, raw, target, rel);
        }
    }

    /// <summary>"D:\\x\\y" (escaped, C#/JSON/Python) → D:\x\y; verbatim and raw strings stay; forward slashes become back.</summary>
    public static string Unescape(string raw)
    {
        var s = raw;
        // an escaped UNC (\\\\srv\\share) or any escaped path: halve the backslashes; a verbatim UNC (\\srv\share) stays
        if (s.StartsWith(@"\\\\") || (!s.StartsWith(@"\\") && s.Contains(@"\\"))) s = s.Replace(@"\\", @"\");
        return s.Replace('/', '\\');
    }

    private static string? Absolute(string p)
    {
        try { var f = Path.GetFullPath(p); return f.Length > 3 ? f.TrimEnd('\\') : f; }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>
    /// Target of a Windows shortcut (MS-SHLLINK): LinkInfo's local base path (+ common path suffix), or the network share
    /// name. Shortcuts without LinkInfo (shell items such as Control Panel) yield nothing.
    /// </summary>
    public static LinkFound? FromShortcut(string file)
    {
        byte[] b;
        try { b = File.ReadAllBytes(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        var t = ShortcutTarget(b);
        return t == null ? null : new LinkFound(0, KindShortcut, t, Absolute(t), false);
    }

    public static string? ShortcutTarget(byte[] b)
    {
        try
        {
            if (b.Length < 0x4C || BitConverter.ToInt32(b, 0) != 0x4C) return null;
            int flags = BitConverter.ToInt32(b, 0x14), at = 0x4C;
            if ((flags & 0x1) != 0) at += 2 + BitConverter.ToUInt16(b, at);                                         // LinkTargetIDList
            if ((flags & 0x2) == 0) return null;                                                                     // no LinkInfo
            int li = at, headerSize = BitConverter.ToInt32(b, li + 4), liFlags = BitConverter.ToInt32(b, li + 8);
            string suffix = headerSize >= 0x24 && BitConverter.ToInt32(b, li + 0x20) is var us and > 0
                ? Utf16Z(b, li + us) : AnsiZ(b, li + BitConverter.ToInt32(b, li + 0x18));
            if ((liFlags & 0x1) != 0)
            {
                var basePath = headerSize >= 0x24 && BitConverter.ToInt32(b, li + 0x1C) is var ub and > 0
                    ? Utf16Z(b, li + ub) : AnsiZ(b, li + BitConverter.ToInt32(b, li + 0x10));
                return basePath + suffix;
            }
            if ((liFlags & 0x2) != 0)
            {
                int net = li + BitConverter.ToInt32(b, li + 0x14);
                var share = AnsiZ(b, net + BitConverter.ToInt32(b, net + 8));
                return suffix.Length > 0 ? share.TrimEnd('\\') + "\\" + suffix : share;
            }
            return null;
        }
        catch (ArgumentException) { return null; }                                                                    // truncated file
        catch (IndexOutOfRangeException) { return null; }
    }

    private static string AnsiZ(byte[] b, int at) { int e = Array.IndexOf(b, (byte)0, at); return Encoding.Latin1.GetString(b, at, (e < 0 ? b.Length : e) - at); }
    private static string Utf16Z(byte[] b, int at)
    {
        int e = at;
        while (e + 1 < b.Length && (b[e] != 0 || b[e + 1] != 0)) e += 2;
        return Encoding.Unicode.GetString(b, at, e - at);
    }

    /// <summary>
    /// External relationships of an Office Open XML file (the <c>_rels\*.rels</c> parts, never the document text):
    /// local and network targets only; web, mail and in-document links are not paths.
    /// </summary>
    public static IReadOnlyList<LinkFound> FromOffice(string file)
    {
        var found = new List<LinkFound>();
        var dir = Path.GetDirectoryName(file)!;
        try
        {
            using var zip = ZipFile.OpenRead(file);
            int parts = 0;
            foreach (var part in zip.Entries)
            {
                if (!part.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase) || part.FullName.StartsWith("_rels/")) continue;
                if (++parts > 500 || part.Length > 4_000_000) break;                                                  // a zip bomb is not a document
                XDocument doc;
                using (var s = part.Open()) doc = XDocument.Load(s);
                foreach (var rel in doc.Root?.Elements().Where(e => e.Name.LocalName == "Relationship") ?? Enumerable.Empty<XElement>())
                {
                    if ((string?)rel.Attribute("TargetMode") != "External") continue;
                    var raw = (string?)rel.Attribute("Target");
                    var type = (string?)rel.Attribute("Type") ?? "";
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    var (target, relative) = OfficeTarget(raw, dir);
                    if (target == null) continue;
                    var kind = type.EndsWith("/externalLinkPath") ? KindExcel
                        : type.EndsWith("/attachedTemplate") ? KindTemplate
                        : type.EndsWith("/hyperlink") ? KindHyperlink : KindObject;
                    found.Add(new LinkFound(0, kind, raw, target, relative));
                }
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or XmlException) { }  // encrypted, damaged
        return found;
    }

    /// <summary>file:///C:/x%20y.xlsx, C:\x, \\server\share\x, ../x.xlsx, x.xlsx → absolute; http, mailto, #anchor → null.</summary>
    public static (string? Target, bool Relative) OfficeTarget(string raw, string dir)
    {
        var t = raw.Trim();
        if (t.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            t = Uri.UnescapeDataString(t[5..]).TrimStart('/', '\\');
            if (!(t.Length > 1 && t[1] == ':')) t = @"\\" + t;                                                          // file://server/share
        }
        else if (Regex.IsMatch(t, @"^[A-Za-z][A-Za-z0-9+.-]+:") && !(t.Length > 1 && t[1] == ':')) return (null, false);   // http:, mailto:…
        else t = Uri.UnescapeDataString(t);
        if (t.StartsWith('#') || t.Length == 0) return (null, false);
        var hash = t.IndexOf('#');
        if (hash > 0) t = t[..hash];
        t = t.Replace('/', '\\');
        bool drive = t.Length > 1 && char.IsAsciiLetter(t[0]) && t[1] == ':';
        if (t.IndexOf(':', drive ? 2 : 0) >= 0 || t.Contains('?')) return (null, false);                            // SharePoint "/:x:/s/…?e=", not a path
        bool rel = !drive && !t.StartsWith(@"\\");
        if (rel && t.StartsWith('\\')) return (null, false);                                                          // Mac-style /Users/…
        return (Absolute(rel ? Path.Combine(dir, t) : t), rel);
    }
}
