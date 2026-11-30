using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Grepo.Core.Content;
using Grepo.Core.Scope;
using Npgsql;

namespace Grepo.Core.Store;

public sealed record HashResult(int QuickHashed, int FullHashed, int Errors, int SkippedChanged, long BytesRead, double Seconds);

public sealed record Location(string Path, DateTime Mtime, bool InRepo, bool LocalOnly, string? Restricted,
    string? Note = null);

public sealed record DupeGroup(string Name, long Size, int Copies, long Reclaim, string Keep, List<Location> Locations,
    string Fp = "", bool Ignored = false);

/// <summary>
/// Clean-up filters (owner 2026-11-28). HideBuild drops build output copies (see <see cref="CatalogStore.BuildCopy"/>);
/// ShowIgnored brings back sets and copies hidden by ignore rules, marked as ignored.
/// </summary>
public sealed record DupeFilter(string? Under = null, string? Kind = null, long MinBytes = 1, string? Name = null,
    bool HideBuild = true, bool ShowIgnored = false);

public sealed record IgnoreRule(int Id, string Rule, string Value, string? Note, DateTime Created);

public sealed record RecycleResult(string Path, bool Ok, string Message, string? Kept = null, long Bytes = 0);

public sealed record DupesReport(int Groups, int Files, long ReclaimBytes, List<DupeGroup> Items);

public sealed record FolderOverlap(string A, string B, int SharedFilesA, int SharedFilesB, long SharedBytes,
    int FilesA, long BytesA, int FilesB, long BytesB, double CoveredA, double CoveredB);

public sealed record FamilyRow(string Name, string Kind, int Copies, int Contents, DateTime Newest);

public sealed record FamilyMember(int Member, bool Verified, long Size, DateTime Newest, bool IsNewest, List<Location> Locations);

public sealed record FamilyReport(string Name, int Contents, List<FamilyMember> Members, List<Location> OtherLocations);

public sealed record BackupGroup(string Path, bool IsFile, int Files, long Bytes, int Unverified, int AtOriginal);

public sealed record BackupReport(string? Under, Dictionary<string, long[]> Totals, List<BackupGroup> Groups);

public sealed record StaleScratch(string Folder, int Files, long Bytes, DateTime LastChange);

/// <summary>
/// Phase 2, "Clean house" (read-only): content fingerprints, exact duplicates, folder overlaps, families, only on
/// backup, stale scratch. Nothing here moves, renames or deletes a file (spec 3b, 3f).
/// </summary>
public sealed partial class CatalogStore
{
    // A file whose content may be read for a fingerprint: never cloud-only placeholders (reading downloads them) and never
    // secrets (spec 3g: never opened).
    private const string Hashable = "not e.is_dir and e.size > 0 and not e.cloud_only and e.restricted_suggested is distinct from 'secrets'";

    /// <summary>
    /// A build output copy: gitignored (local-only) and a compiled binary or symbol file, or anything inside a gitignored
    /// publish / runtimes folder. Rebuilt on demand, so its duplicates are noise (owner 2026-11-28: libSkiaSharp.pdb).
    /// </summary>
    public const string BuildCopy = @"(e.local_only and (e.kind = 'binary' or lower(e.ext) in ('.pdb','.dylib','.so','.a','.lib','.o','.obj','.winmd')
  or e.path ~* '\\(publish|runtimes)\\'))";

    // A copy hidden by a folder or name ignore rule.
    private const string IgnoredCopy = @"exists (select 1 from dupe_ignore i where
  i.rule = 'folder' and starts_with(lower(e.path), lower(i.value) || '\') or
  i.rule = 'name' and lower(e.name) like i.value)";

    /// <summary>
    /// Primary, non-provisional files with a verified content fingerprint: the duplicates population (spec 3d, 3f), less
    /// build output and ignored copies unless the filter asks for them. g.ignored: the set is marked OK, or fewer than two
    /// copies are left once ignored copies are set aside.
    /// </summary>
    private static string DupBase(DupeFilter f) => $@"d as (
  select e.*, {IgnoredCopy} as ign from entry e join root_role rr on rr.id = e.root_id and rr.role = 'primary'
  where not e.is_dir and e.size > 0 and e.scratch_root is null and e.fp is not null and e.fp not like '!%'
  {(f.HideBuild ? "and not " + BuildCopy : "")}),
g0 as (select fp, size, count(*)::int as n, count(*) filter (where not ign)::int as live from d group by fp, size having count(*) > 1),
g as (select g0.*, (g0.live < 2 or exists (select 1 from dupe_ignore i where i.rule = 'content' and i.value = g0.fp)) as ignored from g0
  {(f.ShowIgnored ? "" : "where g0.live >= 2")})";

    // Primary location order (spec 3b): (1) master [phase 6], (2) inside a git repository over a loose copy,
    // (3) most used [phase 4], (4) most recently changed; then shortest path for a stable answer.
    private const string PrimaryOrder = "(d.repo is not null and not d.local_only) desc, d.mtime desc, length(d.path), d.path";

    // ---------- fingerprints ----------

    public async Task<HashResult> FingerprintAsync(Action<string>? log = null, int parallel = 4, bool recheckOriginals = false,
        Func<CancellationToken, Task>? gate = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        int quick = 0, full = 0, errors = 0, skipped = 0;
        long bytes = 0;
        using var low = new LowPriority();
        await using var c = await _ds.OpenConnectionAsync();

        // Stage 1: quick fingerprint for every hashable file whose size collides with another file, one of them primary.
        var todo = await IdsAsync(c, $@"
with s as (select e.size from entry e join root_role rr on rr.id = e.root_id where {Hashable}
           group by e.size having count(*) > 1 and bool_or(rr.role = 'primary'))
select e.id, e.path, e.size from entry e join s on s.size = e.size where {Hashable} and e.qfp is null");
        log?.Invoke($"quick fingerprints to compute: {todo.Count:N0} (found in {sw.Elapsed.TotalSeconds:0.0} s)");
        foreach (var chunk in todo.Chunk(4000))
        {
            if (gate != null) await gate(ct);                // each chunk is saved before the next: a stop resumes here
            var res = new ConcurrentBag<(long Id, string Q, string? F)>();
            Parallel.ForEach(chunk, new ParallelOptions { MaxDegreeOfParallelism = parallel }, t =>
            {
                try
                {
                    var q = Fingerprint.Quick(t.Path, t.Size);
                    if (q == null) { Interlocked.Increment(ref skipped); return; }
                    Interlocked.Add(ref bytes, Math.Min(t.Size, 2 * Fingerprint.Edge));
                    res.Add((t.Id, q, t.Size <= Fingerprint.WholeAtOrBelow ? q : null));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Interlocked.Increment(ref errors);
                    res.Add((t.Id, "!" + e.GetType().Name, null));
                }
            });
            quick += res.Count(r => !r.Q.StartsWith('!'));
            await WriteHashesAsync(c, res);
            log?.Invoke($"  quick {quick:N0}/{todo.Count:N0}");
        }

        // Stage 2: full SHA-256 where quick fingerprints of the same size collide (and one copy is primary).
        var todo2 = await IdsAsync(c, $@"
with g as (select e.size, e.qfp from entry e join root_role rr on rr.id = e.root_id
           where {Hashable} and e.qfp is not null and e.qfp not like '!%' and e.size > {Fingerprint.WholeAtOrBelow}
           group by e.size, e.qfp having count(*) > 1 and bool_or(rr.role = 'primary'))
select e.id, e.path, e.size from entry e join g on g.size = e.size and g.qfp = e.qfp where {Hashable} and e.fp is null");
        log?.Invoke($"full fingerprints to compute: {todo2.Count:N0} ({todo2.Sum(t => t.Size) / 1e9:0.00} GB)");
        foreach (var chunk in todo2.Chunk(500))
        {
            if (gate != null) await gate(ct);
            var res = new ConcurrentBag<(long Id, string Q, string? F)>();
            Parallel.ForEach(chunk, new ParallelOptions { MaxDegreeOfParallelism = parallel }, t =>
            {
                try
                {
                    var f = Fingerprint.Full(t.Path);
                    Interlocked.Add(ref bytes, t.Size);
                    res.Add((t.Id, null!, f));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Interlocked.Increment(ref errors);
                    res.Add((t.Id, null!, "!" + e.GetType().Name));
                }
            });
            full += res.Count(r => !r.F!.StartsWith('!'));
            await WriteHashesAsync(c, res);
            log?.Invoke($"  full {full:N0}/{todo2.Count:N0}");
        }

        await AnalyzeBackupAsync(c, log, recheckOriginals);
        await RefreshCleanupSummaryAsync();
        return new HashResult(quick, full, errors, skipped, bytes, Math.Round(sw.Elapsed.TotalSeconds, 2));
    }

    private static async Task<List<(long Id, string Path, long Size)>> IdsAsync(NpgsqlConnection c, string sql)
    {
        var l = new List<(long, string, long)>();
        await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 600 };
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync()) l.Add((rd.GetInt64(0), rd.GetString(1), rd.GetInt64(2)));
        return l;
    }

    /// <summary>Q null = keep the stored quick fingerprint (stage 2 writes only the full one).</summary>
    private static async Task WriteHashesAsync(NpgsqlConnection c, IEnumerable<(long Id, string Q, string? F)> rows)
    {
        var list = rows.ToList();
        if (list.Count == 0) return;
        await using var cmd = new NpgsqlCommand(@"
update entry e set qfp = coalesce(u.q, e.qfp), fp = coalesce(u.f, e.fp), backup_state = null
from unnest(@ids, @q, @f) as u(id, q, f) where e.id = u.id", c);
        cmd.Parameters.AddWithValue("ids", list.Select(r => r.Id).ToArray());
        cmd.Parameters.AddWithValue("q", list.Select(r => r.Q).ToArray());
        cmd.Parameters.AddWithValue("f", list.Select(r => r.F).ToArray());
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Backup state per backup file (spec 3f): present (same content on a primary volume), unverified (could not be
    /// proved different, e.g. the primary copy is cloud-only), only (exists on no primary volume), at-original (only by
    /// fingerprint, but the mirrored original path still holds a file of the same size: outside the registered roots).
    /// </summary>
    /// <param name="recheckOriginals">
    /// Re-stat every mirrored original path. Otherwise a file already found at its original path keeps that state and
    /// only newly unmatched files are checked (the full re-check runs when the backup volume itself is re-walked).
    /// </param>
    private static async Task AnalyzeBackupAsync(NpgsqlConnection c, Action<string>? log, bool recheckOriginals)
    {
        // Set-based (hash joins over temp tables): a correlated EXISTS per backup row ran past 20 minutes on F:.
        // Order of the updates is the precedence: only < unverified < present.
        var wh = Fingerprint.WholeAtOrBelow;
        var sw = Stopwatch.StartNew();
        await using (var cmd = new NpgsqlCommand($@"
drop table if exists bk; drop table if exists ps; drop table if exists pq;
create temp table bk as
  select e.id, e.path, e.size, e.qfp, e.fp, e.backup_state as old, 'only'::text as st, rr.mirror_of
  from entry e join root_role rr on rr.id = e.root_id
  where rr.role = 'backup' and not e.is_dir and e.size > 0;
create temp table ps as
  select e.size, bool_or(e.qfp is null or e.qfp like '!%') as unhashed from entry e join root_role rr on rr.id = e.root_id
  where rr.role = 'primary' and not e.is_dir and e.size > 0 group by e.size;
create temp table pq as
  select distinct e.size, e.qfp, e.fp from entry e join root_role rr on rr.id = e.root_id
  where rr.role = 'primary' and not e.is_dir and e.size > 0 and e.qfp is not null and e.qfp not like '!%';
analyze bk; analyze ps; analyze pq;
update bk set st = 'unverified' from ps where ps.size = bk.size and (ps.unhashed or bk.qfp is null or bk.qfp like '!%');
update bk set st = 'unverified' from pq where pq.size = bk.size and pq.qfp = bk.qfp;
update bk set st = 'present' from pq where pq.size = bk.size and pq.qfp = bk.qfp and (bk.size <= {wh} or pq.fp = bk.fp);
{(recheckOriginals ? "" : "update bk set st = 'at-original' where old = 'at-original' and st in ('only','unverified');")}", c) { CommandTimeout = 1800 })
            await cmd.ExecuteNonQueryAsync();
        var tContent = sw.Elapsed.TotalSeconds;

        // Mirrored original path check (metadata only; nothing is opened).
        var rows = new List<(long Id, string Path, long Size, string Mirror)>();
        await using (var cmd = new NpgsqlCommand(
            "select id, path, size, mirror_of from bk where mirror_of is not null and st in ('only','unverified')", c))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync()) rows.Add((rd.GetInt64(0), rd.GetString(1), rd.GetInt64(2), rd.GetString(3)));
        var hits = new ConcurrentBag<long>();
        Parallel.ForEach(rows, new ParallelOptions { MaxDegreeOfParallelism = 8 }, r =>
        {
            var orig = r.Mirror + r.Path[1..];
            try { var fi = new FileInfo(orig); if (fi.Exists && fi.Length == r.Size) hits.Add(r.Id); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        });
        await using (var cmd = new NpgsqlCommand(@"
update bk set st = 'at-original' where id = any(@ids);
update entry e set backup_state = bk.st from bk where e.id = bk.id and e.backup_state is distinct from bk.st;
drop table bk; drop table ps; drop table pq;", c))
        {
            cmd.Parameters.AddWithValue("ids", hits.ToArray());
            await cmd.ExecuteNonQueryAsync();
        }
        log?.Invoke($"backup analysis {sw.Elapsed.TotalSeconds:0.0} s (content {tContent:0.0} s): {rows.Count:N0} original paths checked, {hits.Count:N0} still there");
    }

    // ---------- duplicates ----------

    public Task<DupesReport> DupesAsync(int limit = 50, int offset = 0, string? under = null, string? kind = null, long minBytes = 1) =>
        DupesAsync(new DupeFilter(under, kind, minBytes), limit, offset);

    public async Task<DupesReport> DupesAsync(DupeFilter f, int limit = 50, int offset = 0)
    {
        await using var c = await _ds.OpenConnectionAsync();
        var filter = new List<string> { "g.size >= @min" };
        if (!f.ShowIgnored) filter.Add("not g.ignored");
        if (f.Under != null) filter.Add("exists (select 1 from d where d.fp = g.fp and starts_with(lower(d.path), lower(@under)))");
        if (f.Kind != null) filter.Add("exists (select 1 from d where d.fp = g.fp and d.kind = @kind)");
        if (f.Name != null) filter.Add("exists (select 1 from d where d.fp = g.fp and strpos(lower(d.name), lower(@name)) > 0)");
        var where = string.Join(" and ", filter);
        var dupBase = DupBase(f);
        void P(NpgsqlCommand cmd)
        {
            cmd.Parameters.AddWithValue("min", f.MinBytes);
            if (f.Under != null) cmd.Parameters.AddWithValue("under", f.Under.TrimEnd('\\') + "\\");
            if (f.Kind != null) cmd.Parameters.AddWithValue("kind", f.Kind);
            if (f.Name != null) cmd.Parameters.AddWithValue("name", f.Name);
        }

        int groups, files; long reclaim;
        await using (var cmd = new NpgsqlCommand($"with {dupBase} select count(*)::int, coalesce(sum(n),0)::int, coalesce(sum((n-1)::bigint*size),0)::bigint from g where {where}", c) { CommandTimeout = 300 })
        {
            P(cmd);
            await using var rd = await cmd.ExecuteReaderAsync();
            await rd.ReadAsync();
            (groups, files, reclaim) = (rd.GetInt32(0), rd.GetInt32(1), rd.GetInt64(2));
        }

        var items = new List<DupeGroup>();
        await using (var cmd = new NpgsqlCommand($@"
with {dupBase}, page as (select fp, size, n, ignored from g where {where} order by (n-1)::bigint*size desc, fp limit @lim offset @off)
select page.fp, page.size, page.n, d.path, d.name, d.mtime, (d.repo is not null and not d.local_only), d.local_only, d.restricted_suggested,
       page.ignored, d.ign, {BuildCopy.Replace("e.", "d.")}
from page join d on d.fp = page.fp and d.size = page.size
order by (page.n-1)::bigint*page.size desc, page.fp, {PrimaryOrder}", c) { CommandTimeout = 300 })
        {
            P(cmd);
            cmd.Parameters.AddWithValue("lim", limit);
            cmd.Parameters.AddWithValue("off", offset);
            await using var rd = await cmd.ExecuteReaderAsync();
            string? cur = null;
            DupeGroup? g = null;
            while (await rd.ReadAsync())
            {
                var fp = rd.GetString(0);
                var note = rd.GetBoolean(10) ? "ignored (rule)" : rd.GetBoolean(11) ? "build output" : null;
                var loc = new Location(rd.GetString(3), rd.GetDateTime(5), rd.GetBoolean(6), rd.GetBoolean(7), rd.IsDBNull(8) ? null : rd.GetString(8), note);
                if (fp != cur)
                {
                    cur = fp;
                    long size = rd.GetInt64(1); int n = rd.GetInt32(2);
                    g = new DupeGroup(rd.GetString(4), size, n, (n - 1) * size, loc.Path, new List<Location>(), fp, rd.GetBoolean(9));
                    items.Add(g);
                }
                g!.Locations.Add(loc);
            }
        }
        var marks = await LiveMarkingsAsync();
        if (marks.Any)
            foreach (var grp in items)
                if (grp.Locations.FirstOrDefault(l => marks.For(l.Path).Master) is { } master)
                {
                    grp.Locations.Remove(master);
                    grp.Locations.Insert(0, master with { Note = "master (marked " + marks.For(master.Path).MasterFrom + ")" });
                }
        return new DupesReport(groups, files, reclaim, marks.Any
            ? items.Select(g => g.Locations.Count > 0 && marks.For(g.Locations[0].Path).Master ? g with { Keep = g.Locations[0].Path } : g).ToList()
            : items);
    }

    // ---------- folder overlaps (whole-tree copies) ----------

    /// <summary>
    /// Pairs of folders holding the same files, rolled up to the folder where the two copies' paths diverge
    /// (D:\A\x\y.cs and D:\A - Copy\x\y.cs -> D:\A vs D:\A - Copy), with how much of each folder is covered.
    /// </summary>
    public async Task<List<FolderOverlap>> FolderOverlapsAsync(int limit = 50, int maxCopies = 50)
    {
        await using var c = await _ds.OpenConnectionAsync();
        var groups = new List<(long Size, List<string> Paths)>();
        await using (var cmd = new NpgsqlCommand($"with {DupBase(new DupeFilter())} select d.fp, d.size, d.path from d join g on g.fp = d.fp and g.size = d.size where not g.ignored and not d.ign and g.n <= @max order by d.fp", c) { CommandTimeout = 300 })
        {
            cmd.Parameters.AddWithValue("max", maxCopies);
            await using var rd = await cmd.ExecuteReaderAsync();
            string? cur = null;
            while (await rd.ReadAsync())
            {
                var fp = rd.GetString(0);
                if (fp != cur) { cur = fp; groups.Add((rd.GetInt64(1), new List<string>())); }
                groups[^1].Paths.Add(rd.GetString(2));
            }
        }

        // Pass 1: bytes per folder pair.
        var bytes = new Dictionary<(string, string), long>();
        foreach (var (size, paths) in groups)
            for (int i = 0; i < paths.Count; i++)
                for (int j = i + 1; j < paths.Count; j++)
                {
                    var key = DivergePair(paths[i], paths[j]);
                    if (key == null) continue;
                    bytes[key.Value] = bytes.GetValueOrDefault(key.Value) + size;
                }
        var top = bytes.OrderByDescending(kv => kv.Value).Take(limit).Select(kv => kv.Key).ToHashSet();

        // Pass 2: distinct files on each side, for the top pairs only.
        var sideA = top.ToDictionary(k => k, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var sideB = top.ToDictionary(k => k, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        foreach (var (_, paths) in groups)
            for (int i = 0; i < paths.Count; i++)
                for (int j = i + 1; j < paths.Count; j++)
                {
                    var d = Diverge(paths[i], paths[j]);
                    if (d == null) continue;
                    var (pi, pj) = d.Value;
                    bool iIsA = string.CompareOrdinal(pi, pj) <= 0;
                    var key = iIsA ? (pi, pj) : (pj, pi);
                    if (!top.Contains(key)) continue;
                    sideA[key].Add(iIsA ? paths[i] : paths[j]);
                    sideB[key].Add(iIsA ? paths[j] : paths[i]);
                }

        // Totals per folder (primary, non-provisional files), from one pass over the catalog.
        var wanted = top.SelectMany(k => new[] { k.Item1, k.Item2 }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var totals = wanted.ToDictionary(w => w, _ => (Files: 0, Bytes: 0L), StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand(@"select e.path, e.size from entry e join root_role rr on rr.id = e.root_id and rr.role = 'primary'
where not e.is_dir and e.scratch_root is null", c) { CommandTimeout = 300 })
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
            {
                var p = rd.GetString(0);
                long sz = rd.GetInt64(1);
                for (int k = p.LastIndexOf('\\'); k > 0; k = p.LastIndexOf('\\', k - 1))
                {
                    var anc = p[..k];
                    if (totals.TryGetValue(anc, out var t)) totals[anc] = (t.Files + 1, t.Bytes + sz);
                }
            }

        return top.Select(k =>
        {
            var ta = totals[k.Item1]; var tb = totals[k.Item2];
            int a = sideA[k].Count, b = sideB[k].Count;
            return new FolderOverlap(k.Item1, k.Item2, a, b, bytes[k], ta.Files, ta.Bytes, tb.Files, tb.Bytes,
                ta.Files == 0 ? 0 : Math.Round(100.0 * a / ta.Files, 1), tb.Files == 0 ? 0 : Math.Round(100.0 * b / tb.Files, 1));
        }).OrderByDescending(o => o.SharedBytes).ToList();
    }

    /// <summary>The two folders where two copies' paths diverge: strip the common trailing segments (at least the file name).</summary>
    public static (string, string)? DivergePair(string p1, string p2)
    {
        var d = Diverge(p1, p2);
        if (d == null) return null;
        var (a, b) = d.Value;
        return string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
    }

    /// <summary>The folder of each copy (in argument order) where the two paths diverge.</summary>
    public static (string, string)? Diverge(string p1, string p2)
    {
        var s1 = p1.Split('\\'); var s2 = p2.Split('\\');
        int k = 0;
        while (k < s1.Length - 1 && k < s2.Length - 1 && s1[^(k + 1)].Equals(s2[^(k + 1)], StringComparison.OrdinalIgnoreCase)) k++;
        if (k == 0) k = 1;
        var a = string.Join('\\', s1[..^k]); var b = string.Join('\\', s2[..^k]);
        if (a.Equals(b, StringComparison.OrdinalIgnoreCase)) return null;
        return (a, b);
    }

    // ---------- families (same name, different content; never merged) ----------

    private const string ContentKey = "coalesce('f' || e.fp, 'q' || e.size || e.qfp, 's' || e.size)";

    public async Task<List<FamilyRow>> FamiliesAsync(string? kind = null, string? name = null, int limit = 50, int minContents = 2)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($@"
select min(e.name), min(e.kind), count(*)::int, count(distinct {ContentKey})::int, max(e.mtime)
from entry e join root_role rr on rr.id = e.root_id and rr.role = 'primary'
where not e.is_dir and e.size > 0 and e.scratch_root is null
  {(kind != null ? "and e.kind = @kind" : "")} {(name != null ? "and e.words like '%' || @name || '%'" : "")}
group by lower(e.name) having count(distinct {ContentKey}) >= @minc
order by 4 desc, 3 desc, 1 limit @lim", c) { CommandTimeout = 300 };
        if (kind != null) cmd.Parameters.AddWithValue("kind", kind);
        if (name != null) cmd.Parameters.AddWithValue("name", Words.Split(name));
        cmd.Parameters.AddWithValue("minc", minContents);
        cmd.Parameters.AddWithValue("lim", limit);
        var l = new List<FamilyRow>();
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
            l.Add(new FamilyRow(rd.GetString(0), rd.GetString(1), rd.GetInt32(2), rd.GetInt32(3), rd.GetDateTime(4)));
        return l;
    }

    public async Task<FamilyReport> FamilyAsync(string name)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($@"
select {ContentKey}, e.path, e.size, e.mtime, (e.repo is not null and not e.local_only), e.local_only, e.restricted_suggested,
       (e.scratch_root is not null), rr.role, e.cloud_only
from entry e join root_role rr on rr.id = e.root_id
where lower(e.name) = lower(@n) and not e.is_dir
order by e.mtime desc", c);
        cmd.Parameters.AddWithValue("n", System.IO.Path.GetFileName(name.TrimEnd('\\')));
        var members = new Dictionary<string, (long Size, DateTime Newest, List<Location> Locs)>();
        var other = new List<Location>();
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
            {
                string key = rd.GetString(0), role = rd.GetString(8); bool scratch = rd.GetBoolean(7);
                var note = role == "backup" ? "backup copy" : scratch ? "scratch (provisional)" : rd.GetBoolean(9) ? "cloud-only" : null;
                var loc = new Location(rd.GetString(1), rd.GetDateTime(3), rd.GetBoolean(4), rd.GetBoolean(5), rd.IsDBNull(6) ? null : rd.GetString(6), note);
                if (role == "backup" || scratch) { other.Add(loc); continue; }
                if (!members.TryGetValue(key, out var m)) members[key] = m = (rd.GetInt64(2), loc.Mtime, new List<Location>());
                m.Locs.Add(loc);
            }
        var ordered = members.OrderByDescending(kv => kv.Value.Newest).ToList();
        var list = ordered.Select((kv, i) => new FamilyMember(i + 1, !kv.Key.StartsWith('s'), kv.Value.Size, kv.Value.Newest, i == 0,
            kv.Value.Locs.OrderByDescending(l => l.InRepo).ThenByDescending(l => l.Mtime).ToList())).ToList();
        return new FamilyReport(System.IO.Path.GetFileName(name.TrimEnd('\\')), list.Count, list, other);
    }

    // ---------- only on backup ----------

    public async Task<BackupReport> OnlyOnBackupAsync(string? under = null, bool includeAtOriginal = false, int limit = 200)
    {
        await using var c = await _ds.OpenConnectionAsync();
        var totals = new Dictionary<string, long[]>();
        await using (var cmd = new NpgsqlCommand(@"select e.backup_state, count(*), sum(e.size) from entry e join root_role rr on rr.id = e.root_id
where rr.role = 'backup' and e.backup_state is not null group by 1", c) { CommandTimeout = 300 })
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync()) totals[rd.GetString(0)] = new[] { rd.GetInt64(1), rd.GetInt64(2) };

        var states = includeAtOriginal ? new[] { "only", "unverified", "at-original" } : new[] { "only", "unverified" };
        var prefix = under?.TrimEnd('\\');
        await using var q = new NpgsqlCommand($@"select e.path, e.size, e.backup_state, rr.path from entry e join root_role rr on rr.id = e.root_id
where rr.role = 'backup' and e.backup_state = any(@st) {(prefix != null ? "and starts_with(lower(e.path), lower(@u))" : "")}", c) { CommandTimeout = 300 };
        q.Parameters.AddWithValue("st", states);
        if (prefix != null) q.Parameters.AddWithValue("u", prefix + "\\");
        var agg = new Dictionary<string, (bool IsFile, int Files, long Bytes, int Unv, int Orig)>(StringComparer.OrdinalIgnoreCase);
        await using (var rd = await q.ExecuteReaderAsync())
            while (await rd.ReadAsync())
            {
                var path = rd.GetString(0);
                var basePath = (prefix ?? rd.GetString(3)).TrimEnd('\\');
                var rest = path.Length > basePath.Length + 1 ? path[(basePath.Length + 1)..] : path;
                int cut = rest.IndexOf('\\');
                var key = cut < 0 ? path : basePath + "\\" + rest[..cut];
                var st = rd.GetString(2);
                if (!agg.TryGetValue(key, out var a)) a = (cut < 0, 0, 0L, 0, 0);
                agg[key] = (a.IsFile, a.Files + 1, a.Bytes + rd.GetInt64(1), a.Unv + (st == "unverified" ? 1 : 0), a.Orig + (st == "at-original" ? 1 : 0));
            }
        var groups = agg.Select(kv => new BackupGroup(kv.Key, kv.Value.IsFile, kv.Value.Files, kv.Value.Bytes, kv.Value.Unv, kv.Value.Orig))
            .OrderByDescending(g => g.Bytes).Take(limit).ToList();
        return new BackupReport(prefix, totals, groups);
    }

    // ---------- stale scratch ----------

    public async Task<List<StaleScratch>> StaleScratchAsync(int days = ScratchActiveDays)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
select e.scratch_root, count(*)::int, coalesce(sum(e.size),0)::bigint, max(e.mtime)
from entry e join root_role rr on rr.id = e.root_id and rr.role = 'primary'
where e.scratch_root is not null and not e.is_dir
group by e.scratch_root having max(e.mtime) < now() - make_interval(days => @d)
order by 3 desc", c);
        cmd.Parameters.AddWithValue("d", days);
        var l = new List<StaleScratch>();
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync()) l.Add(new StaleScratch(rd.GetString(0), rd.GetInt32(1), rd.GetInt64(2), rd.GetDateTime(3)));
        return l;
    }

    // ---------- summary for the clean-up view ----------

    /// <summary>
    /// The clean-up tab's totals. Computing them takes about 7 s on the full catalog (duplicate sets twice, families,
    /// only-on-backup), so they are stored: computed at the end of each fingerprint pass (index, the watcher's change
    /// check), dropped when anything they count changes (a scan, an ignore rule, a recycle), and computed again on the
    /// next request after a drop. Never served stale: either the stored copy is current or it is recomputed.
    /// </summary>
    public async Task<JsonElement> CleanupSummaryAsync()
    {
        await using (var c = await _ds.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("select body::text from cleanup_summary where id = 1 and body is not null", c))
            if (await cmd.ExecuteScalarAsync() is string body) return JsonDocument.Parse(body).RootElement.Clone();
        return await RefreshCleanupSummaryAsync();
    }

    public async Task<JsonElement> RefreshCleanupSummaryAsync()
    {
        DateTime started;
        await using (var c0 = await _ds.OpenConnectionAsync())
        await using (var now = new NpgsqlCommand("select clock_timestamp()", c0))
            started = (DateTime)(await now.ExecuteScalarAsync())!;
        var body = JsonSerializer.Serialize(await ComputeCleanupSummaryAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        // Stored only if nothing it counts changed while it was computed (a drop after 'started'): else the next
        // request computes again rather than serving totals from before the change.
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"insert into cleanup_summary(id, body, computed_at) values (1, @b::jsonb, @t)
on conflict (id) do update set body = excluded.body, computed_at = excluded.computed_at, dropped_at = null
where cleanup_summary.dropped_at is null or cleanup_summary.dropped_at < @t", c);
        cmd.Parameters.AddWithValue("b", body);
        cmd.Parameters.AddWithValue("t", started);
        await cmd.ExecuteNonQueryAsync();
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task DropCleanupSummaryAsync(NpgsqlConnection c)
    {
        await using var cmd = new NpgsqlCommand(@"insert into cleanup_summary(id, body, computed_at, dropped_at) values (1, null, clock_timestamp(), clock_timestamp())
on conflict (id) do update set body = null, dropped_at = clock_timestamp()", c);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<object> ComputeCleanupSummaryAsync()
    {
        var computedAt = DateTime.UtcNow;
        var dupes = await DupesAsync(new DupeFilter(), limit: 0);
        var allDupes = await DupesAsync(new DupeFilter(HideBuild: false, ShowIgnored: true), limit: 0);
        var backup = await OnlyOnBackupAsync(limit: 0);
        var stale = await StaleScratchAsync();
        await using var c = await _ds.OpenConnectionAsync();
        long hashed = 0, errors = 0, families = 0;
        await using (var cmd = new NpgsqlCommand($@"
select count(*) filter (where qfp is not null and qfp not like '!%'), count(*) filter (where qfp like '!%' or fp like '!%') from entry", c))
        await using (var rd = await cmd.ExecuteReaderAsync()) { await rd.ReadAsync(); hashed = rd.GetInt64(0); errors = rd.GetInt64(1); }
        await using (var cmd = new NpgsqlCommand($@"select count(*) from (select 1 from entry e join root_role rr on rr.id = e.root_id and rr.role = 'primary'
where not e.is_dir and e.size > 0 and e.scratch_root is null group by lower(e.name) having count(distinct {ContentKey}) > 1) x", c) { CommandTimeout = 300 })
            families = (long)(await cmd.ExecuteScalarAsync())!;
        return new
        {
            duplicates = new { dupes.Groups, dupes.Files, dupes.ReclaimBytes, hiddenGroups = allDupes.Groups - dupes.Groups },
            onlyOnBackup = backup.Totals,
            families,
            staleScratch = new { folders = stale.Count, files = stale.Sum(s => s.Files), bytes = stale.Sum(s => s.Bytes) },
            fingerprints = new { hashed, errors },
            computedAt,
        };
    }
}

/// <summary>What the web page may do with a catalogued path (spec 3b UI): launch documents, reveal everything else.</summary>
public static class OpenPolicy
{
    private static readonly HashSet<string> LaunchKinds = new(StringComparer.Ordinal) { "folder", "document", "spreadsheet", "image", "media" };

    /// <summary>
    /// True when a click may open the item with its default app (Explorer for a folder, Word/Excel for documents).
    /// Code, scripts, binaries and secrets are only ever shown in Explorer: a default handler can run them.
    /// </summary>
    public static bool CanLaunch(string kind, string? restricted) => restricted != "secrets" && LaunchKinds.Contains(kind);
}

public sealed partial class CatalogStore
{
    public async Task<(string Kind, string? Restricted)?> GetEntryAsync(string path)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("select kind, restricted_suggested from entry where path = @p", c);
        cmd.Parameters.AddWithValue("p", path);
        await using var rd = await cmd.ExecuteReaderAsync();
        if (!await rd.ReadAsync()) return null;
        return (rd.GetString(0), rd.IsDBNull(1) ? null : rd.GetString(1));
    }
}

/// <summary>Clean-up actions (owner 2026-11-28): ignore rules for intended duplicates, and recycling verified duplicates.</summary>
public sealed partial class CatalogStore
{
    // ---------- ignore rules ----------

    public async Task<List<IgnoreRule>> ListIgnoresAsync()
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("select id, rule, value, note, created from dupe_ignore order by created desc", c);
        var l = new List<IgnoreRule>();
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
            l.Add(new IgnoreRule(rd.GetInt32(0), rd.GetString(1), rd.GetString(2), rd.IsDBNull(3) ? null : rd.GetString(3), rd.GetDateTime(4)));
        return l;
    }

    /// <summary>
    /// content = one duplicate set (its fingerprint) is fine as it is; folder = copies under this folder are intended;
    /// name = copies whose file name matches a pattern (* and ?) are intended. Stored normalised; returns the stored value.
    /// </summary>
    public async Task<string> AddIgnoreAsync(string rule, string value, string? note = null)
    {
        value = NormIgnore(rule, value);
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "insert into dupe_ignore(rule, value, note) values (@r, @v, @n) on conflict (rule, value) do update set note = coalesce(excluded.note, dupe_ignore.note)", c);
        cmd.Parameters.AddWithValue("r", rule);
        cmd.Parameters.AddWithValue("v", value);
        cmd.Parameters.AddWithValue("n", (object?)note ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        await DropCleanupSummaryAsync(c);
        return value;
    }

    public static string NormIgnore(string rule, string value)
    {
        value = value.Trim();
        switch (rule)
        {
            case "content":
                if (value.Length != 64 || !value.All(Uri.IsHexDigit)) throw new ArgumentException("content rule needs a 64-hex fingerprint");
                return value.ToLowerInvariant();
            case "folder":
                if (value.Length < 3 || !Path.IsPathFullyQualified(value)) throw new ArgumentException("folder rule needs a full folder path");
                return value.TrimEnd('\\');
            case "name":
                if (value.Length == 0 || value.Contains('\\')) throw new ArgumentException("name rule needs a file name pattern, e.g. *.pdb");
                // glob -> LIKE: escape LIKE's own wildcards first.
                return value.ToLowerInvariant().Replace("%", "\\%").Replace("_", "\\_").Replace('*', '%').Replace('?', '_');
            default: throw new ArgumentException("rule must be content, folder or name");
        }
    }

    public async Task<bool> RemoveIgnoreAsync(int id)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("delete from dupe_ignore where id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        bool removed = await cmd.ExecuteNonQueryAsync() > 0;
        if (removed) await DropCleanupSummaryAsync(c);
        return removed;
    }

    // ---------- recycle verified duplicates ----------

    /// <summary>
    /// Sends duplicate copies to the Recycle Bin, one at a time, only when all of these hold at the moment of the action:
    /// the copy is a catalogued primary file, not tracked in a git repository, not cloud-only, still the size and time
    /// the catalog holds, and its full SHA-256 equals the set's fingerprint; and another copy of the same content, not
    /// part of this request, is on disk and its full SHA-256 matches too (so the last copy can never go). Each outcome
    /// is written to action_log; a recycled copy leaves the catalog.
    /// </summary>
    /// <param name="recycle">Sends one file to the bin; null on success, otherwise why not (injected for tests).</param>
    /// <param name="precheck">Refusal before any hashing (Recycle Bin capacity); null = allowed.</param>
    public async Task<List<RecycleResult>> RecycleDuplicatesAsync(IReadOnlyList<string> paths, Func<string, string?> recycle,
        Func<string, long, string?>? precheck = null)
    {
        await using var c = await _ds.OpenConnectionAsync();
        var targets = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var verifiedKeeper = new Dictionary<string, string>();          // fp -> keeper path proved in this request
        var results = new List<RecycleResult>();
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            RecycleResult r;
            try { r = await RecycleOneAsync(c, path, targets, verifiedKeeper, recycle, precheck); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { r = new RecycleResult(path, false, "could not read: " + e.Message); }
            results.Add(r);
            await using var log = new NpgsqlCommand(
                "insert into action_log(action, path, size, kept, outcome, detail) values ('recycle', @p, @s, @k, @o, @d)", c);
            log.Parameters.AddWithValue("p", path);
            log.Parameters.AddWithValue("s", r.Bytes);
            log.Parameters.AddWithValue("k", (object?)r.Kept ?? DBNull.Value);
            log.Parameters.AddWithValue("o", r.Ok ? "recycled" : "refused");
            log.Parameters.AddWithValue("d", r.Message);
            await log.ExecuteNonQueryAsync();
        }
        if (results.Any(r => r.Ok)) await DropCleanupSummaryAsync(c);
        return results;
    }

    private async Task<RecycleResult> RecycleOneAsync(NpgsqlConnection c, string path, HashSet<string> targets,
        Dictionary<string, string> verifiedKeeper, Func<string, string?> recycle, Func<string, long, string?>? precheck)
    {
        long id, size; string? fp; DateTime mtime; bool tracked, cloud; string role;
        await using (var cmd = new NpgsqlCommand(@"select e.id, e.size, e.fp, e.mtime, (e.repo is not null and not e.local_only), e.cloud_only, rr.role
from entry e join root_role rr on rr.id = e.root_id where e.path = @p and not e.is_dir", c))
        {
            cmd.Parameters.AddWithValue("p", path);
            await using var rd = await cmd.ExecuteReaderAsync();
            if (!await rd.ReadAsync()) return new RecycleResult(path, false, "not a file in the catalog");
            (id, size, fp, mtime, tracked, cloud, role) = (rd.GetInt64(0), rd.GetInt64(1), rd.IsDBNull(2) ? null : rd.GetString(2),
                rd.GetDateTime(3), rd.GetBoolean(4), rd.GetBoolean(5), rd.GetString(6));
        }
        if (role != "primary") return new RecycleResult(path, false, "backup volumes are not cleaned from here");
        if ((await LiveMarkingsAsync()).For(path) is { Master: true } mk) return new RecycleResult(path, false, $"a master copy (marked {mk.MasterFrom})");
        await using (var lk = new NpgsqlCommand("select count(distinct src), min(src) from path_link where lower(target) = lower(@p)", c))
        {
            lk.Parameters.AddWithValue("p", path);
            await using var lr = await lk.ExecuteReaderAsync();
            if (await lr.ReadAsync() && lr.GetInt64(0) > 0)
                return new RecycleResult(path, false, $"{lr.GetInt64(0)} file{(lr.GetInt64(0) == 1 ? "" : "s")} link to this copy ({lr.GetString(1)}{(lr.GetInt64(0) > 1 ? ", ..." : "")}): keep it and recycle another copy");
        }
        if (tracked) return new RecycleResult(path, false, "tracked in a git repository: remove it with git");
        if (cloud) return new RecycleResult(path, false, "cloud-only");
        if (fp == null || fp.StartsWith('!')) return new RecycleResult(path, false, "content not verified (no fingerprint)");
        var fi = new FileInfo(path);
        if (!fi.Exists) return new RecycleResult(path, false, "no longer on disk (re-index)");
        if (fi.Length != size || Math.Abs((fi.LastWriteTimeUtc - mtime.ToUniversalTime()).TotalSeconds) > 2)
            return new RecycleResult(path, false, "changed since the last index (re-index first)");
        if (precheck?.Invoke(path, size) is { } why) return new RecycleResult(path, false, why);

        // A keeper outside this request, proved identical now.
        if (!verifiedKeeper.TryGetValue(fp, out var keeper))
        {
            var cands = new List<string>();
            await using (var cmd = new NpgsqlCommand(@"select d.path from entry d join root_role rr on rr.id = d.root_id and rr.role = 'primary'
where d.fp = @fp and d.size = @s and not d.is_dir and not d.cloud_only and d.scratch_root is null and d.id <> @id
order by " + PrimaryOrder, c))
            {
                cmd.Parameters.AddWithValue("fp", fp);
                cmd.Parameters.AddWithValue("s", size);
                cmd.Parameters.AddWithValue("id", id);
                await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync()) cands.Add(rd.GetString(0));
            }
            foreach (var k in cands.Where(k => !targets.Contains(k)))
            {
                try
                {
                    var kf = new FileInfo(k);
                    if (kf.Exists && kf.Length == size && Fingerprint.Full(k) == fp) { keeper = k; break; }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            if (keeper == null) return new RecycleResult(path, false, "no other verified copy would remain");
            verifiedKeeper[fp] = keeper;
        }
        if (Fingerprint.Full(path) != fp) return new RecycleResult(path, false, "content differs from the catalog (re-index first)", keeper);

        var err = recycle(path);
        if (err != null) return new RecycleResult(path, false, err, keeper);
        await using (var del = new NpgsqlCommand("delete from entry where id = @id", c))
        {
            del.Parameters.AddWithValue("id", id);
            await del.ExecuteNonQueryAsync();
        }
        return new RecycleResult(path, true, "sent to the Recycle Bin", keeper, size);
    }
}
