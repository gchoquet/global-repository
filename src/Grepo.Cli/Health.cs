using System.Globalization;
using Grepo.Core.Store;

namespace Grepo.Cli;

public sealed record HealthItem(string Level, string Message);

/// <summary>Level: ok, info (paused, checking), warn (something needs a look), error (the refresh is not running).</summary>
public sealed record HealthReport(string Level, string Summary, IReadOnlyList<HealthItem> Items, DateTime? LastCheck);

/// <summary>
/// Is the catalog being kept current? (owner 2026-11-29: a warning on the web page and the tray icon; "wouldn't we show a
/// lock as a 'health warning'?"). From the watcher's own status when it runs in this process (the tray), else from its
/// log; plus the index lock's holder. Warns when no change check finished for well over the interval, the lock has been
/// held a long time (a manual `grepo index` waits behind it), or errors were logged recently; errors when the background
/// refresh is not running at all.
/// </summary>
public static class Health
{
    public static readonly TimeSpan CheckOverdue = TimeSpan.FromMinutes(75), LockLong = TimeSpan.FromMinutes(30),
        RecentErrors = TimeSpan.FromMinutes(30), Silent = TimeSpan.FromMinutes(90);

    public static async Task<HealthReport> GetAsync(CatalogStore store)
    {
        var items = new List<HealthItem>();
        var now = DateTime.Now;
        DateTime? lastCheck = null, lastLine = null, lastError = null;
        string? lastErrorText = null, gate = null;
        bool stopped = false, paused = false;
        foreach (var line in Tail(Path.GetFullPath(Watcher.LogPath), 400))
        {
            if (line.Length < 20 || !DateTime.TryParseExact(line[..19], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) continue;
            var msg = line[20..];
            lastLine = t;
            if (msg.StartsWith("change check:", StringComparison.Ordinal)) lastCheck = t;
            if (msg.StartsWith("error", StringComparison.Ordinal)) { lastError = t; lastErrorText = msg; }
            if (msg == "stopped") stopped = true;
            if (msg.StartsWith("watching ", StringComparison.Ordinal)) stopped = false;
            if (msg.StartsWith("paused:", StringComparison.Ordinal) || msg.StartsWith("still ", StringComparison.Ordinal)) { paused = true; gate = msg; }
            if (msg.StartsWith("resumed", StringComparison.Ordinal) || msg.StartsWith("change check", StringComparison.Ordinal)) paused = false;
        }
        bool inProcess = Watcher.Status.Running;
        if (inProcess)
        {
            lastCheck = Watcher.Status.LastCheck ?? lastCheck;
            paused = Watcher.Status.Gate != null;
            gate = Watcher.Status.Gate;
        }

        if (!inProcess && (stopped || lastLine == null || now - lastLine > Silent))
            items.Add(new HealthItem("error", "the background refresh is not running" +
                (lastLine is { } ll ? $" (last activity {ll:ddd HH:mm})" : "") + ": it starts at logon (Task Scheduler task \"grepo watch\"), or run `grepo tray`"));
        else if (Watcher.Status.PausedUntil is { } pu && pu > DateTime.UtcNow)
            items.Add(new HealthItem("info", $"paused by you until {pu.ToLocalTime():HH:mm}"));
        else if (inProcess && Watcher.Status.Checking)
            items.Add(new HealthItem("info", "checking for changes now"));
        else if (paused && gate != null)
            items.Add(new HealthItem("info", gate));

        if (items.All(i => i.Level != "error") && !(Watcher.Status.PausedUntil is { } p2 && p2 > DateTime.UtcNow) && !(inProcess && Watcher.Status.Checking))
        {
            if (lastCheck == null) items.Add(new HealthItem(paused ? "info" : "warn", "no change check has finished yet since the refresh started"));
            else if (now - lastCheck > CheckOverdue)
                items.Add(new HealthItem(paused ? "info" : "warn", $"last change check finished {lastCheck:ddd HH:mm} ({(now - lastCheck.Value).TotalMinutes:F0} min ago; every 30 min is normal)"));
        }
        try
        {
            if (await store.IndexLockHolderAsync() is { } h && DateTime.UtcNow - h.Since > LockLong)
                items.Add(new HealthItem("warn", $"the index lock has been held by \"{h.Holder}\" since {h.Since.ToLocalTime():HH:mm} ({(DateTime.UtcNow - h.Since).TotalMinutes:F0} min): a manual `grepo index` waits behind it"));
        }
        catch (Exception e) when (e is Npgsql.NpgsqlException or InvalidOperationException)
        {
            items.Add(new HealthItem("error", "the catalog database is not reachable: " + e.Message));
        }
        if (lastError is { } le && now - le < RecentErrors)
            items.Add(new HealthItem("warn", $"error at {le:HH:mm}: {lastErrorText}"));

        var rank = new Dictionary<string, int> { ["ok"] = 0, ["info"] = 1, ["warn"] = 2, ["error"] = 3 };
        var level = items.Count == 0 ? "ok" : items.MaxBy(i => rank[i.Level])!.Level;
        var summary = items.Count == 0
            ? $"up to date · last change check {lastCheck:HH:mm}"
            : items.OrderByDescending(i => rank[i.Level]).First().Message;
        return new HealthReport(level, summary, items, lastCheck);
    }

    private static IEnumerable<string> Tail(string path, int lines)
    {
        try
        {
            if (!File.Exists(path)) return Array.Empty<string>();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(fs);
            var q = new Queue<string>(lines);
            while (r.ReadLine() is { } l) { if (q.Count == lines) q.Dequeue(); q.Enqueue(l); }
            return q.ToArray();
        }
        catch (IOException) { return Array.Empty<string>(); }
    }
}
