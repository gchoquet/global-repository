using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace Grepo.Core.Store;

/// <summary>
/// One thing the dependents use from the old parent, and what the new one has under that name.
/// <see cref="State"/>: <c>present</c> (same name, container and signature), <c>differs</c> (same name and container,
/// another signature: calls may need converting), <c>moved</c> (the name exists in another type or module: references
/// must change), <c>missing</c> (nothing of that name). <see cref="Precision"/>: <c>compiler</c> (C#/VB exact index) or
/// <c>by name</c> (a name match in a file the compiler did not index).
/// </summary>
public sealed record SymbolCheck(string Name, string? Container, string Kind, string? OldSig, string State, string? NewSig,
    string? NewAt, int Uses, IReadOnlyList<string> UsedAt, string Precision);

/// <summary>A link from a dependent into the old parent, and where it would point in the new one.
/// <see cref="State"/>: <c>ok</c>, <c>missing target</c> (no such file in the new parent), <c>missing anchor</c>
/// (the file is there, the heading or bookmark is not), <c>anchor not checked</c> (a format whose anchors are not read).</summary>
public sealed record LinkCheck(string Source, int Line, string Literal, string OldTarget, string NewTarget, string? Anchor,
    string State, string NewLiteral);

/// <summary>A project that references the old parent: the reference to swap.</summary>
public sealed record ReferenceSwap(string Project, string OldProject, string? NewProject, IReadOnlyList<string> Commands);

/// <summary>Step 2a of the family tree (owner 2026-11-30): is the new parent a full replacement for the old one? Read-only.</summary>
public sealed record ReplacementReport(string Old, string New, bool Full, string Verdict, IReadOnlyList<SymbolCheck> Code,
    IReadOnlyList<LinkCheck> Links, IReadOnlyList<ReferenceSwap> References, IReadOnlyList<string> Limits);

/// <summary>
/// Replacement check (roadmap phase 6, "next for the family tree" item 4, increment a: read-only). For a parent and
/// the one meant to replace it: every symbol the dependents use from the old (from the compiler index where there is
/// one, else by name) with what the new one has under that name; every link from a dependent into the old with its
/// target and anchor mapped into the new; every project reference to swap, as commands. Nothing is edited.
/// </summary>
public sealed partial class CatalogStore
{
    private const int ReplaceUsesShown = 5, ReplaceSymbolsMax = 500;

    public async Task<ReplacementReport> ReplacementCheckAsync(string oldPath, string newPath)
    {
        var old = System.IO.Path.GetFullPath(oldPath.Trim().Trim('"')).TrimEnd('\\');
        var nw = System.IO.Path.GetFullPath(newPath.Trim().Trim('"')).TrimEnd('\\');
        foreach (var p in new[] { old, nw })
            if (!File.Exists(p) && !Directory.Exists(p)) throw new ArgumentException($"no such folder or file: {p}");
        if (Under(nw, old) || Under(old, nw)) throw new ArgumentException("the replacement must not be inside the old one, or hold it");
        await using var c = await _ds.OpenConnectionAsync();
        var limits = new List<string>();

        var code = await CodeChecksAsync(c, old, nw, limits);
        var links = await LinkChecksAsync(c, old, nw);
        var refs = await ReferenceSwapsAsync(c, old, nw);

        int bad = code.Count(x => x.State is "missing" or "moved" or "not indexed") + links.Count(l => l.State is "missing target" or "missing anchor");
        int differs = code.Count(x => x.State == "differs");
        bool full = bad == 0 && differs == 0;
        var verdict = full
            ? $"a full replacement: all {code.Count} symbol{(code.Count == 1 ? "" : "s")} the dependents use and all {links.Count} link{(links.Count == 1 ? "" : "s")} map onto it"
            : $"not a full replacement yet: {code.Count(x => x.State == "missing")} missing, {code.Count(x => x.State == "moved")} moved, {differs} with another signature"
              + $", {links.Count(l => l.State == "missing target")} link target(s) and {links.Count(l => l.State == "missing anchor")} anchor(s) missing";
        if (code.Any(x => x.State == "not indexed")) verdict = "cannot tell yet: the replacement's code is not in the index (see the limits)";
        if (code.Count == 0 && links.Count == 0 && refs.Count == 0) verdict = "nothing depends on the old one: nothing to convert (remove it from the family tree)";
        limits.Add("signatures are compared as written on the definition's first line (whitespace ignored); a build of the dependents after repointing is the real check");
        limits.Add("Office hyperlinks to a bookmark keep the bookmark outside the link target: those anchors are not checked");
        return new ReplacementReport(old, nw, full, verdict, code, links, refs, limits);
    }

    private static string SigKey(string? s) => s == null ? "" : Regex.Replace(s, @"\s+", "").TrimEnd('{', ';', '(');

    private async Task<List<SymbolCheck>> CodeChecksAsync(NpgsqlConnection c, string old, string nw, List<string> limits)
    {
        // (name, container, kind, sig) -> uses; compiler first
        var found = new Dictionary<(string Name, string? Cont, string Kind, string? Sig), (List<string> At, int N, string Precision)>();
        await using (var cmd = new NpgsqlCommand(@"
with old as (select id from code_file where lower(path) = lower(@o) or starts_with(lower(path), lower(@o) || '\')),
defs as (
  select distinct on (x.symbol) x.symbol, s.name, s.container, s.kind, s.sig
  from code_xref x join old on old.id = x.file_id
  join code_symbol s on s.file_id = x.file_id and s.line = x.line and position(s.name in x.symbol) > 0
  where x.def and x.symbol not like '%).(%' and x.symbol not like 'local %')
select d.name, d.container, d.kind, d.sig, f.path, x.line
from defs d join code_xref x on x.symbol = d.symbol and not x.def
join code_file f on f.id = x.file_id
where not (lower(f.path) = lower(@o) or starts_with(lower(f.path), lower(@o) || '\'))
order by d.name, f.path, x.line", c) { CommandTimeout = 120 })
        {
            cmd.Parameters.AddWithValue("o", old);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var key = (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3));
                if (!found.TryGetValue(key, out var v)) found[key] = v = (new List<string>(), 0, "compiler");
                if (v.At.Count < ReplaceUsesShown) v.At.Add($"{r.GetString(4)}:{r.GetInt32(5)}");
                found[key] = (v.At, v.N + 1, v.Precision);
            }
        }

        // by name, in the dependents' files the compiler did not index (other languages, projects never built here)
        var depDirs = new List<string>();
        foreach (var (dep, _, _) in await DependentsAsync(c, old, new(StringComparer.OrdinalIgnoreCase)))
            depDirs.Add(dep);
        if (depDirs.Count > 0)
        {
            await using var cmd = new NpgsqlCommand(@"
with defs as (
  select distinct s.name, s.container, s.kind, s.sig from code_symbol s join code_file f on f.id = s.file_id
  where (lower(f.path) = lower(@o) or starts_with(lower(f.path), lower(@o) || '\'))
    and s.kind in ('class', 'interface', 'struct', 'enum', 'record', 'method', 'function', 'property', 'constant', 'delegate',
                   'module', 'type', 'constructor', 'field', 'macro', 'procedure', 'view', 'table')
    and coalesce(s.sig, '') !~* '^\s*private\b'),
files as (
  select f.id, f.path from code_file f
  where exists (select 1 from unnest(@d) d where lower(f.path) = lower(d) or starts_with(lower(f.path), lower(d) || '\'))
    and not exists (select 1 from code_xref x where x.file_id = f.id))
select d.name, d.container, d.kind, d.sig, fl.path, r.line
from code_ref r join files fl on fl.id = r.file_id join defs d on lower(d.name) = lower(r.name)
order by d.name, fl.path, r.line limit 20000", c) { CommandTimeout = 120 };
            cmd.Parameters.AddWithValue("o", old);
            cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = depDirs.ToArray() });
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var key = (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3));
                if (found.TryGetValue(key, out var v) && v.Precision == "compiler") { }
                else
                {
                    if (!found.TryGetValue(key, out v)) found[key] = v = (new List<string>(), 0, "by name");
                    if (v.At.Count < ReplaceUsesShown) v.At.Add($"{r.GetString(4)}:{r.GetInt32(5)}");
                    found[key] = (v.At, v.N + 1, v.Precision);
                }
            }
        }
        if (found.Count > ReplaceSymbolsMax) limits.Add($"{found.Count} symbols used; the {ReplaceSymbolsMax} most used are listed");

        // what the new parent has under those names; a replacement with no code index cannot be judged ("not indexed")
        long newFiles;
        await using (var cnt = new NpgsqlCommand("select count(*) from code_file where lower(path) = lower(@n) or starts_with(lower(path), lower(@n) || '\\')", c))
        { cnt.Parameters.AddWithValue("n", nw); newFiles = (long)(await cnt.ExecuteScalarAsync())!; }
        if (newFiles == 0 && found.Count > 0)
            limits.Add($"{nw} has no code in the index (not inside a code partition, or not indexed yet: add its folder with `grepo paths add` and run `grepo code index`): its symbols cannot be compared");
        var names = found.Keys.Select(k => k.Name.ToLowerInvariant()).Distinct().ToArray();
        var cand = new Dictionary<string, List<(string? Cont, string Kind, string? Sig, string At)>>(StringComparer.OrdinalIgnoreCase);
        if (names.Length > 0)
        {
            await using var cmd = new NpgsqlCommand(@"select s.name, s.container, s.kind, s.sig, f.path, s.line from code_symbol s join code_file f on f.id = s.file_id
where (lower(f.path) = lower(@n) or starts_with(lower(f.path), lower(@n) || '\')) and lower(s.name) = any(@names)", c) { CommandTimeout = 120 };
            cmd.Parameters.AddWithValue("n", nw);
            cmd.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = names });
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                if (!cand.TryGetValue(r.GetString(0), out var l)) cand[r.GetString(0)] = l = new();
                l.Add((r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), $"{r.GetString(4)}:{r.GetInt32(5)}"));
            }
        }

        var list = new List<SymbolCheck>();
        foreach (var ((name, cont, kind, sig), (at, n, precision)) in found.OrderByDescending(x => x.Value.N).Take(ReplaceSymbolsMax))
        {
            var options = cand.GetValueOrDefault(name) ?? new();
            var sameCont = options.Where(o => string.Equals(o.Cont, cont, StringComparison.OrdinalIgnoreCase)).ToList();
            var exact = sameCont.FirstOrDefault(o => SigKey(o.Sig) == SigKey(sig));
            var (state, pick) = newFiles == 0 ? ("not indexed", default)
                : exact.At != null ? ("present", exact)
                : sameCont.Count > 0 ? ("differs", sameCont[0])
                : options.Count > 0 ? ("moved", options[0])
                : ("missing", default);
            list.Add(new SymbolCheck(name, cont, kind, sig, state, pick.At != null ? (state == "moved" ? $"{pick.Cont}.{name}: {pick.Sig}" : pick.Sig) : null,
                pick.At, n, at, precision));
        }
        return list.OrderBy(x => x.State switch { "missing" or "not indexed" => 0, "moved" => 1, "differs" => 2, _ => 3 }).ThenByDescending(x => x.Uses).ToList();
    }

    private static readonly Regex HeadingRx = new(@"^\s{0,3}#{1,6}\s+(.+?)\s*#*\s*$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex HtmlIdRx = new(@"\b(?:id|name)\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>GitHub-style heading anchor: lower case, punctuation dropped, spaces to dashes.</summary>
    public static string Slug(string heading) =>
        Regex.Replace(Regex.Replace(heading.Trim().ToLowerInvariant(), @"[^\p{L}\p{N}\s_-]", ""), @"\s", "-");

    /// <summary>Whether <paramref name="file"/> has the anchor (Markdown heading or explicit id; HTML id/name).
    /// null: anchors in this format are not read.</summary>
    public static bool? HasAnchor(string file, string anchor)
    {
        var ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
        if (ext is not (".md" or ".markdown" or ".htm" or ".html")) return null;
        string text;
        try { text = File.ReadAllText(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        anchor = Uri.UnescapeDataString(anchor);
        if (HtmlIdRx.Matches(text).Any(m => m.Groups[1].Value == anchor)) return true;
        return ext is ".md" or ".markdown" && HeadingRx.Matches(text).Any(m => Slug(m.Groups[1].Value) == anchor.ToLowerInvariant());
    }

    private async Task<List<LinkCheck>> LinkChecksAsync(NpgsqlConnection c, string old, string nw)
    {
        var list = new List<LinkCheck>();
        bool oldIsFile = File.Exists(old);
        await using var cmd = new NpgsqlCommand(@"select src, line, literal, target from path_link
where (lower(target) = lower(@o) or starts_with(lower(target), lower(@o) || '\'))
  and not (lower(src) = lower(@o) or starts_with(lower(src), lower(@o) || '\')) order by src, line limit 2000", c);
        cmd.Parameters.AddWithValue("o", old);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            string src = r.GetString(0), literal = r.GetString(2), target = r.GetString(3);
            int line = r.GetInt32(1);
            var mapped = oldIsFile ? nw : System.IO.Path.Combine(nw, System.IO.Path.GetRelativePath(old, target));
            if (mapped.EndsWith("\\.")) mapped = mapped[..^2];
            var hash = literal.IndexOf('#');
            var anchor = hash >= 0 ? literal[(hash + 1)..] : null;
            if (anchor != null && (anchor.Length == 0 || anchor.Contains('/') || anchor.Contains('\\'))) anchor = null;
            string state = !File.Exists(mapped) && !Directory.Exists(mapped) ? "missing target"
                : anchor == null ? "ok"
                : HasAnchor(mapped, anchor) switch { true => "ok", false => "missing anchor", null => "anchor not checked" };
            list.Add(new LinkCheck(src, line, literal, target, mapped, anchor, state, NewLiteral(src, literal, mapped, anchor)));
        }
        return list;
    }

    /// <summary>The link text after repointing: same style as before (relative stays relative, forward slashes in markup).</summary>
    private static string NewLiteral(string src, string literal, string mapped, string? anchor)
    {
        var bare = anchor != null ? literal[..literal.LastIndexOf('#')] : literal;
        bool absolute = System.IO.Path.IsPathRooted(bare.Replace('/', '\\')) || bare.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || bare.StartsWith("\\\\");
        var ext = System.IO.Path.GetExtension(src).ToLowerInvariant();
        string text = absolute ? mapped : System.IO.Path.GetRelativePath(System.IO.Path.GetDirectoryName(src)!, mapped);
        if (ext is ".md" or ".markdown" or ".htm" or ".html") text = text.Replace('\\', '/');
        if (bare.Contains(' ') == false && text.Contains(' ') && ext is ".md" or ".markdown") text = "<" + text + ">";
        return anchor != null ? text + "#" + anchor : text;
    }

    private async Task<List<ReferenceSwap>> ReferenceSwapsAsync(NpgsqlConnection c, string old, string nw)
    {
        static string? ProjectIn(string p) =>
            File.Exists(p) && Grepo.Core.Code.ProjectGraph.ProjectExts.Any(x => p.EndsWith(x, StringComparison.OrdinalIgnoreCase)) ? p
            : Directory.Exists(p) ? Grepo.Core.Code.ProjectGraph.ProjectExts.SelectMany(x => Directory.EnumerateFiles(p, "*" + x)).FirstOrDefault() : null;
        var oldProj = ProjectIn(old);
        if (oldProj == null) return new();
        var newProj = ProjectIn(nw);
        var list = new List<ReferenceSwap>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (dep, kind, via) in await DependentsAsync(c, old, new(StringComparer.OrdinalIgnoreCase)))
        {
            if (kind != "project" || !via.StartsWith("project reference", StringComparison.Ordinal)) continue;
            var proj = ProjectIn(dep);
            if (proj == null || !seen.Add(proj)) continue;
            var cmds = new List<string> { $"dotnet remove \"{proj}\" reference \"{oldProj}\"" };
            if (newProj != null) cmds.Add($"dotnet add \"{proj}\" reference \"{newProj}\"");
            list.Add(new ReferenceSwap(proj, oldProj, newProj, cmds));
        }
        return list;
    }
}
