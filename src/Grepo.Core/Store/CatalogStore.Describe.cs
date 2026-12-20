using System.Diagnostics;
using System.Text.Json;
using Grepo.Core.Code;
using Grepo.Core.Content;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

/// <summary>What an export found: requests written, and definitions of restricted files left out.</summary>
public sealed record DescribeExport(int Requests, int RestrictedLeftOut, int RestrictedIncluded);

public sealed record DescribeImport(int Descriptions, int Definitions, int Unusable);

/// <summary>Describable definitions under a folder: described and current, described but outdated, never described.</summary>
public sealed record DescribeStatus(string Under, int Current, int Outdated, int Pending, int RestrictedWaiting);

public sealed record DescribeRun(int Rounds, int Requests, int Described, int Unusable, int RestrictedLeftOut, string Stopped);

/// <summary>
/// What re-reading the files did to descriptions (cheap checks, no model): <c>Unchanged</c> the code is as described;
/// <c>Restamped</c> only the body changed, so the description is kept; <c>Outdated</c> the signature or comment
/// changed, so the description is kept but shown as outdated and queued; <c>New</c> not seen before (queued); <c>Waiting</c> seen, no description yet;
/// <c>Reused</c> the same code was described elsewhere, or before; <c>Removed</c> the definition is gone.
/// </summary>
public sealed record DescriptionCheck(int Unchanged = 0, int Restamped = 0, int Outdated = 0, int StillOutdated = 0, int New = 0,
    int Reused = 0, int Removed = 0, int Waiting = 0)
{
    public DescriptionCheck Plus(DescriptionCheck o) => new(Unchanged + o.Unchanged, Restamped + o.Restamped, Outdated + o.Outdated,
        StillOutdated + o.StillOutdated, New + o.New, Reused + o.Reused, Removed + o.Removed, Waiting + o.Waiting);
}

public sealed partial class CatalogStore
{
    private static readonly JsonSerializerOptions Lines = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// The queue: definitions under <paramref name="under"/> with no description yet, or whose description is outdated (the
    /// signature or comment changed since it was written), one JSON line each ({"id","system","user"}) for a model running on
    /// this machine; <see cref="ImportDescriptionsAsync"/> reads the answers. grepo sends nothing itself. A restricted
    /// file's code is left out unless asked for: the request file holds code, so it is as restricted as what is in it.
    /// </summary>
    public async Task<DescribeExport> ExportDescriptionsAsync(string under, TextWriter to, bool includeRestricted = false,
        int limit = int.MaxValue, CancellationToken ct = default, ISet<string>? skip = null)
    {
        var full = Path.GetFullPath(under).TrimEnd('\\');
        var todo = new List<(string Key, string Path, int Line, int End, string? Container, string? Summary, string? Restricted)>();
        await using (var c = await _ds.OpenConnectionAsync(ct))
        await using (var cmd = new NpgsqlCommand(@"
select distinct on (s.desc_key) s.desc_key, f.path, s.line, s.end_line, s.container, s.summary, f.restricted
from code_symbol s join code_file f on f.id = s.file_id
where s.desc_key is not null and (s.description is null or s.desc_stale) and not f.is_test
  and starts_with(lower(f.path), lower(@u) || '\')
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
        foreach (var x in todo.Where(x => skip == null || !skip.Contains(x.Key)).OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Line))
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

    /// <summary>
    /// How much of the queue there is under a folder (no model): definitions with a current description, with an outdated
    /// one, and without any.
    /// </summary>
    public async Task<IReadOnlyList<DescribeStatus>> DescribeStatusAsync(string? under = null, CancellationToken ct = default)
    {
        await using var c = await _ds.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(@"
select r.path,
  count(*) filter (where s.description is not null and not s.desc_stale),
  count(*) filter (where s.description is not null and s.desc_stale),
  count(*) filter (where s.description is null),
  count(*) filter (where (s.description is null or s.desc_stale) and f.restricted is not null)
from code_symbol s join code_file f on f.id = s.file_id join code_repo r on r.id = f.repo_id
where s.desc_key is not null and not f.is_test and (@u::text is null or starts_with(lower(f.path), lower(@u) || '\'))
group by r.path having count(*) filter (where s.description is not null) > 0 or @u::text is not null order by 1", c);
        cmd.Parameters.AddWithValue("u", (object?)(under == null ? null : Path.GetFullPath(under).TrimEnd('\\')) ?? DBNull.Value);
        var list = new List<DescribeStatus>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(new DescribeStatus(r.GetString(0), (int)r.GetInt64(1), (int)r.GetInt64(2), (int)r.GetInt64(3), (int)r.GetInt64(4)));
        return list;
    }

    /// <summary>
    /// Works through the queue with a model on this machine, on request: writes up to <paramref name="batch"/> requests,
    /// runs <paramref name="runner"/> (a program taking <paramref name="runnerArgs"/> with {model}, {in} and {out}
    /// replaced) and reads the answers, until the queue is empty, <paramref name="budget"/> is spent, or the GPU is busy
    /// (with <paramref name="onlyWhenIdle"/>). Nothing runs unless this is called: there is no model service.
    /// </summary>
    public async Task<DescribeRun> DescribeRunAsync(string under, string runner, string runnerArgs, string model, int batch = 100,
        TimeSpan? budget = null, bool onlyWhenIdle = false, bool includeRestricted = false, Action<string>? log = null,
        CancellationToken ct = default)
    {
        var started = DateTime.UtcNow;
        var tried = new HashSet<string>(StringComparer.Ordinal);
        int rounds = 0, requests = 0, described = 0, unusable = 0, left = 0;
        string stopped = "the queue is empty";
        var dir = Path.Combine(Path.GetTempPath(), "grepo-describe-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            while (true)
            {
                if (budget is { } b && DateTime.UtcNow - started >= b) { stopped = "the time budget is spent"; break; }
                if (onlyWhenIdle && !await LocalModel.GpuIdleAsync(ct)) { stopped = "the GPU is busy"; break; }
                var inFile = Path.Combine(dir, $"in-{rounds}.jsonl");
                var outFile = Path.Combine(dir, $"out-{rounds}.jsonl");
                DescribeExport ex;
                await using (var w = new StreamWriter(inFile)) ex = await ExportDescriptionsAsync(under, w, includeRestricted, batch, ct, tried);
                left = ex.RestrictedLeftOut;
                if (ex.Requests == 0) break;
                foreach (var l in File.ReadLines(inFile)) { using var j = JsonDocument.Parse(l); tried.Add(j.RootElement.GetProperty("id").GetString()!); }
                var psi = new ProcessStartInfo(runner)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    Arguments = runnerArgs.Replace("{model}", model).Replace("{in}", $"\"{inFile}\"").Replace("{out}", $"\"{outFile}\""),
                };
                using (var p = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {runner}"))
                {
                    _ = p.StandardOutput.ReadToEndAsync(ct);
                    _ = p.StandardError.ReadToEndAsync(ct);
                    await p.WaitForExitAsync(ct);
                    if (p.ExitCode != 0 && !File.Exists(outFile)) throw new InvalidOperationException($"{runner} stopped with exit code {p.ExitCode} and wrote no answers");
                }
                rounds++; requests += ex.Requests;
                DescribeImport got;
                using (var r = new StreamReader(outFile)) got = await ImportDescriptionsAsync(r, model, ct);
                described += got.Descriptions; unusable += got.Unusable;
                log?.Invoke($"round {rounds}: {ex.Requests} asked, {got.Descriptions} described ({got.Unusable} unusable)");
            }
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        return new DescribeRun(rounds, requests, described, unusable, left, stopped);
    }

    /// <summary>Stores a model's answers (JSON lines {"id","text"}) and puts them on the definitions they describe, current.</summary>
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
            definitions += await ApplyDescriptionsAsync(c, batch.ToDictionary(kv => kv.Key, kv => kv.Value), ct);
        }
        return new DescribeImport(got.Count, definitions, unusable);
    }

    /// <summary>Puts these descriptions on the definitions with these keys (current, whatever was there), and on their states.</summary>
    private static async Task<int> ApplyDescriptionsAsync(NpgsqlConnection c, Dictionary<string, string> byKey, CancellationToken ct)
    {
        if (byKey.Count == 0) return 0;
        var rows = new List<(string Path, int Line, string Name, string Kind, string Key, string Terms)>();
        await using (var cmd = new NpgsqlCommand(@"
select f.path, s.line, s.name, s.kind, s.container, s.summary, s.desc_key
from code_symbol s join code_file f on f.id = s.file_id where s.desc_key = any(@k)", c))
        {
            cmd.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = byKey.Keys.ToArray() });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var key = r.GetString(6);
                var terms = SearchTerms(r.GetString(2), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(0), r.IsDBNull(5) ? null : r.GetString(5), byKey[key]);
                rows.Add((r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), key, string.Join(' ', terms)));
            }
        }
        if (rows.Count == 0) return 0;
        await using (var up = new NpgsqlCommand(@"
update code_symbol s set description = u.d, desc_stale = false, terms = string_to_array(u.w, ' ')
from unnest(@p, @l, @n, @k, @d, @w) as u(path, line, name, kind, d, w)
join code_file f on f.path = u.path
where s.file_id = f.id and s.line = u.line and s.name = u.name and s.kind = u.kind", c))
        {
            up.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(x => x.Path).ToArray() });
            up.Parameters.Add(new NpgsqlParameter("l", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = rows.Select(x => x.Line).ToArray() });
            up.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(x => x.Name).ToArray() });
            up.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(x => x.Kind).ToArray() });
            up.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(x => byKey[x.Key]).ToArray() });
            up.Parameters.Add(new NpgsqlParameter("w", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(x => x.Terms).ToArray() });
            await up.ExecuteNonQueryAsync(ct);
        }
        await using (var st = new NpgsqlCommand(@"
update code_desc_state s set description = u.d, stale = false, made_at = now()
from unnest(@k, @d) as u(k, d) where s.desc_key = u.k", c))
        {
            st.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = byKey.Keys.ToArray() });
            st.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = byKey.Values.ToArray() });
            await st.ExecuteNonQueryAsync(ct);
        }
        return rows.Count;
    }
}
