using System.Text.RegularExpressions;

namespace Grepo.Core.Code;

/// <summary>
/// What one .NET project can see (owner 2026-11-29: "decide `reference` per project, not per repository"): its own
/// sources, the projects it references (followed transitively, across repositories), and the packages those projects
/// reference (PackageReference flows transitively in SDK projects). Read from the project files on disk, read-only.
/// Inside one repository several projects cannot all see each other: ContosoReports.Core cannot use ContosoDocTools types
/// without a ProjectReference, and a planner that assumed it could failed to build (CS0246).
/// </summary>
public sealed partial class ProjectGraph
{
    public string Asker { get; }
    public string AskerRepo { get; }

    /// <summary>Reachable project → the chain of projects from the asker to it (asker first).</summary>
    private readonly Dictionary<string, List<string>> _chains = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Project → (referenced project, line of the ProjectReference).</summary>
    private readonly Dictionary<string, List<(string To, int Line)>> _refs = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Package id → where a reachable project references it (the asker's own first).</summary>
    private readonly Dictionary<string, (string Version, string Project, int Line)> _packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _projectOfDir = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _friends = new(StringComparer.OrdinalIgnoreCase);

    public static readonly string[] ProjectExts = { ".csproj", ".vbproj", ".fsproj" };

    private ProjectGraph(string asker, string askerRepo)
    {
        Asker = asker;
        AskerRepo = askerRepo;
        _chains[asker] = new List<string> { asker };
        var queue = new Queue<string>();
        queue.Enqueue(asker);
        while (queue.Count > 0)
        {
            var p = queue.Dequeue();
            var (refs, pkgs) = Read(p);
            _refs[p] = refs;
            foreach (var (id, version, line) in pkgs) _packages.TryAdd(id, (version, p, line));
            foreach (var (to, _) in refs)
                if (!_chains.ContainsKey(to) && File.Exists(to))
                {
                    _chains[to] = new List<string>(_chains[p]) { to };
                    queue.Enqueue(to);
                }
        }
    }

    /// <summary>
    /// The asking project for a <c>from</c> path: a project file itself, or the nearest project walking up from the path,
    /// not above the repository root. Null when the path is in no project (a repository root holding several, a docs
    /// folder): the answer then stays at repository level.
    /// </summary>
    public static ProjectGraph? For(string from, string repoRoot)
    {
        var full = Path.GetFullPath(from).TrimEnd('\\');
        if (File.Exists(full) && ProjectExts.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase))
            return new ProjectGraph(full, repoRoot);
        var dir = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
        var root = repoRoot.TrimEnd('\\');
        for (; dir != null && dir.Length >= root.Length; dir = Path.GetDirectoryName(dir))
        {
            var p = ProjectIn(dir);
            if (p != null) return new ProjectGraph(p, repoRoot);
            if (dir.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
        }
        return null;
    }

    /// <summary>The project file directly in a folder; with several, the one named like the folder, else none (ambiguous).</summary>
    public static string? ProjectIn(string dir)
    {
        try
        {
            var ps = Directory.EnumerateFiles(dir).Where(f => ProjectExts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToList();
            if (ps.Count == 1) return ps[0];
            return ps.FirstOrDefault(p => Path.GetFileNameWithoutExtension(p).Equals(Path.GetFileName(dir), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The project that compiles a source file: the nearest project walking up, not above <paramref name="repoRoot"/>.</summary>
    public string? ProjectOf(string file, string repoRoot)
    {
        var root = repoRoot.TrimEnd('\\');
        for (var d = Path.GetDirectoryName(file); d != null && d.Length >= root.Length; d = Path.GetDirectoryName(d))
        {
            if (!_projectOfDir.TryGetValue(d, out var p)) _projectOfDir[d] = p = ProjectIn(d);
            if (p != null) return p;
            if (d.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
        }
        return null;
    }

    public bool Reaches(string project) => _chains.ContainsKey(project);

    /// <summary>
    /// How the asker reaches <paramref name="target"/>: "present: same project", "present: project reference in
    /// asker:line", "present: through A -> B", "present: package id version in project:line", or null (not reachable).
    /// </summary>
    public string? Present(string target)
    {
        if (target.Equals(Asker, StringComparison.OrdinalIgnoreCase)) return "present: same project";
        if (_chains.TryGetValue(target, out var chain))
        {
            if (chain.Count == 2)
            {
                var line = _refs[Asker].First(r => r.To.Equals(target, StringComparison.OrdinalIgnoreCase)).Line;
                return $"present: project reference in {Show(Asker)}:{line}";
            }
            return "present: through " + string.Join(" -> ", chain.Skip(1).Select(Show));
        }
        var id = PackageIdOf(target);
        if (id != null && _packages.TryGetValue(id, out var pkg))
            return $"present: package {id}{(pkg.Version.Length > 0 ? " " + pkg.Version : "")} in {Show(pkg.Project)}:{pkg.Line}";
        return null;
    }

    /// <summary>Whether <paramref name="target"/>'s assembly lets the asker see its internals (InternalsVisibleTo).</summary>
    public bool FriendOf(string target)
    {
        if (target.Equals(Asker, StringComparison.OrdinalIgnoreCase)) return true;
        if (!_friends.TryGetValue(target, out var set)) _friends[target] = set = Friends(target);
        return set.Contains(AssemblyNameOf(Asker));
    }

    /// <summary>Repository-relative with forward slashes inside the asker's repository; the full path elsewhere.</summary>
    public string Show(string project) =>
        InAskerRepo(project) ? project[(AskerRepo.TrimEnd('\\').Length + 1)..].Replace('\\', '/') : project;

    private bool InAskerRepo(string path) => path.StartsWith(AskerRepo.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    // ---------- project files ----------

    private (List<(string To, int Line)> Refs, List<(string Id, string Version, int Line)> Packages) Read(string project)
    {
        var refs = new List<(string, int)>();
        var pkgs = new List<(string, string, int)>();
        string[] lines;
        try { lines = File.ReadAllLines(project); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (refs, pkgs); }
        var dir = Path.GetDirectoryName(project)!;
        for (int i = 0; i < lines.Length; i++)
        {
            foreach (Match m in ProjRef().Matches(lines[i]))
            {
                try { refs.Add((Path.GetFullPath(Path.Combine(dir, m.Groups[1].Value.Replace('/', '\\'))), i + 1)); }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
            foreach (Match m in PkgRef().Matches(lines[i]))
            {
                var v = m.Groups[2].Success ? m.Groups[2].Value : "";
                if (v.Contains("$("))   // $(Version) from the project or the Directory.*.props above it, up to its repository
                    v = MsBuildProps.Expand(v, project, InAskerRepo(project) ? AskerRepo : dir) ?? v;
                pkgs.Add((m.Groups[1].Value, v, i + 1));
            }
        }
        return (refs, pkgs);
    }

    /// <summary>The assembly name: &lt;AssemblyName&gt; in the project file, else the file name.</summary>
    public static string AssemblyNameOf(string project) => Property(project, "AssemblyName") ?? Path.GetFileNameWithoutExtension(project);

    /// <summary>The package a project produces: &lt;PackageId&gt;, else its assembly name.</summary>
    public static string? PackageIdOf(string project) => Property(project, "PackageId") ?? AssemblyNameOf(project);

    private static string? Property(string project, string name)
    {
        try
        {
            var m = Regex.Match(File.ReadAllText(project), $@"<{name}>\s*([^<$]+?)\s*</{name}>");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>InternalsVisibleTo friends: &lt;InternalsVisibleTo Include="X"/&gt; items and [assembly: InternalsVisibleTo("X")].</summary>
    private static HashSet<string> Friends(string project)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (Match m in FriendItem().Matches(File.ReadAllText(project))) set.Add(m.Groups[1].Value.Split(',')[0].Trim());
            var dir = Path.GetDirectoryName(project)!;
            foreach (var f in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
                         .Where(f => (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".vb", StringComparison.OrdinalIgnoreCase))
                                     && !f.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase) && !f.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase))
                         .Take(5000))
            {
                var text = File.ReadAllText(f);
                if (!text.Contains("InternalsVisibleTo", StringComparison.Ordinal)) continue;
                foreach (Match m in FriendAttribute().Matches(text)) set.Add(m.Groups[1].Value.Split(',')[0].Trim());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return set;
    }

    [GeneratedRegex(@"<ProjectReference\s+Include\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase)] private static partial Regex ProjRef();
    [GeneratedRegex(@"<PackageReference\s+Include\s*=\s*""([^""]+)""(?:\s+Version\s*=\s*""([^""]*)"")?", RegexOptions.IgnoreCase)] private static partial Regex PkgRef();
    [GeneratedRegex(@"<InternalsVisibleTo\s+Include\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase)] private static partial Regex FriendItem();
    [GeneratedRegex(@"InternalsVisibleTo\s*\(\s*""([^""]+)""")] private static partial Regex FriendAttribute();
}
