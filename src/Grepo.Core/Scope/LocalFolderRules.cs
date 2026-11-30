using System.Text;
using System.Text.RegularExpressions;
using Grepo.Core.Code;

namespace Grepo.Core.Scope;

/// <summary>
/// Folder names that only matter on this machine, such as a local tool's run folders (owner 2026-11-30: tool-specific
/// names stay out of the shipped code). Read from <c>local-rules.txt</c> in the grepo home folder, which is gitignored:
/// <code>
/// # a comment
/// scratch: *.mytool-run-*     work in progress, like a scratch folder (provisional, a leftover candidate, not compiled)
/// skip: .mytool               tool output inside a code project, like bin (not walked, not compiled)
/// </code>
/// Names match case-insensitively; <c>*</c> stands for any characters.
/// </summary>
public sealed record LocalFolderRules(IReadOnlyList<string> Scratch, IReadOnlyList<string> Skip)
{
    public const string FileName = "local-rules.txt";
    public static readonly LocalFolderRules None = new(Array.Empty<string>(), Array.Empty<string>());

    public static LocalFolderRules Load()
    {
        try
        {
            return GrepoHome.Find() is { } home && Path.Combine(home, FileName) is var f && File.Exists(f)
                ? Parse(File.ReadAllText(f)) : None;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return None; }
    }

    public static LocalFolderRules Parse(string text)
    {
        var scratch = new List<string>();
        var skip = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var glob = line[(colon + 1)..].Trim();
            if (glob.Length == 0) continue;
            switch (line[..colon].Trim().ToLowerInvariant())
            {
                case "scratch": scratch.Add(glob); break;
                case "skip": skip.Add(glob); break;
            }
        }
        return new LocalFolderRules(scratch, skip);
    }

    public bool IsScratch(string name) => Scratch.Any(g => Matches(g, name));
    public bool IsSkip(string name) => Skip.Any(g => Matches(g, name));

    /// <summary>Every glob, for tools that take wildcards (robocopy /XD).</summary>
    public IEnumerable<string> All => Scratch.Concat(Skip);

    public static bool Matches(string glob, string name) =>
        Regex.IsMatch(name, "^" + Regex.Escape(glob).Replace(@"\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The glob as a PostgreSQL regular expression (whole name).</summary>
    public static string PosixRegex(string glob)
    {
        var sb = new StringBuilder("^");
        foreach (var ch in glob)
            sb.Append(ch == '*' ? ".*" : char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '_' ? ch.ToString() : "\\" + ch);
        return sb.Append('$').ToString();
    }
}
