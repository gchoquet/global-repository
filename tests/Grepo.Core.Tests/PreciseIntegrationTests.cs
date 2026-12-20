using System.Diagnostics;
using Grepo.Core.Code;
using Grepo.Core.Store;

namespace Grepo.Core.Tests;

/// <summary>
/// Compiler-precise references end to end (spike S1 wrapper): two throwaway repositories, a library with two
/// same-named methods in different classes and a consumer that calls both on different lines. Name matching cannot
/// tell the calls apart; scip-dotnet run on a mirror (with the referenced repository mirrored beside it) can.
/// </summary>
public sealed class PreciseIntegrationTests : IAsyncLifetime
{
    private readonly string _schema = "t_" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "grepo-precise-" + Guid.NewGuid().ToString("N")[..8]);
    private CatalogStore _store = null!;

    private void W(string rel, string text)
    {
        var p = Path.Combine(_dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false" }.Concat(args))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
    }

    private string P(string rel) => Path.Combine(_dir, rel);

    public async Task InitializeAsync()
    {
        const string proj = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n";
        W(@"Lib\Lib.csproj", proj + "</Project>\n");
        W(@"Lib\src\UnitCatalog.cs", "namespace Units;\npublic static class UnitCatalog\n{\n    static UnitCatalog() { }\n    public static bool IsRegistered(string symbol) => symbol != null;\n}\n");
        W(@"Lib\src\Other.cs", "namespace Units;\npublic static class Other\n{\n    public static bool IsRegistered(string symbol) => false;\n}\n");
        W(@"App\App.csproj", proj + "  <ItemGroup>\n    <ProjectReference Include=\"..\\Lib\\Lib.csproj\" />\n  </ItemGroup>\n</Project>\n");
        W(@"App\src\Program.cs", """
public static class Program
{
    public static void Main()
    {
        var a = Units.UnitCatalog.IsRegistered("kPa");
        var b = Units.Other.IsRegistered("kPa");
    }
}
""");
        foreach (var r in new[] { "Lib", "App" })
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
        foreach (var d in new[] { _dir, ScipIndexer.WorkDirFor(_dir) })
        {
            if (!Directory.Exists(d)) continue;
            foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            try { Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Compiler_tells_same_named_methods_apart_across_repositories()
    {
        var ex = CodeExtractor.Locate(out var p1) ?? throw new InvalidOperationException(p1);
        var scip = ScipIndexer.Locate(out var p2) ?? throw new InvalidOperationException(p2);
        var root = await _store.AddRootAsync(_dir);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        var res = await _store.IndexCodeAsync(ex, scip: scip);
        Assert.All(res, r => Assert.DoesNotContain("failed", r.Precise ?? ""));

        var status = await _store.CodeStatusAsync();
        Assert.All(status, s => Assert.Equal("fresh", s.Precise));
        Assert.All(status, s => Assert.True(s.PreciseRefs > 0));

        var program = P(@"App\src\Program.cs");
        var unit = await _store.RefsAsync("UnitCatalog.IsRegistered");
        Assert.StartsWith("compiler", unit.Precision);
        var call = Assert.Single(unit.References, r => r.Path == program);
        Assert.Equal((5, "compiler", "Main"), (call.Line, call.Precision, call.In));

        // a type with a static constructor: still answered by the compiler (the .cctor is one of its definitions)
        var type = await _store.RefsAsync("UnitCatalog");
        Assert.StartsWith("compiler", type.Precision);
        Assert.Contains(type.References, r => r.Path == program && r.Line == 5 && r.Precision == "compiler");

        var other = await _store.RefsAsync("Other.IsRegistered");
        Assert.Equal(6, Assert.Single(other.References, r => r.Path == program).Line);

        // nothing changed → the precise pass is not repeated
        var again = await _store.IndexCodeAsync(ex, scip: scip);
        Assert.All(again, r => Assert.Null(r.Precise));

        // A change parsed without an exact pass (the watcher's quick refresh) is owed one: the next run with the
        // compiler does it although that run itself sees no change (it used to be skipped as "up to date").
        File.AppendAllText(program, "\n// edited\n");
        Assert.Equal(1, (await _store.IndexCodeAsync(ex, P("App"))).Single().Parsed);
        var owed = await _store.IndexCodeAsync(ex, scip: scip);
        Assert.Equal(0, owed.Sum(r => r.Parsed));
        Assert.NotNull(owed.Single(r => r.Repo == P("App")).Precise);
        Assert.All(await _store.IndexCodeAsync(ex, scip: scip), r => Assert.Null(r.Precise));   // and then settled
    }
}
