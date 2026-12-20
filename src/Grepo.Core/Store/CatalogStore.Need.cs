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
select {SymCols}, best.score, best.matched, s.words, coalesce(s.summary, '[AI] ' || s.description)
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

    /// <summary>The comment and search words of the definitions of the files a notes pass read, written in batches.</summary>
    private sealed class SymbolRows
    {
        private readonly List<(long File, int Line, string Name, string Kind, string? Summary, string[] Terms, string? Key)> _rows = new();

        public void Add(long file, string path, string lang, IEnumerable<FileNote.Def> defs, string[] lines)
        {
            foreach (var d in defs.DistinctBy(d => (d.Line, d.Name, d.Kind)))
            {
                if (d.Kind is "variable" or "field" or "module" or "namespace" or "constant" or "macro") continue;
                var summary = SymbolText.Summary(lines, d.Line, lang);
                var key = lines.Length > 0 && SymbolText.Describable(lang, d.Name, d.Kind, d.Signature)
                    ? SymbolText.DescriptionKey(lang, summary, SymbolText.Body(lines, d.Line, d.EndLine)) : null;
                _rows.Add((file, d.Line, d.Name, d.Kind, summary, SearchTerms(d.Name, d.Container, path, summary), key));
            }
        }

        public async Task WriteAsync(NpgsqlConnection c, CancellationToken ct)
        {
            foreach (var batch in _rows.Chunk(2000))
            {
                // the word lists differ in length, so each travels as one space-separated string
                await using var cmd = new NpgsqlCommand(@"
update code_symbol s set summary = u.summary, terms = string_to_array(u.terms, ' '), desc_key = u.key, description = null
from unnest(@f, @l, @n, @k, @s, @t, @d) as u(file_id, line, name, kind, summary, terms, key)
where s.file_id = u.file_id and s.line = u.line and s.name = u.name and s.kind = u.kind", c);
                cmd.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = batch.Select(r => r.File).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("l", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = batch.Select(r => r.Line).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => r.Name).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => r.Kind).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => (object?)r.Summary ?? DBNull.Value).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => string.Join(' ', r.Terms)).ToArray() });
                cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(r => (object?)r.Key ?? DBNull.Value).ToArray() });
                await cmd.ExecuteNonQueryAsync(ct);
                // descriptions written earlier for this same code (a re-parsed or moved file) come back with it
                await ApplyDescriptionsAsync(c, batch.Select(r => r.Key).OfType<string>().ToArray(), ct);
            }
        }
    }
}
