using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Grepo.Core.Code;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

/// <summary>A package a partition uses (spec 3f): requested and resolved versions, with the file and line that say so.</summary>
public sealed record PackageUse(string Repo, string Ecosystem, string Name, string? Requested, string? Resolved, string Source,
    string File, int Line, bool Dev);

public sealed record DriftRow(string Ecosystem, string Package, IReadOnlyDictionary<string, string[]> Versions, int Repos);

public sealed record LibraryRepo(string Repo, string[] Requested, string[] Resolved, string[] Projects, string Evidence,
    IReadOnlyList<CodeRef> EntryPoints, IReadOnlyList<string> Wrappers, int FilesImporting);

public sealed record LibraryAnswer(string Package, string Ecosystem, string Format, string Role, string License, bool OnDrive,
    IReadOnlyList<LibraryRepo> Repos);

public sealed record DepEdge(string From, string To, string Kind, string Evidence, int Line, string? Version);

/// <summary>Links: path literals, shortcuts and document links into (used-by) or out of (deps) the target, spec 3f.</summary>
public sealed record DepsAnswer(string Target, IReadOnlyList<DepEdge> Repositories, IReadOnlyList<PackageUse> Packages, string? Note,
    IReadOnlyList<PathLink>? Links = null);

public sealed partial class CatalogStore
{
    private const string PackagesSchemaSql = @"
create table if not exists pkg_ref(
  repo_id int not null references code_repo(id) on delete cascade, ecosystem text not null, name text not null,
  requested text, resolved text, source text not null, file text not null, line int not null, dev boolean not null default false);
create index if not exists pkg_ref_repo on pkg_ref(repo_id);
create index if not exists pkg_ref_lname on pkg_ref(ecosystem, lower(name));";

    private static readonly string[] PackageFileNames =
    {
        "packages.config", "Directory.Packages.props", "package.json", "pyproject.toml",
    };

    /// <summary>
    /// Packages per partition (spec 3f, spike S5): NuGet (PackageReference, central Directory.Packages.props,
    /// packages.config; resolved from obj\project.assets.json, read as the named exception to the obj skip), npm
    /// (package.json, resolved from package-lock.json), Python (requirements*.txt, pyproject.toml, and imports for the
    /// packages nobody declared: "imported, version unknown"). Read only for dependencies (spec 3g).
    /// </summary>
    private async Task RebuildPackagesAsync(int[]? only)
    {
        await using var c = await _ds.OpenConnectionAsync();
        var parts = new List<(int Id, string Path, bool Folder)>();
        await using (var cmd = new NpgsqlCommand("select id, path, kind = 'folder' from code_repo", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) parts.Add((r.GetInt32(0), r.GetString(1), r.GetBoolean(2)));
        var rows = new List<(int Repo, PackageUse U)>();
        foreach (var (id, path, folder) in parts)
        {
            if (only != null && !only.Contains(id)) continue;
            var files = new List<string>();
            await using (var cmd = new NpgsqlCommand($@"
select path from entry where {InPart} and not is_dir and not local_only and not cloud_only
  and (lower(ext) in ('.csproj', '.vbproj', '.fsproj') or name = any(@n) or lower(name) like 'requirements%.txt')", c))
            {
                cmd.Parameters.AddWithValue("r", path);
                cmd.Parameters.AddWithValue("folder", folder);
                cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = PackageFileNames });
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) files.Add(r.GetString(0));
            }
            var central = files.Where(f => Path.GetFileName(f).Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(f => Path.GetDirectoryName(f)!, ReadCentral, StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                var name = Path.GetFileName(f);
                IEnumerable<PackageUse> found =
                    name.EndsWith("proj", StringComparison.OrdinalIgnoreCase) ? ReadProject(path, f, central)
                    : name.Equals("packages.config", StringComparison.OrdinalIgnoreCase) ? ReadPackagesConfig(path, f)
                    : name.Equals("package.json", StringComparison.OrdinalIgnoreCase) ? ReadPackageJson(path, f)
                    : name.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase) ? ReadPyProject(path, f)
                    : name.StartsWith("requirements", StringComparison.OrdinalIgnoreCase) ? ReadRequirements(path, f)
                    : Array.Empty<PackageUse>();
                rows.AddRange(found.Select(u => (id, u)));
            }
            // Python imports nobody declared (S5: 35 repo/library pairs). Local modules (a .py file or folder of that name
            // in the repository) are the repository's own code, not a package.
            var declared = rows.Where(x => x.Repo == id && x.U.Ecosystem == "pip").Select(x => Norm(x.U.Name)).ToHashSet();
            await using (var cmd = new NpgsqlCommand(@"
select i.module, min(f.path), min(i.line), count(distinct f.id) from code_import i join code_file f on f.id = i.file_id
where f.repo_id = @id and f.lang = 'python'
  and not exists (select 1 from code_file g where g.repo_id = @id
                  and (lower(g.path) like '%\' || lower(i.module) || '.py' or strpos(lower(g.path), '\' || lower(i.module) || '\') > 0))
group by i.module", c))
            {
                cmd.Parameters.AddWithValue("id", id);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    var module = r.GetString(0);
                    var pkg = Capabilities.PyImportToPackage.TryGetValue(module, out var p) ? p : module;
                    if (declared.Contains(Norm(pkg)) || declared.Contains(Norm(module))) continue;
                    rows.Add((id, new PackageUse(path, "pip", pkg, null, null, $"import ({r.GetInt64(3)} files, not declared)",
                        r.GetString(1), r.GetInt32(2), false)));
                }
            }
        }
        await using var tx = await c.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand(only == null ? "delete from pkg_ref" : "delete from pkg_ref where repo_id = any(@o)", c, tx))
        {
            if (only != null) cmd.Parameters.AddWithValue("o", only);
            await cmd.ExecuteNonQueryAsync();
        }
        await using (var w = await c.BeginBinaryImportAsync("copy pkg_ref(repo_id, ecosystem, name, requested, resolved, source, file, line, dev) from stdin (format binary)"))
        {
            foreach (var (repo, u) in rows)
            {
                await w.StartRowAsync();
                await w.WriteAsync(repo, NpgsqlDbType.Integer);
                await w.WriteAsync(u.Ecosystem, NpgsqlDbType.Text);
                await w.WriteAsync(u.Name, NpgsqlDbType.Text);
                await WriteNullable(w, u.Requested, default);
                await WriteNullable(w, u.Resolved, default);
                await w.WriteAsync(u.Source, NpgsqlDbType.Text);
                await w.WriteAsync(u.File, NpgsqlDbType.Text);
                await w.WriteAsync(u.Line, NpgsqlDbType.Integer);
                await w.WriteAsync(u.Dev, NpgsqlDbType.Boolean);
            }
            await w.CompleteAsync();
        }
        await tx.CommitAsync();
    }

    /// <summary>PEP 503 name normalisation: case, '-', '_' and '.' are the same.</summary>
    private static string Norm(string n) => Regex.Replace(n.ToLowerInvariant(), "[-_.]+", "-");

    private static XDocument? LoadXml(string file)
    {
        try { return XDocument.Load(file, LoadOptions.SetLineInfo); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException) { return null; }
    }

    private static int LineOf(XObject x) => x is IXmlLineInfo li && li.HasLineInfo() ? li.LineNumber : 0;

    private static Dictionary<string, string> ReadCentral(string props)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in LoadXml(props)?.Descendants().Where(e => e.Name.LocalName == "PackageVersion") ?? Enumerable.Empty<XElement>())
            if ((string?)e.Attribute("Include") is { } n && ((string?)e.Attribute("Version") ?? e.Elements().FirstOrDefault(x => x.Name.LocalName == "Version")?.Value) is { } v)
                d[n] = v;
        return d;
    }

    private static IEnumerable<PackageUse> ReadProject(string repo, string proj, Dictionary<string, Dictionary<string, string>> central)
    {
        var doc = LoadXml(proj);
        if (doc == null) yield break;
        var resolved = ReadAssets(Path.Combine(Path.GetDirectoryName(proj)!, "obj", "project.assets.json"));
        foreach (var e in doc.Descendants().Where(e => e.Name.LocalName == "PackageReference"))
        {
            var name = (string?)e.Attribute("Include") ?? (string?)e.Attribute("Update");
            if (string.IsNullOrWhiteSpace(name)) continue;
            var req = (string?)e.Attribute("VersionOverride") ?? (string?)e.Attribute("Version")
                      ?? e.Elements().FirstOrDefault(x => x.Name.LocalName == "Version")?.Value;
            var source = "PackageReference";
            if (req == null)
                for (var d = Path.GetDirectoryName(proj); d != null && d.Length >= repo.Length - 1; d = Path.GetDirectoryName(d))
                    if (central.TryGetValue(d, out var cm) && cm.TryGetValue(name, out var v)) { req = v; source = "PackageReference (Directory.Packages.props)"; break; }
            req = MsBuildProps.Expand(req, proj, repo);                             // $(MauiVersion) → 10.0.20
            bool dev = (string?)e.Attribute("PrivateAssets") == "all" || e.Elements().Any(x => x.Name.LocalName == "PrivateAssets" && x.Value == "all");
            yield return new PackageUse(repo, "nuget", name, req, resolved.GetValueOrDefault(name), source, proj, LineOf(e), dev);
        }
    }

    /// <summary>Resolved package versions a restore wrote ("libraries": {"Name/1.2.3": {"type": "package"}}).</summary>
    private static Dictionary<string, string> ReadAssets(string assets)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(assets)) return d;
        try
        {
            using var fs = File.OpenRead(assets);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.TryGetProperty("libraries", out var libs))
                foreach (var p in libs.EnumerateObject())
                {
                    if (p.Value.TryGetProperty("type", out var t) && t.GetString() != "package") continue;
                    var slash = p.Name.IndexOf('/');
                    if (slash > 0) d[p.Name[..slash]] = p.Name[(slash + 1)..];
                }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return d;
    }

    private static IEnumerable<PackageUse> ReadPackagesConfig(string repo, string file)
    {
        foreach (var e in LoadXml(file)?.Descendants().Where(e => e.Name.LocalName == "package") ?? Enumerable.Empty<XElement>())
            if ((string?)e.Attribute("id") is { } id)
            {
                var v = (string?)e.Attribute("version");
                yield return new PackageUse(repo, "nuget", id, v, v, "packages.config", file, LineOf(e), (string?)e.Attribute("developmentDependency") == "true");
            }
    }

    private static IEnumerable<PackageUse> ReadPackageJson(string repo, string file)
    {
        string text;
        try { text = File.ReadAllText(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException) { yield break; }
        using (doc)
        {
            var locked = ReadNpmLock(Path.Combine(Path.GetDirectoryName(file)!, "package-lock.json"));
            var lines = text.Split('\n');
            foreach (var (section, dev) in new[] { ("dependencies", false), ("devDependencies", true) })
            {
                if (!doc.RootElement.TryGetProperty(section, out var deps) || deps.ValueKind != JsonValueKind.Object) continue;
                foreach (var p in deps.EnumerateObject())
                {
                    var line = Array.FindIndex(lines, l => l.Contains($"\"{p.Name}\"")) + 1;
                    yield return new PackageUse(repo, "npm", p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null,
                        locked.GetValueOrDefault(p.Name), "package.json", file, line, dev);
                }
            }
        }
    }

    private static Dictionary<string, string> ReadNpmLock(string lockFile)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(lockFile)) return d;
        try
        {
            using var fs = File.OpenRead(lockFile);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.TryGetProperty("packages", out var pk))                          // lockfile v2/v3
            {
                foreach (var p in pk.EnumerateObject())
                    if (p.Name.StartsWith("node_modules/", StringComparison.Ordinal) && p.Name.LastIndexOf("node_modules/", StringComparison.Ordinal) == 0
                        && p.Value.TryGetProperty("version", out var v))
                        d[p.Name["node_modules/".Length..]] = v.GetString() ?? "";
            }
            else if (doc.RootElement.TryGetProperty("dependencies", out var deps))              // lockfile v1
                foreach (var p in deps.EnumerateObject())
                    if (p.Value.TryGetProperty("version", out var v)) d[p.Name] = v.GetString() ?? "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return d;
    }

    private static readonly Regex PipSpec = new(@"^\s*([A-Za-z0-9][A-Za-z0-9._-]*)\s*(?:\[[^\]]*\])?\s*(?:(==|>=|<=|~=|!=|>|<|===)\s*([^\s;,#]+))?", RegexOptions.Compiled);

    private static IEnumerable<PackageUse> ReadRequirements(string repo, string file)
    {
        string[] lines;
        try { lines = File.ReadAllLines(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i].Trim();
            if (l.Length == 0 || l.StartsWith('#') || l.StartsWith('-') || l.Contains("://")) continue;
            var m = PipSpec.Match(l);
            if (!m.Success) continue;
            var req = m.Groups[2].Success ? m.Groups[2].Value + m.Groups[3].Value : null;
            yield return new PackageUse(repo, "pip", m.Groups[1].Value, req, m.Groups[2].Value == "==" ? m.Groups[3].Value : null,
                Path.GetFileName(file), file, i + 1, Path.GetFileName(file).Contains("dev", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>pyproject.toml: PEP 621 "dependencies = [...]" and Poetry "[tool.poetry.dependencies]" (line rules, no TOML library).</summary>
    private static IEnumerable<PackageUse> ReadPyProject(string repo, string file)
    {
        string[] lines;
        try { lines = File.ReadAllLines(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        string? table = null; bool inList = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i].Trim();
            if (l.StartsWith('[') && !inList) { table = l.Trim('[', ']', ' '); continue; }
            if (table == "project" && Regex.IsMatch(l, @"^(dependencies|optional-dependencies)\s*=\s*\[")) inList = true;
            if (inList)
            {
                foreach (Match q in Regex.Matches(l, @"""([^""]+)""|'([^']+)'"))
                {
                    var spec = q.Groups[1].Success ? q.Groups[1].Value : q.Groups[2].Value;
                    var m = PipSpec.Match(spec);
                    if (m.Success) yield return new PackageUse(repo, "pip", m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value + m.Groups[3].Value : null,
                        null, "pyproject.toml", file, i + 1, false);
                }
                if (l.Contains(']')) inList = false;
                continue;
            }
            if (table is "tool.poetry.dependencies" or "tool.poetry.dev-dependencies" or "tool.poetry.group.dev.dependencies")
            {
                var m = Regex.Match(l, @"^([A-Za-z0-9][A-Za-z0-9._-]*)\s*=\s*(?:""([^""]*)""|\{[^}]*version\s*=\s*""([^""]*)"")");
                if (m.Success && !m.Groups[1].Value.Equals("python", StringComparison.OrdinalIgnoreCase))
                    yield return new PackageUse(repo, "pip", m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value,
                        null, "pyproject.toml (poetry)", file, i + 1, table != "tool.poetry.dependencies");
            }
        }
    }

    // ---------- queries ----------

    public async Task<IReadOnlyList<PackageUse>> PackagesAsync(string? name = null, string? repo = null)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
select r.path, p.ecosystem, p.name, p.requested, p.resolved, p.source, p.file, p.line, p.dev
from pkg_ref p join code_repo r on r.id = p.repo_id
where (@n::text is null or lower(p.name) = lower(@n)) and (@r::text is null or r.path = @r)
order by lower(p.name), r.path, p.file", c);
        cmd.Parameters.AddWithValue("n", (object?)name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("r", repo == null ? DBNull.Value : Path.GetFullPath(repo).TrimEnd('\\'));
        var list = new List<PackageUse>();
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
            list.Add(new PackageUse(rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.IsDBNull(3) ? null : rd.GetString(3),
                rd.IsDBNull(4) ? null : rd.GetString(4), rd.GetString(5), rd.GetString(6), rd.GetInt32(7), rd.GetBoolean(8)));
        return list;
    }

    /// <summary>Drift (spec 3f, acceptance 4i): the same package at more than one version across repositories (the
    /// resolved version where a restore or lock file says it, else the requested one; undeclared imports have none).</summary>
    public async Task<IReadOnlyList<DriftRow>> DriftAsync()
    {
        var all = await PackagesAsync();
        return all.Where(u => (u.Resolved ?? u.Requested) is { Length: > 0 })
            .GroupBy(u => (u.Ecosystem, Key: u.Ecosystem == "pip" ? Norm(u.Name) : u.Name.ToLowerInvariant()))
            .Select(g => (g, versions: g.GroupBy(u => u.Resolved ?? u.Requested!).ToDictionary(v => v.Key, v => v.Select(u => u.Repo).Distinct().OrderBy(x => x).ToArray())))
            .Where(t => t.versions.Count > 1 && t.g.Select(u => u.Repo).Distinct().Count() > 1)
            .Select(t => new DriftRow(t.g.Key.Ecosystem, t.g.First().Name, t.versions, t.g.Select(u => u.Repo).Distinct().Count()))
            .OrderByDescending(d => d.Repos).ThenByDescending(d => d.Versions.Count).ThenBy(d => d.Package, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// "What is my .docx library?" (spec 3 Must 3a, acceptance 2a): for each library that handles the format, the
    /// repositories using it with versions, entry points (file, line) and the user's own wrappers around it; libraries
    /// in the local list not yet on the drive are listed as such, with their licence.
    /// </summary>
    public async Task<IReadOnlyList<LibraryAnswer>> LibraryAsync(string question)
    {
        var caps = Capabilities.Match(question);
        if (caps.Count == 0) throw new ArgumentException("name a file type (.docx, .xlsx, .pdf, .csv, word, excel) and optionally read/write/generate");
        var uses = await PackagesAsync();
        await using var c = await _ds.OpenConnectionAsync();
        var answers = new List<LibraryAnswer>();
        foreach (var (cap, fmt) in caps)
        {
            var names = cap.Names.Select(n => cap.Ecosystem == "pip" ? Norm(n) : n.ToLowerInvariant()).ToHashSet();
            var mine = uses.Where(u => u.Ecosystem == cap.Ecosystem && names.Contains(cap.Ecosystem == "pip" ? Norm(u.Name) : u.Name.ToLowerInvariant())).ToList();
            var repos = new List<LibraryRepo>();
            foreach (var g in mine.GroupBy(u => u.Repo))
            {
                var (eps, wrappers, files) = await EntryPointsAsync(c, g.Key, cap, fmt);
                repos.Add(new LibraryRepo(g.Key,
                    g.Select(u => u.Requested).Where(v => v != null).Distinct().OrderBy(v => v).ToArray()!,
                    g.Select(u => u.Resolved).Where(v => v != null).Distinct().OrderBy(v => v).ToArray()!,
                    g.Select(u => Path.GetRelativePath(g.Key, u.File)).Distinct().OrderBy(v => v).ToArray(),
                    $"{g.First().Source}: {g.First().File}:{g.First().Line}", eps, wrappers, files));
            }
            answers.Add(new LibraryAnswer(cap.Package, cap.Ecosystem, fmt, cap.Role, cap.License, repos.Count > 0,
                repos.OrderByDescending(r => r.FilesImporting).ThenBy(r => r.Repo).ToList()));
        }
        return answers.OrderBy(a => a.Format).ThenByDescending(a => a.Repos.Count).ThenBy(a => a.Package).ToList();
    }

    /// <summary>Files importing the library, the first use of an entry-point name in each, and the user's own types
    /// declared in those files (the wrappers: "also a wrapper in repo C", Must 3a).</summary>
    private static async Task<(List<CodeRef> Eps, List<string> Wrappers, int Files)> EntryPointsAsync(NpgsqlConnection c, string repo, Capability cap, string fmt)
    {
        var eps = new List<CodeRef>();
        var wrappers = new List<string>();
        var importLike = cap.Imports.Select(i => i.ToLowerInvariant()).ToArray();
        await using var cmd = new NpgsqlCommand(@"
with f as (
  select distinct f.id, f.path from code_import i join code_file f on f.id = i.file_id join code_repo r on r.id = f.repo_id
  where r.path = @repo and exists (select 1 from unnest(@imp) m where lower(i.module) = m or lower(i.module) like m || '.%'))
select f.path,
  (select min(x.line) from code_ref x where x.file_id = f.id and x.name = any(@calls)),
  (select string_agg(distinct s.name, ',') from code_symbol s where s.file_id = f.id and s.kind in ('class','interface','struct','record')),
  count(*) over ()
from f order by 2 nulls last, f.path limit 50", c);
        cmd.Parameters.AddWithValue("repo", repo);
        cmd.Parameters.Add(new NpgsqlParameter("imp", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = importLike });
        cmd.Parameters.Add(new NpgsqlParameter("calls", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = cap.CallsFor(fmt) });
        int files = 0;
        var rows = new List<(string Path, int? Line, string? Types, bool Test)>();
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
            {
                files = (int)r.GetInt64(3);
                rows.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2), CodeLang.IsTest(r.GetString(0))));
            }
        // Production code first: an agent should be pointed at the real use, not a test of it.
        foreach (var x in rows.Where(x => x.Line != null).OrderBy(x => x.Test).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (eps.Count < 5) eps.Add(new CodeRef(repo, x.Path, x.Line!.Value, x.Test, null, null, "syntax"));
            // A wrapper is a type of the user's in a file that calls the library's entry point for this format (a file
            // that merely imports the namespace, or a test, is not one).
            if (!x.Test && x.Types != null)
                foreach (var w in x.Types.Split(',')) if (wrappers.Count < 8 && !wrappers.Contains(w)) wrappers.Add(w);
        }
        return (eps, wrappers, files);
    }

    private static string? Capped(List<PathLink> links) =>
        links.Count >= LinksCap ? $"first {LinksCap} links shown (grepo links --under <folder> for one part)" : null;

    /// <summary>What a repository needs (spec 3f, grepo deps): other partitions it references, and its packages.</summary>
    public async Task<DepsAnswer> DepsAsync(string target)
    {
        await using var c = await _ds.OpenConnectionAsync();
        Scope s;
        try { s = await ScopeAsync(c, target, "all"); }
        catch (ArgumentException)
        {
            // not inside a code partition: a folder of documents or scripts still has links out
            var full = Trim(target)!;
            var outOnly = await LinksOutOfAsync(c, full);
            return new DepsAnswer(full, Array.Empty<DepEdge>(), Array.Empty<PackageUse>(),
                outOnly.Count == 0 ? "not an indexed repository, and no links out of it" : null, outOnly);
        }
        var edges = s.Edges.Where(kv => kv.Key.Item1 == s.From)
            .Select(kv => new DepEdge(s.FromPath!, s.Repos[kv.Key.Item2].Path, kv.Value.Kind, kv.Value.Evidence, kv.Value.Line, null)).ToList();
        return new DepsAnswer(s.FromPath!, edges, await PackagesAsync(repo: s.FromPath), null, await LinksOutOfAsync(c, s.FromPath!));
    }

    /// <summary>
    /// What needs this (spec 3f, grepo used-by, acceptance 4i): for a repository, every partition referencing it with
    /// kind, evidence (file, line) and, for a package reference, the requested and resolved version; for a package
    /// name, every repository using it with versions.
    /// </summary>
    public async Task<DepsAnswer> UsedByAsync(string target)
    {
        await using var c = await _ds.OpenConnectionAsync();
        bool isPath = target.Contains('\\') || target.Contains('/') || target.Contains(':');
        if (!isPath)
            return new DepsAnswer(target, Array.Empty<DepEdge>(), await PackagesAsync(name: target), null);
        var full = Trim(target)!;
        var links = await LinksIntoAsync(c, full);
        Scope s;
        try { s = await ScopeAsync(c, target, "all"); }
        catch (ArgumentException)
        {
            return new DepsAnswer(full, Array.Empty<DepEdge>(), Array.Empty<PackageUse>(),
                links.Count == 0 ? "nothing indexed points at it (code, shortcuts, Office links)" : Capped(links), links);
        }
        // a path inside a repository: repository edges are about the whole repository, links about the path itself
        var pkgs = await PackagesAsync();
        var list = new List<DepEdge>();
        // every evidence row (the scope keeps one edge per pair of repositories)
        await using (var cmd = new NpgsqlCommand(@"
select (select path from code_repo where id = e.from_repo), e.kind, e.evidence, coalesce(e.line, 0)
from code_edge e where e.to_repo = @t order by 1, 3", c))
        {
            cmd.Parameters.AddWithValue("t", s.From!.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                string? version = null;
                if (r.GetString(1) == "package")
                {
                    var u = pkgs.FirstOrDefault(p => p.File.Equals(r.GetString(2), StringComparison.OrdinalIgnoreCase) && p.Line == r.GetInt32(3));
                    if (u != null) version = $"requested {u.Requested ?? "?"}, resolved {u.Resolved ?? "?"}";
                }
                list.Add(new DepEdge(r.GetString(0), s.FromPath!, r.GetString(1), r.GetString(2), r.GetInt32(3), version));
            }
        }
        return new DepsAnswer(full, list, Array.Empty<PackageUse>(),
            list.Count == 0 && links.Count == 0 ? "no indexed repository references it, and no link points at it" : Capped(links), links);
    }
}
