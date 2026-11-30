using System.Globalization;
using Grepo.Core.Content;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

/// <summary>A leftover folder and what to do with it, with the evidence.</summary>
public sealed record Leftover(string Path, string Kind, int Files, long Bytes, DateTime? LastChange, int Unique,
    IReadOnlyList<string> UniqueSample, int ReferencedBy, string? ReferenceSample, IReadOnlyList<string> Repositories,
    string? Owner, string? Purpose, DateTime? DeleteAfter, string Verdict, string Action);

public sealed record LeftoverRecycle(string Path, bool Ok, string Message, long Bytes);

/// <summary>
/// "What can go?" (roadmap phase 5b, owner 2026-11-29: "how do I tell/know if it can be deleted or not"). Leftover folders
/// are scratch areas, run copies, "old"/"backup"/"Copy of" folders and folders an agent marked with a <c>.grepo-scratch</c>
/// file. Each gets a verdict from evidence and a recommended action:
/// - recycle: nothing unique (every file has an identical copy outside it and outside every other leftover), nothing
///   points into it, unchanged for a week; or its owner declared it disposable and the date passed;
/// - review: it holds unique files (listed), or a repository, or it is another session's working area (ask its owner);
/// - keep: something points into it, it changed in the last two days, or its owner keeps it until a date.
/// Junk goes to the Recycle Bin only (owner), re-checked at the moment of the action; temp folders are not catalogued.
/// </summary>
public sealed partial class CatalogStore
{
    public const string ScratchMarker = ".grepo-scratch";
    public static readonly TimeSpan LeftoverQuiet = TimeSpan.FromDays(7), LeftoverActive = TimeSpan.FromDays(2);

    private static string LeftoverName => LeftoverNameBase + string.Concat(Grepo.Core.Scope.ScopeRules.Local.Scratch.Select(s => "|" + Grepo.Core.Scope.LocalFolderRules.PosixRegex(s)));

    private const string LeftoverNameBase =
        @"(^copy of |[ _.-](old|bak|backup)([ _.-]|$)|^(old|bak)[ _.-]| - copy( \(\d+\))?$|-old-\d{8}$)";

    public async Task<IReadOnlyList<Leftover>> LeftoversAsync(string? under = null, int limit = 200, CancellationToken ct = default)
    {
        await using var c = await _ds.OpenConnectionAsync(ct);
        var candidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // folder → kind
        await using (var cmd = new NpgsqlCommand($@"
select distinct e.scratch_root, 'scratch area' from entry e join root_role rr on rr.id = e.root_id and rr.role = 'primary' where e.scratch_root is not null
union
select e.path, 'leftover name' from entry e join root_role rr on rr.id = e.root_id and rr.role = 'primary' where e.is_dir and e.name ~* @rx
union
select left(e.path, length(e.path) - {ScratchMarker.Length + 1}), 'marked by its owner' from entry e where e.name = '{ScratchMarker}' and not e.is_dir", c))
        {
            cmd.Parameters.AddWithValue("rx", LeftoverName);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var p = r.GetString(0).TrimEnd('\\');
                if (under != null && !p.StartsWith(Path.GetFullPath(under).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
                if (!candidates.TryGetValue(p, out var k) || r.GetString(1) == "marked by its owner") candidates[p] = r.GetString(1);
            }
        }
        // a leftover inside another leftover is part of it
        var roots = candidates.Keys.OrderBy(p => p.Length).ToList();
        var top = roots.Where(p => !roots.Any(o => o.Length < p.Length && p.StartsWith(o + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
        // Every leftover's files (indexed range on the path), then one count per content key over the whole catalog: a
        // file is unique when every copy of it lies in leftovers (two leftovers that only copy each other would both look
        // disposable). Identity as the duplicate finder decides it: the full fingerprint, or the quick one for small files.
        var files = new Dictionary<string, List<(string Path, long Size, DateTime Mtime, string? Key)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in top)
        {
            var rows = new List<(string, long, DateTime, string?)>();
            await using var cmd = new NpgsqlCommand($@"
select path, size, mtime,
  case when fp is not null and fp not like '!%' then 'f' || fp
       when size <= {Fingerprint.WholeAtOrBelow} and qfp is not null and qfp not like '!%' then 'q' || qfp end
from entry where path > @lo and path < @hi and not is_dir", c);
            cmd.Parameters.AddWithValue("lo", folder + "\\");
            cmd.Parameters.AddWithValue("hi", folder + "]");                 // '\' + 1: every path under the folder
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add((r.GetString(0), r.GetInt64(1), r.GetDateTime(2), r.IsDBNull(3) ? null : r.GetString(3)));
            files[folder] = rows;
        }
        var within = files.Values.SelectMany(v => v).Where(f => f.Key != null).GroupBy(f => f.Key!).ToDictionary(g => g.Key, g => g.Count());
        var total = new Dictionary<string, long>();
        var fps = within.Keys.Where(k => k[0] == 'f').Select(k => k[1..]).ToArray();
        var qs = within.Keys.Where(k => k[0] == 'q').Select(k => k[1..]).ToArray();
        foreach (var (sql, keys, tag) in new[] {
                     ("select fp, count(*) from entry where fp = any(@k) group by fp", fps, "f"),
                     ($"select qfp, count(*) from entry where qfp = any(@k) and size <= {Fingerprint.WholeAtOrBelow} group by qfp", qs, "q") })
        {
            if (keys.Length == 0) continue;
            await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 300 };
            cmd.Parameters.AddWithValue("k", keys);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) total[tag + r.GetString(0)] = r.GetInt64(1);
        }
        bool Unique(string? key, long size) => size > 0 && (key == null || total.GetValueOrDefault(key) <= within.GetValueOrDefault(key));

        var list = new List<Leftover>();
        var marks = await LiveMarkingsAsync();
        foreach (var folder in top)
        {
            ct.ThrowIfCancellationRequested();
            var l = await EvaluateLeftoverAsync(c, folder, candidates[folder], files[folder], Unique, ct);
            if (marks.MasterTouching(folder) is { } m) l = l with { Verdict = "keep", Action = $"keep: a master is marked here ({m})" };
            list.Add(l);
        }
        var order = new Dictionary<string, int> { ["recycle"] = 0, ["review"] = 1, ["keep"] = 2 };
        return list.OrderBy(l => order[l.Verdict]).ThenByDescending(l => l.Bytes).Take(limit).ToList();
    }

    private static async Task<Leftover> EvaluateLeftoverAsync(NpgsqlConnection c, string folder, string kind,
        List<(string Path, long Size, DateTime Mtime, string? Key)> rows, Func<string?, long, bool> unique0, CancellationToken ct)
    {
        var p = folder.ToLowerInvariant() + "\\";
        int files = rows.Count, unique = 0;
        long bytes = rows.Sum(r => r.Size);
        DateTime? last = rows.Count == 0 ? null : rows.Max(r => r.Mtime);
        var sample = new List<string>();
        // build output is regenerable: unique bytes there are not a loss (a run copy's bin\Debug DLLs)
        foreach (var f in rows.Where(f => unique0(f.Key, f.Size) && !Regenerable(f.Path[(folder.Length + 1)..])))
        {
            unique++;
            if (sample.Count < 8) sample.Add(f.Path[(folder.Length + 1)..]);
        }
        int refs = 0; string? refSample = null;
        await using (var cmd = new NpgsqlCommand(@"select count(*), min(src) from path_link
where lower(target) like @like escape '!' and not starts_with(lower(src), @p)", c))
        {
            cmd.Parameters.AddWithValue("p", p);
            cmd.Parameters.AddWithValue("like", p.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) { refs = (int)r.GetInt64(0); refSample = r.IsDBNull(1) ? null : r.GetString(1); }
        }
        var repos = new List<string>();
        await using (var cmd = new NpgsqlCommand("select path from code_repo where lower(path) = @f or starts_with(lower(path), @p)", c))
        {
            cmd.Parameters.AddWithValue("f", folder.ToLowerInvariant());
            cmd.Parameters.AddWithValue("p", p);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) repos.Add(r.GetString(0));
        }
        if (Directory.Exists(Path.Combine(folder, ".git")) && !repos.Contains(folder, StringComparer.OrdinalIgnoreCase)) repos.Add(folder);
        var (owner, purpose, after) = ReadScratchMarker(folder);
        var (verdict, action) = LeftoverVerdict(folder, kind, files, unique, sample, refs, refSample, repos, last, owner, purpose, after, DateTime.UtcNow);
        return new Leftover(folder, kind, files, bytes, last, unique, sample, refs, refSample, repos, owner, purpose, after, verdict, action);
    }

    /// <summary>The verdict and recommended action from the evidence (pure: tested on its own).</summary>
    public static (string Verdict, string Action) LeftoverVerdict(string folder, string kind, int files, int unique, IReadOnlyList<string> uniqueSample,
        int referencedBy, string? referenceSample, IReadOnlyList<string> repositories, DateTime? lastChange,
        string? owner, string? purpose, DateTime? deleteAfter, DateTime now)
    {
        var quiet = lastChange is { } lc ? now - lc.ToUniversalTime() : TimeSpan.MaxValue;
        string who = owner != null ? $" ({owner}{(purpose != null ? ": " + purpose : "")})" : "";
        if (referencedBy > 0)
            return ("keep", $"keep: {referencedBy} file{(referencedBy == 1 ? "" : "s")} outside it point into it (e.g. {referenceSample}); move or fix those first");
        if (deleteAfter is { } da && da > now)
            return ("keep", $"keep until {da:yyyy-MM-dd}, as its owner declared{who}");
        if (quiet < LeftoverActive)
            return ("keep", $"in use (changed {lastChange:yyyy-MM-dd HH:mm}); look again when it has been quiet for a week");
        if (repositories.Count > 0)
            return ("review", $"holds repository {repositories[0]}{(repositories.Count > 1 ? $" (+{repositories.Count - 1})" : "")}: check `grepo branches` for unpushed or uncommitted work, then decide");
        if (deleteAfter is { } d2 && d2 <= now)
            return ("recycle", $"recycle: its owner declared it disposable after {d2:yyyy-MM-dd}{who}" + (unique > 0 ? $"; {Files(unique)} {Exist(unique)} nowhere else" : ""));
        bool sessionArea = kind == "scratch area" && Path.GetFileName(folder).TrimStart('.').Equals("scratch", StringComparison.OrdinalIgnoreCase);
        if (sessionArea && owner == null)
            return ("review", $"another session's working area: ask its owner before anything goes ({unique} unique file{(unique == 1 ? "" : "s")}); agents should mark such folders with {ScratchMarker}");
        if (unique == 0 && files >= 0 && quiet >= LeftoverQuiet)
            return ("recycle", files == 0 ? "recycle: empty, nothing points at it" : $"recycle: nothing unique (every one of its {files} files has an identical copy elsewhere), nothing points at it, unchanged since {lastChange:yyyy-MM-dd}");
        if (unique == 0)
            return ("review", $"nothing unique, but changed {lastChange:yyyy-MM-dd}: recycle once it has been quiet for a week");
        return ("review", $"{Files(unique)} {Exist(unique)} nowhere else (e.g. {string.Join(", ", uniqueSample.Take(3))}): keep what matters, then recycle the folder");
    }

    private static string Files(int n) => n == 1 ? "1 file" : $"{n} files";
    private static string Exist(int n) => n == 1 ? "exists" : "exist";

    private static readonly string[] BuildDirs = { "bin", "obj", "node_modules", "__pycache__", ".vs", ".pio", "TestResults", ".pytest_cache" };

    /// <summary>A path (relative to the leftover) inside build or dependency output: rebuilt on demand, never unique work.</summary>
    public static bool Regenerable(string relative) =>
        relative.Split(Path.DirectorySeparatorChar, '/').SkipLast(1).Any(d => BuildDirs.Contains(d, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The owner's declaration in a .grepo-scratch file: lines "owner: ...", "purpose: ...", "delete after: 2026-12-15"
    /// (or "until: ..."); a missing or unreadable file declares nothing. Cloud-only files are not opened.
    /// </summary>
    public static (string? Owner, string? Purpose, DateTime? DeleteAfter) ReadScratchMarker(string folder)
    {
        var f = Path.Combine(folder, ScratchMarker);
        try
        {
            var fi = new FileInfo(f);
            if (!fi.Exists || fi.Length > 16 * 1024 || (fi.Attributes & (FileAttributes.Offline | (FileAttributes)0x00040000 | (FileAttributes)0x00400000)) != 0)
                return (null, null, null);
            string? owner = null, purpose = null; DateTime? after = null;
            foreach (var raw in File.ReadLines(f))
            {
                var i = raw.IndexOf(':');
                if (i <= 0) continue;
                var (k, v) = (raw[..i].Trim().ToLowerInvariant(), raw[(i + 1)..].Trim());
                if (v.Length == 0) continue;
                if (k is "owner" or "created by") owner = v;
                else if (k is "purpose" or "why") purpose = v;
                else if (k is "delete after" or "delete-after" or "until" or "expires" &&
                         DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var d)) after = d;
            }
            return (owner, purpose, after);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, null, null); }
    }

    /// <summary>
    /// Recycles a leftover folder (one restorable item in the Recycle Bin), only if its verdict is "recycle" at this
    /// moment; logs the outcome in action_log and drops its entries from the catalog. Never deletes permanently.
    /// </summary>
    public async Task<LeftoverRecycle> RecycleLeftoverAsync(string folder, Func<string, long, string?> sendFolder, CancellationToken ct = default)
    {
        folder = Path.GetFullPath(folder).TrimEnd('\\');
        var now = (await LeftoversAsync(ct: ct)).FirstOrDefault(l => l.Path.Equals(folder, StringComparison.OrdinalIgnoreCase));
        await using var c = await _ds.OpenConnectionAsync(ct);
        LeftoverRecycle result;
        if (now == null) result = new LeftoverRecycle(folder, false, "not a leftover folder in the catalog", 0);
        else if (now.Verdict != "recycle") result = new LeftoverRecycle(folder, false, $"not recycled: {now.Action}", 0);
        else
        {
            var why = sendFolder(folder, now.Bytes);
            result = why == null ? new LeftoverRecycle(folder, true, now.Action, now.Bytes) : new LeftoverRecycle(folder, false, why, 0);
            if (why == null)
                await using (var del = new NpgsqlCommand("delete from entry where lower(path) = @f or starts_with(lower(path), @p)", c))
                {
                    del.Parameters.AddWithValue("f", folder.ToLowerInvariant());
                    del.Parameters.AddWithValue("p", folder.ToLowerInvariant() + "\\");
                    await del.ExecuteNonQueryAsync(ct);
                }
        }
        await using (var log = new NpgsqlCommand("insert into action_log(action, path, size, outcome, detail) values ('recycle-folder', @p, @s, @o, @d)", c))
        {
            log.Parameters.AddWithValue("p", folder);
            log.Parameters.AddWithValue("s", result.Bytes);
            log.Parameters.AddWithValue("o", result.Ok ? "recycled" : "refused");
            log.Parameters.AddWithValue("d", result.Message);
            await log.ExecuteNonQueryAsync(ct);
        }
        if (result.Ok) await DropCleanupSummaryAsync(c);
        return result;
    }
}
