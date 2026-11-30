using System.Diagnostics;
using System.Text.Json;
using Grepo.Core.Content;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

public sealed record ContentRefresh(int Candidates, int Read, int Unchanged, int Removed, int TimedOut, double Seconds);

public sealed record DataRefresh(int Candidates, int Read, int Unchanged, int Removed, int Errors, int TimedOut, int Sheets, double Seconds);

/// <summary>A spreadsheet or CSV found by its columns or sheet names: what it holds, never its values (spec 4d).</summary>
public sealed record DataHit(string Path, string? Restricted, string Match, IReadOnlyList<SheetProfile> Sheets, IReadOnlyList<string> NamedRanges,
    string? Summary = null, string? Status = null, bool Master = false);

/// <summary>
/// Phase 5 content passes (documents, spreadsheets): one incremental loop for both. A file is read again only when its
/// size, time or reader version changed; batches are saved one at a time, so a stop resumes at the next batch (spec 3e);
/// <c>gate</c> is where the background refresh yields. Only what the catalog may read is read: primary roots, full
/// layer, not cloud-only, not secrets, not Office lock files (~$).
/// </summary>
public sealed partial class CatalogStore
{
    public static readonly TimeSpan ContentTimeout = TimeSpan.FromMinutes(2);

    private async Task<ContentRefresh> ReadChangedAsync<T>(string what, string table, string[] exts, int version,
        Func<string, T> read, T timedOut, Func<NpgsqlConnection, (string Path, long Size, DateTime Mtime, T Value)[], CancellationToken, Task> save,
        Action<string>? log, int parallel, Func<CancellationToken, Task>? gate, CancellationToken ct, string? under, bool background)
    {
        var sw = Stopwatch.StartNew();
        // background (the watcher): Windows background mode, very-low I/O and CPU, which a busy machine starves almost
        // completely (measured 17x slower); a run the user started and waits for goes at below-normal priority instead
        using var low = background ? new LowPriority() : null;
        if (!background) try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
        var u = (object?)under?.TrimEnd('\\') ?? DBNull.Value;
        await using var c = await _ds.OpenConnectionAsync(ct);
        var want = new Dictionary<string, (long Size, DateTime Mtime)>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand(@"
select e.path, e.size, e.mtime from entry e join root_role rr on rr.id = e.root_id and rr.role = 'primary'
where not e.is_dir and e.layer = 'full' and not e.cloud_only and coalesce(e.restricted_suggested, '') <> 'secrets'
  and lower(e.ext) = any(@x) and e.name not like '~$%' and (@u::text is null or starts_with(lower(e.path), lower(@u)))", c))
        {
            cmd.Parameters.AddWithValue("x", exts);
            cmd.Parameters.AddWithValue("u", NpgsqlDbType.Text, u);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) want[r.GetString(0)] = (r.GetInt64(1), r.GetDateTime(2));
        }
        var have = new Dictionary<string, (long Size, DateTime Mtime, int Version)>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand($"select path, size, mtime, version from {table} where @u::text is null or starts_with(lower(path), lower(@u))", c))
        {
            cmd.Parameters.AddWithValue("u", NpgsqlDbType.Text, u);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) have[r.GetString(0)] = (r.GetInt64(1), r.GetDateTime(2), r.GetInt32(3));
        }
        var gone = have.Keys.Where(p => !want.ContainsKey(p)).ToArray();
        if (gone.Length > 0)
            await using (var cmd = new NpgsqlCommand($"delete from {table} where path = any(@p)", c))
            {
                cmd.Parameters.AddWithValue("p", gone);
                await cmd.ExecuteNonQueryAsync(ct);
            }
        var todo = want.Where(kv => !(have.TryGetValue(kv.Key, out var h) && h.Size == kv.Value.Size
                                      && Math.Abs((h.Mtime - kv.Value.Mtime).TotalMilliseconds) < 1 && h.Version == version))
            .Select(kv => (Path: kv.Key, kv.Value.Size, kv.Value.Mtime)).OrderBy(t => t.Path, StringComparer.Ordinal).ToList();
        log?.Invoke($"{what}: {want.Count:N0} readable, {todo.Count:N0} to read, {gone.Length:N0} gone");
        int done = 0, slow = 0;
        foreach (var batch in todo.Chunk(40))
        {
            if (gate != null) await gate(ct);
            var results = new (string Path, long Size, DateTime Mtime, T Value)[batch.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, batch.Length), new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct },
                async (i, token) =>
                {
                    var t = batch[i];
                    T v;
                    try { v = await Task.Run(() => read(t.Path), token).WaitAsync(ContentTimeout, token); }
                    catch (TimeoutException) { v = timedOut; Interlocked.Increment(ref slow); }
                    results[i] = (t.Path, t.Size, t.Mtime, v);
                });
            await save(c, results, ct);
            done += results.Length;
            if (done % 1000 < batch.Length) log?.Invoke($"  {what}: {done:N0}/{todo.Count:N0} read ({sw.Elapsed.TotalMinutes:F1} min)");
        }
        return new ContentRefresh(want.Count, done, want.Count - todo.Count, gone.Length, slow, Math.Round(sw.Elapsed.TotalSeconds, 1));
    }

    // ---------- spreadsheets and CSV (spec 4d) ----------

    private const string DataSchemaSql = @"
create table if not exists data_profile(
  path text primary key, size bigint not null, mtime timestamptz not null, version int not null,
  sheets jsonb not null, named_ranges text[], err text, names text not null default '',
  tsv tsvector generated always as (to_tsvector('english', names)) stored,
  indexed_at timestamptz not null default now());
create index if not exists data_profile_tsv on data_profile using gin(tsv);
alter table data_profile add column if not exists title text;
alter table data_profile add column if not exists summary text;
alter table data_profile add column if not exists summary_quality text;
alter table data_profile add column if not exists ai_summary text;
alter table data_profile add column if not exists ai_model text;
alter table data_profile add column if not exists ai_at timestamptz;";

    private static readonly string[] DataExts = SheetProfiler.Extensions.Concat(DbProfiler.SqliteExtensions).ToArray();
    private const int DataVersion = SheetProfiler.Version * 100 + DbProfiler.Version;   // either reader changing re-reads
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    /// <summary>Profiles every spreadsheet and CSV whose size, time or profiler version changed (as documents).</summary>
    public async Task<DataRefresh> RefreshDataAsync(Action<string>? log = null, int parallel = 3,
        Func<CancellationToken, Task>? gate = null, CancellationToken ct = default, string? under = null, bool background = false)
    {
        int errors = 0, sheets = 0;
        var r = await ReadChangedAsync("spreadsheets and databases", "data_profile", DataExts, DataVersion,
            path => DbProfiler.SqliteExtensions.Contains(Path.GetExtension(path)) ? DbProfiler.Sqlite(path) : SheetProfiler.Profile(path),
            new DataProfile(Array.Empty<SheetProfile>(), Array.Empty<string>(), "timeout"),
            async (c, rows, token) =>
            {
                await using var tx = await c.BeginTransactionAsync(token);
                await using (var del = new NpgsqlCommand("delete from data_profile where path = any(@p)", c, tx))
                {
                    del.Parameters.AddWithValue("p", rows.Select(x => x.Path).ToArray());
                    await del.ExecuteNonQueryAsync(token);
                }
                await using (var w = await c.BeginBinaryImportAsync(
                    "copy data_profile(path, size, mtime, version, sheets, named_ranges, err, names, title, summary, summary_quality) from stdin (format binary)", token))
                {
                    foreach (var (path, size, mtime, p) in rows)
                    {
                        await w.StartRowAsync(token);
                        await w.WriteAsync(path, NpgsqlDbType.Text, token);
                        await w.WriteAsync(size, NpgsqlDbType.Bigint, token);
                        await w.WriteAsync(mtime, NpgsqlDbType.TimestampTz, token);
                        await w.WriteAsync(DataVersion, NpgsqlDbType.Integer, token);
                        await w.WriteAsync(JsonSerializer.Serialize(p.Sheets, WebJson).Replace("\\u0000", ""), NpgsqlDbType.Jsonb, token);
                        await w.WriteAsync(p.NamedRanges.Select(Clean).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, token);
                        await Nullable(w, p.Err, token);
                        // what the search matches: sheet names, column names and units, named ranges (no values)
                        var names = string.Join('\n', p.Sheets.SelectMany(s => s.Columns.Select(col => col.Name).Prepend(s.Name)).Concat(p.NamedRanges));
                        await w.WriteAsync(Clean(names), NpgsqlDbType.Text, token);
                        await Nullable(w, p.Title is null ? null : Clean(p.Title), token);
                        await Nullable(w, p.Summary is null ? null : Clean(p.Summary), token);
                        await Nullable(w, p.SummaryQuality, token);
                    }
                    await w.CompleteAsync(token);
                }
                await tx.CommitAsync(token);
                errors += rows.Count(x => x.Value.Err != null);
                sheets += rows.Sum(x => x.Value.Sheets.Count);
            }, log, parallel, gate, ct, under, background);
        return new DataRefresh(r.Candidates, r.Read, r.Unchanged, r.Removed, errors, r.TimedOut, sheets, r.Seconds);
    }

    private static string Clean(string s) => DocExtractor.Wellformed(s);

    public sealed record AiPass(int Written, int Unclear, int Left, string StoppedBecause, double Seconds);

    /// <summary>
    /// Option B (owner 2026-11-29): for spreadsheets whose own title and labels do not say what they are for (summary
    /// quality "weak"), a sentence from the local model, newest files first, within <paramref name="budget"/> and only
    /// while the GPU is idle (checked every few files); stops the moment it is not. Each file is asked once, and again
    /// only after it changes (a re-profile clears the answer). The model gets names and labels, never values.
    /// </summary>
    public async Task<AiPass> SummariseSpreadsheetsAsync(LocalModel model, TimeSpan budget, Action<string>? log = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        int written = 0, unclear = 0;
        string why = "nothing left to summarise";
        await using var c = await _ds.OpenConnectionAsync(ct);
        var todo = new List<(string Path, string? Title, string? Summary, string Sheets)>();
        await using (var cmd = new NpgsqlCommand(@"select path, title, summary, sheets::text from data_profile
where summary_quality = 'weak' and ai_at is null and err is null and path not like 'postgresql://%'
order by mtime desc limit 500", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                todo.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3)));
        for (int i = 0; i < todo.Count; i++)
        {
            if (sw.Elapsed > budget) { why = "time budget used"; break; }
            if (i % 10 == 0)
            {
                // our own last answer keeps the GPU busy for a moment: let it settle before asking whether anyone else is
                if (i > 0) await Task.Delay(2000, ct);
                if (!await LocalModel.GpuIdleAsync(ct)) { why = "the GPU is busy"; break; }
                if (await model.OtherModelLoadedAsync(ct) is { } other) { why = $"another program is using the local model server ({other})"; break; }
            }
            var (path, title, summary, sheetsJson) = todo[i];
            var facts = SpreadsheetFacts(path, title, summary, sheetsJson);
            string? sentence;
            try { sentence = await model.SpreadsheetPurposeAsync(facts, ct); }
            catch (HttpRequestException e) { why = "the local model stopped answering: " + e.Message; break; }
            await using var up = new NpgsqlCommand("update data_profile set ai_summary = @s, ai_model = @m, ai_at = now() where path = @p", c);
            up.Parameters.AddWithValue("s", NpgsqlDbType.Text, (object?)sentence ?? DBNull.Value);
            up.Parameters.AddWithValue("m", model.Model);
            up.Parameters.AddWithValue("p", path);
            await up.ExecuteNonQueryAsync(ct);
            if (sentence == null) unclear++; else written++;
        }
        int left;
        await using (var cnt = new NpgsqlCommand("select count(*) from data_profile where summary_quality = 'weak' and ai_at is null and err is null and path not like 'postgresql://%'", c))
            left = (int)(long)(await cnt.ExecuteScalarAsync(ct))!;
        log?.Invoke($"spreadsheet purposes ({model.Model}): {written} written, {unclear} unclear, {left} left; stopped: {why}");
        return new AiPass(written, unclear, left, why, Math.Round(sw.Elapsed.TotalSeconds, 1));
    }

    /// <summary>What the model is told: names and labels only (file, folder, title, sheets with their column headers, the
    /// summary's input and result labels), never a cell value.</summary>
    public static string SpreadsheetFacts(string path, string? title, string? summary, string sheetsJson)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("File: ").AppendLine(Path.GetFileName(path));
        sb.Append("Folder: ").AppendLine(Path.GetFileName(Path.GetDirectoryName(path) ?? ""));
        if (title != null) sb.Append("Title: ").AppendLine(title);
        var sheets = JsonSerializer.Deserialize<List<SheetProfile>>(sheetsJson, WebJson) ?? new();
        foreach (var sh in sheets.Take(5))
        {
            var cols = sh.Columns.Where(col => !col.Name.StartsWith("column ", StringComparison.Ordinal)).Select(col => col.Name).Take(12).ToList();
            sb.Append("Sheet ").Append(sh.Name.Length > 0 ? sh.Name : "1").Append($" ({sh.Rows:N0} rows)");
            if (cols.Count > 0) sb.Append(": columns ").Append(string.Join(", ", cols));
            sb.AppendLine();
        }
        if (summary != null && (summary.Contains("inputs:", StringComparison.Ordinal) || summary.Contains("results:", StringComparison.Ordinal)))
            sb.Append("Calculator labels: ").AppendLine(summary[(summary.IndexOf("calculator", StringComparison.Ordinal) is var k and >= 0 ? k : 0)..]);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// The local PostgreSQL server's databases, profiled from their system catalogs (spec 4p): no table is read and no
    /// credential is stored (the catalog's own login and pgpass). Each is stored as "postgresql://host:port/name"; one the
    /// login may not open is kept with its error ("no access"), so granting access later fills it in on the next pass.
    /// The catalog's own database and templates are skipped.
    /// </summary>
    public async Task<DataRefresh> RefreshServerDatabasesAsync(Action<string>? log = null, CancellationToken ct = default, bool onlyIfReadable = false)
    {
        if (onlyIfReadable)   // the watcher: no connection attempts every 30 minutes until access is granted (they fill the server log)
            await using (var c0 = await _ds.OpenConnectionAsync(ct))
            await using (var any = new NpgsqlCommand("select exists (select 1 from data_profile where path like 'postgresql://%' and err is null)", c0))
                if (!(bool)(await any.ExecuteScalarAsync(ct))!) return new DataRefresh(0, 0, 0, 0, 0, 0, 0, 0);
        var sw = Stopwatch.StartNew();
        var csb = new NpgsqlConnectionStringBuilder(_ds.ConnectionString) { Pooling = false, Timeout = 5 };
        var names = new List<string>();
        await using (var c = await _ds.OpenConnectionAsync(ct))
        await using (var cmd = new NpgsqlCommand("select datname from pg_database where not datistemplate and datallowconn and datname <> current_database() order by 1", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) names.Add(r.GetString(0));
        int read = 0, errors = 0, sheets = 0;
        await using var w0 = await _ds.OpenConnectionAsync(ct);
        foreach (var db in names)
        {
            ct.ThrowIfCancellationRequested();
            var profile = await DbProfiler.PostgresAsync(new NpgsqlConnectionStringBuilder(csb.ConnectionString) { Database = db }.ConnectionString, ct);
            if (profile.Err?.Contains("pg_hba.conf", StringComparison.Ordinal) == true || profile.Err?.Contains("password", StringComparison.OrdinalIgnoreCase) == true)
                profile = profile with { Err = "no access for the catalog's login (" + profile.Err + ")" };
            var key = $"postgresql://{csb.Host}:{csb.Port}/{db}";
            var names2 = string.Join('\n', profile.Sheets.SelectMany(t => t.Columns.Select(col => col.Name).Prepend(t.Name)).Prepend(db));
            await using var cmd = new NpgsqlCommand(@"insert into data_profile(path, size, mtime, version, sheets, named_ranges, err, names)
values (@p, 0, now(), @v, @s::jsonb, '{}', @e, @n)
on conflict (path) do update set mtime = now(), version = excluded.version, sheets = excluded.sheets, err = excluded.err, names = excluded.names, indexed_at = now()", w0);
            cmd.Parameters.AddWithValue("p", key);
            cmd.Parameters.AddWithValue("v", DataVersion);
            cmd.Parameters.AddWithValue("s", JsonSerializer.Serialize(profile.Sheets, WebJson));
            cmd.Parameters.AddWithValue("e", NpgsqlDbType.Text, (object?)profile.Err ?? DBNull.Value);
            cmd.Parameters.AddWithValue("n", Clean(names2));
            await cmd.ExecuteNonQueryAsync(ct);
            read++;
            if (profile.Err != null) errors++;
            sheets += profile.Sheets.Count;
        }
        await using (var del = new NpgsqlCommand("delete from data_profile where path like @prefix and not (substring(path from length(@prefix)) = any(@names))", w0))
        {
            del.Parameters.AddWithValue("prefix", $"postgresql://{csb.Host}:{csb.Port}/%");
            del.Parameters.AddWithValue("names", names.ToArray());
            var gone = await del.ExecuteNonQueryAsync(ct);
            log?.Invoke($"databases: {read} on the local PostgreSQL server, {read - errors} profiled ({sheets} tables), {errors} not readable, {gone} gone");
            return new DataRefresh(names.Count, read, 0, gone, errors, 0, sheets, Math.Round(sw.Elapsed.TotalSeconds, 1));
        }
    }

    /// <summary>
    /// Spreadsheets and CSV files whose sheets, columns or named ranges name the words ("wall thickness", "burst
    /// pressure psig"): the profile of each (sheets, header row, columns with types and units, row counts), never values.
    /// </summary>
    public async Task<IReadOnlyList<DataHit>> DataAsync(string query, string? under = null, int limit = 20)
    {
        query = query.Trim();
        if (query.Length == 0) throw new ArgumentException("give column or sheet words to find");
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
with q as (select plainto_tsquery('english', @q) tq)
select d.path, e.restricted_suggested, d.sheets::text, coalesce(d.named_ranges, '{}'), ts_rank(d.tsv, q.tq) rank,
  coalesce(d.ai_summary || ' [AI]', d.summary)
from data_profile d join q on d.tsv @@ q.tq left join entry e on e.path = d.path
where (@u::text is null or starts_with(lower(d.path), lower(@u)))
order by rank desc, d.mtime desc limit @n", c);
        cmd.Parameters.AddWithValue("q", query);
        cmd.Parameters.AddWithValue("u", NpgsqlDbType.Text, (object?)under?.TrimEnd('\\') ?? DBNull.Value);
        cmd.Parameters.AddWithValue("n", limit);
        var hits = new List<DataHit>();
        var words = CodeWordsOf(query);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var sheets = JsonSerializer.Deserialize<List<SheetProfile>>(r.GetString(2), WebJson) ?? new();
            var restricted = r.IsDBNull(1) ? null : r.GetString(1);
            var named = sheets.SelectMany(s => s.Columns.Select(col => col.Name).Prepend(s.Name))
                .Where(n => words.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase))).Distinct().Take(5).ToList();
            hits.Add(new DataHit(r.GetString(0), restricted,
                (named.Count > 0 ? "names " + string.Join(", ", named.Select(n => $"'{n}'")) : "matches the words")
                + (restricted != null ? "; " + Marking(restricted) : ""), sheets, r.GetFieldValue<string[]>(3),
                r.IsDBNull(5) ? null : r.GetString(5)));
        }
        var marks = await LiveMarkingsAsync();
        return marks.Any ? hits.Select(h => marks.For(h.Path) is var e && e.Any
            ? h with { Status = e.Status, Master = e.Master, Match = h.Match + "; " + MarkingNote(e) } : h).ToList() : hits;
    }

    private static string[] CodeWordsOf(string q) =>
        q.Split(new[] { ' ', ',', ';', '(', ')', '[', ']' }, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 2).ToArray();
}
