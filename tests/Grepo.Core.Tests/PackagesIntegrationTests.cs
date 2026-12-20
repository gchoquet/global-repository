using System.Diagnostics;
using Grepo.Core.Code;
using Grepo.Core.Store;

namespace Grepo.Core.Tests;

/// <summary>
/// Phase 4 end to end (spec 3f, acceptance 2a and 4i): packages with requested and resolved versions (PackageReference,
/// central Directory.Packages.props, obj\project.assets.json, requirements.txt, undeclared Python imports), drift,
/// "what is my .docx library?" with entry points and wrappers, deps and used-by with evidence.
/// </summary>
public sealed class PackagesIntegrationTests : IAsyncLifetime
{
    private readonly string _schema = "t_" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "grepo-pkg-" + Guid.NewGuid().ToString("N")[..8]);
    private CatalogStore _store = null!;

    private void W(string rel, string text)
    {
        var p = Path.Combine(_dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private string P(string rel) => Path.Combine(_dir, rel);

    private static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false" }.Concat(args))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
    }

    public async Task InitializeAsync()
    {
        W(@"Lib\Lib.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <PackageReference Include="DocumentFormat.OpenXml" Version="3.1.1" />
  </ItemGroup>
</Project>
""");
        W(@"Lib\obj\project.assets.json", """{"version": 3, "libraries": {"DocumentFormat.OpenXml/3.1.1": {"type": "package"}, "Lib/1.0.0": {"type": "project"}}}""");
        W(@"Lib\src\WordDoc.cs", """
using DocumentFormat.OpenXml.Packaging;

public class WordDoc
{
    public void Read(string path)
    {
        using var d = WordprocessingDocument.Open(path, false);
    }
}
""");
        W(@"App\Directory.Packages.props", """
<Project>
  <ItemGroup>
    <PackageVersion Include="DocumentFormat.OpenXml" Version="3.0.2" />
  </ItemGroup>
</Project>
""");
        W(@"App\App.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <ProjectReference Include="..\Lib\Lib.csproj" />
    <PackageReference Include="DocumentFormat.OpenXml" />
  </ItemGroup>
</Project>
""");
        W(@"App\src\Program.cs", "public static class Program { public static void Main() { new WordDoc().Read(\"a.docx\"); } }\n");
        W(@"Py\requirements.txt", "# tools\nopenpyxl==3.1.2\n");
        W(@"Py\tool.py", "import openpyxl\nimport docx\nimport os\nimport helpers\n\nwb = openpyxl.load_workbook('x.xlsx')\n");
        W(@"Py\helpers.py", "def nothing():\n    pass\n");
        foreach (var r in new[] { "Lib", "App", "Py" })
        {
            Git(P(r), "init", "-q");
            Git(P(r), "add", "-A");
            Git(P(r), "commit", "-q", "-m", "first");
        }
        _store = new CatalogStore(schema: _schema);
        await Database.Schemas.WaitAsync();
        try { await _store.EnsureSchemaAsync(); }
        finally { Database.Schemas.Release(); }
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
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Packages_library_drift_and_used_by()
    {
        var ex = CodeExtractor.Locate(out var problem) ?? throw new InvalidOperationException(problem);
        var root = await _store.AddRootAsync(_dir);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        await _store.IndexCodeAsync(ex);

        // versions: requested from the project or the central props, resolved from the restore output
        var lib = Assert.Single(await _store.PackagesAsync("DocumentFormat.OpenXml", P("Lib")));
        Assert.Equal(("3.1.1", "3.1.1", 3), (lib.Requested, lib.Resolved, lib.Line));
        var app = Assert.Single(await _store.PackagesAsync("DocumentFormat.OpenXml", P("App")));
        Assert.Equal("3.0.2", app.Requested);
        Assert.Contains("Directory.Packages.props", app.Source);

        // Python: declared (requirements) and undeclared (import); stdlib and local modules are not packages
        var py = await _store.PackagesAsync(repo: P("Py"));
        Assert.Contains(py, u => u.Name == "openpyxl" && u.Requested == "==3.1.2" && u.Resolved == "3.1.2");
        Assert.Contains(py, u => u.Name == "python-docx" && u.Source.StartsWith("import"));
        Assert.DoesNotContain(py, u => u.Name is "os" or "helpers");

        // 4i: drift, and used-by with evidence
        Assert.Contains(await _store.DriftAsync(), d => d.Package == "DocumentFormat.OpenXml" && d.Versions.Count == 2);
        var usedBy = await _store.UsedByAsync(P("Lib"));
        var edge = Assert.Single(usedBy.Repositories);
        Assert.Equal((P("App"), "project", P(@"App\App.csproj"), 3), (edge.From, edge.Kind, edge.Evidence, edge.Line));
        Assert.Equal("3.1.2", Assert.Single((await _store.UsedByAsync("openpyxl")).Packages).Resolved);
        Assert.Contains((await _store.DepsAsync(P(@"App\src"))).Repositories, d => d.To == P("Lib"));

        // 2a: what is my .docx library? versions, entry point (file, line) and the wrapper around it
        var docx = await _store.LibraryAsync(".docx");
        var openxml = docx.Single(a => a.Package == "DocumentFormat.OpenXml");
        Assert.True(openxml.OnDrive);
        var inLib = openxml.Repos.Single(r => r.Repo == P("Lib"));
        Assert.Equal(new[] { "3.1.1" }, inLib.Resolved);
        Assert.Equal((P(@"Lib\src\WordDoc.cs"), 7), (inLib.EntryPoints[0].Path, inLib.EntryPoints[0].Line));
        Assert.Contains("WordDoc", inLib.Wrappers);
        Assert.Contains(docx, a => a.Package == "python-docx" && a.Repos.Any(r => r.Repo == P("Py")));
        Assert.Contains(docx, a => a.Package == "NPOI" && !a.OnDrive);                    // a candidate not on the drive
        Assert.Contains(await _store.LibraryAsync("read pdf"), a => a.Package == "PdfPig");
        Assert.DoesNotContain(await _store.LibraryAsync("read pdf"), a => a.Package == "QuestPDF");   // generate only
    }
}
