using System.Text.RegularExpressions;

namespace Grepo.Core.Code;

/// <summary>
/// The words a definition can be found by when its name is not known (roadmap phase 9): its own comment, its name, the
/// type and file it is in, and (where one was written) a plain-word description. Stems are kept with their repeats, so
/// the search can weigh a word by how often it occurs.
/// </summary>
public static partial class SymbolText
{
    public const int MaxSummary = 600;
    /// <summary>A word of the name counts this many times a word of the comment or description.</summary>
    public const int NameWeight = 3;

    /// <summary>
    /// The comment that documents the definition at <paramref name="line"/> (1-based): the comment block ending just
    /// above it (past attributes and decorators), else, in Python, the docstring under it. Markers and tags removed,
    /// redacted, cut to <see cref="MaxSummary"/>. Null when there is none.
    /// </summary>
    public static string? Summary(IReadOnlyList<string> lines, int line, string lang)
    {
        if (line < 1 || line > lines.Count) return null;
        var raw = Above(lines, line - 1) ?? (lang == "python" ? Docstring(lines, line - 1) : null);
        if (raw == null) return null;
        var s = FileNote.Clean(raw);
        if (s.Length < 8 || Licence().IsMatch(s)) return null;
        if (s.Length > MaxSummary) s = s[..MaxSummary].TrimEnd() + "…";
        return Redact.Line(s);
    }

    /// <summary>What a local model is told when it writes a description. General on purpose: it names no task.</summary>
    public const string DescribePrompt =
        "You write search descriptions for a code index, so that a developer who has never seen this code can find it by describing the job they need done. " +
        "Say in plain everyday words what job it does, when a caller would want it, and what goes in and comes out; use common synonyms for the key ideas. " +
        "Do not repeat identifier names. At most 45 words. Reply with the description only.";

    public const int MaxDescription = 500;
    private const int BodyLines = 30;
    private const int BodyChars = 1800;

    /// <summary>The definition's own code from its first line (1-based), cut for a model request, secrets redacted.</summary>
    public static string Body(IReadOnlyList<string> lines, int line, int endLine)
    {
        if (line < 1 || line > lines.Count) return "";
        int last = Math.Min(Math.Min(Math.Max(endLine, line), lines.Count), line + BodyLines - 1);
        var body = string.Join("\n", Enumerable.Range(line - 1, last - line + 1).Select(k => Redact.Line(lines[k])));
        return body.Length > BodyChars ? body[..BodyChars] : body;
    }

    /// <summary>One description per distinct code and comment: it survives a move and is written again after a change.</summary>
    public static string DescriptionKey(string lang, string? summary, string body) => Hash(lang, summary, body);

    /// <summary>Hash of what the caller sees: the definition line and its comment. A change here makes a description outdated.</summary>
    public static string SignatureHash(string lang, string? signature, string? summary) => Hash(lang, Squash(Head(signature)), summary);

    /// <summary>The definition line up to where the code begins: a one-line routine's expression is body, not signature.</summary>
    private static string? Head(string? signature)
    {
        if (signature == null) return null;
        var cut = signature.Length;
        foreach (var m in new[] { "=>", "{" }) { var i = signature.IndexOf(m, StringComparison.Ordinal); if (i >= 0 && i < cut) cut = i; }
        return signature[..cut];
    }

    /// <summary>Hash of the code. Spacing does not count: a reformatted body is the same body.</summary>
    public static string BodyHash(string lang, string body) => Hash(lang, Squash(body));

    private static string Squash(string? text) => Spaces().Replace(text ?? "", " ").Trim();

    private static string Hash(params string?[] parts) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join("\n", parts))))[..32];

    /// <summary>
    /// True for a definition worth describing: one another file can call or use. Private members, constructors and
    /// (Python) names with a leading underscore cannot be reused as they are.
    /// </summary>
    public static bool Describable(string lang, string name, string kind, string? signature)
    {
        if (kind is "constructor" or "variable" or "field" or "module" or "namespace" or "constant" or "macro") return false;
        if (lang == "python") return !name.StartsWith('_');
        if (!CodeLang.IsDotNet(lang)) return true;
        return Visible().IsMatch(signature ?? "");
    }

    /// <summary>A model's answer as one plain line; null when it gave nothing usable.</summary>
    public static string? CleanDescription(string? answer)
    {
        if (answer == null) return null;
        var t = Thinking().Replace(answer, "");
        t = Spaces().Replace(t, " ").Trim().Trim('"', '*', ' ');
        if (t.Length < 12) return null;
        if (t.Length > MaxDescription) t = t[..MaxDescription].TrimEnd() + "…";
        return Redact.Line(t);
    }

    [GeneratedRegex(@"\b(?:public|internal|protected|friend)\b", RegexOptions.IgnoreCase)] private static partial Regex Visible();
    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)] private static partial Regex Thinking();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();

    private static string? Above(IReadOnlyList<string> lines, int def)
    {
        int i = def - 1;
        while (i >= 0 && IsAttribute(lines[i])) i--;
        if (i < 0) return null;
        int end = i;
        if (lines[i].TrimEnd().EndsWith("*/", StringComparison.Ordinal))
        {
            while (i >= 0 && !lines[i].Contains("/*", StringComparison.Ordinal)) i--;
            // "int x; /* note */" above a definition documents x, not the definition
            if (i < 0 || !lines[i].TrimStart().StartsWith("/*", StringComparison.Ordinal)) return null;
            return Join(lines, i, end);
        }
        while (i >= 0 && IsLineComment(lines[i].Trim())) i--;
        return i == end ? null : Join(lines, i + 1, end);
    }

    private static string? Docstring(IReadOnlyList<string> lines, int def)
    {
        // the body starts after the line whose code ends with ':' (a signature can run over several lines)
        int i = def;
        while (i < lines.Count && i < def + 20 && !lines[i].TrimEnd().EndsWith(':')) i++;
        if (++i >= lines.Count) return null;
        while (i < lines.Count && lines[i].Trim().Length == 0) i++;
        if (i >= lines.Count) return null;
        var m = DocOpen().Match(lines[i]);
        if (!m.Success) return null;
        var q = m.Groups["q"].Value;
        var parts = new List<string>();
        for (int j = i; j < Math.Min(lines.Count, i + 30); j++)
        {
            var part = j == i ? lines[j][(m.Index + m.Length)..] : lines[j];
            int end = part.IndexOf(q, StringComparison.Ordinal);
            if (end >= 0) { parts.Add(part[..end]); break; }
            parts.Add(part);
        }
        return string.Join(" ", parts);
    }

    private static string Join(IReadOnlyList<string> lines, int from, int to) =>
        string.Join("\n", Enumerable.Range(from, to - from + 1).Select(k => lines[k]));

    private static bool IsAttribute(string l)
    {
        var t = l.Trim();
        return t.StartsWith('[') && t.EndsWith(']') || t.StartsWith('@') || t.StartsWith('<') && t.EndsWith('>') && !t.StartsWith("<!--");
    }

    private static bool IsLineComment(string t) =>
        t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("'''", StringComparison.Ordinal)
        || t.StartsWith("--", StringComparison.Ordinal) || t.StartsWith("REM ", StringComparison.OrdinalIgnoreCase)
        || t.StartsWith('#') && !Directive().IsMatch(t);

    [GeneratedRegex(@"^\s*[rRuUbB]?(?<q>""""""|''')")] private static partial Regex DocOpen();
    [GeneratedRegex(@"^#\s*(?:include|region|endregion|if|ifdef|ifndef|else|elif|endif|define|undef|pragma|nullable)\b")] private static partial Regex Directive();
    [GeneratedRegex(@"\bcopyright\b|\blicen[cs]ed under\b|\bpermission is hereby granted\b|<auto-generated", RegexOptions.IgnoreCase)] private static partial Regex Licence();
}
