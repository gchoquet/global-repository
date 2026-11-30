using Grepo.Core.Code;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

/// <summary>A path a file points at (spec 3f): the source file and line (0 in documents), kind, the text as written, the
/// absolute target and what is there now ("catalogued", "exists (not catalogued)", "broken", "drive not present",
/// "network (not checked)", "unresolved (relative)").</summary>
public sealed record PathLink(string Source, int Line, string Kind, string Literal, string Target, string State, string? Repo,
    string? Found = null);

/// <summary>
/// A file's or folder's links both ways. <see cref="LinkedFrom"/> and <see cref="CodeUsers"/> break if it is removed;
/// <see cref="OnlyLinkedFromHere"/> (targets of <see cref="LinksTo"/> that nothing else links to) are orphaned.
/// </summary>
public sealed record LinkView(string Path, IReadOnlyList<PathLink> LinkedFrom, IReadOnlyList<DepEdge> CodeUsers,
    IReadOnlyList<PathLink> LinksTo, IReadOnlyList<string> OnlyLinkedFromHere)
{
    public bool Any => LinkedFrom.Count + CodeUsers.Count + OnlyLinkedFromHere.Count > 0;

    /// <summary>"3 files link to it and 1 project uses its code (they would break); 2 files it links to have no other link (they would be orphaned)".</summary>
    public string Warning()
    {
        static string N(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
        var breaks = new List<string>();
        var from = LinkedFrom.Select(l => l.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (from > 0) breaks.Add(N(from, "file links to it", "files link to it"));
        var projects = CodeUsers.Select(u => u.From).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (projects > 0) breaks.Add(N(projects, "repository uses its code", "repositories use its code"));
        var parts = new List<string>();
        if (breaks.Count > 0) parts.Add(string.Join(" and ", breaks) + " (they would break)");
        if (OnlyLinkedFromHere.Count > 0) parts.Add(N(OnlyLinkedFromHere.Count, "file it links to has", "files it links to have") + " no other link (they would be orphaned)");
        return string.Join("; ", parts);
    }
}

public sealed record LinksRefresh(int Sources, int Reread, int Removed, int Links, int Broken, double Seconds);

public sealed partial class CatalogStore
{
    private const string LinksSchemaSql = @"
create table if not exists path_link(
  src text not null, line int not null, kind text not null, literal text not null, target text not null,
  relative boolean not null, state text not null, src_repo text);
create index if not exists path_link_src on path_link(src);
create index if not exists path_link_ltarget on path_link(lower(target) text_pattern_ops);
create index if not exists path_link_lsrc on path_link(lower(src) text_pattern_ops);
create table if not exists link_source(path text primary key, mtime timestamptz not null, size bigint not null);
alter table link_source add column if not exists ver int not null default 0;
alter table path_link add column if not exists found text;";

    public const string StateCatalogued = "catalogued", StateExists = "exists (not catalogued)", StateBroken = "broken",
        StateNoDrive = "drive not present", StateNetwork = "network (not checked)", StateRelative = "unresolved (relative)",
        StateForeign = "not on this machine", StateMoved = "moved (found)", StateOutside = "outside the catalog (not checked)";

    /// <summary>
    /// Refresh the path links (spec 3f "path literals"). Sources: code, config and script files inside code partitions
    /// (string literals), and on primary volumes .lnk shortcuts, Office files and Markdown/HTML. Never on a backup volume
    /// (a copy repeats its original's links) nor inside a tool cache (owner 2026-11-30). Only what the
    /// catalog may read: full layer, never cloud-only, secret, restricted, scratch or ignored-by-git. A source is re-read
    /// only when its size or time changed; every link's state is re-checked each time (a target moved or deleted makes
    /// the link broken without its source changing). Network targets are never touched (Must 8).
    /// </summary>
    public async Task<LinksRefresh> RefreshLinksAsync(Action<string>? log = null, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await using var c = await _ds.OpenConnectionAsync(ct);

        // 1. what may be read now: path → (mtime, size, partition or null)
        var sources = new Dictionary<string, (DateTime Mtime, long Size, string? Repo)>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand(@"
select e.path, e.mtime, e.size from entry e join root_role r on r.id = e.root_id
where r.role = 'primary' and not e.is_dir and e.layer = 'full' and not e.cloud_only
  and e.restricted_suggested is null and e.scratch_root is null and not e.local_only and lower(e.ext) = any(@x)", c))
        {
            cmd.Parameters.Add(new NpgsqlParameter("x", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = LinkExtractor.OfficeExts.Concat(LinkExtractor.MarkupExts).Append(".lnk").ToArray() });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (!LinkExtractor.InToolCache(r.GetString(0))) sources[r.GetString(0)] = (r.GetDateTime(1), r.GetInt64(2), null);
        }
        var parts = new List<(string Path, bool Folder)>();
        await using (var cmd = new NpgsqlCommand("select path, kind = 'folder' from code_repo order by length(path)", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) parts.Add((r.GetString(0), r.GetBoolean(1)));
        // One pass over the catalog, partitions matched here by the InPart rule (a git partition owns the entries whose
        // repo it is; a folder partition, the entries under it with no repo, the longest folder winning). One query per
        // partition took 21 s of a 25 s refresh.
        var gitParts = parts.Where(p => !p.Folder).Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folderParts = parts.Where(p => p.Folder).Select(p => p.Path).OrderByDescending(p => p.Length).ToList();
        await using (var cmd = new NpgsqlCommand(@"
select e.path, e.mtime, e.size, e.repo from entry e join root_role rr on rr.id = e.root_id
where rr.role = 'primary' and not e.is_dir and not e.local_only and not e.cloud_only and e.layer = 'full'
  and e.restricted_suggested is null and e.scratch_root is null and e.size <= @max and lower(e.ext) = any(@x)", c))
        {
            cmd.Parameters.AddWithValue("max", LinkExtractor.MaxTextBytes);
            cmd.Parameters.Add(new NpgsqlParameter("x", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = LinkExtractor.CodeExts.ToArray() });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var path = r.GetString(0);
                string? part = !r.IsDBNull(3) ? (gitParts.Contains(r.GetString(3)) ? r.GetString(3) : null)
                    : folderParts.FirstOrDefault(f => path.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase));
                if (part != null && !CodeLang.IsGenerated(path) && !LinkExtractor.InToolCache(path)) sources[path] = (r.GetDateTime(1), r.GetInt64(2), part);
            }
        }

        // 2. what was read before, and the links kept for unchanged sources
        var seen = new Dictionary<string, (DateTime, long, int)>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand("select path, mtime, size, ver from link_source", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) seen[r.GetString(0)] = (r.GetDateTime(1), r.GetInt64(2), r.GetInt32(3));
        var changed = sources.Where(kv => !seen.TryGetValue(kv.Key, out var s) || s != (kv.Value.Mtime, kv.Value.Size, LinkExtractor.Version))
            .Select(kv => kv.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int removed = seen.Keys.Count(k => !sources.ContainsKey(k));

        var links = new List<(string Src, LinkFound L, string? Repo)>();
        await using (var cmd = new NpgsqlCommand("select src, line, kind, literal, target, relative, src_repo from path_link", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var src = r.GetString(0);
                if (sources.ContainsKey(src) && !changed.Contains(src))
                    links.Add((src, new LinkFound(r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5)),
                        r.IsDBNull(6) ? null : r.GetString(6)));
            }

        // 3. re-read what changed (file reads only; a file that vanished or is locked keeps no links)
        int n = 0;
        foreach (var src in changed)
        {
            ct.ThrowIfCancellationRequested();
            if (++n % 2000 == 0) log?.Invoke($"links: {n} of {changed.Count} files read");
            var repo = sources[src].Repo;
            IEnumerable<LinkFound> found;
            var ext = Path.GetExtension(src);
            if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                found = LinkExtractor.FromShortcut(src) is { } l ? new[] { l } : Array.Empty<LinkFound>();
            else if (LinkExtractor.OfficeExts.Contains(ext)) found = LinkExtractor.FromOffice(src);
            else if (LinkExtractor.MarkupExts.Contains(ext))
            {
                if (sources[src].Size > LinkExtractor.MaxTextBytes) continue;
                string doc;
                try { doc = await File.ReadAllTextAsync(src, ct); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                found = LinkExtractor.FromMarkup(doc, src).ToList();
            }
            else
            {
                string text;
                try { text = await File.ReadAllTextAsync(src, ct); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                found = LinkExtractor.FromText(text, src).ToList();
            }
            foreach (var l in found) if (l.Target != null) links.Add((src, l, repo));
        }

        log?.Invoke($"links: {changed.Count} read, {links.Count} links, {sw.Elapsed.TotalSeconds:F1}s");
        // 4. state of every target: the catalog first, then the file system (local drives only)
        var targets = links.Select(x => x.L.Target!).Concat(links.Where(x => x.L.Relative && x.Repo != null)
                .Select(x => AltRelative(x.Repo!, x.L.Literal)).Where(t => t != null).Select(t => t!))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var inCatalog = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in targets.Chunk(5000))
        {
            await using var cmd = new NpgsqlCommand("select path from entry where lower(path) = any(@p)", c);
            cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = chunk.Select(t => t.ToLowerInvariant()).ToArray() });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) inCatalog.Add(r.GetString(0));
        }
        var drives = new Dictionary<char, string?>();
        string? DriveProblem(string p)
        {
            if (p.StartsWith(@"\\")) return StateNetwork;
            var d = char.ToUpperInvariant(p[0]);
            if (!drives.TryGetValue(d, out var s))
            {
                try
                {
                    var di = new DriveInfo(d.ToString());
                    s = di.DriveType == DriveType.Network ? StateNetwork : !di.IsReady ? StateNoDrive : null;
                }
                catch (ArgumentException) { s = StateNoDrive; }
                drives[d] = s;
            }
            return s;
        }
        var dirExists = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool DirExists(string d) => dirExists.TryGetValue(d, out var e) ? e : dirExists[d] = Directory.Exists(d);
        string State(string t)
        {
            if (inCatalog.Contains(t)) return StateCatalogued;
            if (DriveProblem(t) is { } s) return s;
            if (File.Exists(t) || DirExists(t)) return StateExists;
            // Broken where something around it still exists (a file missing from its folder: fixable); "not on this
            // machine" when nothing below the drive root or X:\Users does (a document written elsewhere:
            // C:\Users\someone-else\..., C:\My Documents\...)
            for (var d = Path.GetDirectoryName(t); d != null; d = Path.GetDirectoryName(d))
            {
                if (d.Length <= 3 || d.Length == 8 && d.EndsWith(@":\Users", StringComparison.OrdinalIgnoreCase)) return StateForeign;
                if (DirExists(d)) return StateBroken;
            }
            return StateForeign;
        }
        var primaryRoots = new List<string>();
        await using (var cmd = new NpgsqlCommand("select path from root_role where role = 'primary'", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) primaryRoots.Add(r.GetString(0).TrimEnd('\\'));
        var rows = new List<(string Src, LinkFound L, string? Repo, string State, string? Found)>();
        foreach (var (src, l, repo) in links)
        {
            var target = l.Target!;
            var state = State(target);
            if (l.Relative && state == StateBroken)
            {
                // a relative path in code is relative to the working directory at run time, not to the file: try the
                // partition root, and say "unresolved" rather than "broken" when neither exists
                var alt = repo == null ? null : AltRelative(repo, l.Literal);
                if (alt != null && State(alt) is var s2 && s2 != StateBroken) (target, state) = (alt, s2);
                else if (l.Kind == LinkExtractor.KindCode) state = StateRelative;
            }
            // A path in code or a script outside every catalogued folder (C:\inetpub\..., C:\Program Files\...) is where
            // it runs, often a server: grepo cannot say it is broken (owner 2026-11-30)
            if (state == StateBroken && l.Kind == LinkExtractor.KindCode && !primaryRoots.Any(p => Under(target, p)))
                state = StateOutside;
            rows.Add((src, l with { Target = target }, repo, state, null));
        }
        await FindMovedAsync(c, rows, DirExists, ct);

        log?.Invoke($"links: states checked, {sw.Elapsed.TotalSeconds:F1}s");
        // 5. replace in one transaction
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var cmd = new NpgsqlCommand("truncate path_link, link_source", c, tx)) await cmd.ExecuteNonQueryAsync(ct);
        await using (var w = await c.BeginBinaryImportAsync("copy path_link(src, line, kind, literal, target, relative, state, src_repo, found) from stdin (format binary)", ct))
        {
            foreach (var (src, l, repo, state, found) in rows)
            {
                await w.StartRowAsync(ct);
                await w.WriteAsync(src, NpgsqlDbType.Text, ct);
                await w.WriteAsync(l.Line, NpgsqlDbType.Integer, ct);
                await w.WriteAsync(l.Kind, NpgsqlDbType.Text, ct);
                await w.WriteAsync(l.Literal.Length > 2000 ? l.Literal[..2000] : l.Literal, NpgsqlDbType.Text, ct);
                await w.WriteAsync(l.Target!, NpgsqlDbType.Text, ct);
                await w.WriteAsync(l.Relative, NpgsqlDbType.Boolean, ct);
                await w.WriteAsync(state, NpgsqlDbType.Text, ct);
                await WriteNullable(w, repo, ct);
                await WriteNullable(w, found, ct);
            }
            await w.CompleteAsync(ct);
        }
        await using (var w = await c.BeginBinaryImportAsync("copy link_source(path, mtime, size, ver) from stdin (format binary)", ct))
        {
            foreach (var (path, (mtime, size, _)) in sources)
            {
                await w.StartRowAsync(ct);
                await w.WriteAsync(path, NpgsqlDbType.Text, ct);
                await w.WriteAsync(mtime, NpgsqlDbType.TimestampTz, ct);
                await w.WriteAsync(size, NpgsqlDbType.Bigint, ct);
                await w.WriteAsync(LinkExtractor.Version, NpgsqlDbType.Integer, ct);
            }
            await w.CompleteAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new LinksRefresh(sources.Count, changed.Count, removed, rows.Count, rows.Count(x => x.State == StateBroken),
            Math.Round(sw.Elapsed.TotalSeconds, 2));
    }

    /// <summary>
    /// Broken links whose file is still findable, by one of two exact rules (owner 2026-11-30: "the findable ones"); the
    /// state becomes "moved (found)" with the file in <c>found</c>. The link itself still fails when clicked: it needs
    /// repointing. (1) Exactly one catalogued file on a primary volume has the same distinctive name (never a secrets
    /// file). (2) The link's folder exists
    /// and exactly one file in it has the same leading number (a token of 6+ characters with a digit, e.g.
    /// "RPT-0042-R01") and the same extension: the file was retitled. Anything ambiguous stays broken.
    /// </summary>
    private static async Task FindMovedAsync(NpgsqlConnection c, List<(string Src, LinkFound L, string? Repo, string State, string? Found)> rows,
        Func<string, bool> dirExists, CancellationToken ct)
    {
        var broken = Enumerable.Range(0, rows.Count).Where(i => rows[i].State == StateBroken).ToList();
        if (broken.Count == 0) return;
        var names = broken.Select(i => Path.GetFileName(rows[i].L.Target!).ToLowerInvariant()).Where(n => n.Length > 0).Distinct().ToArray();
        var byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in names.Chunk(5000))
        {
            await using var cmd = new NpgsqlCommand(@"
select e.name, e.path from entry e join root_role r on r.id = e.root_id
where r.role = 'primary' and not e.is_dir and e.scratch_root is null and e.restricted_suggested is distinct from 'secrets'
  and lower(e.name) = any(@n)", c);
            cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = chunk });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                (byName.TryGetValue(r.GetString(0), out var l) ? l : byName[r.GetString(0)] = new()).Add(r.GetString(1));
        }
        var listed = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        string[] Files(string d)
        {
            if (listed.TryGetValue(d, out var f)) return f;
            try { f = Directory.GetFiles(d); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { f = Array.Empty<string>(); }
            return listed[d] = f;
        }
        foreach (var i in broken)
        {
            var target = rows[i].L.Target!;
            var name = Path.GetFileName(target);
            string? found = Distinctive(name) && byName.TryGetValue(name, out var same) && same.Count == 1 ? same[0] : null;
            if (found == null && Path.GetDirectoryName(target) is { } dir && dirExists(dir) && LeadingNumber(name) is { } num)
            {
                var ext = Path.GetExtension(name);
                var hits = Files(dir).Where(f => Path.GetExtension(f).Equals(ext, StringComparison.OrdinalIgnoreCase)
                    && !Grepo.Core.Scope.ScopeRules.IsSecretFile(Path.GetFileName(f))
                    && LeadingNumber(Path.GetFileName(f)) is { } n2 && n2.Equals(num, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
                if (hits.Count == 1) found = hits[0];
            }
            if (found != null) rows[i] = rows[i] with { State = StateMoved, Found = found };
        }
    }

    /// <summary>A name specific enough that one match elsewhere is the same file: 10+ characters before the extension,
    /// with a letter. The spot check matched "552.JPG", "style.css" and "rogue.md" to unrelated files.</summary>
    public static bool Distinctive(string fileName) =>
        Path.GetFileNameWithoutExtension(fileName) is var s && s.Length >= 10 && s.Any(char.IsLetter);

    /// <summary>"RPT-0042-R01 Full Scale…" → "RPT-0042-R01": the first word when it is 6+ characters with a
    /// digit (a report or document number); null otherwise.</summary>
    public static string? LeadingNumber(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var cut = stem.IndexOfAny(new[] { ' ', '_' });
        var tok = cut < 0 ? null : stem[..cut];   // a name that is only the number would have matched by name
        return tok != null && tok.Length >= 6 && tok.Any(char.IsDigit) ? tok : null;
    }

    private static string? AltRelative(string repo, string literal)
    {
        try { var f = Path.GetFullPath(Path.Combine(repo, LinkExtractor.Unescape(literal))); return f.Length > 3 ? f.TrimEnd('\\') : f; }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>Links from files under a folder (or everywhere), optionally only broken ones (spec 3f: unresolved links are
    /// kept and reported as broken).</summary>
    public async Task<IReadOnlyList<PathLink>> LinksAsync(string? under = null, bool brokenOnly = false, string? kind = null, int limit = 200)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
select src, line, kind, literal, target, state, src_repo, found from path_link
where (@u::text is null or lower(src) = lower(@u) or starts_with(lower(src), lower(@u) || '\'))
  and (not @b or state = 'broken') and (@k::text is null or kind = @k)
order by src, line limit @lim", c);
        cmd.Parameters.AddWithValue("u", NpgsqlDbType.Text, (object?)Trim(under) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("b", brokenOnly);
        cmd.Parameters.AddWithValue("k", NpgsqlDbType.Text, (object?)kind ?? DBNull.Value);
        cmd.Parameters.AddWithValue("lim", limit);
        return await ReadLinks(cmd);
    }

    /// <summary>Links into a path (an edge into a folder is any edge into an entry inside it), from files outside it.</summary>
    private const int LinksCap = 500;

    private static async Task<List<PathLink>> LinksIntoAsync(NpgsqlConnection c, string path, int limit = LinksCap)
    {
        await using var cmd = new NpgsqlCommand(@"
select src, line, kind, literal, target, state, src_repo, found from path_link
where (lower(target) = lower(@p) or starts_with(lower(target), lower(@p) || '\'))
  and not starts_with(lower(src), lower(@p) || '\')
order by src, line limit @lim", c);
        cmd.Parameters.AddWithValue("p", Trim(path)!);
        cmd.Parameters.AddWithValue("lim", limit);
        return await ReadLinks(cmd);
    }

    /// <summary>Links out of a folder to paths outside it.</summary>
    private static async Task<List<PathLink>> LinksOutOfAsync(NpgsqlConnection c, string path, int limit = LinksCap)
    {
        await using var cmd = new NpgsqlCommand(@"
select src, line, kind, literal, target, state, src_repo, found from path_link
where (lower(src) = lower(@p) or starts_with(lower(src), lower(@p) || '\'))
  and not (lower(target) = lower(@p) or starts_with(lower(target), lower(@p) || '\'))
order by src, line limit @lim", c);
        cmd.Parameters.AddWithValue("p", Trim(path)!);
        cmd.Parameters.AddWithValue("lim", limit);
        return await ReadLinks(cmd);
    }

    /// <summary>
    /// Both directions for a file or folder (owner 2026-11-30): what links to it or uses its code (they break if it goes)
    /// and what it links to, with the targets nothing else links to (they are orphaned if it goes).
    /// </summary>
    public async Task<LinkView> LinkViewAsync(string path)
    {
        var full = Trim(path)!;
        await using var c = await _ds.OpenConnectionAsync();
        var into = await LinksIntoAsync(c, full);
        var outOf = await LinksOutOfAsync(c, full);
        var users = new List<DepEdge>();
        await using (var cmd = new NpgsqlCommand(@"
select fr.path, tr.path, e.kind, e.evidence, coalesce(e.line, 0) from code_edge e
join code_repo tr on tr.id = e.to_repo join code_repo fr on fr.id = e.from_repo
where (lower(tr.path) = lower(@p) or starts_with(lower(tr.path), lower(@p) || '\'))
  and not (lower(fr.path) = lower(@p) or starts_with(lower(fr.path), lower(@p) || '\'))
order by 1, 4 limit 200", c))
        {
            cmd.Parameters.AddWithValue("p", full);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) users.Add(new DepEdge(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), null));
        }
        var live = outOf.Where(l => l.State is StateCatalogued or StateExists).Select(l => l.Target).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var onlyHere = new List<string>();
        if (live.Length > 0)
        {
            await using var cmd = new NpgsqlCommand(@"
select t from unnest(@t) t where not exists (select 1 from path_link l where lower(l.target) = lower(t)
  and not (lower(l.src) = lower(@p) or starts_with(lower(l.src), lower(@p) || '\'))) order by 1", c);
            cmd.Parameters.AddWithValue("t", live);
            cmd.Parameters.AddWithValue("p", full);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) onlyHere.Add(r.GetString(0));
        }
        return new LinkView(full, into, users, outOf, onlyHere);
    }

    private static string? Trim(string? p) => p == null ? null : Path.GetFullPath(p) is var f && f.Length > 3 ? f.TrimEnd('\\') : Path.GetFullPath(p);

    private static async Task<List<PathLink>> ReadLinks(NpgsqlCommand cmd)
    {
        var list = new List<PathLink>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new PathLink(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7)));
        return list;
    }
}
