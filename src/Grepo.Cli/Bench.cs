using System.Diagnostics;
using Grepo.Core.Content;
using Grepo.Core.Scan;
using Grepo.Core.Store;

namespace Grepo.Cli;

/// <summary>
/// `grepo bench`: checks the two speed promises (spec 4q and 4h) on this machine.
/// 4q: agents' questions answer in under 0.5 s at the 95th percentile, also while grepo indexes.
/// 4h: a build is not noticeably slower while grepo indexes at low priority.
/// The indexing load runs in a separate grepo process at the watcher's priority (below-normal CPU, very-low I/O), as it
/// does for real: it walks every primary root and reads document text, writing nothing new. Agents' questions go through
/// the agents' read-only login, as the MCP server does. Builds go to a scratch output folder.
/// </summary>
public static class Bench
{
    public sealed record Kind(string Name, int Runs, double P50, double P95, double Max, int Errors);
    /// <param name="CpuPercent">the whole machine's CPU while asking (grepo's own share is a few percent)</param>
    /// <param name="Fair">false when other programs kept the machine busy: the result says nothing about grepo</param>
    public sealed record Phase(string Load, IReadOnlyList<Kind> Kinds, double P95All, bool Pass, int CpuPercent, bool Fair);
    public sealed record Build(string Target, IReadOnlyList<double> IdleSeconds, IReadOnlyList<double> LoadSeconds, double SlowerPercent, bool Pass,
        bool Fair, string? Why);

    /// <summary>"Quiet" means the whole machine, not only grepo (the owner's run 2026-11-30: other sessions' test runs at 75% CPU).</summary>
    private const double QuietBelow = 0.20, BusyDuringQuietAbove = 0.25, BusyDuringLoadAbove = 0.40;

    private static void Say(string m) => Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");

    public static async Task<object> RunAsync(CatalogStore writer, int runs, string? buildTarget, bool skipBuild, bool skipLoad)
    {
        if (!skipBuild && !skipLoad)
        {
            buildTarget ??= FindOwnSolution();
            if (buildTarget == null || !(File.Exists(buildTarget) || Directory.Exists(buildTarget)))
                throw new ArgumentException(buildTarget == null
                    ? "grepo's own solution was not found: give a project or solution to build (--build <path>), or --no-build"
                    : $"nothing to build at {buildTarget}");
            Say($"will time builds of {buildTarget}");
        }
        Say("sampling questions from the catalog ...");
        var terms = await writer.BenchTermsAsync();
        await using var reader = new CatalogStore(Environment.GetEnvironmentVariable("GREPO_READER_CONN") ?? CatalogStore.ReaderConnection) { AgentView = true };

        var questions = new List<(string Kind, Func<Task> Ask)>();
        void Add(string kind, IEnumerable<string> words, Func<string, Task> ask) { foreach (var w in words) questions.Add((kind, () => ask(w))); }
        Add("search", terms.FileWords, w => reader.SearchAsync(new SearchQuery(w)));
        Add("find", terms.Symbols, w => reader.FindCodeAsync(w));
        Add("members", terms.Symbols, w => reader.MembersAsync(w));
        Add("refs", terms.Methods, w => reader.RefsAsync(w));
        Add("similar", terms.Methods, w => reader.SimilarAsync(w, null, null));
        Add("docs", terms.DocWords, w => reader.DocsAsync(w));
        Add("data", terms.ColumnWords, w => reader.DataAsync(w));

        Say("warming up ...");
        foreach (var q in questions) { try { await q.Ask(); } catch (Exception) { } }

        // quiet = no indexer running (the tray's own change check would be load we did not ask for) AND the machine idle:
        // other programs (builds, test runs, other sessions) slow every answer and make the comparison meaningless.
        // Returns false when the machine stayed busy for 10 minutes (the measurement then goes ahead, labelled unfair).
        async Task<bool> WaitQuiet()
        {
            for (int i = 0; i < 60 && await writer.IndexLockHolderAsync() is { } h; i++)
            {
                if (i == 0) Say($"waiting for {h.Holder} to finish indexing (since {h.Since.ToLocalTime():HH:mm}) ...");
                await Task.Delay(TimeSpan.FromSeconds(20));
            }
            var until = DateTime.UtcNow.AddMinutes(10);
            bool said = false;
            while (true)
            {
                var cpu = await CpuLoad.ProbeAsync(TimeSpan.FromSeconds(5), default);
                if (cpu < QuietBelow) { if (said) Say($"the machine is quiet now (CPU {cpu:P0})"); return true; }
                if (DateTime.UtcNow > until) { Say($"the machine stayed busy for 10 minutes (CPU {cpu:P0}): measuring anyway, marked not a fair test"); return false; }
                if (!said) { Say($"waiting for the machine to quiet down (CPU {cpu:P0}: other programs are busy; up to 10 minutes) ..."); said = true; }
                await Task.Delay(TimeSpan.FromSeconds(10));
            }
        }

        async Task<Phase> Ask(string load, double busyAbove)
        {
            Say($"asking {runs} of each question kind ({load}) ...");
            var cpuStart = CpuLoad.Now();
            var times = questions.Select(q => q.Kind).Distinct().ToDictionary(k => k, _ => new List<double>());
            var errors = times.Keys.ToDictionary(k => k, _ => 0);
            var byKind = questions.GroupBy(q => q.Kind).ToList();
            for (int i = 0; i < runs; i++)
                foreach (var g in byKind)
                {
                    var q = g.ElementAt(i % g.Count());
                    var sw = Stopwatch.StartNew();
                    try { await q.Ask(); times[g.Key].Add(sw.Elapsed.TotalSeconds); }
                    catch (Exception) { errors[g.Key]++; }
                }
            var kinds = times.Select(t => new Kind(t.Key, t.Value.Count, Pct(t.Value, 50), Pct(t.Value, 95),
                t.Value.Count > 0 ? Math.Round(t.Value.Max(), 3) : 0, errors[t.Key])).ToList();
            var p95 = Pct(times.Values.SelectMany(v => v).ToList(), 95);
            var cpu = cpuStart is { } t0 && CpuLoad.Now() is { } t1 ? CpuLoad.Load(t0, t1) : 0;
            return new Phase(load, kinds, p95, p95 < 0.5 && errors.Values.Sum() == 0 && kinds.All(k => k.P95 < 0.5),
                (int)Math.Round(cpu * 100), cpu <= busyAbove);
        }

        await WaitQuiet();
        var quiet = await Ask("machine quiet", BusyDuringQuietAbove);
        Phase? loaded = null;
        Build? build = null;
        if (!skipLoad)
        {
            using (var l = await StartLoadAsync())
            {
                loaded = await Ask("while grepo indexes", BusyDuringLoadAbove);
                StopLoad(l);
            }
        }
        string Line(Phase p) => $"{p.Load} (CPU {p.CpuPercent}%): 95% of questions under {p.P95All:F2} s: "
            + (!p.Fair ? "not a fair test (other programs kept the machine busy; run again when it is idle)"
               : p.Pass ? "pass" : "FAIL (target 0.5 s for every kind)")
            + string.Concat(p.Kinds.Where(k => k.P95 >= 0.5 || k.Errors > 0).Select(k => $"; {k.Name} {k.P95:F2} s" + (k.Errors > 0 ? $" ({k.Errors} errors)" : "")));
        var verdicts = new List<string> { Line(quiet) };
        if (loaded != null) verdicts.Add(Line(loaded));
        foreach (var v in verdicts) Say(v);
        if (!skipLoad && !skipBuild)
        {
            try { build = await BuildAsync(buildTarget, WaitQuiet); }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            { verdicts.Add("build: not measured: " + e.Message); Say(verdicts[^1]); }
        }

        if (build != null)
        {
            verdicts.Add($"build {build.IdleSeconds.Average():F1} s quiet vs {build.LoadSeconds.Average():F1} s while indexing ({build.SlowerPercent:+0;-0}%): "
                + (!build.Fair ? $"not a fair test ({build.Why})" : build.Pass ? "pass" : "FAIL (target: within 10%)"));
            Say(verdicts[^1]);
        }
        return new { verdicts, quiet, loaded, build, questionsPerKind = runs };
    }

    private static double Pct(List<double> v, int p)
    {
        if (v.Count == 0) return 0;
        var s = v.OrderBy(x => x).ToList();
        return Math.Round(s[Math.Min(s.Count - 1, (int)Math.Ceiling(p / 100.0 * s.Count) - 1)], 3);
    }

    /// <summary>Starts the indexing load and returns once it holds the index lock and is working (never measures without it).</summary>
    private static async Task<Process> StartLoadAsync()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exe = Environment.ProcessPath!;
        var psi = new ProcessStartInfo(exe, "bench-load") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        var p = Process.Start(psi)!;
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            Say("  load: " + e.Data);
            if (e.Data.StartsWith("started", StringComparison.Ordinal)) started.TrySetResult();
        };
        p.BeginErrorReadLine();
        LowPriority.Child(p);                                      // the watcher's priority: below-normal CPU, very-low I/O
        var done = await Task.WhenAny(started.Task, p.WaitForExitAsync(), Task.Delay(TimeSpan.FromMinutes(11)));
        if (done != started.Task) { StopLoad(p); throw new InvalidOperationException("the indexing load did not start (another indexer kept the lock)"); }
        await Task.Delay(TimeSpan.FromSeconds(10));                // let the walk get going
        return p;
    }

    private static void StopLoad(Process p)
    {
        try { if (!p.HasExited) p.Kill(true); p.WaitForExit(10_000); } catch (Exception) { }
    }

    /// <summary>
    /// The indexing load, in its own process (`grepo bench-load`): walk every primary root (only changes are written,
    /// as in a change check) and read document text (read and discarded), round and round until stopped.
    /// </summary>
    public static async Task<int> LoadAsync(CatalogStore store)
    {
        if (await store.IndexLockHolderAsync() is { } h) Console.Error.WriteLine($"waiting for {h.Holder} to finish indexing ...");
        await using var lk = await store.AcquireIndexLockAsync(TimeSpan.FromMinutes(10));
        if (lk == null) { Console.Error.WriteLine("another indexer is running"); return 1; }
        var docs = (await store.BenchTermsAsync()).DocPaths;
        Console.Error.WriteLine("started: walking the roots and reading documents at the watcher's priority");
        for (int round = 1; ; round++)
        {
            var roots = await store.ListRootsAsync();
            foreach (var r in roots.Where(r => r.Role == "primary" && Directory.Exists(r.Path)))
                await store.ScanRootAsync(r, roots.Where(x => x.Id != r.Id).Select(x => x.Path));
            int read = 0;
            foreach (var d in docs) { try { DocExtractor.Extract(d); read++; } catch (Exception) { } }
            Console.Error.WriteLine($"round {round}: walked the roots, read {read} documents");
        }
    }

    private static async Task<Build> BuildAsync(string? target, Func<Task<bool>> waitQuiet)
    {
        target ??= FindOwnSolution() ?? throw new InvalidOperationException("give a project or solution to build: --build <path>");
        // build a copy, so the project's own bin and obj are never touched
        var src = File.Exists(target) ? Path.GetDirectoryName(Path.GetFullPath(target))! : Path.GetFullPath(target);
        var copy = Path.Combine(Path.GetTempPath(), "grepo-bench-build");
        if (Directory.Exists(copy)) Directory.Delete(copy, true);
        CopyTree(src, copy);
        var built = File.Exists(target) ? Path.Combine(copy, Path.GetFileName(target)) : copy;
        async Task<double> Once()
        {
            var psi = new ProcessStartInfo("dotnet", $"build \"{built}\" --no-incremental -nologo -v q")
                { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            var sw = Stopwatch.StartNew();
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) throw new InvalidOperationException($"the build failed: {(await o + await e).Trim().Split(Environment.NewLine).LastOrDefault()}");
            return Math.Round(sw.Elapsed.TotalSeconds, 1);
        }
        Say($"building {target} once to warm up (restore, compiler server) ...");
        await Once();
        var idle = new List<double>(); var loaded = new List<double>();
        bool allQuiet = true;
        for (int i = 0; i < 3; i++)                                // alternate, so drift during the run cancels out
        {
            allQuiet &= await waitQuiet();
            Say($"build {i + 1} of 3, quiet ...");
            idle.Add(await Once());
            using var l = await StartLoadAsync();
            Say($"build {i + 1} of 3, while grepo indexes ...");
            loaded.Add(await Once());
            StopLoad(l);
        }
        try { Directory.Delete(copy, true); } catch (Exception) { }
        var slower = Math.Round((loaded.Average() / idle.Average() - 1) * 100, 1);
        // the quiet builds' own spread: when they differ by more than the 10% being tested, the comparison is noise
        var spread = Math.Round((idle.Max() - idle.Min()) / idle.Average() * 100);
        string? why = !allQuiet ? "other programs kept the machine busy; run again when it is idle"
            : spread > 10 ? $"the quiet builds alone varied by {spread}% ({string.Join(", ", idle.Select(x => x.ToString("F1")))} s); time a longer build with --build <path>"
            : null;
        return new Build(target, idle, loaded, slower, slower <= 10, why == null, why);
    }

    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".git", ".vs", "node_modules", "TestResults" };

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in Directory.EnumerateDirectories(from))
            if (!SkipDirs.Contains(Path.GetFileName(d))) CopyTree(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// <summary>grepo's own solution: in the Global-Repository folder (grepo-home.txt beside an installed exe), or above
    /// the current folder or the running program (a development checkout).</summary>
    private static string? FindOwnSolution()
    {
        if (Grepo.Core.Code.GrepoHome.Find() is { } home && File.Exists(Path.Combine(home, "Grepo.slnx"))) return Path.Combine(home, "Grepo.slnx");
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
            for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
                if (d.GetFiles("Grepo.slnx").FirstOrDefault() is { } f) return f.FullName;
        return null;
    }
}
