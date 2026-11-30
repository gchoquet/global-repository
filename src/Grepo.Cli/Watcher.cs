using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Grepo.Core.Code;
using Grepo.Core.Scan;
using Grepo.Core.Store;

namespace Grepo.Cli;

/// <summary>
/// Keeps the catalog and the code index fresh in the background (spec 3e): "light weight in the background", meaning
/// computationally efficient. One per user (named mutex), below-normal priority (very-low I/O for its helper processes
/// and while fingerprinting), yields on battery and while the machine's CPU is above 75% (<see cref="BackgroundGate"/>),
/// between cycles and between the steps of a long pass, which resume where they stopped.
/// - File watcher (ReadDirectoryChangesW via FileSystemWatcher) on every primary root, debounced: a change inside a
///   code partition refreshes that partition a few seconds after the burst of changes ends (a commit included: .git
///   events count); new and removed files elsewhere wait for the next change check.
/// - Change check every <c>interval</c> (default 30 min) and at start: every primary root, then fingerprints, then all
///   code partitions. Covers events the watcher dropped or missed while stopped.
/// - The compiler-precise C#/VB pass (minutes for a large solution) runs at most once per partition per interval.
/// Read-only on the user's files, like every indexer here; writes only the catalog.
/// </summary>
public static class Watcher
{
    private static readonly string[] Noise = { @"\bin\", @"\obj\", @"\node_modules\", @"\.vs\", @"\__pycache__\", @"\.pytest_cache\", @"\TestResults\" };

    public static async Task<int> RunAsync(CatalogStore store, TimeSpan interval, TimeSpan quiet, CancellationToken ct)
    {
        using var single = new Mutex(true, @"Local\grepo-watch", out bool mine);
        if (!mine) { Log("another grepo watch is already running; exiting"); return 0; }
        Status.Running = true;
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }

        var ex = CodeExtractor.Locate(out var p1);
        if (ex == null) { Log("code index disabled: " + p1); }
        var scip = ScipIndexer.Locate(out var p2);
        if (scip == null) Log("compiler-precise C#/VB disabled: " + p2);

        var dirty = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);   // partition → last event
        var lastPrecise = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        List<string> parts = (await store.CodeStatusAsync()).Select(s => s.Path).OrderByDescending(p => p.Length).ToList();
        var roots = (await store.ListRootsAsync()).Where(r => r.Role == "primary").ToList();
        var watchers = new List<FileSystemWatcher>();
        foreach (var r in roots)
        {
            if (!Directory.Exists(r.Path)) continue;
            var w = new FileSystemWatcher(r.Path)
            {
                IncludeSubdirectories = true, InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            void On(string path)
            {
                if (Noise.Any(n => path.Contains(n, StringComparison.OrdinalIgnoreCase))) return;
                var part = parts.FirstOrDefault(pp => path.StartsWith(pp + "\\", StringComparison.OrdinalIgnoreCase));
                if (part != null) dirty[part] = DateTime.UtcNow;
            }
            w.Changed += (_, e) => On(e.FullPath);
            w.Created += (_, e) => On(e.FullPath);
            w.Deleted += (_, e) => On(e.FullPath);
            w.Renamed += (_, e) => { On(e.OldFullPath); On(e.FullPath); };
            // Events dropped (the 64 KB buffer overflows when a build or a copy runs on a busy drive): every partition on
            // this root is refreshed after the quiet period. Unchanged files are skipped by hash, and the exact C#/VB pass
            // runs only where C#/VB files changed. Files outside partitions wait for the change check.
            w.Error += (_, e) =>
            {
                var under = parts.Where(pp => pp.StartsWith(r.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var pp in under) dirty[pp] = DateTime.UtcNow;
                Log($"watcher {r.Path}: {e.GetException().Message} ({under.Count} code partitions on it will be re-checked)");
            };
            w.EnableRaisingEvents = true;
            watchers.Add(w);
        }
        Log($"watching {watchers.Count} roots, {parts.Count} code partitions; change check every {interval.TotalMinutes:F0} min");

        var nextCheck = DateTime.UtcNow;                                  // a change check at start
        // Yields on battery and while the machine is busy, here and between the steps of a long pass (each
        // repository, each batch of fingerprints), so a build or a test run is never competing with a 46-minute
        // exact pass that started before it.
        var gate = BackgroundGate.ForMachine(OnBattery, Log);
        Func<CancellationToken, Task> step = gate.WaitAsync;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // the tray's controls: "pause for an hour" holds everything; "check now" brings the change check forward
                    if (Status.PausedUntil is { } pu && DateTime.UtcNow < pu) { await Task.Delay(TimeSpan.FromSeconds(5), ct); continue; }
                    if (Status.CheckNow) { Status.CheckNow = false; nextCheck = DateTime.UtcNow; }
                    var due = dirty.Where(kv => DateTime.UtcNow - kv.Value >= quiet).Select(kv => kv.Key).ToList();
                    if (DateTime.UtcNow >= nextCheck || due.Count > 0 && ex != null) await gate.WaitAsync(ct);
                    if (DateTime.UtcNow >= nextCheck)
                    {
                        Status.Checking = true;
                        try { await ChangeCheck(store, ex, scip, lastPrecise, interval, step, ct); }
                        finally { Status.Checking = false; }
                        Status.LastCheck = DateTime.Now;
                        parts = (await store.CodeStatusAsync()).Select(s => s.Path).OrderByDescending(p => p.Length).ToList();
                        nextCheck = DateTime.UtcNow + interval;
                    }
                    due = dirty.Where(kv => DateTime.UtcNow - kv.Value >= quiet).Select(kv => kv.Key).ToList();
                    if (due.Count > 0 && ex != null)
                    {
                        foreach (var d in due) dirty.TryRemove(d, out _);
                        await using var lk = await store.AcquireIndexLockAsync(TimeSpan.FromMinutes(10), ct);
                        if (lk == null) { foreach (var d in due) dirty[d] = DateTime.UtcNow; Log("index busy; retrying later"); }
                        else
                            foreach (var part in due)
                            {
                                bool precise = scip != null && (!lastPrecise.TryGetValue(part, out var at) || DateTime.UtcNow - at >= interval);
                                var sw = Stopwatch.StartNew();
                                var res = await store.IndexCodeAsync(ex, part, log: null, ct: ct, scip: precise ? scip : null, gate: step);
                                var r0 = res.FirstOrDefault();
                                if (r0?.Precise != null) lastPrecise[part] = DateTime.UtcNow;
                                if (r0 != null && (r0.Parsed > 0 || r0.Removed > 0 || r0.Precise != null))
                                    Log($"{part}: {r0.Parsed} parsed, {r0.Removed} removed{(r0.Precise != null ? "; precise: " + r0.Precise : "")} ({sw.Elapsed.TotalSeconds:F1}s)");
                            }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception e) when (e is Npgsql.NpgsqlException or IOException or InvalidOperationException or ArgumentException)
                {
                    Log("error (will retry): " + e.Message);
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { foreach (var w in watchers) w.Dispose(); Log("stopped"); }
        return 0;
    }

    private static async Task ChangeCheck(CatalogStore store, CodeExtractor? ex, ScipIndexer? scip,
        ConcurrentDictionary<string, DateTime> lastPrecise, TimeSpan interval, Func<CancellationToken, Task> step, CancellationToken ct)
    {
        await using var lk = await store.AcquireIndexLockAsync(TimeSpan.FromMinutes(30), ct);
        if (lk == null) { Log("change check skipped: another indexer is running"); return; }
        var sw = Stopwatch.StartNew();
        var roots = await store.ListRootsAsync();
        int changed = 0, added = 0, removed = 0;
        foreach (var r in roots.Where(r => r.Role == "primary"))
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(r.Path)) continue;
            var s = await store.ScanRootAsync(r, roots.Where(x => x.Id != r.Id).Select(x => x.Path));
            (changed, added, removed) = (changed + s.Changed, added + s.Added, removed + s.Removed);
        }
        await store.FingerprintAsync(gate: step, ct: ct);
        var docs = await store.RefreshDocsAsync(gate: step, ct: ct, background: true);
        var data = await store.RefreshDataAsync(gate: step, ct: ct, background: true);
        await store.RefreshServerDatabasesAsync(ct: ct, onlyIfReadable: true);
        if (step != null) await step(ct);
        await store.RefreshBranchesAsync(ct);
        // option B: up to 10 minutes of one-line purposes from the local model, only while the GPU is idle
        if (await Grepo.Core.Content.LocalModel.LocateAsync(ct) is ({ } model, _))
        {
            if (step != null) await step(ct);
            var ai = await store.SummariseSpreadsheetsAsync(model, TimeSpan.FromMinutes(10), ct: ct);
            if (ai.Written + ai.Unclear > 0) Log($"spreadsheet purposes: {ai.Written} written, {ai.Unclear} unclear, {ai.Left} left ({ai.StoppedBecause})");
        }                // unmerged and unpushed work, for the Clean-up tab (read-only git)
        int parsed = 0; var precise = new List<string>();
        if (ex != null)
        {
            var res = await store.IndexCodeAsync(ex, null, ct: ct, scip: scip, gate: step);
            parsed = res.Sum(r => r.Parsed);
            foreach (var r in res.Where(r => r.Precise != null)) { lastPrecise[r.Repo] = DateTime.UtcNow; precise.Add(Path.GetFileName(r.Repo)); }
        }
        Log($"change check: {added} added, {changed} changed, {removed} removed; code {parsed} parsed"
            + (docs.Read > 0 || docs.Removed > 0 ? $"; documents {docs.Read} read, {docs.Removed} gone" : "")
            + (data.Read > 0 || data.Removed > 0 ? $"; spreadsheets {data.Read} profiled, {data.Removed} gone" : "")
            + (precise.Count > 0 ? $"; precise: {string.Join(", ", precise)}" : "") + $" ({sw.Elapsed.TotalSeconds:F0}s)");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out PowerStatus s);

    private static bool OnBattery() => GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;

    private static readonly object LogGate = new();
    public static string LogPath => Path.Combine(GrepoHome.WorkRoot, "..", "watch.log");

    /// <summary>What the tray shows and controls (one watcher per user, so static is enough).</summary>
    public static class Status
    {
        public static volatile string? LastLine;
        public static DateTime? LastCheck;
        public static DateTime? PausedUntil;
        public static volatile bool CheckNow, Checking, Running;
        public static volatile string? Gate;                 // "paused: CPU busy (82%)" while the gate holds, else null
    }

    private static void Log(string msg)
    {
        Status.LastLine = msg;
        if (msg.StartsWith("paused:", StringComparison.Ordinal) || msg.StartsWith("still ", StringComparison.Ordinal)) Status.Gate = msg;
        else if (msg.StartsWith("resumed", StringComparison.Ordinal) || msg.StartsWith("change check", StringComparison.Ordinal)) Status.Gate = null;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}";
        Console.Error.WriteLine(line);
        lock (LogGate)
        {
            try
            {
                var p = Path.GetFullPath(LogPath);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                if (File.Exists(p) && new FileInfo(p).Length > 1_000_000) File.Move(p, p + ".1", true);
                File.AppendAllText(p, line + Environment.NewLine);
            }
            catch (IOException) { }
        }
    }
}
