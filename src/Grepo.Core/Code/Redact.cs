using System.Text.RegularExpressions;

namespace Grepo.Core.Code;

/// <summary>
/// Second line of defence (spec 3g): any excerpt the catalog stores is scanned for secret-shaped strings, which become
/// "[redacted]". Secrets files themselves are never opened (section 3d, layer 4).
/// </summary>
public static class Redact
{
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    // key = value / key: value with a secret-like key; the value (quoted or bare) is replaced, the key kept.
    private static readonly Regex KeyValue = new(
        @"((?:password|passwd|pwd|secret|api[_-]?key|access[_-]?key|client[_-]?secret|token|auth[_-]?token|private[_-]?key|connectionstring)\w*""?\s*[:=]\s*)(""[^""]*""|'[^']*'|[^\s;,)""']+)", O);
    private static readonly Regex Shaped = new(
        @"-----BEGIN [A-Z ]*PRIVATE KEY-----|\bAKIA[0-9A-Z]{16}\b|\bsk-[A-Za-z0-9_-]{20,}|\bgh[pousr]_[A-Za-z0-9]{30,}|\bxox[baprs]-[A-Za-z0-9-]{10,}|\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}", O);
    // a long opaque literal (40+ base64/hex characters in quotes): too likely to be a key to keep
    private static readonly Regex Opaque = new(@"([""'])[A-Za-z0-9+/=_-]{40,}\1", O);

    public static string? Line(string? s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        s = KeyValue.Replace(s, m => IsEmptyValue(m.Groups[2].Value) ? m.Value : m.Groups[1].Value + "[redacted]");
        s = Shaped.Replace(s, "[redacted]");
        s = Opaque.Replace(s, m => m.Groups[1].Value + "[redacted]" + m.Groups[1].Value);
        return s;
    }

    // "string password = null" / "token: string" are declarations, not secrets: keep them readable.
    private static bool IsEmptyValue(string v) =>
        v is "\"\"" or "''" or "null" or "None" or "string" or "str" or "string.Empty" or "String.Empty" || v.EndsWith('(') ;
}
