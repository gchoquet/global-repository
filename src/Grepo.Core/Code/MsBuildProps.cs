using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Grepo.Core.Code;

/// <summary>
/// Expands MSBuild properties in a package version (<c>Version="$(MauiVersion)"</c>) from what the project can see
/// without evaluating MSBuild: properties in the project itself, then in the nearest Directory.Build.props and
/// Directory.Packages.props up to the repository root. Only properties without a Condition count (a conditioned value
/// depends on the build configuration); anything not found stays as written. A file read, never a build (Must 8).
/// </summary>
public static class MsBuildProps
{
    private static readonly Regex Ref = new(@"\$\(([A-Za-z_][A-Za-z0-9_.-]*)\)", RegexOptions.Compiled);

    public static string? Expand(string? value, string projectFile, string repo)
    {
        if (value == null || !value.Contains("$(")) return value;
        var props = Visible(projectFile, repo);
        for (int depth = 0; depth < 5 && value.Contains("$("); depth++)
        {
            var next = Ref.Replace(value, m => props.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);
            if (next == value) break;
            value = next;
        }
        return value;
    }

    /// <summary>Unconditioned properties visible to a project; the project's own win over the props files above it.</summary>
    public static Dictionary<string, string> Visible(string projectFile, string repo)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Add(d, projectFile);
        var root = repo.TrimEnd('\\', '/');
        foreach (var name in new[] { "Directory.Build.props", "Directory.Packages.props" })
            for (var dir = Path.GetDirectoryName(projectFile); dir != null && dir.Length >= root.Length; dir = Path.GetDirectoryName(dir))
            {
                var f = Path.Combine(dir, name);
                if (File.Exists(f)) { Add(d, f); break; }                           // the nearest one, as MSBuild imports it
            }
        return d;
    }

    private static void Add(Dictionary<string, string> d, string file)
    {
        XDocument doc;
        try { doc = XDocument.Load(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException) { return; }
        foreach (var g in doc.Descendants().Where(e => e.Name.LocalName == "PropertyGroup" && e.Attribute("Condition") == null))
            foreach (var p in g.Elements().Where(p => p.Attribute("Condition") == null && !p.HasElements))
                d.TryAdd(p.Name.LocalName, p.Value.Trim());
    }
}
