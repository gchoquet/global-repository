using System.Text;
using Grepo.Core.Code;

namespace Grepo.Core.Tests;

public class ScipTests
{
    [Theory]
    [InlineData("scip-dotnet nuget MeasurementUnits MeasurementUnits/UnitCatalog#IsRegistered().", "IsRegistered")]
    [InlineData("scip-dotnet nuget MeasurementUnits MeasurementUnits/UnitCatalog#IsRegistered(+1).", "IsRegistered")]
    [InlineData("scip-dotnet nuget MeasurementUnits MeasurementUnits/UnitCatalog#", "UnitCatalog")]
    [InlineData("scip-dotnet nuget MeasurementUnits MeasurementUnits/Pressure#Value.", "Value")]
    [InlineData("scip-dotnet nuget MeasurementUnits MeasurementUnits/Pressure#`.ctor`().", ".ctor")]
    [InlineData("scip-dotnet nuget MeasurementUnits MeasurementUnits/UnitCatalog#`.cctor`().", ".cctor")]
    [InlineData("scip-dotnet nuget MeasurementUnits MeasurementUnits/UnitCatalog#IsRegistered().(symbol)", null)]   // a parameter
    [InlineData("scip-dotnet nuget X X/Box#[T]", null)]                                                            // a type parameter
    public void Tail_name_of_a_symbol(string symbol, string? name) => Assert.Equal(name, ScipReader.TailName(symbol));

    [Fact]
    public void Versions_are_dropped_and_locals_ignored()
    {
        Assert.Equal("scip-dotnet nuget MeasurementUnits MeasurementUnits/UnitCatalog#",
            ScipReader.Normalize("scip-dotnet nuget MeasurementUnits 1.2.3.0 MeasurementUnits/UnitCatalog#"));
        Assert.Equal(ScipReader.Normalize("scip-dotnet nuget Lib 1.0.0 Lib/A#B()."), ScipReader.Normalize("scip-dotnet nuget Lib 2.0.0 Lib/A#B()."));
        Assert.Null(ScipReader.Normalize("local 12"));
    }

    [Fact]
    public void Mirror_keeps_the_folder_layout()
    {
        var a = ScipIndexer.WorkDirFor(@"D:\CalcToolkit");
        var b = ScipIndexer.WorkDirFor(@"D:\MeasurementUnits\");
        Assert.EndsWith(@"\scip\D\CalcToolkit", a);
        Assert.Equal(Path.GetFullPath(Path.Combine(a, @"..\MeasurementUnits")), b);         // ..\MeasurementUnits resolves in the mirror
    }

    [Theory]
    [InlineData(@"C:\Users\someone\OneDrive - Some Org\Documents 1\WebPortal", true)]
    [InlineData(@"C:\Users\someone\OneDrive\Code\Tool", true)]
    [InlineData(@"D:\MeasurementUnits", false)]
    [InlineData(@"C:\VSProject\OneDriveSync", true)]                      // conservative: any OneDrive-named folder
    [InlineData(@"C:\VSProject\WebPortal", false)]
    public void Never_mirror_OneDrive(string repo, bool refused) => Assert.Equal(refused, ScipIndexer.WhyNotMirrored(repo) != null);

    [Fact]
    public void Fewest_solutions_covering_every_project()
    {
        var d = Path.Combine(Path.GetTempPath(), "grepo-sln-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            foreach (var p in new[] { @"A\A.csproj", @"B\B.csproj", @"C\C.vbproj" })
            { Directory.CreateDirectory(Path.Combine(d, Path.GetDirectoryName(p)!)); File.WriteAllText(Path.Combine(d, p), "<Project />"); }
            string Line(string name, string rel) => $"Project(\"{{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}}\") = \"{name}\", \"{rel}\", \"{{11111111-1111-1111-1111-111111111111}}\"\nEndProject\n";
            File.WriteAllText(Path.Combine(d, "All.sln"), Line("A", @"A\A.csproj") + Line("B", @"B\B.csproj"));
            File.WriteAllText(Path.Combine(d, "OnlyA.sln"), Line("A", @"A\A.csproj"));                       // adds nothing: skipped
            File.WriteAllText(Path.Combine(d, "Vb.slnx"), "<Solution>\n  <Project Path=\"C/C.vbproj\" />\n  <Project Path=\"A/A.csproj\" />\n</Solution>\n");
            File.WriteAllText(Path.Combine(d, "Empty.sln"), "");
            Assert.Equal(2, ScipIndexer.SolutionProjects(Path.Combine(d, "Vb.slnx")).Count);
            var chosen = ScipIndexer.CoverSolutions(new[] { "OnlyA.sln", "Vb.slnx", "All.sln", "Empty.sln" }.Select(f => Path.Combine(d, f)));
            Assert.Equal(new[] { "All.sln", "Vb.slnx" }, chosen.Select(Path.GetFileName));

            // projects no solution lists get a run of their own, except under folders the mirror does not copy
            var projects = new[] { @"A\A.csproj", @"B\B.csproj", @"C\C.vbproj", @"tools\D\D.csproj", @"scratch\E\E.csproj", @"worktree-snapshots\F\F.csproj" }
                .Select(p => Path.Combine(d, p)).ToList();
            var targets = ScipIndexer.Targets(d, new[] { "OnlyA.sln", "Vb.slnx", "All.sln" }.Select(f => Path.Combine(d, f)).ToList(), projects);
            Assert.Equal(new[] { "All.sln", "Vb.slnx", "D.csproj" }, targets.Select(Path.GetFileName));
            Assert.Equal(projects.Take(4), ScipIndexer.Targets(d, Array.Empty<string>(), projects));   // no solution: every copied project
        }
        finally { Directory.Delete(d, true); }
    }

    // ---- protobuf: a hand-encoded index with one document and three occurrences ----
    private static byte[] V(ulong v) { var l = new List<byte>(); do { var b = (byte)(v & 0x7F); v >>= 7; if (v != 0) b |= 0x80; l.Add(b); } while (v != 0); return l.ToArray(); }
    private static byte[] Tag(int field, int wire) => V((ulong)(field << 3 | wire));
    private static byte[] Bytes(int field, byte[] payload) => Tag(field, 2).Concat(V((ulong)payload.Length)).Concat(payload).ToArray();
    private static byte[] Str(int field, string s) => Bytes(field, Encoding.UTF8.GetBytes(s));
    private static byte[] Int(int field, int v) => Tag(field, 0).Concat(V((ulong)v)).ToArray();

    [Fact]
    public void Reads_documents_and_occurrences()
    {
        var packed = Bytes(1, V(41).Concat(V(4)).Concat(V(16)).ToArray());                    // range [41, 4, 16]
        var occ1 = packed.Concat(Str(2, "scip-dotnet nuget Lib 1.0.0 Lib/A#B().")).Concat(Int(3, ScipReader.Definition)).ToArray();
        var typed = Bytes(8, Int(1, 9).Concat(Int(2, 0)).Concat(Int(3, 3)).ToArray());         // single_line_range line 9
        var occ2 = Str(2, "local 3").Concat(typed).ToArray();
        var occ3 = Str(2, "scip-dotnet nuget Lib 1.0.0 Lib/A#").Concat(Int(3, ScipReader.Import)).Concat(Bytes(1, V(0).Concat(V(0)).Concat(V(5)).ToArray())).ToArray();
        var doc = Str(1, "src/A.cs").Concat(Bytes(2, occ1)).Concat(Bytes(2, occ2)).Concat(Bytes(2, occ3)).Concat(Str(4, "CSharp")).ToArray();
        var index = Bytes(1, Str(3, "file:///x")).Concat(Bytes(2, doc)).ToArray();              // metadata, then the document
        var path = Path.Combine(Path.GetTempPath(), "grepo-scip-" + Guid.NewGuid().ToString("N")[..8] + ".scip");
        File.WriteAllBytes(path, index);
        try
        {
            var d = Assert.Single(ScipReader.Read(path));
            Assert.Equal("src/A.cs", d.RelativePath);
            Assert.Equal(new[] { 42, 10, 1 }, d.Occurrences.Select(o => o.Line));               // 1-based
            Assert.Equal(ScipReader.Definition, d.Occurrences[0].Roles);
            Assert.Equal("local 3", d.Occurrences[1].Symbol);
            Assert.Equal(ScipReader.Import, d.Occurrences[2].Roles);
        }
        finally { File.Delete(path); }
    }
}
