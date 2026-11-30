using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Grepo.Core.Code;

public sealed record CodeDef(string Name, string Kind, int Line, int EndLine, string? Container, string? Qual, string? Sig);

public sealed record CodeExtract(string Path, string? Hash, string? Err, IReadOnlyList<CodeDef> Defs,
    IReadOnlyList<(string Name, int Line)> Refs, IReadOnlyList<(string Module, int Line)>? Imports = null);

/// <summary>
/// Runs the tree-sitter helper (tools\grepo-ts\extract.py, decision D1: Python helpers as separate processes) and
/// streams one result per file. Read-only and offline: the helper only opens the files it is given and only uses
/// grammars already cached (spec 3 Must 8). Runs below normal priority (spec 3e, lightweight in the background).
/// </summary>
public sealed class CodeExtractor
{
    public string Python { get; }
    public string Script { get; }
    public string GrammarCache { get; }

    public CodeExtractor(string python, string script, string grammarCache)
    {
        Python = python; Script = script; GrammarCache = grammarCache;
    }

    /// <summary>
    /// Finds the helper from the environment (GREPO_TS_PYTHON, GREPO_TS_SCRIPT, GREPO_TS_CACHE) or next to the build:
    /// the repository's tools\grepo-ts: extract.py, its .venv (pinned in spike S2: py-tree-sitter 0.27, language pack
    /// 1.28) and the pre-downloaded grammars (moved out of Spike\S2 2026-11-29). An installed copy (outside the repository) finds it through grepo-home.txt
    /// beside the exe, which holds the repository folder.
    /// </summary>
    public static CodeExtractor? Locate(out string problem)
    {
        var home = GrepoHome.Find();
        var script = Environment.GetEnvironmentVariable("GREPO_TS_SCRIPT")
                     ?? (home != null ? Path.Combine(home, "tools", "grepo-ts", "extract.py") : null);
        var python = Environment.GetEnvironmentVariable("GREPO_TS_PYTHON")
                     ?? (home != null ? Path.Combine(home, "tools", "grepo-ts", ".venv", "Scripts", "python.exe") : null);
        var cache = Environment.GetEnvironmentVariable("GREPO_TS_CACHE")
                    ?? (home != null ? Path.Combine(home, "tools", "grepo-ts", "grammars") : null);
        if (script == null || !File.Exists(script)) { problem = "tree-sitter helper not found (set GREPO_TS_SCRIPT)"; return null; }
        if (python == null || !File.Exists(python)) { problem = $"Python for the helper not found: {python} (set GREPO_TS_PYTHON)"; return null; }
        if (cache == null || !Directory.Exists(cache)) { problem = $"grammar cache not found: {cache} (set GREPO_TS_CACHE)"; return null; }
        problem = "";
        return new CodeExtractor(Path.GetFullPath(python), Path.GetFullPath(script), Path.GetFullPath(cache));
    }

    public async IAsyncEnumerable<CodeExtract> RunAsync(IReadOnlyList<(string Path, string Lang)> jobs,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (jobs.Count == 0) yield break;
        var psi = new ProcessStartInfo(Python)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-I");                       // isolated: no user site, no script-dir imports
        psi.ArgumentList.Add(Script);
        psi.ArgumentList.Add("--cache");
        psi.ArgumentList.Add(GrammarCache);
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start the tree-sitter helper");
        Grepo.Core.Content.LowPriority.Child(p);         // below-normal CPU, very-low I/O (spec 3e)

        var stderr = new StringBuilder();
        p.ErrorDataReceived += (_, e) => { if (e.Data != null && stderr.Length < 4000) stderr.AppendLine(e.Data); };
        p.BeginErrorReadLine();

        var writer = Task.Run(async () =>
        {
            var w = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = false };
            try
            {
                foreach (var j in jobs)
                {
                    ct.ThrowIfCancellationRequested();
                    await w.WriteLineAsync(JsonSerializer.Serialize(new { p = j.Path, l = j.Lang }));
                }
                await w.FlushAsync();
            }
            catch (IOException) { }                       // helper died; the reader reports it
            finally { try { w.Close(); } catch (IOException) { } }
        }, ct);

        int got = 0;
        while (true)
        {
            var line = await p.StandardOutput.ReadLineAsync(ct);
            if (line == null) break;
            if (line.Length == 0) continue;
            got++;
            yield return Parse(line);
        }
        await writer;
        await p.WaitForExitAsync(ct);
        if (got < jobs.Count)
            throw new InvalidOperationException($"tree-sitter helper stopped after {got} of {jobs.Count} files (exit {p.ExitCode}): {stderr.ToString().Trim()}");
    }

    private static CodeExtract Parse(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var r = doc.RootElement;
        var defs = new List<CodeDef>();
        foreach (var d in r.GetProperty("defs").EnumerateArray())
            defs.Add(new CodeDef(d[0].GetString()!, d[1].GetString()!, d[2].GetInt32(), d[3].GetInt32(),
                d[4].ValueKind == JsonValueKind.Null ? null : d[4].GetString(),
                d[5].ValueKind == JsonValueKind.Null ? null : d[5].GetString(),
                d[6].ValueKind == JsonValueKind.Null ? null : d[6].GetString()));
        var refs = new List<(string, int)>();
        foreach (var x in r.GetProperty("refs").EnumerateArray()) refs.Add((x[0].GetString()!, x[1].GetInt32()));
        var imports = new List<(string, int)>();
        if (r.TryGetProperty("imports", out var im))
            foreach (var x in im.EnumerateArray()) imports.Add((x[0].GetString()!, x[1].GetInt32()));
        return new CodeExtract(r.GetProperty("p").GetString()!, Str(r, "hash"), Str(r, "err"), defs, refs, imports);
    }

    private static string? Str(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
