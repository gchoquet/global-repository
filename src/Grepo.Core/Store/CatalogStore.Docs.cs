using System.Diagnostics;
using Grepo.Core.Code;
using Grepo.Core.Content;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

public sealed record DocsRefresh(int Candidates, int Read, int Unchanged, int Removed, int Errors, int TimedOut, long Chars, double Seconds);

/// <summary>A document found by its text (spec 2b): where, what it is, why it matched, and the passage around the match.</summary>
public sealed record DocHit(string Path, string? Title, string? Format, int Pages, string? Restricted, string Match,
    string? Snippet, IReadOnlyList<string> Headings, int SameText, double Score, string? Status = null, bool Master = false);

/// <summary>An unmarked file holding passages of a restricted document (spec 3g, bleed).</summary>
public sealed record RestrictedTextHit(string Path, int Shared, string Source, string SourceRestriction, IReadOnlyList<string> Sample);

/// <summary>
/// Phase 5, documents: title, headings and text of .docx/.pptx/.pdf/.md/.txt on the primary roots, searchable by phrase
/// (PostgreSQL full text, english configuration), a text fingerprint for "same text", and passage fingerprints for
/// finding restricted text outside its marked folders. Read only what the catalog may read: full layer, not cloud-only,
/// not secrets. Restricted documents are read like any other (spec 3g: a handling marking, not access control).
/// </summary>
public sealed partial class CatalogStore
{
    public const int ChunkChars = 4000, ChunkOverlap = 200;   // as AgentLab's chunk_text: fixed size with overlap
    public static readonly TimeSpan DocTimeout = TimeSpan.FromMinutes(2);

    private const string DocsSchemaSql = @"
create table if not exists doc(
  path text primary key, size bigint not null, mtime timestamptz not null, version int not null,
  title text, author text, modified_by text, headings text[], pages int not null default 0, chars int not null default 0,
  truncated boolean not null default false, err text, text_fp text, passages bigint[],
  indexed_at timestamptz not null default now());
create index if not exists doc_text_fp on doc(text_fp) where text_fp is not null;
create index if not exists doc_passages on doc using gin(passages);
create table if not exists doc_chunk(
  path text not null references doc(path) on delete cascade, seq int not null, body text not null,
  tsv tsvector generated always as (to_tsvector('english', body)) stored, primary key (path, seq));
create index if not exists doc_chunk_tsv on doc_chunk using gin(tsv);
alter table doc add column if not exists title_tsv tsvector generated always as (to_tsvector('english', coalesce(title, ''))) stored;
-- each document's distinct words (from its chunks): which documents hold a common word, without reading 240,000 chunks
alter table doc add column if not exists lexemes text[];
create index if not exists doc_lexemes on doc using gin(lexemes);";

    private static readonly string[] DocExts = DocExtractor.Extensions.ToArray();

    /// <summary>
    /// Fills doc.lexemes (each document's distinct words) for documents read before it existed, 200 at a time, gated
    /// between batches; documents read from now on get it when they are written.
    /// </summary>
    public async Task<int> FillDocWordsAsync(Action<string>? log = null, Func<CancellationToken, Task>? gate = null, CancellationToken ct = default)
    {
        int total = 0;
        await using var c = await _ds.OpenConnectionAsync(ct);
        while (true)
        {
            if (gate != null) await gate(ct);
            await using var cmd = new NpgsqlCommand(@"
with b as (select path from doc where lexemes is null limit 200 for update skip locked)
update doc d set lexemes = coalesce((select array_agg(distinct x) from doc_chunk ch, unnest(tsvector_to_array(ch.tsv)) x
  where ch.path = d.path), '{}') from b where d.path = b.path", c) { CommandTimeout = 600 };
            int n = await cmd.ExecuteNonQueryAsync(ct);
            if (n == 0) break;
            total += n;
            if (total % 2000 < 200) log?.Invoke($"document words: {total} filled");
        }
        return total;
    }

    /// <summary>
    /// Reads every document whose size, time or extractor version changed since it was last read (see
    /// <see cref="ReadChangedAsync{T}"/>: batches saved one at a time, resumable, gated, low priority).
    /// </summary>
    public async Task<DocsRefresh> RefreshDocsAsync(Action<string>? log = null, int parallel = 3,
        Func<CancellationToken, Task>? gate = null, CancellationToken ct = default, string? under = null, bool background = false)
    {
        int errors = 0; long chars = 0;
        await FillDocWordsAsync(log, gate, ct);
        var r = await ReadChangedAsync("documents", "doc", DocExts, DocExtractor.Version, DocExtractor.Extract,
            new DocText(null, null, null, Array.Empty<string>(), "", 0, false, "timeout", null, Array.Empty<long>()),
            async (c, rows, token) =>
            {
                await WriteDocsAsync(c, rows, token);
                errors += rows.Count(x => x.Value.Err != null && x.Value.Text.Length == 0);
                chars += rows.Sum(x => (long)x.Value.Text.Length);
            }, log, parallel, gate, ct, under, background);
        return new DocsRefresh(r.Candidates, r.Read, r.Unchanged, r.Removed, errors, r.TimedOut, chars, r.Seconds);
    }

    private static async Task WriteDocsAsync(NpgsqlConnection c, (string Path, long Size, DateTime Mtime, DocText Value)[] rows, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var cmd = new NpgsqlCommand("delete from doc where path = any(@p)", c, tx))
        {
            cmd.Parameters.AddWithValue("p", rows.Select(r => r.Path).ToArray());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var w = await c.BeginBinaryImportAsync(
            "copy doc(path, size, mtime, version, title, author, modified_by, headings, pages, chars, truncated, err, text_fp, passages) from stdin (format binary)", ct))
        {
            foreach (var (path, size, mtime, d) in rows)
            {
                await w.StartRowAsync(ct);
                await w.WriteAsync(path, NpgsqlDbType.Text, ct);
                await w.WriteAsync(size, NpgsqlDbType.Bigint, ct);
                await w.WriteAsync(mtime, NpgsqlDbType.TimestampTz, ct);
                await w.WriteAsync(DocExtractor.Version, NpgsqlDbType.Integer, ct);
                await Nullable(w, d.Title, ct); await Nullable(w, d.Author, ct); await Nullable(w, d.ModifiedBy, ct);
                await w.WriteAsync(d.Headings.Select(Redact.Line).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await w.WriteAsync(d.Pages, NpgsqlDbType.Integer, ct);
                await w.WriteAsync(d.Text.Length, NpgsqlDbType.Integer, ct);
                await w.WriteAsync(d.Truncated, NpgsqlDbType.Boolean, ct);
                await Nullable(w, d.Err, ct); await Nullable(w, d.TextFp, ct);
                await w.WriteAsync(d.Passages, NpgsqlDbType.Array | NpgsqlDbType.Bigint, ct);
            }
            await w.CompleteAsync(ct);
        }
        await using (var w = await c.BeginBinaryImportAsync("copy doc_chunk(path, seq, body) from stdin (format binary)", ct))
        {
            foreach (var (path, _, _, d) in rows)
            {
                if (d.Text.Length == 0) continue;
                // stored text is redacted line by line (spec 3g: a password in an excerpt is stored as [redacted])
                var text = string.Join('\n', d.Text.Split('\n').Select(Redact.Line));
                int seq = 0;
                foreach (var chunk in Chunks(text))
                {
                    await w.StartRowAsync(ct);
                    await w.WriteAsync(path, NpgsqlDbType.Text, ct);
                    await w.WriteAsync(seq++, NpgsqlDbType.Integer, ct);
                    await w.WriteAsync(chunk.Replace("\0", ""), NpgsqlDbType.Text, ct);
                }
            }
            await w.CompleteAsync(ct);
        }
        await using (var cmd = new NpgsqlCommand(@"update doc d set lexemes = coalesce((select array_agg(distinct x)
  from doc_chunk ch, unnest(tsvector_to_array(ch.tsv)) x where ch.path = d.path), '{}') where d.path = any(@p)", c, tx))
        {
            cmd.Parameters.AddWithValue("p", rows.Select(r => r.Path).ToArray());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task Nullable(NpgsqlBinaryImporter w, string? v, CancellationToken ct)
    {
        if (v == null) await w.WriteNullAsync(ct); else await w.WriteAsync(v.Replace("\0", ""), NpgsqlDbType.Text, ct);
    }

    /// <summary>Fixed-size pieces with overlap (a phrase across a boundary is still whole in one), cut at a space when one is near.</summary>
    public static IEnumerable<string> Chunks(string text, int size = ChunkChars, int overlap = ChunkOverlap)
    {
        int start = 0;
        while (start < text.Length)
        {
            int end = Math.Min(text.Length, start + size);
            if (end < text.Length)
            {
                int sp = text.LastIndexOfAny(new[] { ' ', '\n' }, end - 1, Math.Min(200, end - start));
                if (sp > start + overlap) end = sp;
                else if (char.IsHighSurrogate(text[end - 1])) end--;      // never split a surrogate pair
            }
            yield return text[start..end];
            if (end >= text.Length) break;
            start = Math.Max(start + 1, end - overlap);
            if (start < text.Length && char.IsLowSurrogate(text[start])) start++;   // nor start inside one
        }
    }

    /// <summary>
    /// Documents containing a phrase (spec 2b). Plain words are matched as a phrase first, then, to fill the list, as
    /// all words anywhere in the document; quotes, "or" and "-word" use web-search syntax. Restricted results carry their
    /// marking (spec 3g).
    /// </summary>
    public async Task<IReadOnlyList<DocHit>> DocsAsync(string query, string? under = null, int limit = 20)
    {
        query = query.Trim();
        if (query.Length == 0) throw new ArgumentException("give words or a phrase to find in documents");
        bool web = query.Contains('"') || query.Contains(" or ", StringComparison.OrdinalIgnoreCase) || query.Contains(" -");
        await using var c = await _ds.OpenConnectionAsync();
        var hits = new List<DocHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Speed (spec 4q, measured 2026-11-29): ranking reads each matching chunk's word list (about 3.4 KB, stored out of
        // line), so a common word ("pipeline": 240,000 of 407,000 chunks) took 5.7 s. Which documents hold the words comes
        // from the index alone. Up to CommonChunks matching chunks are ranked exactly; above that, a pool of documents is
        // chosen from each document's stored distinct words (doc.lexemes): title matches first, then the most recently
        // changed, and only their chunks are ranked.
        // The 4,000-character text is read for the shown results only.
        const int CommonChunks = 5_000, PoolTitled = 15, PoolRecent = 30;
        var words = web ? "websearch_to_tsquery" : "plainto_tsquery";
        const string Filters = "(@u::text is null or starts_with(lower(ch.path), lower(@u))) and not (ch.path = any(@seen))";
        const string DocFilters = "(@u::text is null or starts_with(lower(d.path), lower(@u))) and not (d.path = any(@seen))";
        foreach (var (fn, why) in web ? new[] { ("websearch_to_tsquery", "words or phrase") }
                                      : new[] { ("phraseto_tsquery", "the phrase"), ("plainto_tsquery", "all the words, not together") })
        {
            if (hits.Count >= limit) break;
            await using var tx = await c.BeginTransactionAsync();
            await using (var off = new NpgsqlCommand("set local enable_seqscan = off", c, tx)) await off.ExecuteNonQueryAsync();
            void P(NpgsqlCommand cmd)
            {
                cmd.Parameters.AddWithValue("q", query);
                cmd.Parameters.AddWithValue("u", NpgsqlDbType.Text, (object?)under?.TrimEnd(Path.DirectorySeparatorChar) ?? DBNull.Value);
                cmd.Parameters.AddWithValue("seen", seen.ToArray());
                cmd.Parameters.AddWithValue("n", limit - hits.Count);
            }
            long matching;
            await using (var count = new NpgsqlCommand($@"select count(*) from (select 1 from doc_chunk ch
where ch.tsv @@ {words}('english', @q) and {Filters} limit {CommonChunks + 1}) x", c, tx))
            {
                P(count);
                matching = (long)(await count.ExecuteScalarAsync())!;
            }
            if (matching == 0) { await tx.CommitAsync(); continue; }
            bool common = matching > CommonChunks;
            await using var cmd = new NpgsqlCommand($@"
with q as (select {fn}('english', @q) tq),
{(common ? $@"ql as (select tsvector_to_array(to_tsvector('english', @q)) w),
pool as materialized (
  (select d.path from doc d, q, ql where d.lexemes {(web ? "&&" : "@>")} ql.w and d.title_tsv @@ q.tq and {DocFilters}
   order by ts_rank(d.title_tsv, q.tq) desc, d.mtime desc limit {PoolTitled})
  union
  (select d.path from doc d, ql where d.lexemes {(web ? "&&" : "@>")} ql.w and {DocFilters} order by d.mtime desc limit {PoolRecent})),
best as (
  select b.* from pool cross join lateral (
    select ch.path, ch.seq, ts_rank(ch.tsv, q.tq) rank from doc_chunk ch, q
    where ch.path = pool.path and ch.tsv @@ q.tq order by rank desc limit 1) b)," : $@"
best as (
  select distinct on (ch.path) ch.path, ch.seq, ts_rank(ch.tsv, q.tq) rank
  from doc_chunk ch, q where ch.tsv @@ q.tq and {Filters}
  order by ch.path, rank desc),")}
top as (select * from best order by rank desc limit @n)
select t.path, d.title, e.format, d.pages, e.restricted_suggested, t.rank,
  ts_headline('english', b.body, q.tq, 'MaxWords=30, MinWords=12, MaxFragments=2, FragmentDelimiter="" … ""'),
  coalesce(d.headings[1:5], '{{}}'),
  (select count(*) from doc o where o.text_fp = d.text_fp and o.path <> d.path)
from top t join doc_chunk b on b.path = t.path and b.seq = t.seq join doc d on d.path = t.path left join entry e on e.path = t.path, q
order by t.rank desc", c, tx) { CommandTimeout = 120 };
            P(cmd);
            var how = "contains " + why + (common ? $" (common words, in more than {CommonChunks:N0} passages: title matches first, then the most recent documents)" : "");
            await using (var r = await cmd.ExecuteReaderAsync())
                while (await r.ReadAsync())
                {
                    var path = r.GetString(0);
                    if (!seen.Add(path)) continue;
                    var restricted = r.IsDBNull(4) ? null : r.GetString(4);
                    hits.Add(new DocHit(path, r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3),
                        restricted, how + (restricted != null ? "; " + Marking(restricted) : ""),
                        r.IsDBNull(6) ? null : r.GetString(6), r.GetFieldValue<string[]>(7), (int)r.GetInt64(8), Math.Round(r.GetFloat(5), 4)));
                }
            await tx.CommitAsync();
        }
        var marks = await LiveMarkingsAsync();
        return marks.Any ? hits.Select(h => marks.For(h.Path) is var e && e.Any
                ? h with { Status = e.Status, Master = e.Master, Match = h.Match + "; " + MarkingNote(e) } : h)
            .OrderBy(h => h.Status != null && LowStatuses.Contains(h.Status) ? 1 : 0).ToList() : hits;
    }

    /// <summary>
    /// Unmarked documents that hold passages of a restricted document (spec 3g, bleed): sentences of 60+ characters shared
    /// with a restricted document. A passage found in more than <paramref name="commonAbove"/> distinct texts is boilerplate
    /// (a disclaimer, a standard paragraph) and does not count; copies of one text count once.
    /// </summary>
    public async Task<IReadOnlyList<RestrictedTextHit>> RestrictedTextOutsideAsync(int minShared = 2, int commonAbove = 5, int limit = 100)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
with r as (
  select d.path, d.passages, e.restricted_suggested how from doc d join entry e on e.path = d.path
  where e.restricted_suggested is not null and e.restricted_suggested <> 'secrets' and cardinality(d.passages) > 0),
rh as (select distinct unnest(passages) h from r),
rarr as (select array_agg(h) a from rh),
cand as (select d.path, d.passages, coalesce(d.text_fp, d.path) txt from doc d, rarr where d.passages && rarr.a),
freq as (select x.h, count(distinct cand.txt) n from cand, unnest(cand.passages) x(h) join rh on rh.h = x.h group by x.h),
rare as (select array_agg(h) a from freq where n <= @common),
u as (
  select cand.path, array(select unnest(cand.passages) intersect select unnest(rare.a)) shared
  from cand join entry e on e.path = cand.path, rare
  where e.restricted_suggested is null and cand.passages && rare.a)
select u.path, cardinality(u.shared), src.path, src.how
from u cross join lateral (
  select r.path, r.how, cardinality(array(select unnest(r.passages) intersect select unnest(u.shared))) k
  from r where r.passages && u.shared order by k desc limit 1) src
where cardinality(u.shared) >= @min
order by 2 desc limit @n", c) { CommandTimeout = 600 };
        cmd.Parameters.AddWithValue("common", commonAbove);
        cmd.Parameters.AddWithValue("min", minShared);
        cmd.Parameters.AddWithValue("n", limit);
        var hits = new List<RestrictedTextHit>();
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                hits.Add(new RestrictedTextHit(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), Array.Empty<string>()));
        return hits;
    }
}
