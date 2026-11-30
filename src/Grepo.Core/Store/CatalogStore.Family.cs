using System.Text.RegularExpressions;
using Npgsql;

namespace Grepo.Core.Store;

/// <summary>
/// One member of a family tree: <see cref="Path"/> depends on <see cref="Parent"/> (<see cref="Via"/> says how).
/// <see cref="Kind"/>: file, folder, project (a project's folder) or repository. <see cref="Blocked"/>: why grepo will not
/// recycle it (a master, files tracked in git: those go with git, a backup volume); null when it can be recycled.
/// <see cref="AlsoUnder"/>: other members it also depends on (shown once, under its first parent).
/// </summary>
public sealed record FamilyNode(string Path, string Kind, string? Parent, string Via, int Depth, string? Blocked, long Bytes,
    List<string> AlsoUnder, string? Status = null, IReadOnlyList<string>? Notes = null);

public sealed record FamilyTree(string Root, IReadOnlyList<FamilyNode> Nodes, bool Capped, IReadOnlyList<string> OnlyUsedByRoot);

/// <summary>A dependency that removing the selection would break: <see cref="From"/> (staying) needs <see cref="To"/> (going).</summary>
public sealed record FamilyBreak(string From, string To, string How);

public sealed record FamilyPreview(IReadOnlyList<string> Recycle, IReadOnlyList<FamilyBreak> Breaks, IReadOnlyList<string> WithGit,
    IReadOnlyList<string> Refused, long Bytes);

public sealed record FamilyResult(long Batch, IReadOnlyList<(string Path, bool Ok, string Message)> Items, IReadOnlyList<string> WithGit);

/// <summary>One recycle batch on the undo list.</summary>
public sealed record UndoBatch(long Id, DateTime At, string Who, string Summary, int Items, long Bytes, DateTime? UndoneAt);

/// <summary>
/// Remove with dependents (owner 2026-11-30, step 1 of "family tree"): a parent is what others depend on; its children
/// are the files that link to it, the projects that reference it and the repositories that use its code; deleting the
/// parent breaks them. The tree is recursive (a child's own dependents follow), repeats are shown once. The user ticks
/// what goes; the preview lists every dependency the selection would still break; recycling runs as one batch on the
/// undo list (Recycle Bin, restorable from the page). Files tracked in git are never recycled: they come back as a git plan.
/// </summary>
public sealed partial class CatalogStore
{
    private const string FamilySchemaSql = @"
create table if not exists action_batch(
  id bigserial primary key, at timestamptz not null default now(), who text not null, summary text not null,
  undone_at timestamptz, undone_by text);
alter table action_log add column if not exists batch_id bigint;";

    private const int FamilyCap = 300;
    private static readonly Regex ProjectRef = new(@"<ProjectReference\s+Include\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool Under(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Who depends on <paramref name="path"/> directly: (dependent, kind, how).</summary>
    private async Task<List<(string Path, string Kind, string Via)>> DependentsAsync(NpgsqlConnection c, string path,
        Dictionary<string, List<(string Csproj, List<string> Refs)>> projectsByRepo)
    {
        var list = new List<(string, string, string)>();
        foreach (var l in await LinksIntoAsync(c, path))
            list.Add((l.Source, "file", $"{l.Kind}{(l.Line > 0 ? $" (line {l.Line})" : "")} to {l.Target}"));

        // projects in the same repository whose ProjectReference points into it
        string? repo = null;
        await using (var cmd = new NpgsqlCommand("select path from code_repo where starts_with(lower(@p) || '\\', lower(path) || '\\') order by length(path) desc limit 1", c))
        {
            cmd.Parameters.AddWithValue("p", path);
            repo = await cmd.ExecuteScalarAsync() as string;
        }
        if (repo != null)
        {
            if (!projectsByRepo.TryGetValue(repo, out var projects))
            {
                projects = new();
                await using (var cmd = new NpgsqlCommand(@"select path from entry where not is_dir and lower(ext) in ('.csproj', '.vbproj', '.fsproj')
  and starts_with(lower(path), lower(@r) || '\') and path !~* '\\(bin|obj)\\'", c))
                {
                    cmd.Parameters.AddWithValue("r", repo);
                    await using var r = await cmd.ExecuteReaderAsync();
                    while (await r.ReadAsync()) projects.Add((r.GetString(0), new List<string>()));
                }
                foreach (var (csproj, refs) in projects)
                {
                    try
                    {
                        var dir = System.IO.Path.GetDirectoryName(csproj)!;
                        foreach (Match m in ProjectRef.Matches(await File.ReadAllTextAsync(csproj)))
                            refs.Add(System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, m.Groups[1].Value.Replace('/', '\\'))));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                projectsByRepo[repo] = projects;
            }
            foreach (var (csproj, refs) in projects)
            {
                var dir = System.IO.Path.GetDirectoryName(csproj)!;
                if (Under(dir, path) || Under(path, dir) && !refs.Any(rf => Under(rf, path))) continue;      // itself, or a project around it
                if (refs.FirstOrDefault(rf => Under(rf, path)) is { } hit)
                    list.Add((dir, "project", $"project reference in {System.IO.Path.GetFileName(csproj)} to {System.IO.Path.GetFileName(hit)}"));
            }
        }

        // projects in other repositories using code in it. The dependent is the referencing project, not its whole
        // repository (a repository brought in everything linking anywhere into it as "grandchildren"), and it counts only
        // when its project file really points into what was picked: a project reference, a DLL built there (HintPath),
        // or a package of a project there. The repository-level edge says where to look; the project file decides.
        var edges = new List<(string Kind, string ProjectFile)>();
        await using (var cmd = new NpgsqlCommand(@"
select distinct e.kind, e.evidence from code_edge e join code_repo tr on tr.id = e.to_repo join code_repo fr on fr.id = e.from_repo
where (lower(tr.path) = lower(@p) or starts_with(lower(tr.path), lower(@p) || '\') or starts_with(lower(@p), lower(tr.path) || '\'))
  and not (lower(fr.path) = lower(@p) or starts_with(lower(fr.path), lower(@p) || '\')) and fr.id <> tr.id", c))
        {
            cmd.Parameters.AddWithValue("p", path);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) edges.Add((r.GetString(0), r.GetString(1)));
        }
        HashSet<string>? packageNames = null;
        foreach (var (kind, projectFile) in edges)
        {
            string text;
            try { text = await File.ReadAllTextAsync(projectFile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (kind == "package" && packageNames == null) packageNames = await ProjectNamesUnderAsync(c, path);
            if (ProjectFileUses(projectFile, text, path, kind == "package" ? packageNames : null) is { } how)
                list.Add((System.IO.Path.GetDirectoryName(projectFile)!, "project", how));
        }
        return list;
    }

    private static readonly Regex HintPathRx = new(@"<HintPath>\s*([^<]+?)\s*</HintPath>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PackageRefRx = new(@"<PackageReference\s+Include\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>How the project file <paramref name="projectFile"/> uses something under <paramref name="path"/>, or null:
    /// a project reference into it, an assembly built there (HintPath), or a package named after a project there.</summary>
    public static string? ProjectFileUses(string projectFile, string text, string path, IReadOnlySet<string>? packageNames)
    {
        var dir = System.IO.Path.GetDirectoryName(projectFile)!;
        var name = System.IO.Path.GetFileName(projectFile);
        string Full(string p) => System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, p.Trim().Replace('/', '\\')));
        foreach (Match m in ProjectRef.Matches(text))
            if (Full(m.Groups[1].Value) is var t && Under(t, path)) return $"project reference in {name} to {System.IO.Path.GetFileName(t)}";
        foreach (Match m in HintPathRx.Matches(text))
            if (Full(m.Groups[1].Value) is var t && Under(t, path)) return $"assembly reference in {name} to {System.IO.Path.GetFileName(t)} (built there)";
        if (packageNames != null)
            foreach (Match m in PackageRefRx.Matches(text))
                if (packageNames.Contains(m.Groups[1].Value)) return $"package reference in {name} to {m.Groups[1].Value}";
        return null;
    }

    /// <summary>Names of the projects under a path (a package is matched by its project's name).</summary>
    private static async Task<HashSet<string>> ProjectNamesUnderAsync(NpgsqlConnection c, string path)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new NpgsqlCommand(@"select path from entry where not is_dir and lower(ext) in ('.csproj', '.vbproj', '.fsproj')
  and (lower(path) = lower(@p) or starts_with(lower(path), lower(@p) || '\')) and path !~* '\\(bin|obj)\\'", c);
        cmd.Parameters.AddWithValue("p", path);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) set.Add(System.IO.Path.GetFileNameWithoutExtension(r.GetString(0)));
        return set;
    }

    /// <summary>Why a member cannot be recycled by grepo (null: it can), and its size.</summary>
    private async Task<(string? Blocked, long Bytes)> RecyclableAsync(NpgsqlConnection c, string path, MarkingSet marks)
    {
        if (marks.MasterTouching(path) is { } m) return ($"a master is marked here ({m})", 0);
        if (Directory.Exists(System.IO.Path.Combine(path, ".git"))) return ("a git repository: check `grepo branches`, then remove it by hand", 0);
        await using var cmd = new NpgsqlCommand(@"
select bool_or(rr.role <> 'primary'), bool_or(e.repo is not null and not e.local_only and not e.is_dir), coalesce(sum(e.size) filter (where not e.is_dir), 0)
from entry e join root_role rr on rr.id = e.root_id where lower(e.path) = lower(@p) or starts_with(lower(e.path), lower(@p) || '\')", c);
        cmd.Parameters.AddWithValue("p", path);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync() || r.IsDBNull(0)) return (File.Exists(path) || Directory.Exists(path) ? null : "not on disk", 0);
        if (r.GetBoolean(0)) return ("on a backup volume", 0);
        if (!r.IsDBNull(1) && r.GetBoolean(1)) return ("tracked in git: remove it with git", r.GetInt64(2));
        return (null, r.GetInt64(2));
    }

    /// <summary>The family tree of a file, folder or project: everything that depends on it, recursively, each once.</summary>
    public async Task<FamilyTree> FamilyTreeAsync(string path)
    {
        var root = System.IO.Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\');
        if (!File.Exists(root) && !Directory.Exists(root)) throw new ArgumentException($"no such folder or file: {root}");
        var marks = await LiveMarkingsAsync();
        await using var c = await _ds.OpenConnectionAsync();
        var projects = new Dictionary<string, List<(string, List<string>)>>(StringComparer.OrdinalIgnoreCase);
        var nodes = new List<FamilyNode>();
        var index = new Dictionary<string, FamilyNode>(StringComparer.OrdinalIgnoreCase);
        var (rb, rbytes) = await RecyclableAsync(c, root, marks);
        FamilyNode Marked(FamilyNode n) => marks.For(n.Path) is var e ? n with { Status = e.Master ? (e.Status != null ? "master, " + e.Status : "master") : e.Status, Notes = e.Notes } : n;
        var first = Marked(new FamilyNode(root, Directory.Exists(root) ? (ProjectHere(root) ? "project" : "folder") : "file", null, "", 0, rb, rbytes, new()));
        nodes.Add(first); index[root] = first;
        var queue = new Queue<FamilyNode>(); queue.Enqueue(first);
        bool capped = false;
        while (queue.Count > 0)
        {
            var n = queue.Dequeue();
            foreach (var (dep, kind, via) in await DependentsAsync(c, n.Path, projects))
            {
                if (Under(dep, root)) continue;                                                   // inside what goes anyway
                if (index.TryGetValue(dep, out var seen)) { if (seen != first && !seen.AlsoUnder.Contains(n.Path, StringComparer.OrdinalIgnoreCase) && seen.Parent != n.Path) seen.AlsoUnder.Add(n.Path); continue; }
                if (nodes.Count >= FamilyCap) { capped = true; break; }
                var (blocked, bytes) = await RecyclableAsync(c, dep, marks);
                var node = Marked(new FamilyNode(dep, kind, n.Path, via, n.Depth + 1, blocked, bytes, new()));
                nodes.Add(node); index[dep] = node; queue.Enqueue(node);
            }
        }
        var only = (await LinkViewAsync(root)).OnlyLinkedFromHere;
        return new FamilyTree(root, nodes, capped, only);
    }

    private static bool ProjectHere(string dir) =>
        Grepo.Core.Code.ProjectGraph.ProjectExts.Any(x => Directory.EnumerateFiles(dir, "*" + x).Any());

    /// <summary>What removing <paramref name="selection"/> would do: what is recycled, what goes with git, what is refused,
    /// and every dependency from something staying on something going (the breaks).</summary>
    public async Task<FamilyPreview> FamilyPreviewAsync(IEnumerable<string> selection)
    {
        var sel = Normalise(selection);
        var marks = await LiveMarkingsAsync();
        await using var c = await _ds.OpenConnectionAsync();
        var projects = new Dictionary<string, List<(string, List<string>)>>(StringComparer.OrdinalIgnoreCase);
        var recycle = new List<string>(); var git = new List<string>(); var refused = new List<string>(); long bytes = 0;
        var breaks = new List<FamilyBreak>();
        foreach (var p in sel)
        {
            var (blocked, b) = await RecyclableAsync(c, p, marks);
            if (blocked == null) { recycle.Add(p); bytes += b; }
            else if (blocked.Contains("git")) git.Add(p);
            else refused.Add($"{p}: {blocked}");
            foreach (var (dep, _, via) in await DependentsAsync(c, p, projects))
                if (!sel.Any(s => Under(dep, s))) breaks.Add(new FamilyBreak(dep, p, via));
        }
        return new FamilyPreview(recycle, breaks.DistinctBy(x => (x.From.ToLowerInvariant(), x.To.ToLowerInvariant(), x.How)).ToList(), git, refused, bytes);
    }

    /// <summary>The selection without members inside other members (a folder going takes its contents with it).</summary>
    private static List<string> Normalise(IEnumerable<string> selection)
    {
        var all = selection.Select(s => System.IO.Path.GetFullPath(s.Trim().Trim('"')).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return all.Where(p => !all.Any(o => !o.Equals(p, StringComparison.OrdinalIgnoreCase) && Under(p, o))).ToList();
    }

    /// <summary>
    /// Recycles the selection as one batch on the undo list. Refused as a whole when it would break something that stays,
    /// unless <paramref name="acceptBreaks"/>. Members tracked in git are not touched (returned as the git plan).
    /// </summary>
    public async Task<FamilyResult> RecycleFamilyAsync(IEnumerable<string> selection, bool acceptBreaks, string who,
        Func<string, string?> sendFile, Func<string, long, string?> sendFolder)
    {
        var preview = await FamilyPreviewAsync(selection);
        if (preview.Breaks.Count > 0 && !acceptBreaks)
            throw new InvalidOperationException($"{preview.Breaks.Count} dependenc{(preview.Breaks.Count == 1 ? "y" : "ies")} would break: tick them too, or accept the breaks");
        await using var c = await _ds.OpenConnectionAsync();
        long batch;
        await using (var cmd = new NpgsqlCommand("insert into action_batch(who, summary) values (@w, @s) returning id", c))
        {
            cmd.Parameters.AddWithValue("w", who);
            cmd.Parameters.AddWithValue("s", $"{preview.Recycle.Count} item{(preview.Recycle.Count == 1 ? "" : "s")} with dependents"
                + (preview.Breaks.Count > 0 ? $" ({preview.Breaks.Count} breaks accepted)" : "") + ": " + string.Join(", ", preview.Recycle.Take(3).Select(System.IO.Path.GetFileName)));
            batch = (long)(await cmd.ExecuteScalarAsync())!;
        }
        var items = new List<(string, bool, string)>();
        foreach (var p in preview.Recycle.OrderByDescending(p => p.Length))
        {
            bool folder = Directory.Exists(p);
            long size = folder ? 0 : new FileInfo(p).Length;
            if (folder)
                await using (var sz = new NpgsqlCommand("select coalesce(sum(size), 0)::bigint from entry where not is_dir and starts_with(lower(path), lower(@p) || '\\')", c))
                { sz.Parameters.AddWithValue("p", p); size = (long)(await sz.ExecuteScalarAsync())!; }
            var why = folder ? sendFolder(p, size) : sendFile(p);
            items.Add((p, why == null, why ?? "sent to the Recycle Bin"));
            await using (var log = new NpgsqlCommand("insert into action_log(action, path, size, outcome, detail, batch_id) values ('recycle-family', @p, @s, @o, @d, @b)", c))
            {
                log.Parameters.AddWithValue("p", p);
                log.Parameters.AddWithValue("s", why == null ? size : 0);
                log.Parameters.AddWithValue("o", why == null ? "recycled" : "refused");
                log.Parameters.AddWithValue("d", (why ?? "sent to the Recycle Bin") + $" (by {who})");
                log.Parameters.AddWithValue("b", batch);
                await log.ExecuteNonQueryAsync();
            }
            if (why == null)
                await using (var del = new NpgsqlCommand("delete from entry where lower(path) = lower(@p) or starts_with(lower(path), lower(@p) || '\\')", c))
                { del.Parameters.AddWithValue("p", p); await del.ExecuteNonQueryAsync(); }
        }
        if (items.Any(i => i.Item2)) await DropCleanupSummaryAsync(c);
        return new FamilyResult(batch, items, preview.WithGit);
    }

    /// <summary>The undo list: recycle batches, newest first.</summary>
    public async Task<IReadOnlyList<UndoBatch>> UndoListAsync(int limit = 30)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
select b.id, b.at, b.who, b.summary, count(l.id) filter (where l.outcome = 'recycled'), coalesce(sum(l.size) filter (where l.outcome = 'recycled'), 0), b.undone_at
from action_batch b left join action_log l on l.batch_id = b.id group by b.id order by b.at desc limit @n", c);
        cmd.Parameters.AddWithValue("n", limit);
        var list = new List<UndoBatch>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new UndoBatch(r.GetInt64(0), r.GetDateTime(1), r.GetString(2), r.GetString(3), (int)r.GetInt64(4), r.GetInt64(5), r.IsDBNull(6) ? null : r.GetDateTime(6)));
        return list;
    }

    /// <summary>
    /// Undo one batch: every item it recycled is put back from the Recycle Bin. Items that cannot be (the bin was emptied,
    /// something now stands at the place) are reported; the catalog picks the restored items up at the next change check.
    /// </summary>
    public async Task<IReadOnlyList<(string Path, bool Ok, string Message)>> UndoBatchAsync(long id, string who, Func<string, DateTime, string?> restore)
    {
        await using var c = await _ds.OpenConnectionAsync();
        DateTime at; DateTime? undone;
        await using (var cmd = new NpgsqlCommand("select at, undone_at from action_batch where id = @i", c))
        {
            cmd.Parameters.AddWithValue("i", id);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) throw new ArgumentException($"no batch {id} on the undo list");
            (at, undone) = (r.GetDateTime(0), r.IsDBNull(1) ? null : r.GetDateTime(1));
        }
        if (undone != null) throw new ArgumentException($"batch {id} was already undone");
        var paths = new List<string>();
        await using (var cmd = new NpgsqlCommand("select path from action_log where batch_id = @i and outcome = 'recycled' order by length(path)", c))
        {
            cmd.Parameters.AddWithValue("i", id);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) paths.Add(r.GetString(0));
        }
        var results = new List<(string, bool, string)>();
        foreach (var p in paths)
        {
            var why = restore(p, at.ToUniversalTime());
            results.Add((p, why == null, why ?? "restored"));
            await using var log = new NpgsqlCommand("insert into action_log(action, path, outcome, detail, batch_id) values ('restore', @p, @o, @d, @b)", c);
            log.Parameters.AddWithValue("p", p);
            log.Parameters.AddWithValue("o", why == null ? "restored" : "refused");
            log.Parameters.AddWithValue("d", (why ?? "restored from the Recycle Bin") + $" (by {who})");
            log.Parameters.AddWithValue("b", id);
            await log.ExecuteNonQueryAsync();
        }
        if (results.All(x => x.Item2))
            await using (var done = new NpgsqlCommand("update action_batch set undone_at = now(), undone_by = @w where id = @i", c))
            { done.Parameters.AddWithValue("w", who); done.Parameters.AddWithValue("i", id); await done.ExecuteNonQueryAsync(); }
        return results;
    }
}
