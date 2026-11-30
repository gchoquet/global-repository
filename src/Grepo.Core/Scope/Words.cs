using System.Text;

namespace Grepo.Core.Scope;

/// <summary>Splits names into lower-case words: "ConvertPressure.cs" → "convert pressure cs" (spec 3b, spike S4).</summary>
public static class Words
{
    public static string Split(string text)
    {
        var sb = new StringBuilder(text.Length + 8);
        char prev = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (!char.IsLetterOrDigit(c))
            {
                Space(sb);
                prev = c;
                continue;
            }
            char next = i + 1 < text.Length ? text[i + 1] : '\0';
            bool boundary =
                (char.IsUpper(c) && char.IsLower(prev)) ||                                   // camelCase
                (char.IsUpper(c) && char.IsUpper(prev) && char.IsLower(next)) ||             // HTTPServer → http server
                (char.IsDigit(c) && char.IsLetter(prev)) || (char.IsLetter(c) && char.IsDigit(prev));
            if (boundary) Space(sb);
            sb.Append(char.ToLowerInvariant(c));
            prev = c;
        }
        return sb.ToString().Trim();
    }

    /// <summary>Tokens split on delimiters only (no camelCase split), original case kept. Used for restricted-name matching.</summary>
    public static IEnumerable<string> DelimitedTokens(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c)) { sb.Append(c); continue; }
            if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    private static void Space(StringBuilder sb)
    {
        if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
    }
}
