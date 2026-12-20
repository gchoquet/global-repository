using Grepo.Core.Code;
using Grepo.Core.Scope;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

public sealed partial class CatalogStore
{
    /// <summary>Files larger than this have their definitions' text read only this far.</summary>
    private const int MaxSymbolTextBytes = 1024 * 1024;

    /// <summary>A need is cut to this many distinct words (a task sentence rarely has more than 30).</summary>
    private const int MaxNeedWords = 48;

    /// <summary>Definitions a need can be answered with: things that can be called or used as a type.</summary>
    private const string NotAnswers = "('variable','field','module','namespace','constant','macro')";

    /// <summary>The words a definition is indexed under, repeats kept; name words count <see cref="SymbolText.NameWeight"/> times.</summary>
    public static string[] SearchTerms(string name, string? container, string path, string? summary, string? description = null)
    {
        static IEnumerable<string> All(string? text) => string.IsNullOrEmpty(text) ? Array.Empty<string>()
            : Words.Split(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(CodeWords.Stem)
                .Where(t => t.Length >= 2 && t.Length <= 40 && !Stop.Contains(t));
        var own = All(name).ToList();
        var terms = new List<string>();
        for (int i = 0; i < SymbolText.NameWeight; i++) terms.AddRange(own);
        terms.AddRange(All(container));
        terms.AddRange(All(System.IO.Path.GetFileNameWithoutExtension(path)));
        terms.AddRange(All(summary));
        terms.AddRange(All(description));
        return terms.ToArray();
    }

    /// <summary>
    /// Definitions whose words match the need's, best first (BM25 over <see cref="SearchTerms"/>: a word found in few
    /// definitions counts for more, and a long description does not win by being long). The score is the share of the
    /// best possible for these words, 0..1. No model and no network: one query.
    /// </summary>
    private async Task<List<Raw>> ByNeedAsync(NpgsqlConnection c, string[] toks, Scope s, int take)
    {
        // One column per word, written out: unnesting arrays of counts for 50,000 rows cost several times the search itself.
        if (toks.Length > MaxNeedWords) toks = toks[..MaxNeedWords];
        var n = Enumerable.Range(0, toks.Length).ToArray();
        string Join(Func<int, string> each, string by = ", ") => string.Join(by, n.Select(each));
        await using var cmd = new NpgsqlCommand($@"
with cand as materialized (
  select s.ctid as row_id, f.id as file_id, cardinality(s.terms) as len, {Join(i => $"cardinality(s.terms) - cardinality(array_remove(s.terms, @t{i})) as t{i}")}
  from code_symbol s join code_file f on f.id = s.file_id
  where s.terms && @toks and {InScope} and not f.is_test and s.kind not in {NotAnswers}
), seen as (
  select count(*) as rows, avg(len)::float8 as len, {Join(i => $"count(*) filter (where t{i} > 0) as d{i}")} from cand
), idf as (
  select len, {Join(i => $"ln(1 + (greatest(reltuples, rows, 1) - d{i} + 0.5) / (d{i} + 0.5))::float8 as w{i}")}
  from seen, pg_class where pg_class.oid = 'code_symbol'::regclass
), best as (
  select row_id, file_id,
    ({Join(i => $"w{i} * t{i} / (t{i} + 1.2 * (0.25 + 0.75 * cand.len / idf.len))", " + ")}) / ({Join(i => $"w{i}", " + ")}) as score,
    {Join(i => $"(t{i} > 0)::int", " + ")} as matched
  from cand, idf order by score desc limit @take
)
select {SymCols}, best.score, best.matched, s.words, coalesce(s.summary, case when s.description is null then null when s.desc_stale then '[AI, outdated] ' || s.description else '[AI] ' || s.description end)
from best join code_symbol s on s.ctid = best.row_id join code_file f on f.id = best.file_id
order by best.score desc", c);
        cmd.Parameters.Add(new NpgsqlParameter("toks", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = toks });
        foreach (var i in n) cmd.Parameters.AddWithValue("t" + i, toks[i]);
        cmd.Parameters.AddWithValue("take", take);
        AddFilter(cmd, s);
        var raws = new List<Raw>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            raws.Add(ReadRaw(r, r.GetDouble(11), "", r.GetInt32(12), r.IsDBNull(13) ? Array.Empty<string>() : r.GetFieldValue<string[]>(13))
                with { Summary = r.IsDBNull(14) ? null : r.GetString(14) });
        return raws;
    }

    private sealed record DescState(string DescKey, string SigHash, string BodyHash, string? Description, bool Stale);

    /// <summary>The comment, search words and description state of the definitions of the files a notes pass read.</summary>
    private sealed class SymbolRows
    {
        private sealed record Row(long File, string Path, int Line, string Name, string Kind, string? Container, string? Summary,
            string? Key, string? Ident, string? SigHash, string? BodyHash);
        private readonly List<Row> _rows = new();

        public void Add(long file, string path, string lang, IEnumerable<FileNote.Def> defs, string[] lines)
        {
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var d in defs.DistinctBy(d => (d.Line, d.Name, d.Kind)).OrderBy(d => d.Line))
            {
                if (d.Kind is "variable" or "field" or "module" or "namespace" or "constant" or "macro") continue;
                var summary = SymbolText.Summary(lines, d.Line, lang);
                if (lines.Length == 0 || !SymbolText.Describable(lang, d.Name, d.Kind, d.Signature))
                { _rows.Add(new Row(file, path, d.Line, d.Name, d.Kind, d.Container, summary, null, null, null, null)); continue; }
                var body = SymbolText.Body(lines, d.Line, d.EndLine);
                var named = $"{d.Container}.{d.Name}.{d.Kind}";                    // the nth of this name in the file keeps overloads apart
                seen[named] = seen.GetValueOrDefault(named) + 1;
                _rows.Add(new Row(file, path, d.Line, d.Name, d.Kind, d.Container, summary, SymbolText.DescriptionKey(lang, summary, body),
                    named + "#" + seen[named], SymbolText.SignatureHash(lang, d.Signature, summary), SymbolText.BodyHash(lang, body)));
            }
        }

        public async Task<DescriptionCheck> WriteAsync(NpgsqlConnection c, CancellationToken ct)
        {
            // what was described before for these files, and for these exact codes
            var states = new Dictionary<(string, string), DescState>();
            var known = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var batch in _rows.Where(r => r.Ident != null).Select(r => r.Path).Distinct().Chunk(2000))
                await using (var cmd = new NpgsqlCommand("select path, ident, desc_key, sig_hash, body_hash, description, stale from code_desc_state where path = any(@p)", c))
                {
                    cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch });
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                        states[(r.GetString(0), r.GetString(1))] = new DescState(r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetBoolean(6));
                }
            foreach (var batch in _rows.Select(r => r.Key).OfType<string>().Distinct().Chunk(2000))
                await using (var cmd = new NpgsqlCommand("select key, description from code_desc where key = any(@k)", c))
                {
                    cmd.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch });
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct)) known[r.GetString(0)] = r.GetString(1);
                }

            int unchanged = 0, restamped = 0, outdated = 0, stillOutdated = 0, fresh = 0, reused = 0, waiting = 0;
            var rows = new List<(Row Row, string? Description, bool Stale, string[] Terms)>();
            var newStates = new List<(Row Row, string? Description, bool Stale)>();
            foreach (var r in _rows)
            {
                string? description = null; bool stale = false;
                if (r.Ident != null)
                {
                    states.TryGetValue((r.Path, r.Ident), out var was);
                    if (known.TryGetValue(r.Key!, out var byCode))
                    {
                        (description, stale) = (byCode, false);                    // this very code has been described
                        if (was?.DescKey == r.Key) unchanged++; else reused++;
                    }
                    else if (was == null) { fresh++; }                                 // never seen before: queued
                    else if (was.Description == null) { waiting++; }                // seen, still without a description (queued, or not describable here)
                    else if (was.SigHash == r.SigHash)
                    {
                        (description, stale) = (was.Description, was.Stale);       // only the body changed: still true
                        if (was.BodyHash != r.BodyHash) restamped++; else unchanged++;
                    }
                    else
                    {
                        (description, stale) = (was.Description, true);            // the signature or the comment changed
                        if (was.Stale) stillOutdated++; else outdated++;
                    }
                    newStates.Add((r, description, stale));
                }
                rows.Add((r, description, stale, SearchTerms(r.Name, r.Container, r.Path, r.Summary, description)));
            }

            foreach (var batch in rows.Chunk(2000))
            {
                // the word lists differ in length, so each travels as one space-separated string
                await using var cmd = new NpgsqlCommand(@"
update code_symbol s set summary = u.summary, terms = string_to_array(u.terms, ' '), desc_key = u.key, description = u.d, desc_stale = u.stale
from unnest(@f, @l, @n, @k, @s, @t, @d, @e, @x) as u(file_id, line, name, kind, summary, terms, key, d, stale)
where s.file_id = u.file_id and s.line = u.line and s.name = u.name and s.kind = u.kind", c);
                cmd.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = batch.Select(r => r.Row.File).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("l", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = batch.Select(r => r.Row.Line).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => r.Row.Name).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => r.Row.Kind).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => (object?)r.Row.Summary ?? DBNull.Value).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => string.Join(' ', r.Terms)).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => (object?)r.Row.Key ?? DBNull.Value).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => (object?)r.Description ?? DBNull.Value).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("x", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = batch.Select(r => r.Stale).ToArray() });
                await cmd.ExecuteNonQueryAsync(ct);
            }
            foreach (var batch in newStates.Chunk(2000))
            {
                await using var cmd = new NpgsqlCommand(@"
insert into code_desc_state(path, ident, desc_key, sig_hash, body_hash, description, stale)
select * from unnest(@p, @i, @k, @g, @b, @d, @x)
on conflict (path, ident) do update set desc_key = excluded.desc_key, sig_hash = excluded.sig_hash, body_hash = excluded.body_hash,
  description = excluded.description, stale = excluded.stale, made_at = case when excluded.description is not distinct from code_desc_state.description then code_desc_state.made_at else now() end", c);
                cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => r.Row.Path).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("i", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => r.Row.Ident!).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => r.Row.Key!).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("g", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => r.Row.SigHash!).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("b", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => r.Row.BodyHash!).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => (object?)r.Description ?? DBNull.Value).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("x", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = batch.Select(r => r.Stale).ToArray() });
                await cmd.ExecuteNonQueryAsync(ct);
            }

            // definitions that are gone from the files read, and files that are gone
            int removed;
            var paths = _rows.Select(r => r.Path).Distinct().ToArray();
            await using (var cmd = new NpgsqlCommand(@"
delete from code_desc_state s where s.path = any(@p) and not exists (
  select 1 from unnest(@pp, @ii) as u(p, i) where u.p = s.path and u.i = s.ident)", c))
            {
                cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = paths });
                cmd.Parameters.Add(new NpgsqlParameter("pp", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = newStates.Select(r => r.Row.Path).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("ii", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = newStates.Select(r => r.Row.Ident!).ToArray() });
                removed = await cmd.ExecuteNonQueryAsync(ct);
            }
            await using (var cmd = new NpgsqlCommand("delete from code_desc_state s where not exists (select 1 from code_file f where f.path = s.path)", c))
                removed += await cmd.ExecuteNonQueryAsync(ct);
            return new DescriptionCheck(unchanged, restamped, outdated, stillOutdated, fresh, reused, removed, waiting);
        }
    }
}
