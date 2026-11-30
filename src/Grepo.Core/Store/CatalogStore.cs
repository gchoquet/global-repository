using System.Diagnostics;
using Grepo.Core.Scan;
using Grepo.Core.Scope;
using Grepo.Core.Volumes;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

public sealed record RootInfo(int Id, string Path, string Role, string? VolumeGuid, string? VolumeLabel, DateTime? LastScan,
    long Entries, double? LastScanSeconds, long CloudOnly = 0);

public sealed record VolumeInfo(int Id, string Guid, string Serial, string Label, string Letter, string Role, DateTime? LastSeen,
    string? MirrorOf = null);

public sealed record ScanResult(string Root, int Files, int Folders, int Added, int Changed, int Removed, int SkippedDirs,
    int InaccessibleDirs, int GitRepos, int GitErrors, double GitSeconds, int CloudOnly, int LocalOnly, double WalkSeconds, double StoreSeconds,
    IReadOnlyList<string> GitErrorRepos);

public sealed record SearchHit(string Name, string Path, string Kind, string? Format, long Size, DateTime Mtime, string Layer,
    bool CloudOnly, string? Restricted, int Locations, int DistinctSizes, double Score, string Match, bool LocalOnly = false,
    int Contents = 1, bool OnBackup = false, string? Note = null, string? Status = null, bool Master = false);

public sealed record SearchQuery(string Text, string? Kind = null, string? Format = null, string? Layer = null,
    bool? Restricted = null, string? Root = null, int Limit = 20, bool IncludeProvisional = true, bool? LocalOnly = null,
    bool IncludeBackup = false, int Offset = 0, string? Sort = null);

/// <summary>PostgreSQL catalog store (spec 3g). Derived data only in phase 1; overrides arrive in phase 6.</summary>
public sealed partial class CatalogStore : IAsyncDisposable
{
    /// <summary>Bump when derived fields change (classifier, scope rules): older rows are rewritten on the next scan.</summary>
    public const int DeriveVersion = 3;                 // 3: "private" no longer a restricted word

    public const string DefaultConnection = "Host=127.0.0.1;Port=5432;Database=grepo;Username=grepo";
    /// <summary>Read-only login for agents (spec 3g): SELECT only, writes refused by the server.</summary>
    public const string ReaderConnection = "Host=127.0.0.1;Port=5432;Database=grepo;Username=grepo_reader";
    private readonly NpgsqlDataSource _ds;
    private readonly string _schema;

    public CatalogStore(string? connectionString = null, string schema = "public")
    {
        _schema = schema;
        var csb = new NpgsqlConnectionStringBuilder(connectionString ?? Environment.GetEnvironmentVariable("GREPO_CONN") ?? DefaultConnection)
        {
            SearchPath = schema == "public" ? "public" : $"{schema},public",
            CommandTimeout = 300,          // background work (backup analysis, bulk updates); searches return in ms
        };
        _ds = NpgsqlDataSource.Create(csb.ConnectionString);
    }

    public ValueTask DisposeAsync() => _ds.DisposeAsync();

    public async Task EnsureSchemaAsync()
    {
        await using var c = await _ds.OpenConnectionAsync();
        var sql = $@"
create schema if not exists {_schema};
create table if not exists volume(
  id serial primary key, guid text unique not null, serial text, label text, letter text,
  role text not null default 'primary' check (role in ('primary','backup')), last_seen timestamptz);
create table if not exists root(
  id serial primary key, path text unique not null, volume_id int references volume(id),
  added timestamptz not null default now());
create table if not exists scan(
  id bigserial primary key, root_id int not null references root(id) on delete cascade,
  started timestamptz not null, finished timestamptz, files int, folders int, added int, changed int, removed int,
  walk_seconds double precision, store_seconds double precision);
create table if not exists entry(
  id bigserial primary key,
  root_id int not null references root(id) on delete cascade,
  path text not null unique,
  name text not null,
  ext text not null,
  is_dir boolean not null,
  kind text not null,
  format text,
  size bigint not null,
  mtime timestamptz not null,
  created timestamptz,
  layer text not null check (layer in ('full','metadata','provisional')),
  cloud_only boolean not null default false,
  repo text,
  restricted_suggested text,
  words text not null,
  first_seen timestamptz not null default now(),
  changed_at timestamptz not null default now());
alter table entry add column if not exists local_only boolean not null default false;
alter table entry add column if not exists scratch_root text;
alter table entry add column if not exists qfp text;
alter table entry add column if not exists fp text;
alter table entry add column if not exists backup_state text;
alter table entry add column if not exists derive_version int not null default 0;
alter table root add column if not exists role text check (role in ('primary','backup'));
alter table volume add column if not exists mirror_of text;
create index if not exists entry_size on entry(size) where not is_dir and size > 0;
create index if not exists entry_fp on entry(fp) where fp is not null;
create index if not exists entry_scratch on entry(scratch_root) where scratch_root is not null;
create or replace view root_role as
  select r.id, r.path, coalesce(r.role, v.role, 'primary') as role, v.mirror_of, v.letter
  from root r left join volume v on v.id = r.volume_id;
create index if not exists entry_words_trgm on entry using gin (words gin_trgm_ops);
create index if not exists entry_root on entry(root_id);
create index if not exists entry_lname on entry(lower(name));
-- this path and everything under it (lower(path) = p, or starts_with on p plus a backslash): equality and prefix
create index if not exists entry_lpath on entry(lower(path) text_pattern_ops);
create index if not exists entry_qfp on entry(qfp) where qfp is not null;
create table if not exists synonym(term text primary key, canonical text not null);
create table if not exists dupe_ignore(
  id serial primary key, rule text not null check (rule in ('content','folder','name')), value text not null,
  note text, created timestamptz not null default now(), unique (rule, value));
create table if not exists action_log(
  id bigserial primary key, at timestamptz not null default now(), action text not null, path text not null,
  size bigint, fp text, kept text, outcome text not null, detail text);
create table if not exists cleanup_summary(id int primary key check (id = 1), body jsonb, computed_at timestamptz not null,
  dropped_at timestamptz);
insert into synonym(term, canonical) values
  ('xls','excel'),('xlsx','excel'),('spreadsheet','excel'),('doc','word'),('docx','word'),
  ('uom','units'),('unit','units')
on conflict do nothing;
{CodeSchemaSql}
{PackagesSchemaSql}
{LinksSchemaSql}
{DocsSchemaSql}
{DataSchemaSql}
{BranchesSchemaSql}
{MarkingsSchemaSql}
{FamilySchemaSql}";
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    // ---------- volumes and roots ----------

    public async Task<int?> UpsertVolumeAsync(VolumeId? v, string? role = null)
    {
        if (v == null) return null;
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
insert into volume(guid, serial, label, letter, role, last_seen) values (@g,@s,@l,@d,coalesce(@r,'primary'),now())
on conflict (guid) do update set serial=excluded.serial, label=excluded.label, letter=excluded.letter, last_seen=now(),
  role=coalesce(@r, volume.role)
returning id", c);
        cmd.Parameters.AddWithValue("g", v.Guid);
        cmd.Parameters.AddWithValue("s", v.Serial);
        cmd.Parameters.AddWithValue("l", v.Label);
        cmd.Parameters.AddWithValue("d", v.Letter);
        cmd.Parameters.Add(new NpgsqlParameter("r", NpgsqlDbType.Text) { Value = (object?)role ?? DBNull.Value });
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task<RootInfo> AddRootAsync(string path, string? role = null)
    {
        path = NormRoot(path);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
        var vid = await UpsertVolumeAsync(VolumeProbe.For(path));
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "insert into root(path, volume_id, role) values (@p,@v,@role) on conflict (path) do update set volume_id=excluded.volume_id, role=coalesce(excluded.role, root.role)", c);
        cmd.Parameters.Add(new NpgsqlParameter("role", NpgsqlDbType.Text) { Value = (object?)role ?? DBNull.Value });
        cmd.Parameters.AddWithValue("p", path);
        cmd.Parameters.Add(new NpgsqlParameter("v", NpgsqlDbType.Integer) { Value = (object?)vid ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync();
        return (await ListRootsAsync()).Single(r => r.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<bool> RemoveRootAsync(string path)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("delete from root where lower(path)=lower(@p)", c);
        cmd.Parameters.AddWithValue("p", NormRoot(path));
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    public async Task<List<RootInfo>> ListRootsAsync()
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
select r.id, r.path, coalesce(r.role, v.role, 'primary'), v.guid, v.label,
  (select max(finished) from scan s where s.root_id=r.id),
  (select count(*) from entry e where e.root_id=r.id),
  (select walk_seconds+store_seconds from scan s where s.root_id=r.id and finished is not null order by id desc limit 1),
  (select count(*) from entry e where e.root_id=r.id and e.cloud_only)
from root r left join volume v on v.id=r.volume_id order by r.path", c);
        var list = new List<RootInfo>();
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
            list.Add(new RootInfo(rd.GetInt32(0), rd.GetString(1), rd.GetString(2), rd.IsDBNull(3) ? null : rd.GetString(3),
                rd.IsDBNull(4) ? null : rd.GetString(4), rd.IsDBNull(5) ? null : rd.GetDateTime(5), rd.GetInt64(6),
                rd.IsDBNull(7) ? null : rd.GetDouble(7), rd.GetInt64(8)));
        return list;
    }

    /// <summary>Which primary drive a backup volume mirrors (F: mirrors C:), so "only on backup" can check the original path.</summary>
    public async Task SetMirrorAsync(string letterOrPath, string? mirrorOf)
    {
        var v = VolumeProbe.For(letterOrPath.Length == 1 ? letterOrPath + ":\\" : letterOrPath.Length == 2 ? letterOrPath + "\\" : letterOrPath)
                ?? throw new DirectoryNotFoundException(letterOrPath);
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("update volume set mirror_of=@m where guid=@g", c);
        cmd.Parameters.Add(new NpgsqlParameter("m", NpgsqlDbType.Text) { Value = (object?)mirrorOf?.TrimEnd(':', '\\').ToUpperInvariant() ?? DBNull.Value });
        cmd.Parameters.AddWithValue("g", v.Guid);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<List<VolumeInfo>> ListVolumesAsync()
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("select id, guid, serial, label, letter, role, last_seen, mirror_of from volume order by letter", c);
        var list = new List<VolumeInfo>();
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
            list.Add(new VolumeInfo(rd.GetInt32(0), rd.GetString(1), rd.GetString(2), rd.GetString(3), rd.GetString(4),
                rd.GetString(5), rd.IsDBNull(6) ? null : rd.GetDateTime(6), rd.IsDBNull(7) ? null : rd.GetString(7)));
        return list;
    }

    public async Task<VolumeInfo?> SetVolumeRoleAsync(string letterOrPath, string role)
    {
        var v = VolumeProbe.For(letterOrPath.Length == 1 ? letterOrPath + ":\\" : letterOrPath.Length == 2 ? letterOrPath + "\\" : letterOrPath);
        if (v == null) return null;
        await UpsertVolumeAsync(v, role);
        return (await ListVolumesAsync()).Single(x => x.Guid == v.Guid);
    }

    // ---------- scanning (change check, spec 3e) ----------

    public async Task<ScanResult> ScanRootAsync(RootInfo root, IEnumerable<string> otherRoots)
    {
        var started = DateTime.UtcNow;
        await using var c = await _ds.OpenConnectionAsync();
        await DropCleanupSummaryAsync(c);                 // its counts may change; recomputed after fingerprints or on demand

        // Existing state for this root: path -> (id, size, mtime). Unchanged files are never touched (spec 3e).
        var existing = new Dictionary<string, (long Id, long Size, DateTime Mtime, bool LocalOnly, int Derive, string? Restricted)>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand("select id, path, size, mtime, local_only, derive_version, restricted_suggested from entry where root_id=@r", c))
        {
            cmd.Parameters.AddWithValue("r", root.Id);
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                existing[rd.GetString(1)] = (rd.GetInt64(0), rd.GetInt64(2), rd.GetDateTime(3), rd.GetBoolean(4), rd.GetInt32(5),
                    rd.IsDBNull(6) ? null : rd.GetString(6));
        }

        var walker = new Walker(otherRoots, backup: root.Role == "backup");
        var swWalk = Stopwatch.StartNew();
        var changed = new List<FileRecord>();
        var seen = new HashSet<long>();
        int added = 0, updated = 0;
        foreach (var r in walker.Walk(root.Path))
        {
            if (existing.TryGetValue(r.Path, out var e))
            {
                seen.Add(e.Id);
                // Folders: only existence matters. NTFS updates a folder's time in the parent's directory listing lazily
                // (measured: 1–2 ms drift right after children change), so comparing it would rewrite rows for nothing.
                // a marking added or removed above an unchanged file (.grepo-restricted) rewrites it too
                bool same = e.LocalOnly == r.LocalOnly && e.Derive == DeriveVersion && e.Restricted == r.Restricted;
                if (same && r.IsDir) continue;
                if (same && e.Size == r.Size && Math.Abs((e.Mtime - r.MtimeUtc).TotalMilliseconds) < 1) continue;
                updated++;
            }
            else added++;
            changed.Add(r);
        }
        swWalk.Stop();
        var removedIds = existing.Values.Where(v => !seen.Contains(v.Id)).Select(v => v.Id).ToArray();

        var swStore = Stopwatch.StartNew();
        await using (var tx = await c.BeginTransactionAsync())
        {
            if (changed.Count > 0)
            {
                await using (var tmp = new NpgsqlCommand(@"create temp table stage (like entry including defaults) on commit drop;
alter table stage drop column id;", c, tx))
                    await tmp.ExecuteNonQueryAsync();
                await using (var w = await c.BeginBinaryImportAsync(
                    "copy stage(root_id,path,name,ext,is_dir,kind,format,size,mtime,created,layer,cloud_only,repo,restricted_suggested,words,local_only,scratch_root,derive_version) from stdin (format binary)"))
                {
                    foreach (var r in changed)
                    {
                        var ext = r.IsDir ? "" : Path.GetExtension(r.Name).ToLowerInvariant();
                        var (kind, format) = r.IsDir ? ("folder", (string?)null) : Classifier.Classify(ext);
                        await w.StartRowAsync();
                        await w.WriteAsync(root.Id, NpgsqlDbType.Integer);
                        await w.WriteAsync(r.Path, NpgsqlDbType.Text);
                        await w.WriteAsync(r.Name, NpgsqlDbType.Text);
                        await w.WriteAsync(ext, NpgsqlDbType.Text);
                        await w.WriteAsync(r.IsDir, NpgsqlDbType.Boolean);
                        await w.WriteAsync(kind, NpgsqlDbType.Text);
                        if (format == null) await w.WriteNullAsync(); else await w.WriteAsync(format, NpgsqlDbType.Text);
                        await w.WriteAsync(r.Size, NpgsqlDbType.Bigint);
                        await w.WriteAsync(r.MtimeUtc, NpgsqlDbType.TimestampTz);
                        await w.WriteAsync(r.CreatedUtc, NpgsqlDbType.TimestampTz);
                        await w.WriteAsync(r.Layer.ToString().ToLowerInvariant(), NpgsqlDbType.Text);
                        await w.WriteAsync(r.CloudOnly, NpgsqlDbType.Boolean);
                        if (r.Repo == null) await w.WriteNullAsync(); else await w.WriteAsync(r.Repo, NpgsqlDbType.Text);
                        if (r.Restricted == null) await w.WriteNullAsync(); else await w.WriteAsync(r.Restricted, NpgsqlDbType.Text);
                        await w.WriteAsync(EntryWords(r), NpgsqlDbType.Text);
                        await w.WriteAsync(r.LocalOnly, NpgsqlDbType.Boolean);
                        if (r.ScratchRoot == null) await w.WriteNullAsync(); else await w.WriteAsync(r.ScratchRoot, NpgsqlDbType.Text);
                        await w.WriteAsync(DeriveVersion, NpgsqlDbType.Integer);
                    }
                    await w.CompleteAsync();
                }
                await using var up = new NpgsqlCommand(@"
insert into entry(root_id,path,name,ext,is_dir,kind,format,size,mtime,created,layer,cloud_only,repo,restricted_suggested,words,local_only,scratch_root,derive_version)
select root_id,path,name,ext,is_dir,kind,format,size,mtime,created,layer,cloud_only,repo,restricted_suggested,words,local_only,scratch_root,derive_version from stage
on conflict (path) do update set root_id=excluded.root_id, name=excluded.name, ext=excluded.ext, is_dir=excluded.is_dir,
  kind=excluded.kind, format=excluded.format, size=excluded.size, mtime=excluded.mtime, created=excluded.created,
  layer=excluded.layer, cloud_only=excluded.cloud_only, repo=excluded.repo,
  restricted_suggested=excluded.restricted_suggested, words=excluded.words, local_only=excluded.local_only,
  scratch_root=excluded.scratch_root, derive_version=excluded.derive_version,
  qfp = case when entry.size=excluded.size and entry.mtime=excluded.mtime and not excluded.cloud_only then entry.qfp end,
  fp  = case when entry.size=excluded.size and entry.mtime=excluded.mtime and not excluded.cloud_only then entry.fp end,
  backup_state = null,
  changed_at = case when entry.size=excluded.size and entry.mtime=excluded.mtime then entry.changed_at else now() end", c, tx);
                up.CommandTimeout = 600;
                await up.ExecuteNonQueryAsync();
            }
            if (removedIds.Length > 0)
            {
                await using var del = new NpgsqlCommand("delete from entry where id = any(@ids)", c, tx);
                del.Parameters.AddWithValue("ids", removedIds);
                await del.ExecuteNonQueryAsync();
            }
            await using (var s = new NpgsqlCommand(@"insert into scan(root_id,started,finished,files,folders,added,changed,removed,walk_seconds,store_seconds)
values (@r,@st,now(),@f,@d,@a,@c,@x,@w,@s)", c, tx))
            {
                s.Parameters.AddWithValue("r", root.Id);
                s.Parameters.AddWithValue("st", started);
                s.Parameters.AddWithValue("f", walker.Stats.Files);
                s.Parameters.AddWithValue("d", walker.Stats.Folders);
                s.Parameters.AddWithValue("a", added);
                s.Parameters.AddWithValue("c", updated);
                s.Parameters.AddWithValue("x", removedIds.Length);
                s.Parameters.AddWithValue("w", swWalk.Elapsed.TotalSeconds);
                s.Parameters.AddWithValue("s", swStore.Elapsed.TotalSeconds);
                await s.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }
        swStore.Stop();

        var st = walker.Stats;
        return new ScanResult(root.Path, st.Files, st.Folders, added, updated, removedIds.Length, st.SkippedDirs,
            st.InaccessibleDirs, st.GitRepos, st.GitErrors, Math.Round(st.GitSeconds, 2), st.CloudOnly, st.LocalOnly,
            Math.Round(swWalk.Elapsed.TotalSeconds, 2), Math.Round(swStore.Elapsed.TotalSeconds, 2), st.GitErrorRepos);
    }

    /// <summary>Searchable words: the split name plus the extension (spec 3b).</summary>
    public static string EntryWords(FileRecord r) => Words.Split(r.Name);

    // ---------- search (spec 3b, spike S4) ----------

    public async Task<List<SearchHit>> SearchAsync(SearchQuery q)
    {
        var words = Words.Split(q.Text ?? "");
        await using var c = await _ds.OpenConnectionAsync();
        // No name words: browse everything that passes the filters (facet-only search).
        if (words.Length == 0) return await RunAsync(c, q, new List<string>(), prefix: false, await SearchContextAsync(c));

        var variants = await ExpandSynonymsAsync(c, words);
        var tokens = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var ctx = await SearchContextAsync(c);
        var hits = await RunAsync(c, q, variants, prefix: false, ctx);
        if (hits.Count < q.Limit && tokens.Any(t => t.Length <= 4))
        {
            // Prefix fallback for short words (too few trigrams; spike S4 misses "code conut", "cart test").
            var more = await RunAsync(c, q, new List<string> { words }, prefix: true, ctx);
            foreach (var h in more)
                if (hits.Count < q.Limit && !hits.Any(x => x.Name.Equals(h.Name, StringComparison.OrdinalIgnoreCase)))
                    hits.Add(h);
        }
        return hits;
    }

    private static async Task<List<string>> ExpandSynonymsAsync(NpgsqlConnection c, string words)
    {
        var variants = new List<string> { words };
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand("select term, canonical from synonym", c))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync()) map[rd.GetString(0)] = rd.GetString(1);
        var toks = words.Split(' ');
        var swapped = toks.Select(t => map.TryGetValue(t, out var canon) ? canon : t).ToArray();
        var v2 = string.Join(' ', swapped);
        if (v2 != words) variants.Add(v2);
        // reverse: canonical -> each term
        foreach (var t in toks)
            foreach (var kv in map.Where(kv => kv.Value.Equals(t, StringComparison.OrdinalIgnoreCase)).Take(3))
            {
                var v = string.Join(' ', toks.Select(x => x == t ? kv.Key : x));
                if (!variants.Contains(v)) variants.Add(v);
            }
        return variants.Take(6).ToList();
    }

    private sealed record SearchCtx(int[] BackupRoots, string[] StaleScratch);

    /// <summary>Backup roots (never primary, hidden by default) and stale scratch folders (spec 3d active window).</summary>
    private static async Task<SearchCtx> SearchContextAsync(NpgsqlConnection c)
    {
        var bk = new List<int>();
        await using (var cmd = new NpgsqlCommand("select id from root_role where role='backup'", c))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync()) bk.Add(rd.GetInt32(0));
        var stale = new List<string>();
        await using (var cmd = new NpgsqlCommand($@"select scratch_root from entry where scratch_root is not null and not is_dir
group by scratch_root having max(mtime) < now() - interval '{ScratchActiveDays} days'", c))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync()) stale.Add(rd.GetString(0));
        return new SearchCtx(bk.ToArray(), stale.ToArray());
    }

    /// <summary>Scratch active window in days (spec 3d, configurable later).</summary>
    public const int ScratchActiveDays = 30;

    private async Task<List<SearchHit>> RunAsync(NpgsqlConnection c, SearchQuery q, List<string> variants, bool prefix, SearchCtx ctx)
    {
        var filters = new List<string>();
        var cmd = new NpgsqlCommand { Connection = c };
        string matchSql, scoreSql, tieSql;
        bool browse = variants.Count == 0;
        if (browse) { matchSql = "true"; scoreSql = "0::real"; tieSql = "0::real"; }
        else if (!prefix)
        {
            var ors = new List<string>();
            var scores = new List<string>();
            for (int i = 0; i < variants.Count; i++)
            {
                ors.Add($"@v{i} <% e.words");
                scores.Add($"word_similarity(@v{i}, e.words)");
                cmd.Parameters.AddWithValue($"v{i}", variants[i]);
            }
            matchSql = "(" + string.Join(" or ", ors) + ")";
            scoreSql = scores.Count == 1 ? scores[0] : "greatest(" + string.Join(", ", scores) + ")";
            tieSql = "similarity(@v0, e.words)";
        }
        else
        {
            var toks = variants[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var ands = new List<string>();
            for (int i = 0; i < toks.Length; i++)
            {
                ands.Add($"e.words ~ @p{i}");
                cmd.Parameters.AddWithValue($"p{i}", @"(^| )" + System.Text.RegularExpressions.Regex.Escape(toks[i]));
            }
            matchSql = "(" + string.Join(" and ", ands) + ")";
            scoreSql = "0.5::real";
            tieSql = "0::real";
        }
        if (q.Kind != null) { filters.Add("e.kind = @kind"); cmd.Parameters.AddWithValue("kind", q.Kind); }
        if (q.Format != null) { filters.Add("lower(e.format) = lower(@format)"); cmd.Parameters.AddWithValue("format", q.Format); }
        if (q.Layer == "provisional") filters.Add("e.scratch_root is not null");
        else if (q.Layer != null) { filters.Add("e.layer = @layer"); cmd.Parameters.AddWithValue("layer", q.Layer); }
        if (q.LocalOnly != null) { filters.Add("e.local_only = @lo"); cmd.Parameters.AddWithValue("lo", q.LocalOnly.Value); }
        if (q.Restricted == true) filters.Add("e.restricted_suggested is not null");
        if (q.Restricted == false) filters.Add("e.restricted_suggested is null");
        if (!q.IncludeProvisional) filters.Add("e.scratch_root is null");
        cmd.Parameters.AddWithValue("bk", ctx.BackupRoots);
        if (!q.IncludeBackup) filters.Add("e.root_id <> all(@bk)");
        // Promoted scratch (spec 3d): content also present outside scratch on a primary volume -> hidden from search.
        filters.Add("not (e.scratch_root is not null and e.fp is not null and exists (select 1 from entry x where x.fp=e.fp and x.size=e.size and x.scratch_root is null and x.root_id <> all(@bk)))");
        // Stale scratch drops out of default search; an explicit provisional filter still finds it.
        if (q.Layer != "provisional" && ctx.StaleScratch.Length > 0)
        {
            filters.Add("(e.scratch_root is null or e.scratch_root <> all(@stale))");
            cmd.Parameters.AddWithValue("stale", ctx.StaleScratch);
        }
        if (q.Root != null) { filters.Add("starts_with(lower(e.path), lower(@root))"); cmd.Parameters.AddWithValue("root", q.Root.TrimEnd('\\') + "\\"); }
        var where = matchSql + (filters.Count > 0 ? " and " + string.Join(" and ", filters) : "");

        var order = (q.Sort ?? (browse ? "newest" : "relevance")) switch
        {
            "newest" => "e.mtime desc, e.name",
            "largest" => "e.size desc, e.name",
            "name" => "lower(e.name), e.mtime desc",
            _ => "g.score desc, g.whole desc, (e.scratch_root is not null), e.mtime desc",
        };
        // Group same-name rows BEFORE the top-k cut (spike S4), so replicas cannot fill the list.
        // Within a group the primary location is: a marked master (spec 3b order: "marked master by the user" first), not
        // provisional, then most recently changed.
        cmd.CommandText = $@"
with m as (
  select e.*, {scoreSql} as score, {tieSql} as whole from entry e where {where}
), g as (
  select lower(name) as lname, max(score) as score, max(whole) as whole, count(*) as locations, count(distinct size) as sizes,
         count(distinct case when not is_dir then coalesce('f'||fp, 'q'||size||qfp, 's'||size) end) as contents,
         (array_agg(id order by (lower(path) = any(@mexact) or exists (select 1 from unnest(@mpre) x where starts_with(lower(path), x))) desc,
                    (scratch_root is not null), mtime desc))[1] as primary_id
  from m group by lower(name)
)
select e.name, e.path, e.kind, e.format, e.size, e.mtime, e.layer, e.cloud_only, e.restricted_suggested,
       g.locations, g.sizes, g.score, e.words, e.local_only, g.contents, e.root_id = any(@bk)
from g join entry e on e.id = g.primary_id
order by {order}
limit @limit offset @offset";
        cmd.Parameters.AddWithValue("limit", q.Limit);
        cmd.Parameters.AddWithValue("offset", browse ? q.Offset : 0);
        var masterPrefixes = (await LiveMarkingsAsync()).MasterPrefixes.ToArray();
        cmd.Parameters.AddWithValue("mpre", NpgsqlDbType.Array | NpgsqlDbType.Text, masterPrefixes);
        cmd.Parameters.AddWithValue("mexact", NpgsqlDbType.Array | NpgsqlDbType.Text, masterPrefixes.Select(x => x.TrimEnd(Path.DirectorySeparatorChar)).ToArray());

        // `set local` needs a transaction.
        await using var tx = await c.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("set local pg_trgm.word_similarity_threshold = 0.5", c, tx))
            await set.ExecuteNonQueryAsync();
        cmd.Transaction = tx;
        var hits = new List<SearchHit>();
        await using (var rd = await cmd.ExecuteReaderAsync())
        {
            while (await rd.ReadAsync())
            {
                var score = Math.Round(Convert.ToDouble(rd.GetValue(11)), 3);
                var matchedWords = rd.GetString(12);
                var why = browse ? "filters only (no name words)" : prefix
                    ? $"prefix match on name words '{matchedWords}'"
                    : $"fuzzy match {score:0.00} on name words '{matchedWords}'" + (variants.Count > 1 ? " (synonyms applied)" : "");
                hits.Add(new SearchHit(rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.IsDBNull(3) ? null : rd.GetString(3),
                    rd.GetInt64(4), rd.GetDateTime(5), rd.GetString(6), rd.GetBoolean(7), rd.IsDBNull(8) ? null : rd.GetString(8),
                    (int)rd.GetInt64(9), (int)rd.GetInt64(10), score, why, rd.GetBoolean(13), Math.Max(1, (int)rd.GetInt64(14)), rd.GetBoolean(15)));
            }
        }
        await tx.CommitAsync();
        await cmd.DisposeAsync();
        return await NoteSearchAsync(hits);
    }

    /// <summary>
    /// The summary note on each search result: a code file's stored note (its doc comment and what it defines); for any
    /// other file, what it is and where, and how many files link to it. Built from names only: document text comes
    /// with phase 5.
    /// </summary>
    private async Task<List<SearchHit>> NoteSearchAsync(List<SearchHit> hits)
    {
        if (hits.Count == 0) return hits;
        var marks = await LiveMarkingsAsync();
        await using var c = await _ds.OpenConnectionAsync();
        var code = await NotesForAsync(c, hits.Where(h => h.Kind == "code").Select(h => h.Path));
        var sheetNotes = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand("select path, coalesce(ai_summary || ' [AI]', summary) from data_profile where path = any(@p) and coalesce(ai_summary, summary) is not null", c))
        {
            cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = hits.Select(h => h.Path).ToArray() });
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) sheetNotes[r.GetString(0)] = r.GetString(1);
        }
        var linked = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand(@"select lower(target), count(distinct src) from path_link
where lower(target) = any(@p) group by 1", c))
        {
            cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = hits.Select(h => h.Path.ToLowerInvariant()).Distinct().ToArray() });
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) linked[r.GetString(0)] = r.GetInt64(1);
        }
        return hits.Select(h =>
        {
            string? note = code.TryGetValue(h.Path, out var n) ? ComposeNote(n.Doc, n.Outline, n.Restricted == "secrets")
                : sheetNotes.GetValueOrDefault(h.Path);
            if (note == null)
            {
                var what = h.Kind == "folder" ? "folder" : h.Format != null && h.Format != h.Kind ? $"{h.Format} {h.Kind}" : h.Kind;
                note = $"{what} in {ParentLabel(h.Path)}";
            }
            if (linked.TryGetValue(h.Path.ToLowerInvariant(), out var k))
                note += $"; linked from {k} file{(k == 1 ? "" : "s")}";
            var e = marks.For(h.Path);
            var match = h.Restricted is { } r ? h.Match + "; " + Marking(r) : h.Match;
            if (MarkingNote(e) is { } mn) match += "; " + mn;
            return h with { Note = note, Match = match, Status = e.Status, Master = e.Master };
        }).OrderBy(h => h.Status != null && LowStatuses.Contains(h.Status) ? 1 : 0).ToList();
    }

    /// <summary>The last two folders above a path ("Deliverable QA\Compendia"), or the drive.</summary>
    public static string ParentLabel(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) return path;
        var parts = dir.TrimEnd('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 2 ? dir : string.Join('\\', parts[^2..]);
    }

    // ---------- status and facets ----------

    public async Task<object> FacetsAsync()
    {
        await using var c = await _ds.OpenConnectionAsync();
        async Task<List<object>> Q(string sql)
        {
            var l = new List<object>();
            await using var cmd = new NpgsqlCommand(sql, c);
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync()) l.Add(new { value = rd.IsDBNull(0) ? null : rd.GetString(0), count = rd.GetInt64(1) });
            return l;
        }
        return new
        {
            kind = await Q("select kind, count(*) from entry group by kind order by 2 desc"),
            format = await FormatFacetsAsync(c),
            layer = await Q("select layer, count(*) from entry group by layer order by 2 desc"),
            localOnly = await Q("select case when local_only then 'local-only' else 'tracked or loose' end, count(*) from entry group by 1 order by 2 desc"),
            restricted = await Q("select restricted_suggested, count(*) from entry where restricted_suggested is not null group by 1 order by 2 desc"),
        };
    }

    public sealed record FormatFacet(string Value, string Kind, long Count, IReadOnlyList<string> Exts);

    /// <summary>
    /// Formats with the kind they belong to and the extensions present under each (most files first), so the page can
    /// offer only the formats of the chosen kind ("document": PDF, Text, Word, Markdown...). Every format of a named
    /// kind is listed; of kind "other" (format = the bare extension) only the 60 commonest.
    /// </summary>
    private static async Task<List<FormatFacet>> FormatFacetsAsync(NpgsqlConnection c)
    {
        var rows = new List<(string Kind, string Format, string? Ext, long N)>();
        await using (var cmd = new NpgsqlCommand(
            "select kind, format, lower(ext), count(*) from entry where format is not null group by 1, 2, 3", c))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
                rows.Add((rd.GetString(0), rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2), rd.GetInt64(3)));
        var all = rows.GroupBy(r => (r.Kind, r.Format))
            .Select(g => new FormatFacet(g.Key.Format, g.Key.Kind, g.Sum(r => r.N),
                g.Where(r => !string.IsNullOrEmpty(r.Ext)).OrderByDescending(r => r.N)
                    .Select(r => r.Ext!.StartsWith('.') ? r.Ext! : "." + r.Ext).Distinct().ToList()))
            .OrderByDescending(f => f.Count).ToList();
        return all.Where(f => f.Kind != "other").Concat(all.Where(f => f.Kind == "other").Take(60))
            .OrderByDescending(f => f.Count).ToList();
    }

    private static string NormRoot(string p)
    {
        var full = Path.GetFullPath(p);
        return full.Length > 3 ? full.TrimEnd('\\') : full;
    }
}
