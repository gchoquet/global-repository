using System.Text.Json;
using Grepo.Core.Code;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

/// <summary>What an export found: requests written, and definitions of restricted files left out.</summary>
public sealed record DescribeExport(int Requests, int RestrictedLeftOut, int RestrictedIncluded);

public sealed record DescribeImport(int Descriptions, int Definitions, int Unusable);

public sealed partial class CatalogStore
{
    private static readonly JsonSerializerOptions Lines = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// The definitions under <paramref name="under"/> that have no description yet, one JSON line each
    /// ({"id","system","user"}) for a model running on this machine; <see cref="ImportDescriptionsAsync"/> reads the
    /// answers. grepo sends nothing itself. A restricted file's code is left out unless asked for: the request file
    /// holds code, so it is as restricted as what is in it.
    /// </summary>
    public async Task<DescribeExport> ExportDescriptionsAsync(string under, TextWriter to, bool includeRestricted = false,
        int limit = int.MaxValue, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(under).TrimEnd('\\');
        var todo = new List<(string Key, string Path, int Line, int End, string? Container, string? Summary, string? Restricted)>();
        await using (var c = await _ds.OpenConnectionAsync(ct))
        await using (var cmd = new NpgsqlCommand(@"
select distinct on (s.desc_key) s.desc_key, f.path, s.line, s.end_line, s.container, s.summary, f.restricted
from code_symbol s join code_file f on f.id = s.file_id
where s.desc_key is not null and s.description is null and not f.is_test and starts_with(lower(f.path), lower(@u) || '\')
order by s.desc_key, f.path, s.line", c))
        {
            cmd.Parameters.AddWithValue("u", full);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                todo.Add((r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6)));
        }
        int written = 0, left = 0, included = 0;
        var files = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var x in todo.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Line))
        {
            if (written >= limit) break;
            var restricted = x.Restricted != null;
            if (restricted && !includeRestricted) { left++; continue; }
            if (!files.TryGetValue(x.Path, out var lines))
            {
                try { lines = File.ReadAllLines(x.Path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { lines = Array.Empty<string>(); }
                files[x.Path] = lines;
            }
            var body = SymbolText.Body(lines, x.Line, x.End);
            if (body.Length == 0) continue;
            var user = $"File: {Path.GetFileName(x.Path)}\nInside: {x.Container}\nDocumentation comment: {x.Summary}\nCode:\n{body}";
            await to.WriteLineAsync(JsonSerializer.Serialize(new { Id = x.Key, System = SymbolText.DescribePrompt, User = user }, Lines));
            written++;
            if (restricted) included++;
        }
        return new DescribeExport(written, left, included);
    }

    /// <summary>Stores a model's answers (JSON lines {"id","text"}) and adds their words to the definitions they describe.</summary>
    public async Task<DescribeImport> ImportDescriptionsAsync(TextReader answers, string? model = null, CancellationToken ct = default)
    {
        var got = new Dictionary<string, string>(StringComparer.Ordinal);
        int unusable = 0;
        while (await answers.ReadLineAsync(ct) is { } line)
        {
            if (line.Trim().Length == 0) continue;
            string? id = null, text = null;
            try
            {
                using var j = JsonDocument.Parse(line);
                if (j.RootElement.TryGetProperty("id", out var i)) id = i.GetString();
                if (j.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) text = t.GetString();
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
            if (id != null && SymbolText.CleanDescription(text) is { } d) got[id] = d;
            else unusable++;
        }
        await using var c = await _ds.OpenConnectionAsync(ct);
        int definitions = 0;
        foreach (var batch in got.Chunk(2000))
        {
            var keys = batch.Select(kv => kv.Key).ToArray();
            await using (var cmd = new NpgsqlCommand(@"
insert into code_desc(key, description, model) select u.k, u.d, @m from unnest(@k, @d) as u(k, d)
on conflict (key) do update set description = excluded.description, model = excluded.model, made_at = now()", c))
            {
                cmd.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = keys });
                cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(kv => kv.Value).ToArray() });
                cmd.Parameters.AddWithValue("m", (object?)model ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            definitions += await ApplyDescriptionsAsync(c, keys, ct);
        }
        return new DescribeImport(got.Count, definitions, unusable);
    }

    /// <summary>Puts stored descriptions on the definitions with these keys that have none, and adds their words.</summary>
    private static async Task<int> ApplyDescriptionsAsync(NpgsqlConnection c, string[] keys, CancellationToken ct)
    {
        if (keys.Length == 0) return 0;
        var rows = new List<(string Key, string Description)>();
        await using (var cmd = new NpgsqlCommand("select key, description from code_desc where key = any(@k)", c))
        {
            cmd.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = keys });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add((r.GetString(0), r.GetString(1)));
        }
        if (rows.Count == 0) return 0;
        await using var up = new NpgsqlCommand(@"
update code_symbol s set description = u.d, terms = s.terms || string_to_array(u.w, ' ')
from unnest(@k, @d, @w) as u(k, d, w) where s.desc_key = u.k and s.description is null", c);
        up.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(x => x.Key).ToArray() });
        up.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(x => x.Description).ToArray() });
        up.Parameters.Add(new NpgsqlParameter("w", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(x => string.Join(' ', DescriptionTerms(x.Description))).ToArray() });
        return await up.ExecuteNonQueryAsync(ct);
    }

    private static string[] DescriptionTerms(string description) => SearchTerms("", null, "", null, description);
}
