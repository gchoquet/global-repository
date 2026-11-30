using System.Text;
using Grepo.Core.Content;
using Grepo.Core.Scope;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

/// <summary>One file about to be shared that carries a restriction: marked itself, or holding restricted passages.</summary>
public sealed record CheckFinding(string Path, string Reason, string? Restriction, string? Source, int Shared);

/// <summary>
/// The check before something leaves (spec 3g, item 4: "a check before a commit, push, publish or shared feed warns when
/// it carries marked files or restricted passages"). Works on files that may not be catalogued yet (a new note about
/// to be committed): the marking comes from the folders above it (a .grepo-restricted file or a restricted folder name,
/// as the scanner decides), the passages from the file itself, compared with the restricted documents' passages.
/// Read-only; nothing is stored.
/// </summary>
public sealed partial class CatalogStore
{
    public const long CheckMaxBytes = 20L * 1024 * 1024;

    public async Task<IReadOnlyList<CheckFinding>> CheckRestrictedAsync(IEnumerable<string> files, int minShared = 2, int commonAbove = 5)
    {
        var findings = new List<CheckFinding>();
        await using var c = await _ds.OpenConnectionAsync();
        foreach (var raw in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path;
            try { path = Path.GetFullPath(raw); } catch (Exception e) when (e is ArgumentException or NotSupportedException) { continue; }
            if (!File.Exists(path)) continue;
            if (ScopeRules.IsSecretFile(Path.GetFileName(path)))
            {
                findings.Add(new CheckFinding(path, "a secrets file (credentials): never share it", "secrets", null, 0));
                continue;
            }
            var marking = await MarkingOfAsync(c, path);
            if (marking != null)
            {
                findings.Add(new CheckFinding(path, $"in a restricted folder ({marking})", marking, null, 0));
                continue;
            }
            var passages = PassagesOf(path);
            if (passages.Length == 0) continue;
            await using var cmd = new NpgsqlCommand(@"
with r as (
  select d.path, e.restricted_suggested how, array(select unnest(d.passages) intersect select unnest(@h)) shared
  from doc d join entry e on e.path = d.path
  where e.restricted_suggested is not null and e.restricted_suggested <> 'secrets' and d.passages && @h and d.path <> @self),
common as (
  select x.h from doc d, unnest(d.passages) x(h)
  where d.passages && (select coalesce(array_agg(distinct s), '{}') from r, unnest(r.shared) s) and x.h = any(@h)
  group by x.h having count(distinct coalesce(d.text_fp, d.path)) > @common)
select r.path, r.how, cardinality(array(select unnest(r.shared) except select h from common)) k
from r order by k desc limit 1", c);
            cmd.Parameters.AddWithValue("h", NpgsqlDbType.Array | NpgsqlDbType.Bigint, passages);
            cmd.Parameters.AddWithValue("self", path);
            cmd.Parameters.AddWithValue("common", commonAbove);
            await using var rd = await cmd.ExecuteReaderAsync();
            if (await rd.ReadAsync() && rd.GetInt32(2) >= minShared)
                findings.Add(new CheckFinding(path, $"holds {rd.GetInt32(2)} passages of a restricted document", rd.GetString(1), rd.GetString(0), rd.GetInt32(2)));
        }
        return findings;
    }

    /// <summary>The marking that applies to a file: its catalog entry, else the folders above it as the scanner would decide.</summary>
    private static async Task<string?> MarkingOfAsync(NpgsqlConnection c, string path)
    {
        await using (var cmd = new NpgsqlCommand("select restricted_suggested from entry where path = @p", c))
        {
            cmd.Parameters.AddWithValue("p", path);
            if (await cmd.ExecuteScalarAsync() is string known) return known;
        }
        string? found = null;
        for (var dir = Path.GetDirectoryName(path); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            // the nearest marker wins (more specific than one above it, as in the walker); a restricted folder name
            // anywhere above applies too
            found ??= ScopeRules.MarkerRestriction(dir);
            if (found != null) return found;
            if (ScopeRules.RestrictedReason(Path.GetFileName(dir)) is { } byName) return byName;
        }
        return ScopeRules.RestrictedReason(Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>Sentence fingerprints of any text file (documents through their extractor, everything else as UTF-8 text).</summary>
    private static long[] PassagesOf(string path)
    {
        try
        {
            if (DocExtractor.Extensions.Contains(Path.GetExtension(path))) return DocExtractor.Extract(path).Passages;
            var fi = new FileInfo(path);
            if (fi.Length == 0 || fi.Length > CheckMaxBytes) return Array.Empty<long>();
            var bytes = File.ReadAllBytes(path);
            if (bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).IndexOf((byte)0) >= 0) return Array.Empty<long>();   // binary
            var text = new UTF8Encoding(false, false).GetString(bytes);
            return DocExtractor.Passages(DocExtractor.Canonical(text.Split('\n')));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<long>(); }
    }
}
