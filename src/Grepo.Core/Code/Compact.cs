using System.Globalization;
using System.Text;
using Grepo.Core.Store;

namespace Grepo.Core.Code;

/// <summary>
/// One line per hit for agents (owner 2026-11-29, `compact: true`): about 600 characters of JSON per candidate, repeating
/// repo, commit and stale, become one line of what a planner reads: verdict and score, what it is, its signature,
/// where, and whether the asker can use it. Flags (stale, dirty, test, restricted) are kept: they change what to do.
/// </summary>
public static class Compact
{
    private const int SummaryChars = 160;
    public static string Hits(IEnumerable<CodeHit> hits)
    {
        var sb = new StringBuilder();
        foreach (var h in hits) sb.AppendLine(Line(h));
        return sb.ToString().TrimEnd();
    }

    public static string Line(CodeHit h)
    {
        var head = h.Verdict != null ? $"{h.Verdict} {h.Score.ToString("0.00", CultureInfo.InvariantCulture)}" : h.Score.ToString("0.00", CultureInfo.InvariantCulture);
        var what = $"{(h.Container != null ? h.Container + "." : "")}{h.Symbol} ({h.Kind}, {h.Lang}{(h.Accessibility != null ? ", " + h.Accessibility : "")})";
        var parts = new List<string> { head, what, OneLine(h.Signature ?? ""), $"{h.Path}:{h.Line}" };
        if (h.Reference != null) parts.Add(h.Reference);
        var flags = new List<string>();
        if (h.Stale) flags.Add("stale");
        if (h.Dirty == true) flags.Add("dirty");
        if (h.Test) flags.Add("test");
        if (h.Restricted != null) flags.Add($"restricted ({h.Restricted}): derived content is under the same restriction");
        if (flags.Count > 0) parts.Add(string.Join(", ", flags));
        if (h.Summary != null) parts.Add(OneLine(h.Summary.Length > SummaryChars ? h.Summary[..SummaryChars].TrimEnd() + "…" : h.Summary));
        return string.Join(" | ", parts);
    }

    public static string Similar(SimilarAnswer a) => $"verdict: {a.Verdict} | {a.Why}\n{Hits(a.Candidates)}".TrimEnd();

    public static string Refs(RefsAnswer a)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{a.Symbol} | precision: {a.Precision} | {a.Total} references" + (a.Note != null ? " | " + a.Note : ""));
        sb.AppendLine("definitions:");
        foreach (var d in a.Definitions) sb.AppendLine("  " + Line(d));
        sb.AppendLine("references:");
        foreach (var r in a.References)
            sb.AppendLine($"  {r.Path}:{r.Line} | in {r.In ?? "(top level)"} | {r.Precision}" + (r.Of != null ? " | of " + r.Of : "") + (r.Test ? " | test" : ""));
        return sb.ToString().TrimEnd();
    }

    /// <summary>Several types' members in one answer: a section per type.</summary>
    public static string Members(IReadOnlyDictionary<string, IReadOnlyList<CodeHit>> byType) =>
        string.Join("\n\n", byType.Select(kv => $"## {kv.Key}\n" + (kv.Value.Count == 0 ? "(not found)" : Hits(kv.Value))));

    private static string OneLine(string s) => s.Replace('\n', ' ').Replace('\r', ' ').Replace(" | ", " / ");
}
