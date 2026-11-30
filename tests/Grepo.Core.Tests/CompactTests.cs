using Grepo.Core.Code;
using Grepo.Core.Store;

namespace Grepo.Core.Tests;

public class CompactTests
{
    private static CodeHit Hit(string? verdict = "extend", bool stale = false, bool? dirty = null, string? restricted = null) =>
        new("D:\\Lib", "abc", stale, "D:\\Lib\\src\\Units.cs", 12, "ToPsi", "method", "Units", "public static double ToPsi(double kpa)",
            "csharp", "syntax", "name", "present: same project", restricted, 3, false, 1, verdict, 0.667, null, "public", dirty);

    [Fact]
    public void One_line_with_verdict_what_signature_where_reference()
    {
        Assert.Equal("extend 0.67 | Units.ToPsi (method, csharp, public) | public static double ToPsi(double kpa) | D:\\Lib\\src\\Units.cs:12 | present: same project",
            Compact.Line(Hit()));
        Assert.StartsWith("0.67 | Units.ToPsi", Compact.Line(Hit(verdict: null)));
    }

    [Fact]
    public void Flags_that_change_what_to_do_are_kept()
    {
        var line = Compact.Line(Hit(stale: true, dirty: true, restricted: "NDA"));
        Assert.EndsWith("| stale, dirty, restricted (NDA): derived content is under the same restriction", line);
    }

    [Fact]
    public void Several_types_one_section_each()
    {
        var text = Compact.Members(new Dictionary<string, IReadOnlyList<CodeHit>> { ["Units"] = new[] { Hit(null) }, ["Nope"] = Array.Empty<CodeHit>() });
        Assert.Contains("## Units\n0.67 | Units.ToPsi", text);
        Assert.EndsWith("## Nope\n(not found)", text);
    }
}
