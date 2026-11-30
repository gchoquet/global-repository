using System.Diagnostics;
using System.Text;

namespace Grepo.Core.Code;

public sealed record ScipRun(IReadOnlyList<string> Indexes, string WorkDir, bool RestoreOk, string Note, double Seconds)
{
    public bool Failed => Indexes.Count == 0;
}

/// <summary>
/// Compiler-precise C#/VB references (spike S1: adopt scip-dotnet 0.2.16, extend with this wrapper).
/// The wrapper handles what S1 found:
/// - scip-dotnet writes obj\ into the tree it indexes → it runs on a mirror copy under %LOCALAPPDATA%\grepo\work
///   (source only: no bin, obj, .git, node_modules; secrets files are never copied, spec 3g);
/// - its own restore exits 0 on failure and leaves a degraded index → we pass --skip-dotnet-restore and use the
///   repository's own restore results (obj\project.assets.json from the user's builds), copied into the mirror; only a
///   project never restored gets an offline restore (local global-packages folder only, spec 3 Must 8), checked;
/// - symbols must be global (--allow-global-symbol-definitions) to join across repositories.
/// Everything runs below normal priority (spec 3e).
/// </summary>
public sealed class ScipIndexer
{
    public string Exe { get; }

    private ScipIndexer(string exe) => Exe = exe;

    public static ScipIndexer? Locate(out string problem)
    {
        var exe = Environment.GetEnvironmentVariable("GREPO_SCIP")
                  ?? (GrepoHome.Find() is { } h ? Path.Combine(h, "tools", "scip-dotnet", "scip-dotnet.exe") : null);
        if (exe == null || !File.Exists(exe)) { problem = $"scip-dotnet not found: {exe} (set GREPO_SCIP)"; return null; }
        problem = "";
        return new ScipIndexer(exe);
    }

    /// <summary>
    /// Folders that must never be mirrored: copying reads every file, and reading a OneDrive cloud-only placeholder
    /// downloads it (spec 3d layer 4: cloud-only files are never opened). Any path under a OneDrive root qualifies,
    /// whether or not the catalog saw cloud-only files there (it does not walk every folder robocopy would).
    /// </summary>
    public static string? WhyNotMirrored(string repo)
    {
        var full = Path.GetFullPath(repo).TrimEnd('\\') + "\\";
        foreach (var v in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
            if (Environment.GetEnvironmentVariable(v) is { Length: > 0 } od && full.StartsWith(od.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                return "under OneDrive: a copy could download cloud-only files";
        if (full.Split('\\').Any(seg => seg.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase)))
            return "under a OneDrive folder: a copy could download cloud-only files";
        return null;
    }

    // Not copied: build output and tool folders, and what the catalog itself never indexes as code (spec 3d: tmp/temp,
    // parking lots, scratch, run folders, snapshots, Python environments). A repository's .scratch holds other
    // sessions' working copies (2026-11-28: 2 GB of clones under D:\AgentLab\.scratch).
    private static readonly string[] SkipDirs =
    {
        "bin", "obj", ".git", ".vs", "node_modules", "packages", "TestResults", ".claude",
        "tmp", ".tmp", "temp", ".temp", "scratch", ".scratch", "worktree-snapshots", "_parking-lot", "_archive",
        "__pycache__", ".venv", "venv", "site-packages", ".pytest_cache", ".mypy_cache", ".idea", "dist", "artifacts",
    };

    // Copied: what a design-time build and the compiler read (sources, project and build files, resources, additional
    // files for generators). Documents, data, media and binaries stay where they are.
    private static readonly string[] CopyFiles =
    {
        "*.cs", "*.vb", "*.fs", "*.csproj", "*.vbproj", "*.fsproj", "*.shproj", "*.projitems", "*.sln", "*.slnx", "*.props", "*.targets",
        "*.json", "*.resx", "*.xaml", "*.axaml", "*.razor", "*.cshtml", "*.vbhtml", "*.config", "*.settings", "*.editorconfig",
        "*.globalconfig", "*.ruleset", "*.manifest", "*.tt", "*.xsd", "*.wsdl", "*.myapp", "*.licx", "*.datasource", "*.edmx",
        "*.vsct", "*.disco", "*.svcmap", "*.xml", "*.txt",
    };
    // Secrets are never opened (spec 3d layer 4, 3g), so never copied either.
    private static readonly string[] SkipFiles = { "appsettings.Production*", ".env*", "secrets.json", "*.pfx", "*.key", "*.pem", "*.snk" };

    /// <summary>
    /// The mirror keeps the real folder layout (…\work\scip\D\CalcToolkit for D:\CalcToolkit), so
    /// relative project references to sibling repositories (..\MeasurementUnits\…) resolve inside the mirror.
    /// </summary>
    public static string WorkDirFor(string repo)
    {
        var full = Path.GetFullPath(repo).TrimEnd('\\');
        var root = Path.GetPathRoot(full)!;                                    // "D:\" (UNC paths: \\server\share)
        var drive = new string(root.Where(char.IsLetterOrDigit).ToArray());
        return Path.Combine(GrepoHome.WorkRoot, "scip", drive, full[root.Length..]);
    }

    private async Task<int> Mirror(string src, IEnumerable<string> nested, CancellationToken ct)
    {
        var dst = WorkDirFor(src);
        Directory.CreateDirectory(dst);
        // 1. source, incremental (robocopy copies only what changed; obj\ in the copy is kept). Other partitions inside
        //    this folder are their own repositories: left out (mirrored on their own when referenced).
        var rc = new List<string> { src, dst };
        rc.AddRange(CopyFiles);
        rc.AddRange(new[] { "/MIR", "/R:0", "/W:0", "/NFL", "/NDL", "/NJH", "/NJS", "/NP", "/XJ", "/XD" });
        rc.AddRange(SkipDirs);
        rc.AddRange(Scope.ScopeRules.Local.All);                                  // this machine's tool folders (local-rules.txt)
        rc.AddRange(nested.Take(200));
        rc.Add("*Keys");                                                          // secret key folders (spec 3g)
        rc.Add("/XF");
        rc.AddRange(SkipFiles);
        var code = (await Run("robocopy", rc, null, ct, TimeSpan.FromMinutes(10))).Code;
        if (code >= 8) return code;
        // 2. the repository's own restore results (obj\project.assets.json and friends, written by the user's builds):
        //    offline and exactly what those builds compile against.
        return (await CopyRestoreOutputs(src, dst, ct)).Code;
    }

    private Task<(int Code, string Output)> CopyRestoreOutputs(string src, string dst, CancellationToken ct) =>
        Run("robocopy", new[] { src, dst, "project.assets.json", "*.nuget.g.props", "*.nuget.g.targets", "project.nuget.cache",
            "*.nuget.dgspec.json", "/S", "/R:0", "/W:0", "/NFL", "/NDL", "/NJH", "/NJS", "/NP", "/XJ", "/XD", "bin", ".git", ".vs",
            "node_modules", "*Keys" }, null, ct, TimeSpan.FromMinutes(5));

    /// <param name="dependencies">Repositories this one references by project or path: mirrored too, so those
    /// references resolve and their symbols join across repositories.</param>
    public async Task<ScipRun> RunAsync(string repo, IReadOnlyList<string> targets, IReadOnlyList<string>? dependencies = null,
        CancellationToken ct = default, Func<string, IEnumerable<string>>? nestedOf = null)
    {
        nestedOf ??= _ => Array.Empty<string>();
        var sw = Stopwatch.StartNew();
        var work = WorkDirFor(repo);
        if (WhyNotMirrored(repo) is { } why) return new ScipRun(Array.Empty<string>(), work, false, why, 0);
        var notMirrored = new List<string>();
        foreach (var dep in dependencies ?? Array.Empty<string>())
        {
            if (WhyNotMirrored(dep) != null) { notMirrored.Add(dep); continue; }        // its references stay unresolved
            if (await Mirror(dep, nestedOf(dep), ct) >= 8) return new ScipRun(Array.Empty<string>(), work, false, $"mirror copy of {dep} failed", sw.Elapsed.TotalSeconds);
        }
        var code = await Mirror(repo, nestedOf(repo), ct);
        if (code >= 8) return new ScipRun(Array.Empty<string>(), work, false, $"mirror copy failed (robocopy {code})", sw.Elapsed.TotalSeconds);
        var mapped = targets.Select(t => Path.Combine(work, Path.GetRelativePath(repo, t))).ToList();
        Task<(int Code, string Output)> CopyRestoreOutputsAgain() => CopyRestoreOutputs(repo, work, ct);
        var projects = Directory.EnumerateFiles(work, "*.*proj", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var unrestored = projects.Where(f => !File.Exists(Path.Combine(Path.GetDirectoryName(f)!, "obj", "project.assets.json"))).ToList();
        bool restoreOk = true;
        var notes = new List<string>();
        if (notMirrored.Count > 0) notes.Add($"not mirrored (OneDrive), references into it unresolved: {string.Join(", ", notMirrored)}");
        if (unrestored.Count > 0)
        {
            var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
                           ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            foreach (var t in mapped)
            {
                var (rcode, rout) = await Run("dotnet", new[] { "restore", t, "--source", packages, "-nodeReuse:false", "-v", "q" }, work, ct, TimeSpan.FromMinutes(10));
                if (rcode != 0)
                {
                    var first = rout.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)) ?? $"exit {rcode}";
                    notes.Add($"offline restore {Path.GetFileName(t)}: {Trim(first, 160)}");
                }
            }
            await CopyRestoreOutputsAgain();                                    // the user's own restore wins where it exists
            var still = projects.Count(f => !File.Exists(Path.Combine(Path.GetDirectoryName(f)!, "obj", "project.assets.json")));
            if (still > 0) { restoreOk = false; notes.Add($"{still} of {projects.Count} projects never restored (build them once)"); }
        }

        // 3. index: one run per target (one workspace each: two targets sharing a project in one run either load it
        //    twice and fail, "already part of the workspace", or compile it twice); outputs are merged by the caller.
        foreach (var old in Directory.EnumerateFiles(work, "grepo-*.scip")) File.Delete(old);
        var outputs = new List<string>();
        for (int i = 0; i < mapped.Count; i++)
        {
            var output = Path.Combine(work, $"grepo-{i}.scip");
            var args = new List<string> { "index", mapped[i], "--working-directory", work, "--output", output,
                "--skip-dotnet-restore", "--allow-global-symbol-definitions" };
            var (icode, iout) = await Run(Exe, args, work, ct, TimeSpan.FromMinutes(45));
            if (icode == 0 && File.Exists(output)) { outputs.Add(output); continue; }
            notes.Add($"{Path.GetFileName(mapped[i])}: {(icode == -1 ? iout.Trim() : FirstError(iout) ?? $"exit {icode}")}");
        }
        return new ScipRun(outputs, work, restoreOk, string.Join("; ", notes), sw.Elapsed.TotalSeconds);
    }

    /// <summary>The line that says what went wrong (an exception message or an error), not the last stack frame.</summary>
    private static string? FirstError(string output)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var hit = lines.FirstOrDefault(l => l.Contains("Exception:", StringComparison.Ordinal))
                  ?? lines.FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase) && !l.StartsWith("at ", StringComparison.Ordinal));
        return hit == null ? null : Trim(hit, 200);
    }

    private static readonly System.Text.RegularExpressions.Regex SlnProject = new(
        @"Project\(""\{[^}]+\}""\)\s*=\s*""[^""]*""\s*,\s*""([^""]+\.(?:cs|vb)proj)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex SlnxProject = new(
        @"<Project\s+Path\s*=\s*""([^""]+\.(?:cs|vb)proj)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The C#/VB projects a .sln or .slnx lists (full paths; missing files left out).</summary>
    public static IReadOnlyList<string> SolutionProjects(string sln)
    {
        string text;
        try { text = File.ReadAllText(sln); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
        var dir = Path.GetDirectoryName(sln)!;
        var rx = sln.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? SlnxProject : SlnProject;
        return rx.Matches(text).Select(m => { try { return Path.GetFullPath(Path.Combine(dir, m.Groups[1].Value.Replace('/', '\\'))); } catch (Exception) { return null; } })
            .Where(p => p != null && File.Exists(p)).Select(p => p!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The fewest solutions that cover every project any of them lists (largest first, then only those adding a project
    /// not yet covered). WebPortal has three overlapping solutions: indexing all three compiled shared projects three times.
    /// </summary>
    public static IReadOnlyList<string> CoverSolutions(IEnumerable<string> solutions)
    {
        var lists = solutions.Select(s => (Sln: s, Projects: SolutionProjects(s))).Where(x => x.Projects.Count > 0)
            .OrderByDescending(x => x.Projects.Count).ThenBy(x => x.Sln, StringComparer.OrdinalIgnoreCase).ToList();
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chosen = new List<string>();
        foreach (var (sln, projects) in lists)
            if (projects.Any(p => !covered.Contains(p))) { chosen.Add(sln); covered.UnionWith(projects); }
        return chosen;
    }

    /// <summary>At most this many projects outside every solution get a run of their own (each costs a workspace load).</summary>
    public const int MaxLooseProjects = 40;

    /// <summary>
    /// What scip-dotnet runs on: the fewest covering solutions, plus each project no solution lists (a tool or spike
    /// beside the main solution: PipelineToolkit's tools\ExampleWorkbookBuilder was left at syntax precision without it).
    /// Projects under folders the mirror skips (scratch, archive, bin…) are left out: they are not in the copy.
    /// Without any solution: every project.
    /// </summary>
    public static IReadOnlyList<string> Targets(string repo, IReadOnlyList<string> solutions, IReadOnlyList<string> projects)
    {
        var chosen = solutions.Count > 0 ? CoverSolutions(solutions).ToList() : new List<string>();
        if (solutions.Count > 0 && chosen.Count == 0) chosen.AddRange(solutions);              // solutions that list no C#/VB project
        var listed = new HashSet<string>(solutions.SelectMany(SolutionProjects), StringComparer.OrdinalIgnoreCase);
        bool Skipped(string p) => Path.GetRelativePath(repo, Path.GetDirectoryName(p)!).Split('\\', '/')
            .Any(seg => Scope.ScopeRules.Local.All.Any(g => Scope.LocalFolderRules.Matches(g, seg)) || SkipDirs.Any(s => s.EndsWith('*') ? seg.StartsWith(s[..^1], StringComparison.OrdinalIgnoreCase)
                                                           : seg.Equals(s, StringComparison.OrdinalIgnoreCase)));
        chosen.AddRange(projects.Where(p => !listed.Contains(p) && !Skipped(p)).Take(MaxLooseProjects));
        return chosen;
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private static async Task<(int Code, string Output)> Run(string file, IEnumerable<string> args, string? cwd, CancellationToken ct, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (cwd != null) psi.WorkingDirectory = cwd;
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";       // no network at index time (Must 8)
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";             // no build servers left running after us
        psi.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {file}");
        Grepo.Core.Content.LowPriority.Child(p);         // below-normal CPU, very-low I/O (spec 3e)
        var sb = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null && sb.Length < 200_000) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null && sb.Length < 200_000) sb.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            return (-1, $"timed out after {timeout.TotalMinutes:F0} min");
        }
        return (p.ExitCode, sb.ToString());
    }
}

/// <summary>
/// Minimal SCIP reader (protobuf wire format, the four messages we need: Index.documents, Document.relative_path and
/// occurrences, Occurrence.range/symbol/symbol_roles). Field numbers from scip.proto (Apache-2.0).
/// </summary>
public static class ScipReader
{
    public sealed record Occ(int Line, string Symbol, int Roles);
    public sealed record Doc(string RelativePath, List<Occ> Occurrences);

    public const int Definition = 0x1, Import = 0x2;

    public static IEnumerable<Doc> Read(string path)
    {
        var data = File.ReadAllBytes(path);
        int pos = 0;
        while (pos < data.Length)
        {
            var (field, wire) = Tag(data, ref pos);
            if (field == 2 && wire == 2) { var (s, e) = Len(data, ref pos); yield return ReadDoc(data, s, e); }
            else Skip(data, ref pos, wire);
        }
    }

    private static Doc ReadDoc(byte[] d, int pos, int end)
    {
        string rel = "";
        var occ = new List<Occ>();
        while (pos < end)
        {
            var (field, wire) = Tag(d, ref pos);
            if (field == 1 && wire == 2) { var (s, e) = Len(d, ref pos); rel = Encoding.UTF8.GetString(d, s, e - s); }
            else if (field == 2 && wire == 2) { var (s, e) = Len(d, ref pos); if (ReadOcc(d, s, e) is { } o) occ.Add(o); }
            else Skip(d, ref pos, wire);
        }
        return new Doc(rel, occ);
    }

    private static Occ? ReadOcc(byte[] d, int pos, int end)
    {
        int line = -1, roles = 0;
        string? sym = null;
        while (pos < end)
        {
            var (field, wire) = Tag(d, ref pos);
            switch (field, wire)
            {
                case (1, 2): { var (s, e) = Len(d, ref pos); if (line < 0 && s < e) { int p = s; line = (int)Varint(d, ref p); } break; }   // packed range: first = start line
                case (1, 0): { var v = (int)Varint(d, ref pos); if (line < 0) line = v; break; }
                case (8, 2) or (9, 2): { var (s, e) = Len(d, ref pos); int p = s; if (p < e) { var (f, w) = Tag(d, ref p); if (f == 1 && w == 0) line = (int)Varint(d, ref p); } break; }
                case (2, 2): { var (s, e) = Len(d, ref pos); sym = Encoding.UTF8.GetString(d, s, e - s); break; }
                case (3, 0): roles = (int)Varint(d, ref pos); break;
                default: Skip(d, ref pos, wire); break;
            }
        }
        return sym == null || line < 0 ? null : new Occ(line + 1, sym, roles);
    }

    private static (int Field, int Wire) Tag(byte[] d, ref int pos) { var t = Varint(d, ref pos); return ((int)(t >> 3), (int)(t & 7)); }

    private static ulong Varint(byte[] d, ref int pos)
    {
        ulong r = 0; int shift = 0;
        while (true)
        {
            var b = d[pos++];
            r |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return r;
            shift += 7;
        }
    }

    private static (int Start, int End) Len(byte[] d, ref int pos) { var n = (int)Varint(d, ref pos); var s = pos; pos += n; return (s, s + n); }

    private static void Skip(byte[] d, ref int pos, int wire)
    {
        switch (wire)
        {
            case 0: Varint(d, ref pos); break;
            case 1: pos += 8; break;
            case 2: Len(d, ref pos); break;
            case 5: pos += 4; break;
            default: throw new InvalidDataException($"unsupported protobuf wire type {wire}");
        }
    }

    private static readonly System.Text.RegularExpressions.Regex Tail = new(
        @"(?:`([^`]+)`|([^\s/#.()\[\]:!`]+))(?:\(\+?\d*\)\.|\.|#|:|!)$");

    /// <summary>The name a SCIP symbol defines: "…/UnitCatalog#IsRegistered(+1)." → "IsRegistered"; parameters,
    /// type parameters and locals give null.</summary>
    public static string? TailName(string symbol)
    {
        var m = Tail.Match(symbol);
        return m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;
    }

    /// <summary>
    /// A symbol comparable across repositories: drop the package version (S1: the assembly version is part of the
    /// string), keep scheme, manager, package name and descriptors. Locals ("local 12") are file-private: null.
    /// </summary>
    public static string? Normalize(string symbol)
    {
        if (symbol.StartsWith("local ", StringComparison.Ordinal)) return null;
        var parts = symbol.Split(' ', 5);
        return parts.Length == 5 ? $"{parts[0]} {parts[1]} {parts[2]} {parts[4]}" : symbol;
    }
}
