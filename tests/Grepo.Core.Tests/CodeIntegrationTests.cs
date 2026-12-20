using System.Diagnostics;
using Grepo.Core.Code;
using Grepo.Core.Store;

namespace Grepo.Core.Tests;

/// <summary>
/// Phase 3 end to end on throwaway git repositories against the real PostgreSQL (own schema) and the real tree-sitter
/// helper. Covers acceptance 1 (fresh at commits), 2 (similar: adopt with the reference present; extend for a near or
/// unreachable match), 2b code half (a Python function found by name), 3 (one changed file re-indexes one
/// partition), 4 (stale after a commit until refreshed), 4n (restricted: metadata only for agents) and 4o (redaction).
/// </summary>
public sealed class CodeIntegrationTests : IAsyncLifetime
{
    private readonly string _schema = "t_" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "grepo-code-" + Guid.NewGuid().ToString("N")[..8]);
    private CatalogStore _store = null!;
    private CodeExtractor _ex = null!;

    private void W(string rel, string text)
    {
        var p = Path.Combine(_dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false" }.Concat(args))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
        return o.Trim();
    }

    private void Commit(string repo, string msg) { Git(Path.Combine(_dir, repo), "add", "-A"); Git(Path.Combine(_dir, repo), "commit", "-q", "-m", msg); }

    public async Task InitializeAsync()
    {
        W(@"Lib\Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        W(@"Lib\src\UnitCatalog.cs", """
namespace Units;
public static class UnitCatalog
{
    public static bool IsRegistered(string symbol) => symbol != null;
    internal static string FormatValue(double value, int sigFigs) => value.ToString();
}
""");
        W(@"Lib\tests\Lib.Tests\UnitCatalogTests.cs", """
public class UnitCatalogTests
{
    public void IsRegistered_ReportsKnown()
    {
        var ok = Units.UnitCatalog.IsRegistered("psi");
    }
}
""");
        W(@"App\App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <ProjectReference Include=\"..\\Lib\\Lib.csproj\" />\n  </ItemGroup>\n</Project>");
        W(@"App\src\Program.cs", """
public static class Program
{
    public static void Main() { var k = Units.UnitCatalog.IsRegistered("kPa"); }
}
""");
        W(@"App\Client-NDA\Vault.cs", """
public static class Vault
{
    public static void HiddenThing(string user, string password = "hunter2") { }
}
""");
        W(@"Py\grid\api_client.py", "def get_allocations(year, region=None):\n    return []\n");
        // a delivered project with a solution but no git (spec 3 Must 1): a folder partition; its nested solution joins it
        W(@"Legacy\Legacy.sln", "");
        W(@"Legacy\src\FlowCalc.cs", "public static class FlowCalc { public static double OrificeFlow(double dp) => dp; }\n");
        W(@"Legacy\tools\Tool.sln", "");
        foreach (var r in new[] { "Lib", "App", "Py" }) { Git(Path.Combine(_dir, r), "init", "-q"); Commit(r, "first"); }

        _store = new CatalogStore(schema: _schema);
        await Database.Schemas.WaitAsync();
        try { await _store.EnsureSchemaAsync(); }
        finally { Database.Schemas.Release(); }
        _ex = CodeExtractor.Locate(out var problem) ?? throw new InvalidOperationException(problem);
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        await using (var c = new Npgsql.NpgsqlConnection(CatalogStore.DefaultConnection + ";Pooling=false"))
        {
            await c.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand($"drop schema if exists {_schema} cascade", c);
            await Database.Schemas.WaitAsync();
            try { await cmd.ExecuteNonQueryAsync(); }
            finally { Database.Schemas.Release(); }
        }
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);  // git objects are read-only
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string P(string rel) => Path.Combine(_dir, rel);

    // a missing file in a folder that exists (the temp folder), outside the catalogued root
    private static readonly string Outside = Path.Combine(Path.GetTempPath(), "grepo-not-catalogued-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    [Fact]
    public async Task Path_links_resolve_and_go_broken_when_the_target_goes()
    {
        W(@"Data\rates.csv", "a,b\n");
        W(@"App\tools\load.py", $"RATES = r\"{P(@"Data\rates.csv")}\"\nOLD = \"{P(@"Gone\old.csv").Replace(@"\", @"\\")}\"\nLIB = \"../../Lib/src/UnitCatalog.cs\"\nSRV = r\"{Outside}\"\n");
        var docx = P(@"Docs\Plan.docx");
        Directory.CreateDirectory(Path.GetDirectoryName(docx)!);
        using (var zip = System.IO.Compression.ZipFile.Open(docx, System.IO.Compression.ZipArchiveMode.Create))
        using (var w = new StreamWriter(zip.CreateEntry("word/_rels/document.xml.rels").Open()))
            w.Write("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId9\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink\" " +
                    "Target=\"../Data/rates.csv\" TargetMode=\"External\"/></Relationships>");
        var root = await _store.AddRootAsync(_dir);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        await _store.IndexCodeAsync(_ex);                                       // refreshes the links too

        var links = await _store.LinksAsync(_dir);
        var lit = links.Where(l => l.Source == P(@"App\tools\load.py")).ToDictionary(l => l.Line);
        Assert.Equal((P(@"Data\rates.csv"), CatalogStore.StateCatalogued), (lit[1].Target, lit[1].State));
        Assert.Equal((P(@"Gone\old.csv"), CatalogStore.StateBroken), (lit[2].Target, lit[2].State));
        Assert.Equal((P(@"Lib\src\UnitCatalog.cs"), CatalogStore.StateCatalogued), (lit[3].Target, lit[3].State));
        Assert.Equal(P("App"), lit[1].Repo);
        // a path outside every catalogued folder (a server path in a deploy script) is not judged broken
        Assert.Equal(CatalogStore.StateOutside, lit[4].State);
        var doc = Assert.Single(links, l => l.Source == docx);
        Assert.Equal((LinkExtractor.KindHyperlink, P(@"Data\rates.csv")), (doc.Kind, doc.Target));

        // what needs the Data folder (not a repository): both links, with file and line
        var used = await _store.UsedByAsync(P("Data"));
        Assert.Equal(new[] { (docx, 0), (P(@"App\tools\load.py"), 1) }, used.Links!.Select(l => (l.Source, l.Line)).OrderBy(x => x.Item2));
        // what App needs outside itself: the data file, the library source and the broken path
        var deps = await _store.DepsAsync(P("App"));
        Assert.Equal(4, deps.Links!.Count);
        // the search result's note says what it is, where, and that two files point at it
        Assert.Equal(@"CSV spreadsheet in " + Path.GetFileName(_dir) + @"\Data; linked from 2 files",
            Assert.Single(await _store.SearchAsync(new SearchQuery("rates", Kind: "spreadsheet"))).Note);

        // the target is deleted: the link turns broken on the next refresh without its source changing
        File.Delete(P(@"Data\rates.csv"));
        await _store.ScanRootAsync(root, Array.Empty<string>());
        var r = await _store.RefreshLinksAsync();
        Assert.Equal(0, r.Reread);
        Assert.Equal(3, (await _store.LinksAsync(_dir, brokenOnly: true)).Count);
    }

    /// <summary>
    /// owner 2026-11-29: `reference` per project, not per repository. One repository, projects A -> B -> D, C unreferenced;
    /// from inside A: A's types same project, B's by project reference (with line), D's through B, C's needed; from the
    /// repository root the old answer, marked "project not known".
    /// </summary>
    [Fact]
    public async Task Reference_is_decided_per_project()
    {
        string Proj(string name, params string[] refs) =>
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n" + string.Concat(refs.Select(r => $"    <ProjectReference Include=\"..\\{r}\\{r}.csproj\" />\n")) + "  </ItemGroup>\n</Project>";
        W(@"Multi\A\A.csproj", Proj("A", "B"));
        W(@"Multi\A\Program.cs", "namespace A;\npublic static class AlphaTool { public static int Run() => 1; }\n");
        W(@"Multi\B\B.csproj", Proj("B", "D"));
        W(@"Multi\B\BetaTool.cs", "namespace B;\npublic static class BetaTool { public static int Run() => 2; }\ninternal static class BetaSecret { public static int Run() => 3; }\n");
        W(@"Multi\C\C.csproj", Proj("C"));
        W(@"Multi\C\GammaTool.cs", "namespace C;\npublic static class GammaTool { public static int Run() => 4; }\n");
        W(@"Multi\D\D.csproj", Proj("D"));
        W(@"Multi\D\DeltaTool.cs", "namespace D;\npublic static class DeltaTool { public static int Run() => 5; }\n");
        W(@"Multi\Multi.sln", "");
        Git(P("Multi"), "init", "-q"); Commit("Multi", "first");
        var root = await _store.AddRootAsync(_dir);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        await _store.IndexCodeAsync(_ex);

        async Task<CodeHit> One(string name, string from) =>
            (await _store.FindCodeAsync(name, from)).First(h => h.Symbol == name && h.Kind == "class");
        var fromA = P(@"Multi\A\Program.cs");
        Assert.Equal("present: same project", (await One("AlphaTool", fromA)).Reference);
        Assert.Equal("present: project reference in A/A.csproj:3", (await One("BetaTool", fromA)).Reference);
        Assert.Equal("present: through B/B.csproj -> D/D.csproj", (await One("DeltaTool", fromA)).Reference);
        Assert.Equal("needed: project reference from A/A.csproj to C/C.csproj", (await One("GammaTool", fromA)).Reference);
        var secret = await One("BetaSecret", fromA);
        Assert.Equal("internal", secret.Accessibility);
        Assert.StartsWith("needed: InternalsVisibleTo(\"A\") in B/B.csproj", secret.Reference);
        Assert.Equal("public", (await One("BetaTool", fromA)).Accessibility);

        // the project file itself works as `from`; reachable hits rank ahead of needed ones
        var tools = await _store.FindCodeAsync("Tool", P(@"Multi\A\A.csproj"));
        var refs = tools.Where(h => h.Kind == "class").Select(h => h.Reference!).ToList();
        Assert.True(refs.FindLastIndex(r => r.StartsWith("present")) < refs.FindIndex(r => r.StartsWith("needed")));

        // repository level: the old answer, said to be repository-level
        Assert.Equal("present: same repository" + CatalogStore.ProjectNotKnown, (await One("GammaTool", P("Multi"))).Reference);
    }

    /// <summary>Spec 3e: a long pass stopped at a step (logoff, reboot, kill) resumes there; nothing finished is redone.</summary>
    [Fact]
    public async Task A_stopped_pass_resumes_and_owes_the_exact_pass()
    {
        var root = await _store.AddRootAsync(_dir);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        int steps = 0;
        Task StopAtSecond(CancellationToken _) => ++steps == 2 ? throw new OperationCanceledException("stopped") : Task.CompletedTask;
        await Assert.ThrowsAsync<OperationCanceledException>(() => _store.IndexCodeAsync(_ex, gate: StopAtSecond));

        var after = await _store.IndexCodeAsync(_ex);
        Assert.Equal(4, after.Count);
        Assert.Equal(1, after.Count(r => r.Parsed == 0 && r.Files > 0));    // the first repository was kept, not re-parsed
        Assert.Equal(3, after.Count(r => r.Parsed > 0));

        // C#/VB parsed without an exact pass (no scip here): owed, remembered across runs until one completes
        await using var c = new Npgsql.NpgsqlConnection(CatalogStore.DefaultConnection + ";Pooling=false");
        await c.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand($"select path from {_schema}.code_repo where precise_due order by path", c);
        var due = new List<string>();
        await using (var r = await cmd.ExecuteReaderAsync()) while (await r.ReadAsync()) due.Add(r.GetString(0));
        Assert.Equal(new[] { P("App"), P("Legacy"), P("Lib") }, due);
    }

    [Fact]
    public async Task Index_query_and_stay_fresh()
    {
        var root = await _store.AddRootAsync(_dir);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        var first = await _store.IndexCodeAsync(_ex);
        Assert.Equal(4, first.Count);
        Assert.All(first, r => Assert.Equal(0, r.Errors));

        // 1: every partition fresh at its commit; the library is known from the consumer's project reference.
        var status = await _store.CodeStatusAsync();
        Assert.All(status, s => Assert.StartsWith("fresh", s.State));
        Assert.Equal("fresh (no git)", status.Single(s => s.Path == P("Legacy")).State);
        Assert.Equal(P(@"Legacy\src\FlowCalc.cs"), Assert.Single(await _store.FindCodeAsync("OrificeFlow")).Path);
        var lib = status.Single(s => s.Path == P("Lib"));
        Assert.Equal(Git(P("Lib"), "rev-parse", "HEAD"), lib.IndexedCommit);
        Assert.True(lib.Library);
        Assert.Equal(1, lib.UsedBy);

        // 2: a planned duplicate of the library helper → adopt, reference already present.
        var adopt = await _store.SimilarAsync("IsRegistered", "bool IsRegistered(string s)", null, P(@"App\src"));
        Assert.Equal("adopt", adopt.Verdict);
        Assert.Equal(P(@"Lib\src\UnitCatalog.cs"), adopt.Candidates[0].Path);
        Assert.StartsWith("present: project reference", adopt.Candidates[0].Reference);
        // near name → extend that type; reachable only inside its assembly → extend (expose it), not adopt.
        var near = await _store.SimilarAsync("IsUnitRegistered", null, null, P("App"));
        Assert.Equal("extend", near.Verdict);
        Assert.Equal("UnitCatalog", near.Candidates[0].Container);
        var hidden = await _store.SimilarAsync("FormatValue", null, null, P("App"));
        Assert.Equal("extend", hidden.Verdict);
        Assert.Contains("internal", hidden.Candidates[0].Match);
        Assert.Equal("build", (await _store.SimilarAsync("ExportBudgetPdf", null, null, P("App"))).Verdict);
        Assert.Equal("adopt", (await _store.SimilarAsync(null, null, "is the unit registered", P("App"))).Verdict);
        // name and need together: the need's adopt is not lost behind a name that matches nothing well
        var both = await _store.SimilarAsync("ExportBudgetPdf", null, "is the unit registered", P("App"));
        Assert.Equal(("adopt", "IsRegistered"), (both.Verdict, both.Candidates[0].Symbol));

        // 2b (code half): a non-C# function found by name.
        var py = Assert.Single(await _store.FindCodeAsync("get_allocations"), h => h.Lang == "python");
        Assert.Equal((P(@"Py\grid\api_client.py"), 1), (py.Path, py.Line));

        // Summary notes: what the file defines, on find hits, on the type (not each member), and on search results.
        Assert.Equal("function: get_allocations", py.Note);
        Assert.Equal("class UnitCatalog (2 members)",
            (await _store.FindCodeAsync("UnitCatalog")).First(h => h.Kind == "class").Note);
        var mem = await _store.MembersAsync("UnitCatalog");
        Assert.NotNull(mem.Single(m => m.Kind == "class").Note);
        Assert.All(mem.Where(m => m.Kind != "class"), m => Assert.Null(m.Note));
        var found = await _store.SearchAsync(new SearchQuery("UnitCatalog", Kind: "code"));
        Assert.Equal("class UnitCatalog (2 members)", found.Single(h => h.Name == "UnitCatalog.cs").Note);
        Assert.Equal("tests: class UnitCatalogTests (1 member)", found.Single(h => h.Name == "UnitCatalogTests.cs").Note);

        // refs and tests-for: the consumer's call and the test, with the enclosing test method.
        var refs = await _store.RefsAsync("UnitCatalog.IsRegistered");
        Assert.Contains(refs.References, r => r.Path == P(@"App\src\Program.cs"));
        var tests = await _store.TestsForAsync("IsRegistered");
        Assert.Equal("IsRegistered_ReportsKnown", Assert.Single(tests.References).In);
        Assert.Contains(await _store.MembersAsync("UnitCatalog"), m => m.Symbol == "FormatValue");

        // 4o: the stored excerpt is redacted; 4n (owner 2026-11-29): a restriction is a handling marking, so agents get
        // the content with the marking on the answer, not metadata only.
        var mine = Assert.Single(await _store.FindCodeAsync("HiddenThing"));
        Assert.Contains("[redacted]", mine.Signature);
        Assert.DoesNotContain("hunter2", mine.Signature);
        await using (var agent = new CatalogStore(schema: _schema) { AgentView = true })
        {
            var theirs = Assert.Single(await agent.FindCodeAsync("HiddenThing"));
            Assert.Equal("NDA", theirs.Restricted);
            Assert.Equal(mine.Signature, theirs.Signature);
            Assert.Contains("restricted (NDA)", theirs.Match);
            Assert.Contains("derived from it", theirs.Match);
        }
        // The restriction follows the catalog without the file changing (a rule change re-derives the entry only).
        await using (var c = new Npgsql.NpgsqlConnection(CatalogStore.DefaultConnection + ";Pooling=false"))
        {
            await c.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand($"update {_schema}.entry set restricted_suggested = null where path = @p", c);
            cmd.Parameters.AddWithValue("p", P(@"App\Client-NDA\Vault.cs"));
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        Assert.Equal(0, (await _store.IndexCodeAsync(_ex, P("App"))).Sum(r => r.Parsed));
        await using (var agent = new CatalogStore(schema: _schema) { AgentView = true })
        {
            var now = Assert.Single(await agent.FindCodeAsync("HiddenThing"));
            Assert.Null(now.Restricted);
            Assert.NotNull(now.Signature);
        }

        // 3: one changed file → only that file of that partition is parsed again.
        File.AppendAllText(P(@"App\src\Program.cs"), "\npublic static class Extra { public static int Twice(int x) => 2 * x; }\n");
        // saved, not re-indexed (and not committed): the hit says dirty; stale covers commits only
        Assert.True((await _store.FindCodeAsync("Main")).Single(h => h.Path == P(@"App\src\Program.cs")).Dirty);
        Assert.Null((await _store.FindCodeAsync("IsRegistered")).First(h => h.Path == P(@"Lib\src\UnitCatalog.cs")).Dirty);
        var again = await _store.IndexCodeAsync(_ex);
        Assert.Null((await _store.FindCodeAsync("Main")).Single(h => h.Path == P(@"App\src\Program.cs")).Dirty);
        Assert.Equal(1, again.Sum(r => r.Parsed));
        Assert.Equal(1, again.Single(r => r.Repo == P("App")).Parsed);
        Assert.Single(await _store.FindCodeAsync("Twice"));

        // 4: a commit moves HEAD → stale (and marked on answers) until refreshed.
        File.AppendAllText(P(@"Lib\src\UnitCatalog.cs"), "\n// note\n");
        Commit("Lib", "second");
        Assert.Equal("stale", (await _store.CodeStatusAsync()).Single(s => s.Path == P("Lib")).State);
        Assert.True((await _store.FindCodeAsync("IsRegistered")).First(h => h.Repo == P("Lib")).Stale);
        await _store.IndexCodeAsync(_ex, P("Lib"));
        Assert.Equal("fresh", (await _store.CodeStatusAsync()).Single(s => s.Path == P("Lib")).State);
    }

    [Fact]
    public void Head_read_without_git_matches_git()
    {
        Assert.Equal(Git(P("Py"), "rev-parse", "HEAD"), GitHead.Read(P("Py")).Commit);
        Git(P("Py"), "pack-refs", "--all");                                  // ref moved into packed-refs
        Assert.Equal(Git(P("Py"), "rev-parse", "HEAD"), GitHead.Read(P("Py")).Commit);
        Assert.Null(GitHead.Read(P(@"Py\grid")).Commit);                     // not a repository root
    }
}
