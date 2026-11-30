using Grepo.Core.Content;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

/// <summary>One marking the user set (never derived, never erased by re-indexing; undo keeps the record).</summary>
public sealed record Marking(long Id, string Path, string Kind, string Value, string? Reason, string Who, DateTime At,
    DateTime? UndoneAt, string? UndoneBy);

/// <summary>What applies to a path: its own marking or the nearest marked folder above it, and where it comes from.
/// <see cref="Notes"/>: your notes on it and on every folder above it, nearest first ("text (on path)").</summary>
public sealed record EffectiveMarking(string? Status, string? StatusFrom, bool Master, string? MasterFrom, IReadOnlyList<string>? Notes = null)
{
    public bool Any => Status != null || Master || Notes is { Count: > 0 };
}

/// <summary>A file outside the master folders that is newer than, and different from, a master of the same name.</summary>
public sealed record NewerThanMaster(string Master, DateTime MasterChanged, string Newer, DateTime NewerChanged);

public sealed record MarkDeleteResult(string Path, bool Ok, string Message, IReadOnlyList<string> PointedAtBy, long Bytes,
    LinkView? Links = null);

/// <summary>
/// Phase 6, your markings (owner 2026-11-29). Set on folders and flowing down to everything inside, the nearest one
/// winning ("To individually mark every file will be time consuming. Easier to mark folders"): <b>master</b> (the copies
/// that count: listed first, never recycled, preferred by agents) and a <b>status</b>: active, draft, final, archived,
/// superseded (archived and superseded rank lower; agents are told). <b>Delete</b> is an action, not a status: the
/// file or folder goes to the Recycle Bin after the usual checks. A newer, different copy of a master outside the master
/// folders is reported (owner: warn). Markings are their own layer: re-indexing never touches them; undo keeps history.
/// </summary>
public sealed partial class CatalogStore
{
    public static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "active", "draft", "final", "archived", "superseded" };
    public static readonly IReadOnlySet<string> LowStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "archived", "superseded" };

    private const string MarkingsSchemaSql = @"
create table if not exists marking(
  id bigserial primary key, path text not null, kind text not null check (kind in ('master', 'status', 'note')),
  value text not null, reason text, who text not null, at timestamptz not null default now(),
  undone_at timestamptz, undone_by text);
create index if not exists marking_live on marking(lower(path)) where undone_at is null;
do $$ begin
  if exists (select 1 from pg_constraint where conname = 'marking_kind_check' and pg_get_constraintdef(oid) not like '%note%') then
    alter table marking drop constraint marking_kind_check;
    alter table marking add constraint marking_kind_check check (kind in ('master', 'status', 'note'));
  end if;
end $$;";

    /// <summary>A note is free text on a file or folder (owner 2026-11-30, family tree walk-through), one per path, kept
    /// with history like the markings; folders' notes flow down to everything inside (all of them, nearest first).</summary>
    public const int NoteMax = 2000;

    private static string NormPath(string p) => Path.GetFullPath(p.Trim().Trim('"')).TrimEnd('\\') is { Length: 2 } drive ? drive + "\\" : Path.GetFullPath(p.Trim().Trim('"')).TrimEnd('\\');

    /// <summary>
    /// Marks a folder or file: "master", or a status (active, draft, final, archived, superseded). A marking of the same
    /// kind already on that path is undone first (kept in the history). The path must exist.
    /// </summary>
    public async Task<Marking> MarkAsync(string path, string what, string? reason, string who)
    {
        path = NormPath(path);
        if (!Directory.Exists(path) && !File.Exists(path)) throw new ArgumentException($"no such folder or file: {path}");
        what = what.Trim().ToLowerInvariant();
        if (what == "note")
        {
            reason = reason?.Trim();
            if (string.IsNullOrEmpty(reason)) throw new ArgumentException("a note needs text");
            if (reason.Length > NoteMax) throw new ArgumentException($"a note is at most {NoteMax} characters");
        }
        var (kind, value) = what == "master" ? ("master", "yes")
            : what == "note" ? ("note", reason!)
            : Statuses.Contains(what) ? ("status", what)
            : throw new ArgumentException("mark as master, a status (active, draft, final, archived, superseded) or a note (delete is its own action)");
        if (kind == "note") reason = null;
        await using var c = await _ds.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using (var undo = new NpgsqlCommand("update marking set undone_at = now(), undone_by = @w where lower(path) = lower(@p) and kind = @k and undone_at is null", c, tx))
        {
            undo.Parameters.AddWithValue("w", who + " (replaced)");
            undo.Parameters.AddWithValue("p", path);
            undo.Parameters.AddWithValue("k", kind);
            await undo.ExecuteNonQueryAsync();
        }
        Marking m;
        await using (var ins = new NpgsqlCommand(@"insert into marking(path, kind, value, reason, who) values (@p, @k, @v, @r, @w)
returning id, at", c, tx))
        {
            ins.Parameters.AddWithValue("p", path);
            ins.Parameters.AddWithValue("k", kind);
            ins.Parameters.AddWithValue("v", value);
            ins.Parameters.AddWithValue("r", NpgsqlDbType.Text, (object?)reason ?? DBNull.Value);
            ins.Parameters.AddWithValue("w", who);
            await using var r = await ins.ExecuteReaderAsync();
            await r.ReadAsync();
            m = new Marking(r.GetInt64(0), path, kind, value, reason, who, r.GetDateTime(1), null, null);
        }
        await tx.CommitAsync();
        return m;
    }

    /// <summary>Undoes a marking (it stays in the history, with who undid it and when).</summary>
    public async Task<bool> UnmarkAsync(long id, string who)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("update marking set undone_at = now(), undone_by = @w where id = @i and undone_at is null", c);
        cmd.Parameters.AddWithValue("w", who);
        cmd.Parameters.AddWithValue("i", id);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    public async Task<IReadOnlyList<Marking>> MarkingsAsync(bool history = false)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($@"select id, path, kind, value, reason, who, at, undone_at, undone_by from marking
{(history ? "" : "where undone_at is null")} order by {(history ? "at desc" : "lower(path), kind")}", c);
        var list = new List<Marking>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new Marking(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.GetString(5), r.GetDateTime(6), r.IsDBNull(7) ? null : r.GetDateTime(7), r.IsDBNull(8) ? null : r.GetString(8)));
        return list;
    }

    /// <summary>The live markings, to resolve many paths in memory (the table is small: folders, not files).</summary>
    public sealed class MarkingSet
    {
        private readonly List<(string Prefix, string Path, string Kind, string Value)> _live;
        internal MarkingSet(IEnumerable<Marking> live) =>
            _live = live.Select(m => (Prefix: m.Path.ToLowerInvariant().TrimEnd('\\') + "\\", m.Path, m.Kind, m.Value))
                .OrderByDescending(x => x.Prefix.Length).ToList();

        public bool Any => _live.Count > 0;

        /// <summary>The nearest marking of each kind: the path itself, else the closest marked folder above it.</summary>
        public EffectiveMarking For(string path)
        {
            var p = path.ToLowerInvariant().TrimEnd('\\') + "\\";
            string? status = null, statusFrom = null, masterFrom = null;
            List<string>? notes = null;
            foreach (var m in _live)                                         // longest prefix first = nearest
            {
                if (!p.StartsWith(m.Prefix, StringComparison.Ordinal)) continue;
                if (m.Kind == "status" && status == null) { status = m.Value; statusFrom = m.Path; }
                if (m.Kind == "master" && masterFrom == null) masterFrom = m.Path;
                if (m.Kind == "note" && (notes ??= new()).Count < 5) notes.Add($"{m.Value} (on {m.Path})");
            }
            return new EffectiveMarking(status, statusFrom, masterFrom != null, masterFrom, notes);
        }

        /// <summary>A master marking on this folder, inside it, or above it (deleting it would delete a master).</summary>
        public string? MasterTouching(string path)
        {
            var p = path.ToLowerInvariant().TrimEnd('\\') + "\\";
            return _live.Where(m => m.Kind == "master")
                .FirstOrDefault(m => p.StartsWith(m.Prefix, StringComparison.Ordinal) || m.Prefix.StartsWith(p, StringComparison.Ordinal)).Path;
        }

        public IEnumerable<string> MasterPrefixes => _live.Where(m => m.Kind == "master").Select(m => m.Prefix);
    }

    public async Task<MarkingSet> LiveMarkingsAsync() => new(await MarkingsAsync());

    /// <summary>"marked archived (D:\Old)" for the why-it-matched text; null when nothing applies.</summary>
    public static string? MarkingNote(EffectiveMarking e) =>
        !e.Any ? null
        : string.Join("; ", new[]
        {
            e.Master ? $"master copy (marked {e.MasterFrom})" : null,
            e.Status != null ? $"marked {e.Status} ({e.StatusFrom})" + (LowStatuses.Contains(e.Status) ? ": do not build on it" : "") : null,
        }.Concat((e.Notes ?? []).Select(n => "note: " + n)).Where(x => x != null));

    /// <summary>
    /// Delete as an action (owner: "plus delete outright"): the file or folder goes to the Recycle Bin, restorable, after
    /// the usual checks: never a master (or a folder holding or inside one: remove the marking first), never a backup
    /// volume, never a git-tracked file or a folder holding a repository (use git, check `grepo branches`); when
    /// it is linked both ways (owner 2026-11-30: files or repositories that link to it or use its code would break; files only
    /// it links to would be orphaned), it is refused with the lists until <paramref name="confirmed"/> (the extra are-you-sure).
    /// Logged in action_log with the reason; its entries leave the catalog.
    /// </summary>
    public async Task<MarkDeleteResult> DeleteMarkedAsync(string path, string? reason, string who, bool confirmed,
        Func<string, string?> sendFile, Func<string, long, string?> sendFolder)
    {
        path = NormPath(path);
        bool folder = Directory.Exists(path);
        if (!folder && !File.Exists(path)) return new MarkDeleteResult(path, false, "no such folder or file", [], 0);
        var marks = await LiveMarkingsAsync();
        await using var c = await _ds.OpenConnectionAsync();
        async Task<MarkDeleteResult> Done(MarkDeleteResult r)
        {
            await using var log = new NpgsqlCommand("insert into action_log(action, path, size, outcome, detail) values ('delete-marked', @p, @s, @o, @d)", c);
            log.Parameters.AddWithValue("p", path);
            log.Parameters.AddWithValue("s", r.Bytes);
            log.Parameters.AddWithValue("o", r.Ok ? "recycled" : "refused");
            log.Parameters.AddWithValue("d", $"{r.Message} (by {who}{(reason != null ? ": " + reason : "")})");
            await log.ExecuteNonQueryAsync();
            if (r.Ok) await DropCleanupSummaryAsync(c);
            return r;
        }
        if (marks.MasterTouching(path) is { } m)
            return await Done(new MarkDeleteResult(path, false, $"a master is marked here ({m}): remove that marking first", [], 0));
        var lower = path.ToLowerInvariant();
        string? role = null; bool tracked = false; long bytes = 0;
        await using (var cmd = new NpgsqlCommand(@"
select rr.role, bool_or(e.repo is not null and not e.local_only and not e.is_dir), coalesce(sum(e.size) filter (where not e.is_dir), 0)
from entry e join root_role rr on rr.id = e.root_id
where lower(e.path) = @p or starts_with(lower(e.path), @p || '\') group by rr.role", c))
        {
            cmd.Parameters.AddWithValue("p", lower);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) { role = r.GetString(0); tracked = !r.IsDBNull(1) && r.GetBoolean(1); bytes = r.GetInt64(2); }
        }
        if (role == "backup") return await Done(new MarkDeleteResult(path, false, "backup volumes are not cleaned from here", [], 0));
        if (tracked) return await Done(new MarkDeleteResult(path, false, folder
            ? "holds files tracked in a git repository: check `grepo branches`, then remove them with git"
            : "tracked in a git repository: remove it with git", [], 0));
        if (folder && Directory.Exists(Path.Combine(path, ".git")))
            return await Done(new MarkDeleteResult(path, false, "is a git repository: check `grepo branches` for unpushed work, then delete it by hand", [], 0));
        var view = await LinkViewAsync(path);
        var pointers = view.LinkedFrom.Select(l => l.Source).Concat(view.CodeUsers.Select(u => u.From))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList();
        if (view.Any && !confirmed)
            return await Done(new MarkDeleteResult(path, false, $"are you sure? {view.Warning()}", pointers, 0, view));
        if (!folder) bytes = new FileInfo(path).Length;
        var why = folder ? sendFolder(path, bytes) : sendFile(path);
        if (why != null) return await Done(new MarkDeleteResult(path, false, why, pointers, 0));
        await using (var del = new NpgsqlCommand("delete from entry where lower(path) = @p or starts_with(lower(path), @p || '\')", c))
        {
            del.Parameters.AddWithValue("p", lower);
            await del.ExecuteNonQueryAsync();
        }
        return await Done(new MarkDeleteResult(path, true, "sent to the Recycle Bin (restore it from there if needed)"
            + (view.Any ? $"; confirmed although {view.Warning()}" : ""), pointers, bytes, view));
    }

    /// <summary>
    /// Files outside every master folder with the same name as a master, changed after it and with different content
    /// (owner: warn): someone saved a newer version elsewhere; move it into the master folder or discard it.
    /// </summary>
    public async Task<IReadOnlyList<NewerThanMaster>> NewerThanMastersAsync(int limit = 200)
    {
        var marks = await LiveMarkingsAsync();
        var prefixes = marks.MasterPrefixes.ToArray();
        if (prefixes.Length == 0) return [];
        var exact = prefixes.Select(p => p.TrimEnd('\\')).ToArray();
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($@"
with m as (
  select e.path, e.name, e.size, e.mtime, coalesce(e.fp, e.qfp) k from entry e
  where not e.is_dir and (lower(e.path) = any(@exact) or exists (select 1 from unnest(@pre) p where starts_with(lower(e.path), p))))
select m.path, m.mtime, o.path, o.mtime
from m join entry o on lower(o.name) = lower(m.name) and not o.is_dir and o.path <> m.path
join root_role rr on rr.id = o.root_id and rr.role = 'primary'
where o.mtime > m.mtime + interval '1 minute'
  and (o.size <> m.size or coalesce(o.fp, o.qfp, '') <> coalesce(m.k, '') or m.k is null)
  and not (lower(o.path) = any(@exact)) and not exists (select 1 from unnest(@pre) p where starts_with(lower(o.path), p))
order by o.mtime desc limit @n", c) { CommandTimeout = 300 };
        cmd.Parameters.AddWithValue("pre", prefixes);
        cmd.Parameters.AddWithValue("exact", exact);
        cmd.Parameters.AddWithValue("n", limit);
        var list = new List<NewerThanMaster>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(new NewerThanMaster(r.GetString(0), r.GetDateTime(1), r.GetString(2), r.GetDateTime(3)));
        return list;
    }
}
