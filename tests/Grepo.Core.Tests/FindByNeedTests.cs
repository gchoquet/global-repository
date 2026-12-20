using System.Diagnostics;
using Grepo.Core.Code;
using Grepo.Core.Store;

namespace Grepo.Core.Tests;

public class SymbolTextTests
{
    private static string? Summary(string code, int line, string lang = "csharp") => SymbolText.Summary(code.Split('\n'), line, lang);

    [Fact]
    public void Summary_is_the_comment_above_past_attributes_with_tags_removed()
    {
        const string code = "class C\n{\n    /// <summary>Keeps a value inside <see cref=\"Limits\"/>.</summary>\n    [Obsolete]\n    int Clamp(int v) => v;\n\n    int Other(int v) => v;\n}";
        Assert.Equal("Keeps a value inside Limits.", Summary(code, 5));
        Assert.Null(Summary(code, 7));                                        // a blank line: the comment is not this one's
    }

    [Fact]
    public void Summary_reads_block_comments_and_python_docstrings()
    {
        Assert.Equal("Adds the two amounts together.", Summary("/**\n * Adds the two amounts together.\n */\nfunction add(a, b) {}", 4, "javascript"));
        Assert.Equal("Turns kilopascals into pounds per square inch.",
            Summary("def to_psi(kpa,\n           digits=2):\n    \"\"\"Turns kilopascals into pounds per square inch.\"\"\"\n    return kpa", 1, "python"));
        Assert.Null(Summary("int total; /* running */\nint Next() => 1;", 2));
    }

    [Fact]
    public void Summary_is_redacted()
    {
        var s = Summary("// sign in with password=hunter2 first\nvoid Connect() {}", 2);
        Assert.Contains("[redacted]", s);
        Assert.DoesNotContain("hunter2", s);
    }

    [Fact]
    public void Search_terms_weigh_the_name_and_drop_filler()
    {
        var terms = CatalogStore.SearchTerms("ToPsi", "Pressure", @"C:\x\Converters.cs", "Changes the unit of a reading.");
        Assert.Equal(SymbolText.NameWeight, terms.Count(t => t == "psi"));
        Assert.Equal(1, terms.Count(t => t == "pressure"));
        Assert.Contains("unit", terms);
        Assert.DoesNotContain("the", terms);
    }
}

/// <summary>Phase 9 end to end: a job described in words that are in no name finds the routine by its own comment.</summary>
public sealed class FindByNeedIntegrationTests : IAsyncLifetime
{
    private readonly string _schema = "t_" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "grepo-need-" + Guid.NewGuid().ToString("N")[..8]);
    private CatalogStore _store = null!;

    private void W(string rel, string text)
    {
        var p = Path.Combine(_dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-C", Path.Combine(_dir, "App"), "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false" }.Concat(args))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
    }

    public async Task InitializeAsync()
    {
        W(@"App\App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        W(@"App\Guard.cs", """
namespace Demo;
public static class Guard
{
    /// <summary>Gives the full location for a relative entry, refusing one that would climb outside the base folder.</summary>
    public static string Under(string root, string relative) => root + relative;

    /// <summary>Reads a settings value.</summary>
    public static string Lookup(string key) => key;
}
""");
        W(@"App\Client-NDA\Tariff.cs", """
/// <summary>Works out the demurrage owed for a late vessel.</summary>
public static class Tariff { public static double Owed(int days) => days; }
""");
        Git("init", "-q"); Git("add", "-A"); Git("commit", "-q", "-m", "first");
        _store = new CatalogStore(schema: _schema);
        await Database.Schemas.WaitAsync();
        try { await _store.EnsureSchemaAsync(); }
        finally { Database.Schemas.Release(); }
        var root = await _store.AddRootAsync(_dir);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        var ex = CodeExtractor.Locate(out var problem) ?? throw new InvalidOperationException(problem);
        await _store.IndexCodeAsync(ex);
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
    public async Task A_need_in_other_words_than_the_name_finds_the_routine_by_its_comment()
    {
        var from = Path.Combine(_dir, "App");
        // a whole task sentence, sharing no word with the member's name
        var a = await _store.SimilarAsync(null, null,
            "a tool gets a relative file name and must return the absolute location, refusing anything that escapes the folder", from);
        Assert.Equal("Under", a.Candidates[0].Symbol);
        Assert.Equal("check", a.Verdict);                                     // the name gives no ground for adopt or extend
        Assert.StartsWith("Gives the full location", a.Candidates[0].Summary);
        Assert.Contains("Gives the full location", Compact.Similar(a));

        // one shared word is not a match worth reading; no shared word is no candidate at all
        Assert.Equal("build", (await _store.SimilarAsync(null, null, "render a settings dialog", from)).Verdict);
        Assert.Empty((await _store.SimilarAsync(null, null, "zzz qqq", from)).Candidates);

        // a restricted file's comment comes with the marking
        var t = (await _store.SimilarAsync(null, null, "demurrage for a late vessel", from)).Candidates[0];
        Assert.Equal("NDA", t.Restricted);
        Assert.Contains("restricted (NDA)", t.Match);
    }

    [Fact]
    public async Task Descriptions_written_by_a_local_model_are_searched_and_survive_a_reparse()
    {
        var from = Path.Combine(_dir, "App");
        const string need = "fetch a configuration option for the program";
        Assert.DoesNotContain("[AI]", (await _store.SimilarAsync(null, null, need, from)).Candidates.FirstOrDefault()?.Summary ?? "");

        // requests: one per describable definition, restricted code left out unless asked for
        var requests = new StringWriter();
        var done = await _store.ExportDescriptionsAsync(_dir, requests);
        Assert.Equal(1, done.RestrictedLeftOut);                              // Tariff and Owed share one line: one request
        Assert.DoesNotContain("demurrage", requests.ToString());
        var lines = requests.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal(done.Requests, lines.Count);
        var lookup = lines.Single(l => l.GetProperty("user").GetString()!.Contains("string Lookup(", StringComparison.Ordinal)
                                       && !l.GetProperty("user").GetString()!.Contains("static class Guard", StringComparison.Ordinal));

        // a comment would win over a description as the text shown; the words of both are searched
        var answer = System.Text.Json.JsonSerializer.Serialize(new { id = lookup.GetProperty("id").GetString(), text = "Fetches one configuration option of the program by its key." });
        var got = await _store.ImportDescriptionsAsync(new StringReader(answer + "\n{\"id\":\"x\",\"text\":null}\nnot json\n"), "test-model");
        Assert.Equal((1, 1, 2), (got.Descriptions, got.Definitions, got.Unusable));
        var hit = (await _store.SimilarAsync(null, null, need, from)).Candidates[0];
        Assert.Equal(("Lookup", "check"), (hit.Symbol, hit.Verdict));
        Assert.Equal("Reads a settings value.", hit.Summary);

        // the file changes elsewhere: it is parsed again, and the description of the unchanged routine comes back
        W(@"App\Guard.cs", File.ReadAllText(Path.Combine(from, "Guard.cs")) + "\npublic static class Later { }\n");
        var ex = CodeExtractor.Locate(out var problem) ?? throw new InvalidOperationException(problem);
        Assert.Equal(1, (await _store.IndexCodeAsync(ex)).Sum(r => r.Parsed));
        Assert.Equal("Lookup", (await _store.SimilarAsync(null, null, need, from)).Candidates[0].Symbol);
        var again = new StringWriter();
        await _store.ExportDescriptionsAsync(_dir, again);
        Assert.DoesNotContain("string Lookup(string key) => key;\\n\"", again.ToString());
        Assert.DoesNotContain(lookup.GetProperty("id").GetString()!, again.ToString());
    }

    private async Task<(int Asked, string Text)> DescribeQueueAsync(string words)
    {
        var requests = new StringWriter();
        var done = await _store.ExportDescriptionsAsync(_dir, requests);
        var answers = string.Join("\n", requests.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => System.Text.Json.JsonSerializer.Serialize(new { id = System.Text.Json.JsonDocument.Parse(l).RootElement.GetProperty("id").GetString(), text = words })));
        await _store.ImportDescriptionsAsync(new StringReader(answers), "test-model");
        return (done.Requests, requests.ToString());
    }

    private async Task<DescriptionCheck> ReindexAsync()
    {
        var ex = CodeExtractor.Locate(out var problem) ?? throw new InvalidOperationException(problem);
        return (await _store.IndexCodeAsync(ex)).Aggregate(new DescriptionCheck(), (a, r) => a.Plus(r.Descriptions ?? new DescriptionCheck()));
    }

    [Fact]
    public async Task An_edit_that_leaves_a_description_true_keeps_it_and_one_that_may_not_queues_it()
    {
        var from = Path.Combine(_dir, "App");
        var file = Path.Combine(from, "Guard.cs");
        W(@"App\Guard.cs", File.ReadAllText(file) + "\npublic static class Plain\n{\n    public static int Twice(int n) => n * 2;\n    public static int Thrice(int n) => n * 3;\n}\n");
        var first = await ReindexAsync();
        Assert.True(first.New >= 3);
        var asked = await DescribeQueueAsync("Multiplies a whole number so that doubling happens for the caller.");
        Assert.True(asked.Asked >= 3);
        var after = (await _store.DescribeStatusAsync(_dir)).Single();
        Assert.Equal((0, after.RestrictedWaiting), (after.Outdated, after.Pending));          // only restricted code is left waiting

        // nothing changed: nothing to do
        Assert.Equal(0, (await ReindexAsync()).Restamped);

        // Twice: only its body changes. Thrice: its signature changes. Lookup: only its comment changes.
        var text = File.ReadAllText(file)
            .Replace("n * 2;", "n + n;")
            .Replace("Thrice(int n)", "Thrice(long n)")
            .Replace("/// <summary>Reads a settings value.</summary>", "/// <summary>Reads a settings value, or nothing.</summary>");
        W(@"App\Guard.cs", text);
        var edit = await ReindexAsync();
        Assert.Equal((3, 2), (edit.Restamped, edit.Outdated));      // Twice, and the two classes whose bodies hold an edit; Thrice and Lookup are outdated
        var status = (await _store.DescribeStatusAsync(_dir)).Single();
        Assert.Equal((2, status.RestrictedWaiting), (status.Outdated, status.Pending));

        // an outdated description is shown as outdated, and only the outdated ones are queued
        var shown = (await _store.SimilarAsync(null, null, "doubling happens for the caller thrice", from)).Candidates.First(c => c.Symbol == "Thrice");
        Assert.Contains("[AI, outdated]", shown.Summary);
        var twice = (await _store.SimilarAsync(null, null, "doubling happens for the caller twice", from)).Candidates.First(c => c.Symbol == "Twice");
        Assert.StartsWith("[AI] ", twice.Summary);
        var queue = new StringWriter();
        await _store.ExportDescriptionsAsync(_dir, queue);
        Assert.Contains("long n", queue.ToString());
        Assert.DoesNotContain("n + n", queue.ToString());

        // the same edit read again is not counted again; answering the queue makes the descriptions current
        Assert.Equal(0, (await ReindexAsync()).Outdated);
        await DescribeQueueAsync("Multiplies a number by three.");
        var last = (await _store.DescribeStatusAsync(_dir)).Single();
        Assert.Equal((0, last.RestrictedWaiting), (last.Outdated, last.Pending));
        Assert.StartsWith("[AI] ", (await _store.SimilarAsync(null, null, "multiplies a number by three", from)).Candidates.First(c => c.Symbol == "Thrice").Summary);

        // a routine that goes away takes its state with it
        W(@"App\Guard.cs", text.Replace("public static int Twice(int n) => n + n;", ""));
        Assert.Equal(1, (await ReindexAsync()).Removed);
    }

    [Fact]
    public async Task Describe_run_works_through_the_queue_with_any_program_that_reads_requests_and_writes_answers()
    {
        // the program is a stand-in model: it answers every request with one fixed sentence
        var script = Path.Combine(_dir, "answer.ps1");
        File.WriteAllText(script, "param($in, $out)\nGet-Content -LiteralPath $in | ForEach-Object { $id = ($_ | ConvertFrom-Json).id; @{ id = $id; text = 'Answers a question about the settings of the program.' } | ConvertTo-Json -Compress } | Set-Content -LiteralPath $out\n");
        var shell = Environment.GetEnvironmentVariable("windir") is { } w ? Path.Combine(w, @"System32\WindowsPowerShell\v1.0\powershell.exe") : "powershell";
        var ran = await _store.DescribeRunAsync(_dir, shell, $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" {{in}} {{out}}", "stand-in", batch: 2);
        Assert.True(ran.Rounds >= 2);                                         // two at a time
        Assert.Equal(ran.Requests, ran.Described);
        Assert.Equal("the queue is empty", ran.Stopped);
        Assert.Equal(1, ran.RestrictedLeftOut);                               // restricted code is not handed to the program
        var status = (await _store.DescribeStatusAsync(_dir)).Single();
        Assert.Equal((0, status.RestrictedWaiting), (status.Outdated, status.Pending));
    }
}
