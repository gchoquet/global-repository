using System.Text;
using System.Text.RegularExpressions;

namespace Grepo.Core.Code;

/// <summary>
/// The per-file summary note (owner 2026-11-29: "a 'summary note' for what each file's function is"), deterministic,
/// no model: the file's own doc comment (first sentence) plus an outline of what it defines. Two parts, stored
/// separately: the doc is an excerpt of the file (redacted; withheld from agents for restricted files, spec 3g), the
/// outline is names only (metadata, like the symbols themselves).
/// </summary>
public static partial class FileNote
{
    /// <summary>Bump when the rules below (or <see cref="SymbolText"/>'s) change: every code file's note and its definitions'
    /// search text are recomputed on the next pass (2: per-definition text; 3: description keys; 4: what a description was written for, so edits can be told apart).</summary>
    public const int Version = 4;
    public const int HeadBytes = 64 * 1024;
    public const int MaxDoc = 200;

    public sealed record Def(string Name, string Kind, int Line, string? Container, int EndLine = 0, string? Signature = null);

    private static readonly HashSet<string> TypeKinds = new(StringComparer.Ordinal)
        { "class", "interface", "struct", "enum", "record", "trait", "type", "object", "impl" };
    private static readonly HashSet<string> CallableKinds = new(StringComparer.Ordinal) { "function", "method", "procedure", "macro" };

    /// <summary>
    /// "class UnitCatalog (14 members); class UnitCatalogExtensions (2 members)"; a file without types lists its top-level
    /// functions ("functions: get_allocations, load_rates +3 more"); test files start "tests: ". Null when nothing to say.
    /// </summary>
    public static string? Outline(IReadOnlyList<Def> defs, bool test)
    {
        // namespaces (C# "module") and modules are not types: a type directly inside one is top-level
        var spaces = defs.Where(d => d.Kind is "module" or "namespace").Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var types = defs.Where(d => TypeKinds.Contains(d.Kind) && (d.Container == null || spaces.Contains(d.Container)))
            .GroupBy(d => d.Name).Select(g => g.First()).OrderBy(d => d.Line).ToList();
        string text;
        if (types.Count > 0)
        {
            string One(Def t)
            {
                int n = defs.Count(d => d.Container == t.Name && !TypeKinds.Contains(d.Kind));
                return $"{t.Kind} {t.Name}" + (n > 0 ? $" ({n} member{(n == 1 ? "" : "s")})" : "");
            }
            text = string.Join("; ", types.Take(3).Select(One)) + (types.Count > 3 ? $"; +{types.Count - 3} more types" : "");
        }
        else
        {
            var fns = defs.Where(d => CallableKinds.Contains(d.Kind) && (d.Container == null || spaces.Contains(d.Container)))
                .Select(d => d.Name).Distinct(StringComparer.Ordinal).ToList();
            if (fns.Count == 0)
            {
                // a VB6 module, a SQL script, a PowerShell script with only variables: name what is there
                var any = defs.Where(d => !spaces.Contains(d.Name)).GroupBy(d => d.Kind).OrderByDescending(g => g.Count()).FirstOrDefault();
                if (any == null) return test ? "tests" : null;
                var names = any.Select(d => d.Name).Distinct(StringComparer.Ordinal).ToList();
                text = $"{Plural(any.Key)}: {string.Join(", ", names.Take(4))}" + (names.Count > 4 ? $" +{names.Count - 4} more" : "");
            }
            else
                text = (fns.Count == 1 ? "function: " : "functions: ") + string.Join(", ", fns.Take(4)) + (fns.Count > 4 ? $" +{fns.Count - 4} more" : "");
        }
        return test ? "tests: " + text : text;
    }

    private static string Plural(string kind) => kind.EndsWith('s') ? kind : kind.EndsWith('y') ? kind[..^1] + "ies" : kind + "s";

    /// <summary>
    /// First sentence of the file's own description: a Python module docstring; a PowerShell .SYNOPSIS; else the doc
    /// comment just above the first top-level type or function (<c>///</c>, <c>'''</c>, <c>/** */</c>, <c>#</c>,
    /// <c>//</c>), else the file's leading comment block. Licence and generated-code headers are not descriptions.
    /// Redacted (spec 3g: a password in an excerpt is stored as [redacted]).
    /// </summary>
    public static string? Doc(string text, string lang, int? firstDefLine)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        string? raw = lang switch
        {
            "python" => PyDocstring(lines),
            "powershell" => PsSynopsis(text),
            _ => null,
        };
        if (raw == null && firstDefLine is int ln and > 1) raw = CommentAbove(lines, ln - 1);
        raw ??= LeadingComment(lines);
        if (raw == null) return null;
        var s = Clean(raw);
        if (s.Length < 8 || Boilerplate().IsMatch(s)) return null;
        return Redact.Line(FirstSentence(s));
    }

    private static string? PyDocstring(string[] lines)
    {
        int i = 0;
        while (i < lines.Length && (lines[i].Trim().Length == 0 || lines[i].TrimStart().StartsWith('#'))) i++;
        if (i >= lines.Length) return null;
        var m = PyOpen().Match(lines[i]);
        if (!m.Success) return null;
        var q = m.Groups["q"].Value;
        var rest = lines[i][(m.Index + m.Length)..];
        var sb = new StringBuilder();
        for (int j = i; j < Math.Min(lines.Length, i + 40); j++)
        {
            var part = j == i ? rest : lines[j];
            int end = part.IndexOf(q, StringComparison.Ordinal);
            if (end >= 0) { sb.Append(part[..end]); return sb.ToString(); }
            sb.Append(part).Append(' ');
        }
        return sb.ToString();
    }

    private static string? PsSynopsis(string text)
    {
        var m = PsHelp().Match(text);
        return m.Success ? m.Groups["t"].Value : null;
    }

    /// <summary>The comment block ending just above line index <paramref name="defIndex"/> (0-based), past attributes and decorators.</summary>
    private static string? CommentAbove(string[] lines, int defIndex)
    {
        int i = Math.Min(defIndex, lines.Length) - 1;
        while (i >= 0 && IsAttribute(lines[i])) i--;
        if (i < 0) return null;
        var t = lines[i].Trim();
        if (t.EndsWith("*/"))
        {
            int start = i;
            while (start >= 0 && !lines[start].Contains("/*")) start--;
            return start < 0 ? null : string.Join(" ", lines[start..(i + 1)]);
        }
        if (!IsLineComment(t)) return null;
        int s = i;
        while (s - 1 >= 0 && IsLineComment(lines[s - 1].Trim())) s--;
        return string.Join(" ", lines[s..(i + 1)]);
    }

    private static string? LeadingComment(string[] lines)
    {
        int i = 0;
        while (i < lines.Length && (lines[i].Trim().Length == 0 || lines[i].StartsWith("#!") || lines[i].Contains("coding:")))
            i++;
        if (i >= lines.Length) return null;
        var t = lines[i].Trim();
        if (t.StartsWith("/*") || t.StartsWith("<#"))
        {
            string close = t.StartsWith("<#") ? "#>" : "*/";
            for (int j = i; j < Math.Min(lines.Length, i + 40); j++)
                if (lines[j].Contains(close)) return string.Join(" ", lines[i..(j + 1)]);
            return null;
        }
        if (!IsLineComment(t)) return null;
        int e = i;
        while (e + 1 < lines.Length && IsLineComment(lines[e + 1].Trim())) e++;
        return string.Join(" ", lines[i..(e + 1)]);
    }

    private static bool IsAttribute(string l)
    {
        var t = l.Trim();
        return t.StartsWith('[') && t.EndsWith(']') || t.StartsWith('@') || t.StartsWith("<") && t.EndsWith(">") && !t.StartsWith("<!--");
    }

    private static bool IsLineComment(string t) =>
        t.StartsWith("//") || t.StartsWith("'''") || t.StartsWith('#') && !t.StartsWith("#include") && !t.StartsWith("#region")
        && !t.StartsWith("#if") && !t.StartsWith("#define") && !t.StartsWith("#pragma") || t.StartsWith("--") || t.StartsWith("REM ", StringComparison.OrdinalIgnoreCase);

    /// <summary>Comment markers, XML doc tags (cref and code text kept), JSDoc tags and repeated whitespace removed.</summary>
    public static string Clean(string raw)
    {
        var s = CrefTag().Replace(raw, "${n}");
        s = XmlTag().Replace(s, " ");
        s = JsDocTag().Replace(s, " ");
        s = Markers().Replace(s, " ");
        s = PsKeyword().Replace(s, " ");
        s = System.Net.WebUtility.HtmlDecode(s);
        return Spaces().Replace(s, " ").Trim();
    }

    private static string FirstSentence(string s)
    {
        var m = SentenceEnd().Match(s);
        var first = m.Success ? s[..(m.Index + 1)] : s;
        return first.Length <= MaxDoc ? first : first[..(MaxDoc - 1)].TrimEnd() + "…";
    }

    [GeneratedRegex(@"^\s*[rRuUbB]?(?<q>""""""|''')")] private static partial Regex PyOpen();
    [GeneratedRegex(@"<#[\s\S]*?\.(?:SYNOPSIS|DESCRIPTION)\s+(?<t>[\s\S]*?)(?:\n\s*\.[A-Z]+|#>)", RegexOptions.IgnoreCase)] private static partial Regex PsHelp();
    [GeneratedRegex(@"<see(?:also)?\s+(?:cref|langword|href)=""(?:[A-Z]:)?(?<n>[^""]+)""\s*/?>")] private static partial Regex CrefTag();
    [GeneratedRegex(@"</?[a-zA-Z][^>]*>")] private static partial Regex XmlTag();
    [GeneratedRegex(@"(?<=\s|^)@(?:param|returns?|throws|type|example|see|since|author|version)\b[^.]*", RegexOptions.Multiline)] private static partial Regex JsDocTag();
    [GeneratedRegex(@"/\*\*?|\*/|^\s*\*(?!/)|(?<=\s)\*(?=\s)|///?|'''|<#|#>|(?<=^|\s)#+|(?<=^|\s)--+|(?<=^|\s)REM\b", RegexOptions.Multiline | RegexOptions.IgnoreCase)] private static partial Regex Markers();
    [GeneratedRegex(@"\.(?:SYNOPSIS|DESCRIPTION|NOTES)\b", RegexOptions.IgnoreCase)] private static partial Regex PsKeyword();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"(?<!\b(?:e\.g|i\.e|etc|vs|approx|No|Fig|cf))[.!?](?=\s|$)")] private static partial Regex SentenceEnd();
    [GeneratedRegex(@"^(?:copyright|\(c\)|©|licensed|license|spdx|all rights reserved|this file is part of|auto-?generated|<auto-generated|generated by|do not edit|-\*-|todo\b|using\b|namespace\b|import\b|region\b)|\bcopyright\b|\blicen[cs]ed under\b|\bpermission is hereby granted\b", RegexOptions.IgnoreCase)] private static partial Regex Boilerplate();
}
