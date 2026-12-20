using System.Diagnostics;
using System.Text.RegularExpressions;
using Grepo.Core.Code;
using Grepo.Core.Scope;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

public sealed record CodeRepoStatus(int Id, string Path, string? Branch, string? Head, string? IndexedCommit,
    DateTime? IndexedAt, int Files, int Symbols, int Errors, string State, bool Library, int UsedBy, int Uses,
    string? Precise = null, int PreciseRefs = 0, string? PreciseNote = null);

public sealed record CodeIndexResult(string Repo, string? Commit, int Files, int Parsed, int Unchanged, int Removed,
    int Symbols, int Refs, int Errors, double Seconds, IReadOnlyDictionary<string, int> ErrorKinds, int DotNetChanged = 0,
    string? Precise = null, DescriptionCheck? Descriptions = null);

/// <summary>
/// One answer row (spec 5: every result carries repo, commit, path, line, symbol, kind, match and reference).
/// <c>Precision</c> is "syntax" (tree-sitter definitions, references matched by name) until the compiler-precise
/// indexer is wired in for C#/VB. <c>Stale</c>: the repository's HEAD moved since it was indexed (spec 3 Must 2).
/// </summary>
public sealed record CodeHit(string Repo, string? Commit, bool Stale, string Path, int Line, string Symbol, string Kind,
    string? Container, string? Signature, string Lang, string Precision, string Match, string? Reference,
    string? Restricted, int Uses, bool Test, int Copies = 1, string? Verdict = null, double Score = 0, string? Note = null,
    string? Accessibility = null, bool? Dirty = null, string? Status = null, bool? Master = null, string? Summary = null);

public sealed record CodeRef(string Repo, string Path, int Line, bool Test, string? In, string? Restricted,
    string Precision = "syntax", string? Of = null);

public sealed record RefsAnswer(string Symbol, string Precision, IReadOnlyList<CodeHit> Definitions, int Total,
    IReadOnlyDictionary<string, int> ByRepo, IReadOnlyList<CodeRef> References, string? Note);

public sealed record SimilarAnswer(string Verdict, string Why, IReadOnlyList<CodeHit> Candidates, string? From);

public sealed partial class CatalogStore
{
    /// <summary>
    /// Agent view (MCP, and CLI calls flagged as agent). A restriction is a handling marking, not access control (spec 3g,
    /// owner 2026-11-29): agents get restricted content like any other, and every restricted answer says so and that
    /// content derived from it carries the same restriction. Secrets are never indexed, so never returned.
    /// </summary>
    public bool AgentView { get; init; }

    /// <summary>SQL: the entry (columns repo, path) belongs to partition @r (@folder: a solution folder without git).</summary>
    private const string InPart = @"(repo = @r or (@folder and repo is null and starts_with(path, @r || '\')))";

    private static async Task<bool> IsFolderPartAsync(NpgsqlConnection c, int repoId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("select kind = 'folder' from code_repo where id = @id", c);
        cmd.Parameters.AddWithValue("id", repoId);
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private const string CodeSchemaSql = @"
create table if not exists code_repo(
  id serial primary key, path text unique not null, branch text, head text, indexed_commit text,
  indexed_at timestamptz, files int not null default 0, symbols int not null default 0, refs int not null default 0,
  errors int not null default 0, seconds double precision, library_mark boolean);
create table if not exists code_file(
  id bigserial primary key, repo_id int not null references code_repo(id) on delete cascade, path text unique not null,
  lang text not null, size bigint not null, mtime timestamptz not null, hash text, is_test boolean not null,
  err text, restricted text, extractor int not null);
create index if not exists code_file_repo on code_file(repo_id);
alter table code_file add column if not exists doc text;
alter table code_file add column if not exists outline text;
alter table code_file add column if not exists note_version int not null default 0;
create table if not exists code_symbol(
  file_id bigint not null references code_file(id) on delete cascade, name text not null, kind text not null,
  line int not null, end_line int not null, container text, qual text, sig text, words text[] not null);
create index if not exists code_symbol_file on code_symbol(file_id);
create index if not exists code_symbol_lname on code_symbol(lower(name));
create index if not exists code_symbol_lcont on code_symbol(lower(container)) where container is not null;
create index if not exists code_symbol_words on code_symbol using gin(words);
create index if not exists code_symbol_trgm on code_symbol using gin(lower(name) gin_trgm_ops);
-- find by need (phase 9): the definition's own comment, and every word it can be found by (repeats kept, as a weight)
alter table code_symbol add column if not exists summary text;
alter table code_symbol add column if not exists terms text[];
create index if not exists code_symbol_terms on code_symbol using gin(terms);
-- a local model's plain-word description, kept by a key of the code it describes so a re-parse does not lose it
alter table code_symbol add column if not exists desc_key text;
alter table code_symbol add column if not exists description text;
create index if not exists code_symbol_desc on code_symbol(desc_key) where desc_key is not null;
create table if not exists code_desc(key text primary key, description text not null, model text, made_at timestamptz not null default now());
-- what each description was written for, kept while the file is re-read: tells an edit that leaves the description true
-- (the body) from one that may not (the signature or comment). ident = container.name.kind and the nth of that name in the file
create table if not exists code_desc_state(
  path text not null, ident text not null, desc_key text not null, sig_hash text not null, body_hash text not null,
  description text, stale boolean not null default false, made_at timestamptz not null default now(), primary key (path, ident));
create index if not exists code_desc_state_key on code_desc_state(desc_key);
alter table code_symbol add column if not exists desc_stale boolean not null default false;
create table if not exists code_ref(file_id bigint not null references code_file(id) on delete cascade, name text not null, line int not null);
create index if not exists code_ref_file on code_ref(file_id);
create index if not exists code_ref_lname on code_ref(lower(name));
create table if not exists code_edge(
  from_repo int not null references code_repo(id) on delete cascade, to_repo int not null references code_repo(id) on delete cascade,
  kind text not null, evidence text not null, line int, target text, primary key (from_repo, to_repo, evidence, kind));
create table if not exists code_import(file_id bigint not null references code_file(id) on delete cascade, module text not null, line int not null);
create index if not exists code_import_file on code_import(file_id);
create index if not exists code_import_lmodule on code_import(lower(module));
create table if not exists code_xref(
  file_id bigint not null references code_file(id) on delete cascade, line int not null, symbol text not null, def boolean not null);
create index if not exists code_xref_symbol on code_xref(symbol);
create index if not exists code_xref_file on code_xref(file_id, line);
alter table code_repo add column if not exists precise_commit text;
alter table code_repo add column if not exists precise_at timestamptz;
alter table code_repo add column if not exists precise_note text;
alter table code_repo add column if not exists precise_refs int not null default 0;
alter table code_repo add column if not exists kind text not null default 'git';
alter table code_repo add column if not exists precise_due boolean not null default false;
-- catch-up (and a safety net): a C#/VB file saved after the last exact pass means one is owed
update code_repo r set precise_due = true where not r.precise_due and r.precise_at is not null
  and exists (select 1 from code_file f where f.repo_id = r.id and f.lang in ('csharp','vb') and f.mtime > r.precise_at);";

    // ---------- partitions ----------

    /// <summary>
    /// Repository partitions (spec 3 Must 1-2): git repositories on primary roots whose folder is fully indexed
    /// (not scratch/provisional, not metadata-only, not cloud-only). Linked worktrees are skipped: they are checkouts of
    /// another repository's branch, so they would repeat its symbols. Backup volumes never hold partitions.
    /// </summary>
    public async Task<IReadOnlyList<(int Id, string Path)>> SyncCodeReposAsync()
    {
        await using var c = await _ds.OpenConnectionAsync();
        var found = new List<string>();
        await using (var cmd = new NpgsqlCommand(@"
select d.path from entry d join root_role rr on rr.id = d.root_id
where d.is_dir and d.layer = 'full' and not d.cloud_only and rr.role = 'primary'
  and d.path in (select distinct repo from entry where repo is not null)", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) found.Add(r.GetString(0));
        // A registered root that is itself a repository has no folder entry of its own.
        await using (var cmd = new NpgsqlCommand(@"
select r.path from root_role r where r.role = 'primary' and r.path in (select distinct repo from entry where repo is not null)", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) found.Add(r.GetString(0));
        var keep = found.Distinct(StringComparer.OrdinalIgnoreCase).Where(GitHead.IsRepo).ToArray();

        // Folders with a solution but no git (spec 3 Must 1): the solution's folder, fully indexed, on a primary root,
        // outside any git repository; a solution folder inside another one belongs to the outer one.
        var slnDirs = new List<string>();
        await using (var cmd = new NpgsqlCommand(@"
select e.path from entry e join root_role rr on rr.id = e.root_id
where not e.is_dir and lower(e.ext) in ('.sln', '.slnx') and e.repo is null and e.layer = 'full' and not e.cloud_only
  and rr.role = 'primary'", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) slnDirs.Add(Path.GetDirectoryName(r.GetString(0))!);
        var folders = slnDirs.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(d => d.Length).ToList();
        var outer = new List<string>();
        foreach (var d in folders)
            if (!outer.Any(o => d.StartsWith(o + "\\", StringComparison.OrdinalIgnoreCase))) outer.Add(d);

        await using (var cmd = new NpgsqlCommand(@"
insert into code_repo(path, kind) select unnest(@p), 'git' on conflict (path) do update set kind = 'git';
insert into code_repo(path, kind) select unnest(@f), 'folder' on conflict (path) do update set kind = 'folder';
delete from code_repo where not (path = any(@p) or path = any(@f));", c))
        {
            cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = keep });
            cmd.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = outer.ToArray() });
            await cmd.ExecuteNonQueryAsync();
        }
        var list = new List<(int, string)>();
        await using (var cmd = new NpgsqlCommand("select id, path from code_repo order by path", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) list.Add((r.GetInt32(0), r.GetString(1)));
        return list;
    }

    /// <summary>
    /// Incremental per file (spec 3 Must 2): a file is parsed again only when its size or modified time changed (or the
    /// extractor version did); a parse whose content hash is unchanged keeps the stored symbols. Only files the catalog
    /// lists for the repository are read: tracked or loose (not gitignored), not cloud-only, not secrets.
    /// </summary>
    public async Task<IReadOnlyList<CodeIndexResult>> IndexCodeAsync(CodeExtractor extractor, string? repoPath = null,
        bool full = false, Action<string>? log = null, CancellationToken ct = default, ScipIndexer? scip = null,
        Func<CancellationToken, Task>? gate = null)
    {
        // gate: where the background refresh yields (battery, busy CPU); every step before it is already saved, so
        // a stop there loses nothing (resumable, spec 3e)
        var repos = await SyncCodeReposAsync();
        if (repoPath != null)
        {
            var want = Path.GetFullPath(repoPath).TrimEnd('\\');
            repos = repos.Where(r => r.Path.Equals(want, StringComparison.OrdinalIgnoreCase)).ToList();
            if (repos.Count == 0) throw new ArgumentException($"not a repository partition: {repoPath} (index its root first, and it must be a git repository on a primary root)");
        }
        var results = new List<CodeIndexResult>();
        foreach (var (id, path) in repos)
        {
            ct.ThrowIfCancellationRequested();
            if (gate != null) await gate(ct);
            var res = await IndexRepoAsync(extractor, id, path, full, ct);
            results.Add(res);
            if (res.Parsed > 0 || res.Removed > 0 || log != null && repoPath != null)
                log?.Invoke($"{path}: {res.Files} files, {res.Parsed} parsed, {res.Removed} removed, {res.Symbols} symbols, {res.Errors} errors, {res.Seconds:F1}s");
        }
        await RebuildEdgesAsync(repoPath == null ? null : repos.Select(r => r.Id).ToArray());
        await RebuildPackagesAsync(repoPath == null ? null : repos.Select(r => r.Id).ToArray());
        if (repoPath == null)                                 // full passes only (index, code index, the watcher's change check):
        {                                                     // ~5 s even when nothing changed, too much after every save
            var links = await RefreshLinksAsync(null, ct);
            if (links.Reread > 0 || links.Removed > 0)
                log?.Invoke($"links: {links.Reread} files read, {links.Removed} gone, {links.Links} links, {links.Broken} broken, {links.Seconds:F1}s");
        }
        if (scip != null)                                     // after the edges: a repository's references are mirrored with it
            for (int i = 0; i < results.Count; i++)
            {
                if (gate != null) await gate(ct);
                results[i] = results[i] with { Precise = await PreciseAsync(scip, repos[i].Id, repos[i].Path, results[i], full, log, ct) };
            }
        return results;
    }

    private async Task<CodeIndexResult> IndexRepoAsync(CodeExtractor extractor, int repoId, string repo, bool full, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var head = GitHead.Read(repo);                    // read before parsing: if it moves meanwhile, the stamp is stale
        await using var c = await _ds.OpenConnectionAsync();
        var folderPart = await IsFolderPartAsync(c, repoId, ct);

        var exts = CodeLang.Extensions.Select(e => e.ToLowerInvariant()).ToArray();
        var listed = new List<(string Path, string Lang, string? Restricted)>();
        await using (var cmd = new NpgsqlCommand($@"
select path, ext, restricted_suggested from entry
where {InPart} and not is_dir and not local_only and not cloud_only and layer = 'full'
  and coalesce(restricted_suggested, '') <> 'secrets' and lower(ext) = any(@x)", c))
        {
            cmd.Parameters.AddWithValue("r", repo);
            cmd.Parameters.AddWithValue("folder", folderPart);
            cmd.Parameters.Add(new NpgsqlParameter("x", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = exts });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (!CodeLang.IsGenerated(r.GetString(0)))
                    listed.Add((r.GetString(0), CodeLang.For(r.GetString(1))!, r.IsDBNull(2) ? null : r.GetString(2)));
        }

        var have = new Dictionary<string, (long Size, DateTime Mtime, string? Hash, int Ext)>(StringComparer.OrdinalIgnoreCase);
        var haveRestricted = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand("select path, size, mtime, hash, extractor, restricted from code_file where repo_id = @id", c))
        {
            cmd.Parameters.AddWithValue("id", repoId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                have[r.GetString(0)] = (r.GetInt64(1), r.GetDateTime(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt32(4));
                haveRestricted[r.GetString(0)] = r.IsDBNull(5) ? null : r.GetString(5);
            }
        }
        // The restriction follows the catalog even for unchanged files (a rule change re-derives the entry, not the
        // file): otherwise a file stays hidden from agents, or shown, after its catalog entry changed.
        var resync = listed.Where(f => haveRestricted.TryGetValue(f.Path, out var was) && was != f.Restricted).ToList();
        if (resync.Count > 0)
            await using (var cmd = new NpgsqlCommand(@"update code_file f set restricted = u.r from unnest(@p, @x) as u(p, r)
where f.repo_id = @id and f.path = u.p", c))
            {
                cmd.Parameters.AddWithValue("id", repoId);
                cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = resync.Select(f => f.Path).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("x", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = resync.Select(f => f.Restricted).ToArray() });
                await cmd.ExecuteNonQueryAsync(ct);
            }

        var jobs = new List<(string Path, string Lang)>();
        var meta = new Dictionary<string, (string Lang, long Size, DateTime Mtime, string? Restricted)>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in listed)
        {
            var fi = new FileInfo(f.Path);
            if (!fi.Exists) continue;                                            // gone since the last change check
            var mt = fi.LastWriteTimeUtc;
            meta[f.Path] = (f.Lang, fi.Length, mt, f.Restricted);
            if (!full && have.TryGetValue(f.Path, out var h) && h.Size == fi.Length
                && Math.Abs((h.Mtime - mt).TotalMilliseconds) < 1 && h.Ext == CodeLang.ExtractorVersion) continue;
            jobs.Add((f.Path, f.Lang));
        }
        var removed = have.Keys.Where(p => !meta.ContainsKey(p)).ToArray();
        int dotnetChanged = jobs.Count(j => CodeLang.IsDotNet(j.Lang))
                            + removed.Count(p => CodeLang.For(Path.GetExtension(p)) is { } l && CodeLang.IsDotNet(l));
        if (removed.Length > 0)
            await using (var cmd = new NpgsqlCommand("delete from code_file where path = any(@p)", c))
            {
                cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = removed });
                await cmd.ExecuteNonQueryAsync(ct);
            }

        int parsed = 0, unchanged = 0;
        var errKinds = new Dictionary<string, int>();
        var batch = new List<CodeExtract>();
        async Task Flush()
        {
            if (batch.Count == 0) return;
            // same content, same extractor: keep the stored symbols, only restamp size and time
            var same = batch.Where(b => b.Hash != null && have.TryGetValue(b.Path, out var h) && h.Hash == b.Hash
                                        && h.Ext == CodeLang.ExtractorVersion && !full).ToList();
            var fresh = batch.Except(same).ToList();
            await using var tx = await c.BeginTransactionAsync(ct);
            if (same.Count > 0)
                await using (var cmd = new NpgsqlCommand(@"
update code_file f set size = u.size, mtime = u.mtime, extractor = @v
from unnest(@p, @s, @m) as u(path, size, mtime) where f.path = u.path", c, tx))
                {
                    cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = same.Select(b => b.Path).ToArray() });
                    cmd.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = same.Select(b => meta[b.Path].Size).ToArray() });
                    cmd.Parameters.Add(new NpgsqlParameter("m", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = same.Select(b => meta[b.Path].Mtime).ToArray() });
                    cmd.Parameters.AddWithValue("v", CodeLang.ExtractorVersion);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            if (fresh.Count > 0)
            {
                var paths = fresh.Select(b => b.Path).ToArray();
                await using (var cmd = new NpgsqlCommand("delete from code_file where path = any(@p)", c, tx))
                {
                    cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = paths });
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                var ids = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                await using (var cmd = new NpgsqlCommand(@"
insert into code_file(repo_id, path, lang, size, mtime, hash, is_test, err, restricted, extractor)
select @r, u.* , @v from unnest(@p, @l, @s, @m, @h, @t, @e, @x) as u
returning id, path", c, tx))
                {
                    cmd.Parameters.AddWithValue("r", repoId);
                    cmd.Parameters.AddWithValue("v", CodeLang.ExtractorVersion);
                    cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = paths });
                    cmd.Parameters.Add(new NpgsqlParameter("l", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = fresh.Select(b => meta[b.Path].Lang).ToArray() });
                    cmd.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = fresh.Select(b => meta[b.Path].Size).ToArray() });
                    cmd.Parameters.Add(new NpgsqlParameter("m", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = fresh.Select(b => meta[b.Path].Mtime).ToArray() });
                    cmd.Parameters.Add(new NpgsqlParameter("h", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = fresh.Select(b => (object?)b.Hash ?? DBNull.Value).ToArray() });
                    cmd.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = fresh.Select(b => CodeLang.IsTest(b.Path)).ToArray() });
                    cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = fresh.Select(b => (object?)b.Err ?? DBNull.Value).ToArray() });
                    cmd.Parameters.Add(new NpgsqlParameter("x", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = fresh.Select(b => (object?)meta[b.Path].Restricted ?? DBNull.Value).ToArray() });
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct)) ids[r.GetString(1)] = r.GetInt64(0);
                }
                await using (var w = await c.BeginBinaryImportAsync(
                    "copy code_symbol(file_id, name, kind, line, end_line, container, qual, sig, words) from stdin (format binary)", ct))
                {
                    foreach (var b in fresh)
                        foreach (var d in b.Defs)
                        {
                            await w.StartRowAsync(ct);
                            await w.WriteAsync(ids[b.Path], NpgsqlDbType.Bigint, ct);
                            await w.WriteAsync(d.Name, NpgsqlDbType.Text, ct);
                            await w.WriteAsync(d.Kind, NpgsqlDbType.Text, ct);
                            await w.WriteAsync(d.Line, NpgsqlDbType.Integer, ct);
                            await w.WriteAsync(d.EndLine, NpgsqlDbType.Integer, ct);
                            await WriteNullable(w, d.Container, ct);
                            await WriteNullable(w, d.Qual, ct);
                            await WriteNullable(w, Redact.Line(d.Sig), ct);
                            await w.WriteAsync(CodeWords.Stems(d.Name), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                        }
                    await w.CompleteAsync(ct);
                }
                await using (var w = await c.BeginBinaryImportAsync("copy code_import(file_id, module, line) from stdin (format binary)", ct))
                {
                    foreach (var b in fresh)
                        foreach (var (module, line) in b.Imports ?? Array.Empty<(string, int)>())
                        {
                            await w.StartRowAsync(ct);
                            await w.WriteAsync(ids[b.Path], NpgsqlDbType.Bigint, ct);
                            await w.WriteAsync(module, NpgsqlDbType.Text, ct);
                            await w.WriteAsync(line, NpgsqlDbType.Integer, ct);
                        }
                    await w.CompleteAsync(ct);
                }
                await using (var w = await c.BeginBinaryImportAsync("copy code_ref(file_id, name, line) from stdin (format binary)", ct))
                {
                    foreach (var b in fresh)
                        foreach (var (name, line) in b.Refs)
                        {
                            var last = name.LastIndexOf('.');                     // MeasurementUnits.Internal → Internal
                            await w.StartRowAsync(ct);
                            await w.WriteAsync(ids[b.Path], NpgsqlDbType.Bigint, ct);
                            await w.WriteAsync(last >= 0 && last < name.Length - 1 ? name[(last + 1)..] : name, NpgsqlDbType.Text, ct);
                            await w.WriteAsync(line, NpgsqlDbType.Integer, ct);
                        }
                    await w.CompleteAsync(ct);
                }
            }
            await tx.CommitAsync(ct);
            parsed += fresh.Count;
            unchanged += same.Count;
            batch.Clear();
        }

        await foreach (var x in extractor.RunAsync(jobs, ct))
        {
            if (x.Err != null) { var k = x.Err.Split(':')[0]; errKinds[k] = errKinds.GetValueOrDefault(k) + 1; }
            batch.Add(x);
            if (batch.Count >= 250) await Flush();
        }
        await Flush();
        var described = await WriteNotesAsync(c, repoId, ct);

        int files, symbols, refs, errors;
        await using (var cmd = new NpgsqlCommand(@"
update code_repo set head = @h, branch = @b, indexed_commit = @h, indexed_at = now(), seconds = @sec,
  precise_due = precise_due or @due,
  files = (select count(*) from code_file where repo_id = @id),
  symbols = (select count(*) from code_symbol s join code_file f on f.id = s.file_id where f.repo_id = @id),
  refs = (select count(*) from code_ref s join code_file f on f.id = s.file_id where f.repo_id = @id),
  errors = (select count(*) from code_file where repo_id = @id and err is not null and err not in ('partial', 'generated'))
where id = @id returning files, symbols, refs, errors", c))
        {
            cmd.Parameters.AddWithValue("id", repoId);
            cmd.Parameters.AddWithValue("h", (object?)head.Commit ?? DBNull.Value);
            cmd.Parameters.AddWithValue("b", (object?)head.Branch ?? DBNull.Value);
            cmd.Parameters.AddWithValue("sec", sw.Elapsed.TotalSeconds);
            cmd.Parameters.AddWithValue("due", dotnetChanged > 0);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            (files, symbols, refs, errors) = (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3));
        }
        return new CodeIndexResult(repo, head.Commit, files, parsed, unchanged, removed.Length, symbols, refs, errors,
            Math.Round(sw.Elapsed.TotalSeconds, 2), errKinds, dotnetChanged, Descriptions: described);
    }

    /// <summary>
    /// Summary notes (<see cref="FileNote"/>) for this partition's files that have none at the current rules: new and
    /// re-parsed files, or all of them after a rules change. Reads only the head of each file (the catalog already
    /// allowed it: full layer, not secret, not cloud-only) and the definitions already stored; symbols and compiler
    /// references are not touched, so a rules change never sets off a re-parse or an exact pass.
    /// </summary>
    private static async Task<DescriptionCheck> WriteNotesAsync(NpgsqlConnection c, int repoId, CancellationToken ct)
    {
        var files = new Dictionary<long, (string Path, string Lang, bool Test, List<FileNote.Def> Defs)>();
        await using (var cmd = new NpgsqlCommand(@"
select f.id, f.path, f.lang, f.is_test, s.name, s.kind, s.line, s.container, s.end_line, s.sig
from code_file f left join code_symbol s on s.file_id = f.id
where f.repo_id = @id and f.note_version <> @v and (f.err is null or f.err = 'partial')", c))
        {
            cmd.Parameters.AddWithValue("id", repoId);
            cmd.Parameters.AddWithValue("v", FileNote.Version);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var id = r.GetInt64(0);
                if (!files.TryGetValue(id, out var f))
                    files[id] = f = (r.GetString(1), r.GetString(2), r.GetBoolean(3), new List<FileNote.Def>());
                if (!r.IsDBNull(4))
                    f.Defs.Add(new FileNote.Def(r.GetString(4), r.GetString(5), r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7),
                        r.GetInt32(8), r.IsDBNull(9) ? null : r.GetString(9)));
            }
        }
        if (files.Count == 0) return new DescriptionCheck();
        var ids = new List<long>(); var docs = new List<string?>(); var outlines = new List<string?>();
        var buf = new byte[MaxSymbolTextBytes];
        var symbols = new SymbolRows();
        foreach (var (id, f) in files)
        {
            ct.ThrowIfCancellationRequested();
            string? doc = null;
            var lines = Array.Empty<string>();
            try
            {
                int n;
                await using (var fs = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
                    n = await fs.ReadAtLeastAsync(buf, buf.Length, throwOnEndOfStream: false, ct);
                var first = f.Defs.Where(d => d.Kind is not ("module" or "namespace" or "variable" or "constant" or "field"))
                    .Select(d => (int?)d.Line).Min();
                var text = System.Text.Encoding.UTF8.GetString(buf, 0, n);
                doc = FileNote.Doc(text.Length > FileNote.HeadBytes ? text[..FileNote.HeadBytes] : text, f.Lang, first);
                lines = text.Split('\n');
                for (int i = 0; i < lines.Length; i++) lines[i] = lines[i].TrimEnd('\r').TrimStart('\uFEFF');
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // gone or locked: outline only
            ids.Add(id); docs.Add(doc); outlines.Add(FileNote.Outline(f.Defs, f.Test));
            symbols.Add(id, f.Path, f.Lang, f.Defs, lines);
        }
        var check = await symbols.WriteAsync(c, ct);
        await using (var cmd = new NpgsqlCommand(@"update code_file f set doc = u.d, outline = u.o, note_version = @v
from unnest(@i, @d, @o) as u(i, d, o) where f.id = u.i", c))
        {
            cmd.Parameters.AddWithValue("v", FileNote.Version);
            cmd.Parameters.Add(new NpgsqlParameter("i", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = ids.ToArray() });
            cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = docs.ToArray() });
            cmd.Parameters.Add(new NpgsqlParameter("o", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = outlines.ToArray() });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        return check;
    }

    /// <summary>
    /// The handling marking carried on every restricted answer (spec 3g): what the restriction is, and that anything
    /// derived from the content is under it too.
    /// </summary>
    public static string Marking(string restriction) =>
        $"restricted ({restriction}): handle with care; anything derived from it (notes, summaries, code, reports) is under the same restriction";

    /// <summary>"doc — outline"; the doc withheld only for a secrets file (never indexed today; a second line of defence).</summary>
    public static string? ComposeNote(string? doc, string? outline, bool withheldDoc) =>
        (withheldDoc ? null : doc, outline) switch
        {
            (null, null) => null,
            (string d, null) => d,
            (null, string o) => o,
            (string d, string o) => d + " — " + o,
        };

    /// <summary>Notes for these files: path → (doc, outline, restricted, and the size and time the file had when indexed).</summary>
    private static async Task<Dictionary<string, (string? Doc, string? Outline, string? Restricted, long Size, DateTime Mtime)>> NotesForAsync(NpgsqlConnection c, IEnumerable<string> paths)
    {
        var arr = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var d = new Dictionary<string, (string?, string?, string?, long, DateTime)>(StringComparer.OrdinalIgnoreCase);
        if (arr.Length == 0) return d;
        await using var cmd = new NpgsqlCommand("select path, doc, outline, restricted, size, mtime from code_file where path = any(@p)", c);
        cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = arr });
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            d[r.GetString(0)] = (r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.GetInt64(4), r.GetDateTime(5));
        return d;
    }

    /// <summary>
    /// Adds the file's note to each hit (for <paramref name="typesOnly"/>, only to type-level hits, not to every member)
    /// and <c>dirty: true</c> when the file on disk is no longer the one indexed (saved since, committed or not; deleted):
    /// <c>stale</c> covers commits only (owner 2026-11-29). Checked at query time from the file's size and time.
    /// </summary>
    private async Task<List<CodeHit>> NotedAsync(NpgsqlConnection c, IEnumerable<CodeHit> hits, bool typesOnly = false)
    {
        var marks = await LiveMarkingsAsync();
        var list = hits.Select(h =>
        {
            if (!marks.Any) return h;
            var e = marks.For(h.Path);
            return !e.Any ? h
                : h with { Status = e.Status, Master = e.Master ? true : null, Match = h.Match + "; " + MarkingNote(e) };
        }).ToList();
        var notes = await NotesForAsync(c, list.Select(h => h.Path));
        var dirty = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Dirty(string path, long size, DateTime mtime)
        {
            if (dirty.TryGetValue(path, out var d)) return d;
            var fi = new FileInfo(path);
            return dirty[path] = !fi.Exists || fi.Length != size || Math.Abs((fi.LastWriteTimeUtc - mtime.ToUniversalTime()).TotalMilliseconds) >= 1;
        }
        return list.Select(h =>
        {
            if (!notes.TryGetValue(h.Path, out var n)) return h;
            var hit = Dirty(h.Path, n.Size, n.Mtime) ? h with { Dirty = true } : h;
            return typesOnly && !IsTypeKind(h.Kind) ? hit : hit with { Note = ComposeNote(n.Doc, n.Outline, n.Restricted == "secrets") };
        }).ToList();
    }

    private static bool IsTypeKind(string kind) => kind is "class" or "interface" or "struct" or "enum" or "record" or "trait" or "type" or "module" or "object";

    private static async Task WriteNullable(NpgsqlBinaryImporter w, string? v, CancellationToken ct)
    {
        if (v == null) await w.WriteNullAsync(ct); else await w.WriteAsync(v, NpgsqlDbType.Text, ct);
    }

    // ---------- compiler-precise C#/VB (spike S1: scip-dotnet) ----------

    /// <summary>
    /// Runs scip-dotnet for a repository with C#/VB code when that code changed (or was never indexed precisely) and
    /// stores every non-local occurrence: symbol (version stripped, so it joins across repositories), file, line,
    /// definition or use. Solutions are the targets; without one, every project file.
    /// </summary>
    private async Task<string?> PreciseAsync(ScipIndexer scip, int repoId, string repo, CodeIndexResult res, bool full,
        Action<string>? log, CancellationToken ct)
    {
        await using var c = await _ds.OpenConnectionAsync(ct);
        DateTime? at; long dotnetFiles; bool failedBefore, due;
        await using (var cmd = new NpgsqlCommand(@"
select precise_at, (select count(*) from code_file where repo_id = @id and lang in ('csharp','vb')),
  coalesce(precise_note like 'failed:%', false), precise_due from code_repo where id = @id", c))
        {
            cmd.Parameters.AddWithValue("id", repoId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            at = r.IsDBNull(0) ? null : r.GetDateTime(0);
            dotnetFiles = r.GetInt64(1);
            failedBefore = r.GetBoolean(2);
            due = r.GetBoolean(3);
        }
        // C#/VB files re-parsed since the last exact pass, in this run or an earlier one (a run stopped before its
        // exact passes, or a watcher refresh without one): owed until an exact pass completes or is ruled out.
        bool changed = res.DotNetChanged > 0 || due;
        async Task Settled()
        {
            await using var cmd = new NpgsqlCommand("update code_repo set precise_due = false where id = @id", c);
            cmd.Parameters.AddWithValue("id", repoId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (dotnetFiles == 0) { if (due) await Settled(); return null; }
        // never copy a folder holding cloud-only files (copying would download them, spec 3d layer 4)
        string? why = ScipIndexer.WhyNotMirrored(repo);
        if (why == null)
            await using (var cmd = new NpgsqlCommand($"select exists (select 1 from entry where {InPart} and cloud_only)", c))
            {
                cmd.Parameters.AddWithValue("r", repo);
                cmd.Parameters.AddWithValue("folder", await IsFolderPartAsync(c, repoId, ct));
                if ((bool)(await cmd.ExecuteScalarAsync(ct))!) why = "holds cloud-only files: a copy would download them";
            }
        if (why != null)
        {
            await using (var cmd = new NpgsqlCommand(@"
delete from code_xref x using code_file f where x.file_id = f.id and f.repo_id = @id;
update code_repo set precise_note = @n, precise_at = null, precise_commit = null, precise_refs = 0 where id = @id", c))
            {
                cmd.Parameters.AddWithValue("id", repoId);
                cmd.Parameters.AddWithValue("n", "skipped: " + why);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            if (due) await Settled();
            return null;
        }
        if (!full && at != null && !changed) return null;                                   // up to date
        if (!full && failedBefore && !changed) return null;                                 // failed on these same files: retried when they
                                                                                            // change or on --full (the watcher retried every 30 min)

        var sln = new List<string>();
        var proj = new List<string>();
        await using (var cmd = new NpgsqlCommand($@"
select path, lower(ext) from entry where {InPart} and not is_dir and not local_only and not cloud_only
  and lower(ext) in ('.sln', '.slnx', '.csproj', '.vbproj') order by path", c))
        {
            cmd.Parameters.AddWithValue("r", repo);
            cmd.Parameters.AddWithValue("folder", await IsFolderPartAsync(c, repoId, ct));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) (r.GetString(1) is ".sln" or ".slnx" ? sln : proj).Add(r.GetString(0));
        }
        var targets = ScipIndexer.Targets(repo, sln, proj);
        if (targets.Count == 0) { await Settled(); return "no solution or project file"; }
        var deps = new List<string>();
        await using (var cmd = new NpgsqlCommand(@"
with recursive d(id) as (select to_repo from code_edge where from_repo = @id and kind in ('project', 'path')
  union select e.to_repo from code_edge e join d on e.from_repo = d.id where e.kind in ('project', 'path'))
select r.path from code_repo r join d on d.id = r.id where r.id <> @id", c))
        {
            cmd.Parameters.AddWithValue("id", repoId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) deps.Add(r.GetString(0));
        }
        log?.Invoke($"{repo}: compiler-precise index of {targets.Count} solution/project target(s)"
                    + (deps.Count > 0 ? $" with {deps.Count} referenced repositories" : "") + " ...");
        var allParts = new List<string>();
        await using (var cmd = new NpgsqlCommand("select path from code_repo", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) allParts.Add(r.GetString(0));
        IEnumerable<string> NestedOf(string p) => allParts.Where(x => x.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase));
        var run = await scip.RunAsync(repo, targets, deps, ct, NestedOf);
        var head = res.Commit;
        if (run.Failed)
        {
            await using var cmd = new NpgsqlCommand("update code_repo set precise_note = @n where id = @id", c);
            cmd.Parameters.AddWithValue("id", repoId);
            cmd.Parameters.AddWithValue("n", "failed: " + run.Note);
            await cmd.ExecuteNonQueryAsync(ct);
            await Settled();
            log?.Invoke($"{repo}: compiler-precise failed: {run.Note}");
            return "failed: " + run.Note;
        }

        var ids = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand("select path, id from code_file where repo_id = @id and lang in ('csharp','vb')", c))
        {
            cmd.Parameters.AddWithValue("id", repoId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) ids[r.GetString(0)] = r.GetInt64(1);
        }
        var seen = new HashSet<(long, int, string, bool)>();
        foreach (var doc in run.Indexes.SelectMany(ScipReader.Read))
        {
            string path;
            try { path = Path.GetFullPath(Path.Combine(repo, doc.RelativePath.Replace('/', '\\'))); } catch (Exception) { continue; }
            if (!ids.TryGetValue(path, out var fid)) continue;                                  // generated, obj, not catalogued
            foreach (var o in doc.Occurrences)
            {
                if ((o.Roles & ScipReader.Import) != 0) continue;                               // using directives
                var sym = ScipReader.Normalize(o.Symbol);
                if (sym != null) seen.Add((fid, o.Line, sym, (o.Roles & ScipReader.Definition) != 0));
            }
        }
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            await using (var cmd = new NpgsqlCommand("delete from code_xref x using code_file f where x.file_id = f.id and f.repo_id = @id", c, tx))
            {
                cmd.Parameters.AddWithValue("id", repoId);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await using (var w = await c.BeginBinaryImportAsync("copy code_xref(file_id, line, symbol, def) from stdin (format binary)", ct))
            {
                foreach (var (fid, line, sym, def) in seen)
                {
                    await w.StartRowAsync(ct);
                    await w.WriteAsync(fid, NpgsqlDbType.Bigint, ct);
                    await w.WriteAsync(line, NpgsqlDbType.Integer, ct);
                    await w.WriteAsync(sym, NpgsqlDbType.Text, ct);
                    await w.WriteAsync(def, NpgsqlDbType.Boolean, ct);
                }
                await w.CompleteAsync(ct);
            }
            // how much of the name-matched C#/VB usage the compiler resolved (a project that does not fully compile in
            // the workspace leaves calls unresolved; those keep their name match in answers, marked as such)
            await using (var cmd = new NpgsqlCommand(@"
select count(*), count(*) filter (where exists (select 1 from code_xref x where x.file_id = r.file_id and x.line = r.line
  and strpos(x.symbol, r.name) > 0))
from code_ref r join code_file f on f.id = r.file_id where f.repo_id = @id and f.lang in ('csharp','vb')", c, tx))
            {
                cmd.Parameters.AddWithValue("id", repoId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                await r.ReadAsync(ct);
                var (all, ok) = (r.GetInt64(0), r.GetInt64(1));
                if (all > 0)
                {
                    var share = $"compiler resolved {100.0 * ok / all:F0}% of name uses";
                    run = run with { Note = string.IsNullOrEmpty(run.Note) ? share : share + "; " + run.Note };
                }
            }
            await using (var cmd = new NpgsqlCommand(@"update code_repo set precise_commit = @h, precise_at = now(), precise_note = @n,
  precise_refs = @k, precise_due = false where id = @id", c, tx))
            {
                cmd.Parameters.AddWithValue("id", repoId);
                cmd.Parameters.AddWithValue("h", (object?)head ?? DBNull.Value);
                cmd.Parameters.AddWithValue("n", string.IsNullOrEmpty(run.Note) ? DBNull.Value : run.Note);
                cmd.Parameters.AddWithValue("k", seen.Count);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        var msg = $"{seen.Count} occurrences in {run.Seconds:F0}s" + (string.IsNullOrEmpty(run.Note) ? "" : "; " + run.Note);
        log?.Invoke($"{repo}: {msg}");
        return msg;
    }

    // ---------- libraries (spec 3 Must 4): a repository other indexed repositories reference ----------

    private static readonly Regex ProjRef = new(@"<ProjectReference\s+Include\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex HintPath = new(@"<HintPath>\s*([^<]+?)\s*</HintPath>", RegexOptions.IgnoreCase);
    private static readonly Regex PkgRef = new(@"<PackageReference\s+Include\s*=\s*""([^""]+)""(?:\s+Version\s*=\s*""([^""]*)"")?", RegexOptions.IgnoreCase);

    /// <summary>
    /// Project, path and package references between partitions, read from .NET project files (config is read only for
    /// dependency edges, spec 3g). A package counts when its id equals a project name in another partition. The full
    /// dependency model (all ecosystems, versions, both directions) is phase 4.
    /// </summary>
    private async Task RebuildEdgesAsync(int[]? only)
    {
        await using var c = await _ds.OpenConnectionAsync();
        var repos = new List<(int Id, string Path)>();
        await using (var cmd = new NpgsqlCommand("select id, path from code_repo", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) repos.Add((r.GetInt32(0), r.GetString(1)));
        var byLen = repos.OrderByDescending(r => r.Path.Length).ToList();
        int? Owner(string p) => byLen.FirstOrDefault(r => p.StartsWith(r.Path + "\\", StringComparison.OrdinalIgnoreCase)
                                                        || p.Equals(r.Path, StringComparison.OrdinalIgnoreCase)).Id is var id && id != 0 ? id : null;

        var projects = new List<(int Repo, string Path)>();
        await using (var cmd = new NpgsqlCommand(@"
select r.id, e.path from entry e join code_repo r
  on r.path = e.repo or (r.kind = 'folder' and e.repo is null and starts_with(e.path, r.path || '\'))
where not e.is_dir and not e.local_only and not e.cloud_only and lower(e.ext) in ('.csproj', '.vbproj', '.fsproj')", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) projects.Add((r.GetInt32(0), r.GetString(1)));
        var byName = projects.GroupBy(p => Path.GetFileNameWithoutExtension(p.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Repo).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);

        var edges = new List<(int From, int To, string Kind, string Evidence, int Line, string Target)>();
        foreach (var (from, proj) in projects)
        {
            if (only != null && !only.Contains(from)) continue;
            string[] lines;
            try { lines = File.ReadAllLines(proj); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            var dir = Path.GetDirectoryName(proj)!;
            for (int i = 0; i < lines.Length; i++)
            {
                foreach (Match m in ProjRef.Matches(lines[i])) Add("project", m.Groups[1].Value, i);
                foreach (Match m in HintPath.Matches(lines[i])) Add("path", m.Groups[1].Value, i);
                foreach (Match m in PkgRef.Matches(lines[i]))
                    if (byName.TryGetValue(m.Groups[1].Value, out var tos))
                        foreach (var to in tos.Where(t => t != from))
                            edges.Add((from, to, "package", proj, i + 1, m.Groups[1].Value + (m.Groups[2].Success ? " " + m.Groups[2].Value : "")));
            }
            void Add(string kind, string rel, int i)
            {
                string full;
                try { full = Path.GetFullPath(Path.Combine(dir, rel.Replace('/', '\\'))); } catch (Exception) { return; }
                var to = Owner(full);
                if (to != null && to != from) edges.Add((from, to.Value, kind, proj, i + 1, full));
            }
        }

        await using var tx = await c.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand(only == null ? "delete from code_edge" : "delete from code_edge where from_repo = any(@o)", c, tx))
        {
            if (only != null) cmd.Parameters.AddWithValue("o", only);
            await cmd.ExecuteNonQueryAsync();
        }
        foreach (var e in edges.DistinctBy(e => (e.From, e.To, e.Evidence, e.Kind)))
            await using (var cmd = new NpgsqlCommand(@"insert into code_edge(from_repo, to_repo, kind, evidence, line, target)
values (@f, @t, @k, @e, @l, @g) on conflict do nothing", c, tx))
            {
                cmd.Parameters.AddWithValue("f", e.From); cmd.Parameters.AddWithValue("t", e.To);
                cmd.Parameters.AddWithValue("k", e.Kind); cmd.Parameters.AddWithValue("e", e.Evidence);
                cmd.Parameters.AddWithValue("l", e.Line); cmd.Parameters.AddWithValue("g", e.Target);
                await cmd.ExecuteNonQueryAsync();
            }
        await tx.CommitAsync();
    }

    // ---------- status ----------

    public async Task<IReadOnlyList<CodeRepoStatus>> CodeStatusAsync()
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
select r.id, r.path, r.branch, r.indexed_commit, r.indexed_at, r.files, r.symbols, r.errors,
  coalesce(r.library_mark, exists (select 1 from code_edge e where e.to_repo = r.id)),
  (select count(distinct from_repo) from code_edge e where e.to_repo = r.id),
  (select count(distinct to_repo) from code_edge e where e.from_repo = r.id),
  r.precise_commit, r.precise_at, r.precise_refs, r.precise_note
from code_repo r order by r.path", c);
        var list = new List<CodeRepoStatus>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var path = r.GetString(1);
            var head = GitHead.Read(path).Commit;
            var indexed = r.IsDBNull(3) ? null : r.GetString(3);
            var at = r.IsDBNull(4) ? (DateTime?)null : r.GetDateTime(4);
            var state = at == null ? "not indexed" : head == indexed ? (head == null ? "fresh (no git)" : "fresh") : "stale";
            string? precise = r.IsDBNull(12)
                ? (r.IsDBNull(14) ? null : r.GetString(14).StartsWith("skipped") ? "skipped" : "failed")         // OneDrive is a rule, not a failure
                : r.IsDBNull(11) ? (head == null ? "fresh (no git)" : "no commit") : r.GetString(11) == head ? "fresh" : "stale";
            list.Add(new CodeRepoStatus(r.GetInt32(0), path, r.IsDBNull(2) ? null : r.GetString(2), head, indexed, at,
                r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), state, r.GetBoolean(8), (int)r.GetInt64(9), (int)r.GetInt64(10),
                precise, r.GetInt32(13), r.IsDBNull(14) ? null : r.GetString(14)));
        }
        return list;
    }

    // ---------- scopes (spec 3 Must 5): the repository and what it references, then libraries, then everything ----------

    /// <summary>
    /// Where a query asks from. <c>Graph</c>: the asking .NET project when <c>from</c> is a project file or a path inside
    /// one, so <c>reference</c> is decided per project (what that project can compile against), not per repository.
    /// </summary>
    private sealed record Scope(int? From, string? FromPath, HashSet<int> Referenced, HashSet<int> Libraries, int[]? Filter,
        Dictionary<int, (string Path, string? Indexed)> Repos, Dictionary<(int, int), (string Kind, string Evidence, int Line)> Edges,
        ProjectGraph? Graph = null)
    {
        public int Tier(int repo) => repo == From ? 0 : Referenced.Contains(repo) ? 1 : Libraries.Contains(repo) ? 2 : 3;
        private readonly Dictionary<int, string?> _heads = new();
        public bool Stale(int repo)
        {
            if (!_heads.TryGetValue(repo, out var h)) _heads[repo] = h = GitHead.Read(Repos[repo].Path).Commit;
            return h != Repos[repo].Indexed;
        }
    }

    private async Task<Scope> ScopeAsync(NpgsqlConnection c, string? from, string? scope)
    {
        var repos = new Dictionary<int, (string, string?)>();
        await using (var cmd = new NpgsqlCommand("select id, path, indexed_commit from code_repo", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) repos[r.GetInt32(0)] = (r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2));
        var edges = new Dictionary<(int, int), (string, string, int)>();
        var libs = new HashSet<int>();
        await using (var cmd = new NpgsqlCommand("select from_repo, to_repo, kind, evidence, coalesce(line, 0) from code_edge order by kind = 'project' desc", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
            {
                edges.TryAdd((r.GetInt32(0), r.GetInt32(1)), (r.GetString(2), r.GetString(3), r.GetInt32(4)));
                libs.Add(r.GetInt32(1));
            }
        await using (var cmd = new NpgsqlCommand("select id from code_repo where library_mark", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) libs.Add(r.GetInt32(0));

        int? fromId = null;
        string? fromPath = null;
        if (!string.IsNullOrWhiteSpace(from))
        {
            from = GitHead.MapWorktree(from);              // a path in a linked worktree asks about its main repository
            var full = Path.GetFullPath(from).TrimEnd('\\');
            var hit = repos.Where(kv => full.Equals(kv.Value.Item1, StringComparison.OrdinalIgnoreCase)
                                        || full.StartsWith(kv.Value.Item1 + "\\", StringComparison.OrdinalIgnoreCase))
                           .OrderByDescending(kv => kv.Value.Item1.Length).FirstOrDefault();
            if (hit.Value.Item1 == null) throw new ArgumentException($"--from is not inside an indexed repository: {from}");
            fromId = hit.Key; fromPath = hit.Value.Item1;
        }
        var referenced = fromId == null ? new HashSet<int>() : Closure(fromId.Value, edges.Keys);
        scope = (scope ?? (fromId == null ? "all" : "libraries")).ToLowerInvariant();
        int[]? filter = scope switch
        {
            "all" => null,
            "repo" when fromId != null => referenced.Append(fromId.Value).ToArray(),
            "libraries" => (fromId == null ? libs : libs.Concat(referenced).Append(fromId.Value)).Distinct().ToArray(),
            "repo" => throw new ArgumentException("scope 'repo' needs --from"),
            _ => throw new ArgumentException("scope is repo, libraries or all"),
        };
        var graph = fromId != null && from != null ? ProjectGraph.For(from, fromPath!) : null;
        return new Scope(fromId, fromPath, referenced, libs, filter, repos, edges, graph);
    }

    /// <summary>Repositories that can use code from the given ones: themselves and everything that references them,
    /// directly or through others.</summary>
    private static HashSet<int> CanSee(IEnumerable<int> targets, IEnumerable<(int From, int To)> edges)
    {
        var rev = edges.GroupBy(e => e.To).ToDictionary(g => g.Key, g => g.Select(e => e.From).ToList());
        var seen = new HashSet<int>(targets);
        var stack = new Stack<int>(seen);
        while (stack.Count > 0)
            foreach (var n in rev.GetValueOrDefault(stack.Pop()) ?? new List<int>())
                if (seen.Add(n)) stack.Push(n);
        return seen;
    }

    /// <summary>What a repository references, directly or through its references.</summary>
    private static HashSet<int> Closure(int from, IEnumerable<(int From, int To)> edges)
    {
        var adj = edges.GroupBy(e => e.From).ToDictionary(g => g.Key, g => g.Select(e => e.To).ToList());
        var seen = new HashSet<int>();
        var stack = new Stack<int>(); stack.Push(from);
        while (stack.Count > 0)
            foreach (var n in adj.GetValueOrDefault(stack.Pop()) ?? new List<int>())
                if (n != from && seen.Add(n)) stack.Push(n);
        return seen;
    }

    private const string SymCols = @"f.repo_id, f.path, s.line, s.name, s.kind, s.container, s.qual, s.sig, f.lang, f.is_test, f.restricted";

    private sealed record Raw(int Repo, string Path, int Line, string Name, string Kind, string? Container, string? Qual,
        string? Sig, string Lang, bool Test, string? Restricted, double Score, string Match, int Overlap = 0, string[]? Words = null, string? Summary = null);

    private static Raw ReadRaw(NpgsqlDataReader r, double score, string match, int overlap = 0, string[]? words = null) => new(
        r.GetInt32(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
        r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetString(8), r.GetBoolean(9),
        r.IsDBNull(10) ? null : r.GetString(10), score, match, overlap, words);

    private static void AddFilter(NpgsqlCommand cmd, Scope s) =>
        cmd.Parameters.Add(new NpgsqlParameter("repos", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = (object?)s.Filter ?? DBNull.Value });

    private const string InScope = "(@repos::int[] is null or f.repo_id = any(@repos))";

    /// <summary>Distinct repositories that reference each name (rank by use, spec 3 Must 6).</summary>
    private static async Task<Dictionary<string, int>> UsesAsync(NpgsqlConnection c, IEnumerable<string> names)
    {
        var arr = names.Select(n => n.ToLowerInvariant()).Distinct().ToArray();
        var d = new Dictionary<string, int>();
        if (arr.Length == 0) return d;
        await using var cmd = new NpgsqlCommand(@"
select lower(r.name), count(distinct f.repo_id) from code_ref r join code_file f on f.id = r.file_id
where lower(r.name) = any(@n) group by 1", c);
        cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = arr });
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync()) d[rd.GetString(0)] = (int)rd.GetInt64(1);
        return d;
    }

    private CodeHit ToHit(Raw x, Scope s, Dictionary<string, int> uses, string? verdict = null, int copies = 1, double? score = null, string? reference = null)
    {
        var restricted = x.Restricted;
        var match = restricted != null ? x.Match + "; " + Marking(restricted) : x.Match;
        var stale = s.Stale(x.Repo);
        return new CodeHit(s.Repos[x.Repo].Path, s.Repos[x.Repo].Indexed, stale, x.Path, x.Line, x.Name, x.Kind, x.Container,
            x.Sig, x.Lang, "syntax", stale ? match + "; repository moved since indexed (stale)" : match,
            reference ?? ReferenceFor(x, s), restricted, uses.GetValueOrDefault(x.Name.ToLowerInvariant()), x.Test, copies, verdict,
            Math.Round(score ?? x.Score, 3), Accessibility: AccessOf(x), Summary: x.Summary);
    }

    public const string ProjectNotKnown = " (project not known; pass a path inside a project for an exact answer)";

    /// <summary>
    /// Whether the asker can use the hit (spec 5): "present: ..." or "needed: ..." with what to add. For C#/VB with a
    /// project-level <c>from</c>, decided from that project's references (same project, a project reference, through
    /// others, a package; an internal type also needs InternalsVisibleTo). Otherwise per repository, and a C#/VB
    /// "present" then says the project was not known, so a caller can tell an exact answer from a repository-level one.
    /// </summary>
    private static string? ReferenceFor(Raw x, Scope s)
    {
        if (s.From == null) return null;
        if (CodeLang.IsDotNet(x.Lang))
        {
            if (s.Graph is { } g)
            {
                var target = g.ProjectOf(x.Path, s.Repos[x.Repo].Path);
                if (target == null) return "needed: a reference to the assembly that compiles this file (no project file above it)";
                if (g.Present(target) is { } present)
                    return AccessOf(x) is "internal" or "internal (implicit)" or "friend" && !g.FriendOf(target)
                        ? $"needed: InternalsVisibleTo(\"{ProjectGraph.AssemblyNameOf(g.Asker)}\") in {g.Show(target)} (the type is internal; {present[9..]})"
                        : present;
                return $"needed: project reference from {g.Show(g.Asker)} to {g.Show(target)}" + (x.Repo == s.From ? "" : " (or its package)");
            }
            var repoLevel = RepoLevelReference(x, s);
            return repoLevel.StartsWith("present", StringComparison.Ordinal) ? repoLevel + ProjectNotKnown : repoLevel;
        }
        // a .NET project cannot call a TypeScript interface or a Python function, same repository or not
        if (s.Graph is { } g2) return $"needed: written in {x.Lang}, not callable from {g2.Show(g2.Asker)} (a port or an interop layer)";
        return RepoLevelReference(x, s);
    }

    /// <summary>
    /// The declared accessibility of a C#/VB definition from its signature line: public, internal, protected, private,
    /// "protected internal", "private protected", VB's friend; "internal (implicit)" for a top-level C# type declared
    /// without one. Null for other languages, or a member without a modifier (its default depends on the container).
    /// </summary>
    private static string? AccessOf(Raw x) => AccessOf(x.Lang, x.Sig, x.Name, x.Kind, x.Container);

    public static string? AccessOf(string lang, string? sig, string name, string kind, string? container)
    {
        if (!CodeLang.IsDotNet(lang) || sig == null) return null;
        var head = sig;
        var at = head.IndexOf(name, StringComparison.Ordinal);
        if (at > 0) head = head[..at];
        var w = head.Split(new[] { ' ', '\t', '(' }, StringSplitOptions.RemoveEmptyEntries).Select(t => t.ToLowerInvariant()).ToList();
        if (w.Contains("protected") && w.Contains("internal")) return "protected internal";
        if (w.Contains("private") && w.Contains("protected")) return "private protected";
        foreach (var m in new[] { "public", "internal", "protected", "private", "friend" }) if (w.Contains(m)) return m;
        // A C# type without a modifier is never public: internal at top level, private when nested. The index records a
        // namespace as the container too, so with a container the two cannot be told apart here.
        bool type = kind is "class" or "struct" or "interface" or "enum" or "record";
        if (lang != "csharp" || !type) return null;
        return container == null ? "internal (implicit)" : "not public (implicit: internal, or private if nested)";
    }

    private static string RepoLevelReference(Raw x, Scope s)
    {
        if (s.From is not int from) return "";                             // callers only ask with a `from`
        if (x.Repo == from) return "present: same repository";
        if (s.Edges.TryGetValue((from, x.Repo), out var e)) return $"present: {e.Kind} reference in {e.Evidence}:{e.Line}";
        if (s.Referenced.Contains(x.Repo)) return "present: through a referenced repository";
        if (CodeLang.IsDotNet(x.Lang))
        {
            var proj = NearestProject(x.Path, s.Repos[x.Repo].Path);
            return proj != null ? $"needed: project reference to {proj} (or its package)" : "needed: a reference to the assembly that compiles this file";
        }
        return x.Lang == "python" ? $"needed: import from {s.Repos[x.Repo].Path} (add it to the path or install it as a package)"
            : $"needed: no reference exists; use from {s.Repos[x.Repo].Path} (copy or path reference)";
    }

    private static string? NearestProject(string file, string repoRoot)
    {
        try
        {
            for (var d = Path.GetDirectoryName(file); d != null && d.Length >= repoRoot.Length; d = Path.GetDirectoryName(d))
            {
                var p = Directory.EnumerateFiles(d, "*.*proj").FirstOrDefault(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase));
                if (p != null) return p;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Identical definitions in copies of a repository (a OneDrive copy, a clone) collapse to the best one.</summary>
    private List<CodeHit> Rank(IEnumerable<Raw> raws, Scope s, Dictionary<string, int> uses, int limit,
        Func<Raw, double> score, Func<Raw, string?>? verdict = null, Func<Raw, int>? verdictRank = null, bool relative = false)
    {
        // Nearness, use, tests and variables nudge the order. A need's scores are small shares, so there the nudge is a
        // proportion of the score (relative); added as is, it would decide the order by itself.
        double Order(Raw x)
        {
            var nudge = (3 - s.Tier(x.Repo)) * 0.05 + Math.Min(uses.GetValueOrDefault(x.Name.ToLowerInvariant()), 10) * 0.01
                        - (x.Test ? 0.1 : 0) - (x.Kind is "variable" or "field" ? 0.05 : 0);
            // by need, a routine the asker cannot call as it stands comes after one it can
            if (relative && Accessibility(x, s.From) != null) nudge -= 0.2;
            return relative ? score(x) * (1 + nudge) : score(x) + nudge;
        }
        // With a project-level `from`, what the asking project can already compile against comes first (owner
        // 2026-11-29); `needed` hits stay, as evidence for "extend" or "add a reference".
        return raws
            .GroupBy(x => (x.Name.ToLowerInvariant(), x.Kind, x.Qual, x.Sig, x.Lang))
            .Select(g =>
            {
                var best = g.OrderBy(x => s.Tier(x.Repo)).ThenBy(x => x.Test).ThenBy(x => x.Path.Length).First();
                return (best, copies: g.Select(x => x.Repo).Distinct().Count(), reference: ReferenceFor(best, s));
            })
            .OrderBy(t => verdictRank?.Invoke(t.best) ?? 0)
            .ThenBy(t => s.Graph != null && t.reference?.StartsWith("needed", StringComparison.Ordinal) == true ? 1 : 0)
            .ThenByDescending(t => Order(t.best))
            .ThenBy(t => t.best.Path, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.best.Line)
            .Take(limit)
            .Select(t => ToHit(t.best, s, uses, verdict?.Invoke(t.best), t.copies, score(t.best), t.reference))
            .ToList();
    }

    private static string Like(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    // ---------- queries (spec 3 Must 6) ----------

    /// <summary>Find a symbol by name or partial name: exact, then prefix, then contains, then fuzzy.</summary>
    public async Task<IReadOnlyList<CodeHit>> FindCodeAsync(string name, string? from = null, string? scope = null,
        string? kind = null, int limit = 20)
    {
        name = name.Trim();
        var last = name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;
        var n = last.ToLowerInvariant();
        await using var c = await _ds.OpenConnectionAsync();
        var s = await ScopeAsync(c, from, scope);
        await using var cmd = new NpgsqlCommand($@"
select {SymCols},
  (case when lower(s.name) = @n then 1.0 when lower(s.name) like @pfx then 0.8 when lower(s.name) like @sub then 0.6
       else similarity(lower(s.name), @n) * 0.6 end)::float8 as score
from code_symbol s join code_file f on f.id = s.file_id
where (lower(s.name) = @n or lower(s.name) like @sub or lower(s.name) % @n) and {InScope}
  and (@kind::text is null or s.kind = @kind) and (@qual::text is null or lower(s.qual) = @qual or lower(s.qual) like @qsfx)
order by score desc limit 400", c);
        cmd.Parameters.AddWithValue("n", n);
        cmd.Parameters.AddWithValue("pfx", Like(n) + "%");
        cmd.Parameters.AddWithValue("sub", "%" + Like(n) + "%");
        cmd.Parameters.AddWithValue("kind", (object?)kind ?? DBNull.Value);
        var qual = name.Contains('.') ? name[..name.LastIndexOf('.')].ToLowerInvariant() : null;
        cmd.Parameters.AddWithValue("qual", (object?)qual ?? DBNull.Value);
        cmd.Parameters.AddWithValue("qsfx", qual == null ? "" : "%." + Like(qual));
        AddFilter(cmd, s);
        var raws = new List<Raw>();
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
            {
                var sc = r.GetDouble(11);
                raws.Add(ReadRaw(r, sc, sc >= 1 ? "name" : sc >= 0.8 ? "name starts with" : sc >= 0.6 ? "name contains" : $"fuzzy name ({sc / 0.6:F2})"));
            }
        var uses = await UsesAsync(c, raws.Select(x => x.Name));
        return await NotedAsync(c, Rank(raws, s, uses, limit, x => x.Score));
    }

    /// <summary>Members of a type (and the type's own definitions), across partitions in scope.</summary>
    public async Task<IReadOnlyList<CodeHit>> MembersAsync(string type, string? from = null, string? scope = null, int limit = 200)
    {
        type = type.Trim();
        var last = (type.Contains('.') ? type[(type.LastIndexOf('.') + 1)..] : type).ToLowerInvariant();
        var qual = type.ToLowerInvariant();
        await using var c = await _ds.OpenConnectionAsync();
        var s = await ScopeAsync(c, from, scope);
        await using var cmd = new NpgsqlCommand($@"
select {SymCols}, (case when lower(s.container) = @t then 1.0 else 0.9 end)::float8
from code_symbol s join code_file f on f.id = s.file_id
where {InScope} and (
   (lower(s.container) = @t and (@dotted = false or lower(s.qual) = @q or lower(s.qual) like @qsfx))
   or (lower(s.name) = @t and s.kind in ('class','interface','struct','enum','record','module','type','trait')))
order by f.path, s.line limit 2000", c);
        cmd.Parameters.AddWithValue("t", last);
        cmd.Parameters.AddWithValue("q", qual);
        cmd.Parameters.AddWithValue("qsfx", "%." + Like(qual));
        cmd.Parameters.AddWithValue("dotted", type.Contains('.'));
        AddFilter(cmd, s);
        var raws = new List<Raw>();
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
            {
                raws.Add(ReadRaw(r, r.GetDouble(11), r.GetString(3).Equals(last, StringComparison.OrdinalIgnoreCase) ? "the type" : "member of " + last));
            }
        var uses = await UsesAsync(c, raws.Select(x => x.Name));
        // keep declaration order per file: types first, then members by line
        var members = raws.GroupBy(x => (x.Name.ToLowerInvariant(), x.Kind, x.Qual, x.Sig, x.Lang))
            .Select(g => (best: g.OrderBy(x => s.Tier(x.Repo)).ThenBy(x => x.Path.Length).First(), copies: g.Select(x => x.Repo).Distinct().Count()))
            .OrderBy(t => s.Tier(t.best.Repo)).ThenBy(t => t.best.Match == "the type" ? 0 : 1)
            .ThenBy(t => t.best.Path, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.best.Line)
            .Take(limit).Select(t => ToHit(t.best, s, uses, null, t.copies));
        return await NotedAsync(c, members, typesOnly: true);           // the note on the type, not repeated per member
    }

    /// <summary>
    /// Definition and references of a symbol. Syntax precision: a reference is a use of the same name (calls, type
    /// uses), not resolved to an overload or a type; the compiler-precise indexer narrows this for C#/VB.
    /// </summary>
    public async Task<RefsAnswer> RefsAsync(string symbol, string? from = null, string? scope = null, int limit = 200, bool testsOnly = false)
    {
        var name = symbol.Trim();
        var last = name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;
        var defs = await FindCodeAsync(name, from, scope, null, 50);
        defs = defs.Where(d => d.Symbol.Equals(last, StringComparison.OrdinalIgnoreCase)).ToList();
        await using var c = await _ds.OpenConnectionAsync();
        var s = await ScopeAsync(c, from, scope);
        var precise = await PreciseRefsAsync(c, s, defs, limit, testsOnly);
        if (precise != null) return precise with { Symbol = last };
        var byRepo = new Dictionary<string, int>();
        int total = 0;
        await using (var cmd = new NpgsqlCommand($@"
select f.repo_id, count(*) from code_ref r join code_file f on f.id = r.file_id
where lower(r.name) = @n and {InScope} and (@t = false or f.is_test) group by 1 order by 2 desc", c))
        {
            cmd.Parameters.AddWithValue("n", last.ToLowerInvariant());
            cmd.Parameters.AddWithValue("t", testsOnly);
            AddFilter(cmd, s);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) { var k = (int)r.GetInt64(1); byRepo[s.Repos[r.GetInt32(0)].Path] = k; total += k; }
        }
        var refs = new List<CodeRef>();
        await using (var cmd = new NpgsqlCommand($@"
select f.repo_id, f.path, r.line, f.is_test, f.restricted,
  (select s.name from code_symbol s where s.file_id = f.id and s.kind in ('method','function','constructor','property')
     and s.line <= r.line and s.end_line >= r.line order by s.line desc limit 1)
from code_ref r join code_file f on f.id = r.file_id
where lower(r.name) = @n and {InScope} and (@t = false or f.is_test)
order by f.is_test desc, f.path, r.line limit @lim", c))
        {
            cmd.Parameters.AddWithValue("n", last.ToLowerInvariant());
            cmd.Parameters.AddWithValue("t", testsOnly);
            cmd.Parameters.AddWithValue("lim", limit);
            AddFilter(cmd, s);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                refs.Add(new CodeRef(s.Repos[r.GetInt32(0)].Path, r.GetString(1), r.GetInt32(2), r.GetBoolean(3),
                    r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(4) ? null : r.GetString(4)));
        }
        var note = defs.Count > 1 && defs.Select(d => d.Container).Distinct().Count() > 1
            ? $"{defs.Count} definitions share this name; syntax-level references cannot tell them apart" : null;
        if (defs.Any(d => CodeLang.IsDotNet(d.Lang)))
            note = (note == null ? "" : note + "; ") + "no compiler-precise index for these C#/VB definitions yet (grepo code index)";
        return new RefsAnswer(last, "syntax (name match)", defs, total, byRepo, refs, note);
    }

    private const string Enclosing = @"(select s.name from code_symbol s where s.file_id = f.id and s.kind in ('method','function','constructor','property')
     and s.line <= {0} and s.end_line >= {0} order by s.line desc limit 1)";

    /// <summary>
    /// Compiler-precise references when every C#/VB definition found has a precise index: the exact uses of those
    /// symbols across repositories (overloads and same-named members elsewhere are not mixed in), plus name-matched
    /// uses in other languages. Null when there is nothing precise to say.
    /// </summary>
    private async Task<RefsAnswer?> PreciseRefsAsync(NpgsqlConnection c, Scope s, IReadOnlyList<CodeHit> defs, int limit, bool testsOnly)
    {
        var dotnet = defs.Where(d => CodeLang.IsDotNet(d.Lang)).ToList();
        if (dotnet.Count == 0) return null;
        var syms = new Dictionary<string, string>();
        foreach (var d in dotnet)
        {
            int before = syms.Count;
            await using var cmd = new NpgsqlCommand(@"
select x.symbol from code_xref x join code_file f on f.id = x.file_id where f.path = @p and x.line = @l and x.def", c);
            cmd.Parameters.AddWithValue("p", d.Path);
            cmd.Parameters.AddWithValue("l", d.Line);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var sym = r.GetString(0);
                var tail = ScipReader.TailName(sym);
                if (tail == d.Symbol || (d.Kind == "constructor" && tail is ".ctor" or ".cctor"))
                    syms[sym] = (d.Container != null ? d.Container + "." : "") + d.Symbol;
            }
            if (syms.Count == before) return null;                         // one definition without a precise index: say so via syntax
        }

        var rows = new List<CodeRef>();
        await using (var cmd = new NpgsqlCommand($@"
select distinct f.repo_id, f.path, x.line, f.is_test, f.restricted, {string.Format(Enclosing, "x.line")}, x.symbol
from code_xref x join code_file f on f.id = x.file_id
where x.symbol = any(@syms) and not x.def and {InScope} and (@t = false or f.is_test)
order by f.is_test desc, f.path, x.line limit 5000", c))
        {
            cmd.Parameters.Add(new NpgsqlParameter("syms", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = syms.Keys.ToArray() });
            cmd.Parameters.AddWithValue("t", testsOnly);
            AddFilter(cmd, s);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                rows.Add(new CodeRef(s.Repos[r.GetInt32(0)].Path, r.GetString(1), r.GetInt32(2), r.GetBoolean(3),
                    r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(4) ? null : r.GetString(4), "compiler", syms[r.GetString(6)]));
        }
        // By name where the compiler cannot answer: other languages, and C#/VB lines where the compiler emitted nothing
        // for this name (a project that does not fully compile in the workspace). A line where the compiler resolved the
        // name to something else is left out: that is the precision gained.
        // A C#/VB use can only be in the defining repository or one that references it (project, path or package,
        // directly or through others); other languages count only when the name also has a definition there.
        var name = dotnet[0].Symbol;
        var defRepos = s.Repos.Where(kv => dotnet.Any(d => d.Repo == kv.Value.Path)).Select(kv => kv.Key).ToHashSet();
        var canSee = CanSee(defRepos, s.Edges.Keys);
        bool otherLangs = defs.Any(d => !CodeLang.IsDotNet(d.Lang));
        await using (var cmd = new NpgsqlCommand($@"
select f.repo_id, f.path, r.line, f.is_test, f.restricted, {string.Format(Enclosing, "r.line")}, f.lang in ('csharp','vb'),
  exists (select 1 from code_xref x where x.file_id = f.id limit 1),
  (select cr.precise_commit is not null from code_repo cr where cr.id = f.repo_id)
from code_ref r join code_file f on f.id = r.file_id
where r.name = @n and {InScope} and (@t = false or f.is_test)
  and ((f.lang in ('csharp','vb') and f.repo_id = any(@see)
        and not exists (select 1 from code_xref x where x.file_id = f.id and x.line = r.line and strpos(x.symbol, @n) > 0))
       or (@other and f.lang not in ('csharp','vb')))
order by f.path, r.line limit 2000", c))
        {
            cmd.Parameters.AddWithValue("n", name);
            cmd.Parameters.AddWithValue("t", testsOnly);
            cmd.Parameters.AddWithValue("other", otherLangs);
            cmd.Parameters.Add(new NpgsqlParameter("see", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = canSee.ToArray() });
            AddFilter(cmd, s);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                rows.Add(new CodeRef(s.Repos[r.GetInt32(0)].Path, r.GetString(1), r.GetInt32(2), r.GetBoolean(3),
                    r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(4) ? null : r.GetString(4),
                    !r.GetBoolean(6) ? "syntax" : r.GetBoolean(7) ? "syntax (unresolved by compiler)"
                    : !r.IsDBNull(8) && r.GetBoolean(8) ? "syntax (file in no compiled project)" : "syntax (no compiler index yet)"));
        }
        var byRepo = rows.GroupBy(x => x.Repo).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count());
        bool mixed = rows.Any(x => x.Precision != "compiler");
        var staleRepos = s.Repos.Where(kv => dotnet.Any(d => d.Repo == kv.Value.Path) && s.Stale(kv.Key)).Select(kv => kv.Value.Path).ToList();
        string? note = staleRepos.Count > 0 ? $"repository moved since indexed: {string.Join(", ", staleRepos)}" : null;
        if (syms.Values.Distinct().Count() > 1) note = (note == null ? "" : note + "; ") + "several definitions: each reference names the one it uses (of)";
        return new RefsAnswer("", mixed ? "compiler (C#/VB) + name match where the compiler could not resolve" : "compiler (C#/VB)",
            defs, rows.Count, byRepo, rows.Take(limit).ToList(), note);
    }

    /// <summary>Tests that exercise a symbol: test files that reference it, with the enclosing test method.</summary>
    public Task<RefsAnswer> TestsForAsync(string symbol, string? from = null, string? scope = null, int limit = 200) =>
        RefsAsync(symbol, from, scope, limit, testsOnly: true);

    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "to", "of", "for", "in", "on", "and", "or", "by", "with", "from", "at", "is", "as", "into",
        "this", "that", "it", "be", "get", "set", "do", "my", "we", "i", "need", "want", "some", "new", "using", "use",
        "which", "what", "where", "there", "already", "something", "like", "can", "should", "would", "will",
    };

    private static string[] Tokens(string text) =>
        CodeWords.Stems(text).Where(t => !Stop.Contains(t) && t.Length >= 2).Distinct().ToArray();

    /// <summary>
    /// "Is there already something like this" (spec 3 Must 6, rule 1a). Given a planned member name (and optionally its
    /// signature) or a capability in words, returns the closest existing symbols, each with a verdict:
    /// adopt (same name, compatible parameters), extend (close: add an overload, a member or an extension to the
    /// container), or build (nothing close). Test code is never a candidate.
    /// </summary>
    public async Task<SimilarAnswer> SimilarAsync(string? name, string? signature, string? need, string? from = null,
        string? scope = null, int limit = 10)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(need))
            return await SimilarOneAsync(name, signature, need, from, scope, limit);
        // Both given: a name alone matches name words only ("ToPsi" misses the MeasurementUnits Pressure type), the need
        // alone misses an exact name. Both searches, merged: the better verdict first, then the higher score.
        var byName = await SimilarOneAsync(name, signature, null, from, scope, limit);
        var byNeed = await SimilarOneAsync(null, null, need, from, scope, limit);
        static int VR(string? v) => v switch { "adopt" => 0, "extend" => 1, "check" => 2, _ => 3 };
        var merged = byName.Candidates.Concat(byNeed.Candidates)
            .GroupBy(h => (h.Path, h.Line, h.Symbol))
            .Select(g => g.OrderBy(h => VR(h.Verdict)).ThenByDescending(h => h.Score).First())
            .OrderBy(h => VR(h.Verdict)).ThenByDescending(h => h.Score).Take(limit).ToList();
        if (merged.Count == 0) return byName;
        var top = byName.Candidates.Contains(merged[0]) ? byName : byNeed;
        return new SimilarAnswer(merged[0].Verdict ?? top.Verdict, top.Why, merged, top.From);
    }

    private async Task<SimilarAnswer> SimilarOneAsync(string? name, string? signature, string? need, string? from,
        string? scope, int limit)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(need)) throw new ArgumentException("give a planned name or a need");
        bool byName = !string.IsNullOrWhiteSpace(name);
        var text = byName ? name!.Trim() : need!.Trim();
        var last = byName && text.Contains('.') ? text[(text.LastIndexOf('.') + 1)..] : text;
        var n = last.ToLowerInvariant();
        var toks = Tokens(last);
        if (toks.Length == 0) toks = CodeWords.Stems(last);
        int? wantParams = ParamCount(signature);

        await using var c = await _ds.OpenConnectionAsync();
        var s = await ScopeAsync(c, from, scope);
        var raws = new List<Raw>();
        if (byName)
        {
            await using var cmd = new NpgsqlCommand($@"
select {SymCols}, similarity(lower(s.name), @n)::float8,
  cardinality(array(select unnest(s.words) intersect select unnest(@toks))), s.words, s.summary
from code_symbol s join code_file f on f.id = s.file_id
where (s.words && @toks or lower(s.name) = @n or lower(s.name) % @n) and {InScope} and not f.is_test
  and s.kind not in {NotAnswers}
order by 13 desc, 12 desc limit 600", c);
            cmd.Parameters.AddWithValue("n", n);
            cmd.Parameters.Add(new NpgsqlParameter("toks", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = toks });
            AddFilter(cmd, s);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                raws.Add(ReadRaw(r, r.GetDouble(11), "", r.GetInt32(12), r.GetFieldValue<string[]>(13))
                    with { Summary = r.IsDBNull(14) ? null : r.GetString(14) });
        }
        else raws = await ByNeedAsync(c, toks, s, 200);

        // score: by name, the better of word overlap (Jaccard over content words) and trigram similarity; by need, how
        // well the definition's words match the need's (ByNeedAsync).
        double Score(Raw x)
        {
            if (!byName) return x.Score;
            if (x.Name.Equals(last, StringComparison.OrdinalIgnoreCase)) return 1.0;
            var mine = x.Words!.Where(w => !Stop.Contains(w)).ToHashSet();
            var inter = mine.Intersect(toks).Count();
            var union = mine.Union(toks).Count();
            return Math.Max(union == 0 ? 0 : (double)inter / union, x.Score);
        }
        // the share of the need's words in the symbol's name, type or file: the only ground for adopt or extend
        double InName(Raw x)
        {
            var bag = x.Words!.Concat(CodeWords.Stems(x.Container ?? "")).Concat(CodeWords.Stems(Path.GetFileNameWithoutExtension(x.Path))).ToHashSet();
            return (double)toks.Count(bag.Contains) / toks.Length;
        }
        string Verdict(Raw x)
        {
            string v;
            if (byName && x.Name.Equals(last, StringComparison.OrdinalIgnoreCase))
                v = wantParams == null || ParamCount(x.Sig) == null || ParamCount(x.Sig) == wantParams ? "adopt" : "extend";
            else if (byName) v = Score(x) >= 0.5 ? "extend" : "build";
            else if (InName(x) is var share && share >= 1.0 && toks.Length >= 2) v = "adopt";
            // "check": described like the need, but nothing in its name says so: read it before writing a new one
            else v = share >= 0.5 ? "extend" : x.Overlap >= Math.Min(2, toks.Length) ? "check" : "build";
            // a match the caller cannot reach is not adoptable as is: expose it (or wrap it) = extend
            return v == "adopt" && Hidden(x) != null ? "extend" : v;
        }
        string? Hidden(Raw x) => Accessibility(x, s.From);
        // by need the match score orders (only a name holding every word goes first): a half-matching name says less
        int VRank(Raw x) => Verdict(x) switch { "adopt" => 0, "extend" when byName => 1, "check" when byName => 2, _ => byName ? 3 : 1 };
        var uses = await UsesAsync(c, raws.Select(x => x.Name));
        var scored = raws.Select(x => x with { Match = Why(x) }).ToList();
        string Why(Raw x)
        {
            var v = Verdict(x);
            var where = x.Container != null ? $" in {x.Container}" : "";
            return v switch
            {
                "adopt" when byName => wantParams != null ? $"same name and parameter count{where}" : $"same name{where}",
                "adopt" => $"all words of the need ({string.Join(", ", toks)}) in its name, type or file{where}",
                "extend" when Hidden(x) is { } h && (Score(x) >= 1.0 || byName && x.Name.Equals(last, StringComparison.OrdinalIgnoreCase)) =>
                    $"matches, but it is {h}: make it accessible (or add a public wrapper in {x.Container ?? Path.GetFileName(x.Path)}) rather than a copy",
                "extend" when byName && x.Name.Equals(last, StringComparison.OrdinalIgnoreCase) =>
                    $"same name, different parameters ({ParamCount(x.Sig)} vs {wantParams}): add an overload to {x.Container ?? "its file"}",
                "check" => $"its words match the need ({Score(x):F2}): read it before writing a new one{where}",
                "extend" => $"close ({(byName ? Score(x) : InName(x)):F2}): extend {x.Container ?? Path.GetFileName(x.Path)} (overload, member or extension method) rather than a new copy",
                _ => $"weak ({Score(x):F2})",
            };
        }
        var hits = await NotedAsync(c, Rank(scored, s, uses, limit, Score, Verdict, VRank, relative: !byName));
        string verdict, why;
        if (hits.Count == 0) { verdict = "build"; why = "nothing in scope shares a word with it"; }
        else
        {
            verdict = hits[0].Verdict!;
            why = verdict switch
            {
                "adopt" => $"use {hits[0].Container ?? ""}{(hits[0].Container != null ? "." : "")}{hits[0].Symbol} ({hits[0].Path}:{hits[0].Line}); {hits[0].Reference ?? "reference: give --from to check"}",
                "extend" => $"extend {hits[0].Container ?? hits[0].Symbol} ({hits[0].Path}:{hits[0].Line}) instead of writing a new one",
                "check" => $"read {hits[0].Container ?? ""}{(hits[0].Container != null ? "." : "")}{hits[0].Symbol} ({hits[0].Path}:{hits[0].Line}) and the other candidates before writing a new one",
                _ => $"nothing close; the best match is {hits[0].Symbol} at {hits[0].Score:F2}",
            };
        }
        return new SimilarAnswer(verdict, why, hits, s.FromPath);
    }

    /// <summary>
    /// Why a definition cannot be called from the caller's code, from its signature line: private (any caller outside
    /// its type), internal or protected (another repository, which is another assembly). Python: a leading underscore.
    /// Null when it is reachable or the signature says nothing.
    /// </summary>
    private static string? Accessibility(Raw x, int? from)
    {
        if (x.Lang == "python") return x.Name.StartsWith('_') && !x.Name.StartsWith("__") ? "private by convention (leading underscore)" : null;
        if (!CodeLang.IsDotNet(x.Lang) || x.Sig == null) return null;
        var head = x.Sig;
        var at = head.IndexOf(x.Name, StringComparison.Ordinal);
        if (at > 0) head = head[..at];
        var words = head.Split(new[] { ' ', '	', '(' }, StringSplitOptions.RemoveEmptyEntries).Select(w => w.ToLowerInvariant()).ToHashSet();
        if (words.Contains("public")) return null;
        if (words.Contains("private")) return "private";
        if ((words.Contains("internal") || words.Contains("friend") || words.Contains("protected")) && x.Repo != from)
            return words.Contains("protected") ? "protected" : "internal to its assembly";
        return null;
    }

    /// <summary>Parameter count from a signature line ("(double kpa, string unit)" → 2); null when it has none.</summary>
    public static int? ParamCount(string? sig)
    {
        if (string.IsNullOrWhiteSpace(sig)) return null;
        int open = sig.IndexOf('(');
        if (open < 0) return null;
        int depth = 0, count = 0; bool any = false;
        for (int i = open; i < sig.Length; i++)
        {
            var ch = sig[i];
            if (ch is '(' or '<' or '[' or '{') { depth++; continue; }
            if (ch is ')' or '>' or ']' or '}') { depth--; if (depth == 0) return any ? count + 1 : 0; continue; }
            if (depth == 1 && ch == ',') count++;
            else if (depth >= 1 && !char.IsWhiteSpace(ch)) any = true;
        }
        return null;                                                                  // signature runs past the line
    }

    /// <summary>"Where does the code already name this phrase or id": words of a request matched to identifiers.</summary>
    public async Task<IReadOnlyList<CodeHit>> PhrasesAsync(string text, string? from = null, string? scope = null, int limit = 30)
    {
        var toks = Tokens(text).Where(t => t.Length >= 3 || t.Any(char.IsDigit)).ToArray();
        if (toks.Length == 0) return Array.Empty<CodeHit>();
        await using var c = await _ds.OpenConnectionAsync();
        var s = await ScopeAsync(c, from, scope ?? (from == null ? "all" : "repo"));
        await using var cmd = new NpgsqlCommand($@"
select {SymCols}, 0.0::float8, cardinality(array(select unnest(s.words) intersect select unnest(@toks))), s.words
from code_symbol s join code_file f on f.id = s.file_id
where s.words && @toks and {InScope}
order by 13 desc, cardinality(s.words) limit 800", c);
        cmd.Parameters.Add(new NpgsqlParameter("toks", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = toks });
        AddFilter(cmd, s);
        var raws = new List<Raw>();
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
            {
                var words = r.GetFieldValue<string[]>(13);
                var matched = toks.Where(words.Contains).ToArray();
                raws.Add(ReadRaw(r, (double)matched.Length / toks.Length + 0.2 * matched.Length / Math.Max(words.Length, 1),
                    "names: " + string.Join(", ", matched), matched.Length, words));
            }
        var uses = await UsesAsync(c, raws.Select(x => x.Name));
        return await NotedAsync(c, Rank(raws, s, uses, limit, x => x.Score));
    }
}

/// <summary>Word stems of identifiers and requests, so "reader", "reading" and "read" meet (plain suffix rules).</summary>
public static class CodeWords
{
    public static string[] Stems(string text) =>
        Words.Split(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Stem).Distinct().ToArray();

    public static string Stem(string w)
    {
        if (w.Length > 5 && w.EndsWith("ing")) return w[..^3];
        if (w.Length > 4 && w.EndsWith("ies")) return w[..^3] + "y";
        if (w.Length > 4 && (w.EndsWith("er") || w.EndsWith("ed"))) return w[..^2];
        if (w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss") && !w.EndsWith("us") && !w.EndsWith("is")) return w[..^1];
        return w;
    }
}
