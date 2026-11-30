using Npgsql;

namespace Grepo.Core.Store;

/// <summary>The words `grepo bench` asks about, sampled from this catalog (same sample every run: fixed seed).</summary>
public sealed record BenchTerms(IReadOnlyList<string> FileWords, IReadOnlyList<string> Symbols, IReadOnlyList<string> Methods,
    IReadOnlyList<string> DocWords, IReadOnlyList<string> ColumnWords, IReadOnlyList<string> DocPaths);

public sealed partial class CatalogStore
{
    /// <summary>
    /// Typical agent questions for the speed bench (spec 4q): file-name words, type and method names, words from document
    /// titles and spreadsheet labels. Sampled with a fixed seed so runs compare; nothing is written.
    /// </summary>
    public async Task<BenchTerms> BenchTermsAsync(int each = 10)
    {
        await using var c = await _ds.OpenConnectionAsync();
        await using (var seed = new NpgsqlCommand("select setseed(0.42)", c)) await seed.ExecuteNonQueryAsync();
        async Task<List<string>> Q(string sql)
        {
            var l = new List<string>();
            await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 120 };
            cmd.Parameters.AddWithValue("n", each);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) if (!r.IsDBNull(0)) l.Add(r.GetString(0));
            return l;
        }
        // tablesample keeps each draw cheap on large tables; the order by random() after it uses the seed
        var files = await Q(@"select w from (select distinct lower(substring(name from '^([A-Za-z]{5,})')) w from entry tablesample system (2)
  where not is_dir) x where w is not null order by w limit 200");
        var symbols = await Q("select name from (select distinct name from code_symbol where kind in ('class', 'interface', 'struct', 'record') and length(name) > 5) x order by name limit 400");
        var methods = await Q("select name from (select distinct name from code_symbol where kind = 'method' and length(name) > 6) x order by name limit 400");
        var docWords = await Q(@"select w from (select distinct lower(w) w from doc, regexp_split_to_table(coalesce(title, ''), '[^A-Za-z]+') w
  where length(w) >= 6) x order by w limit 400");
        var cols = await Q(@"select w from (select distinct lower(w) w from data_profile, regexp_split_to_table(names, '[^A-Za-z]+') w
  where length(w) >= 5) x order by w limit 400");
        var docs = await Q("select path from doc where err is null and chars > 0 order by path limit 2000");
        var rnd = new Random(42);
        List<string> Pick(List<string> l, int n) => l.OrderBy(_ => rnd.Next()).Take(n).ToList();
        return new BenchTerms(Pick(files, each), Pick(symbols, each), Pick(methods, each), Pick(docWords, each), Pick(cols, each),
            Pick(docs, 400));
    }
}
