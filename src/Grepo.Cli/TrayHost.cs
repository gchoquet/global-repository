using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Grepo.Core.Store;

namespace Grepo.Cli;

/// <summary>
/// The Global Repository in the notification area (owner 2026-11-29: "can we put this in systray?"): one process at logon
/// runs the watcher and the web page, with an icon whose tooltip says what it is doing and a menu to open the page, see
/// what needs cleaning, check now, pause for an hour, open the log, or exit. Nothing destructive is on the menu: recycling
/// stays a click on the Clean-up page, re-checked there.
/// </summary>
public static class TrayHost
{
    public static int Run(CatalogStore store, int port, TimeSpan interval, TimeSpan quiet)
    {
        using var single = new Mutex(true, @"Local\grepo-tray", out bool mine);
        if (!mine) return 0;                                                  // already in the tray
        var cts = new CancellationTokenSource();
        var watcher = Task.Run(() => Watcher.RunAsync(store, interval, quiet, cts.Token));
        string? webError = null;
        _ = Task.Run(async () =>
        {
            try { await WebHost.RunAsync(store, port); }
            catch (Exception e) { webError = e is IOException ? $"port {port} is in use (another grepo serve?)" : e.Message; }
        });

        // WinForms wants a single-threaded apartment; the program's main thread is not one (async Main)
        var ui = new Thread(() => RunTray(store, port, cts, () => webError)) { IsBackground = false };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        cts.Cancel();
        try { watcher.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
        return 0;
    }

    private static void RunTray(CatalogStore store, int port, CancellationTokenSource cts, Func<string?> webError)
    {
        Application.EnableVisualStyles();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var url = $"http://127.0.0.1:{port}/";
        var icons = new Dictionary<string, Icon>
        {
            ["ok"] = MakeIcon(Color.FromArgb(37, 99, 235)), ["info"] = MakeIcon(Color.FromArgb(107, 114, 128)),
            ["warn"] = MakeIcon(Color.FromArgb(217, 119, 6)), ["error"] = MakeIcon(Color.FromArgb(220, 38, 38)),
        };
        var icon = icons["ok"];
        using var tray = new NotifyIcon { Icon = icon, Visible = true, Text = "Global Repository" };
        var menu = new ContextMenuStrip();
        var open = (ToolStripMenuItem)menu.Items.Add("Open Global Repository", null, (_, _) => Shell(url));
        open.Font = new Font(open.Font, FontStyle.Bold);
        var cleanup = (ToolStripMenuItem)menu.Items.Add("Clean-up: counting…", null, (_, _) => Shell(url + "#cleanup/leftovers"));
        var branches = (ToolStripMenuItem)menu.Items.Add("Branches: counting…", null, (_, _) => Shell(url + "#cleanup/branches"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Check for changes now", null, (_, _) => Watcher.Status.CheckNow = true);
        var pause = (ToolStripMenuItem)menu.Items.Add("Pause for 1 hour", null, (_, _) =>
            Watcher.Status.PausedUntil = Watcher.Status.PausedUntil is { } pu && pu > DateTime.UtcNow ? null : DateTime.UtcNow.AddHours(1));
        menu.Items.Add("Open the log", null, (_, _) => Shell(Path.GetFullPath(Watcher.LogPath)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit (stops the background refresh until next logon)", null, (_, _) => { tray.Visible = false; Application.ExitThread(); });
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Shell(url); };

        // the counts come from the stored branch report (instant) and the leftovers evaluation (seconds): refreshed in
        // the background every ten minutes, never on the menu's click
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var left = await store.LeftoversAsync(ct: cts.Token);
                    int recycle = left.Count(l => l.Verdict == "recycle"), review = left.Count(l => l.Verdict == "review");
                    long bytes = left.Where(l => l.Verdict == "recycle").Sum(l => l.Bytes);
                    var (repos, _) = await store.StoredBranchesAsync(TimeSpan.FromHours(6), cts.Token);
                    int newer = (await store.NewerThanMastersAsync()).Count;
                    int risk = repos.Sum(r => r.Branches.Count(b => b.Severity == "risk") + r.RepoActions.Count(a => a.StartsWith("risk", StringComparison.Ordinal)));
                    int tidy = repos.Sum(r => r.Branches.Count(b => b.Severity == "tidy"));
                    menu.BeginInvoke(() =>
                    {
                        cleanup.Text = recycle + review == 0 ? "Clean-up: no leftover folders"
                            : $"Clean-up: {recycle} folder{(recycle == 1 ? "" : "s")} to recycle ({Size(bytes)}), {review} to review";
                        if (newer > 0) cleanup.Text += $", {newer} newer cop{(newer == 1 ? "y" : "ies")} of masters";
                        branches.Text = $"Branches: {risk} at risk (only on this machine), {tidy} safe to delete";
                    });
                }
                catch (Exception e) when (e is Npgsql.NpgsqlException or InvalidOperationException or IOException) { }
                try { await Task.Delay(TimeSpan.FromMinutes(10), cts.Token); } catch (OperationCanceledException) { break; }
            }
        });

        // health (the same report as the web page's banner) every 30 s in the background; the icon's colour follows it
        HealthReport? health = null;
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { health = await Health.GetAsync(store); } catch (Exception e) when (e is Npgsql.NpgsqlException or InvalidOperationException or IOException) { }
                try { await Task.Delay(TimeSpan.FromSeconds(30), cts.Token); } catch (OperationCanceledException) { break; }
            }
        });
        var timer = new System.Windows.Forms.Timer { Interval = 3000 };
        timer.Tick += (_, _) =>
        {
            var s = Watcher.Status.PausedUntil is { } pu && pu > DateTime.UtcNow ? $"paused until {pu.ToLocalTime():HH:mm}"
                : !Watcher.Status.Running ? "background refresh not running (another grepo watch?)"
                : Watcher.Status.Checking ? "checking for changes…"
                : health is { Level: "warn" or "error" } hw ? hw.Summary
                : Watcher.Status.Gate is { } g ? g
                : Watcher.Status.LastCheck is { } lc ? $"watching · last check {lc:HH:mm}" : "watching · first check running";
            if (webError() is { } we) s += " · web page: " + we;
            var level = webError() != null || !Watcher.Status.Running ? "error" : health?.Level ?? "ok";
            if (icons[level] != tray.Icon) tray.Icon = icons[level];
            var text = "Global Repository: " + s;
            tray.Text = text.Length <= 127 ? text : text[..126] + "…";      // the shell's limit
            pause.Text = Watcher.Status.PausedUntil is { } p2 && p2 > DateTime.UtcNow ? "Resume now" : "Pause for 1 hour";
        };
        timer.Start();
        Application.Run();
        timer.Stop();
        tray.Visible = false;
    }

    private static void Shell(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private static string Size(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.#} GB" : b >= 1 << 20 ? $"{b / (double)(1 << 20):0} MB" : $"{b / 1024.0:0} KB";

    /// <summary>A small "g" on a rounded square in the health colour, drawn at run time (no icon file to ship).</summary>
    private static Icon MakeIcon(Color colour)
    {
        using var bmp = new Bitmap(32, 32);
        using (var gfx = Graphics.FromImage(bmp))
        {
            gfx.SmoothingMode = SmoothingMode.AntiAlias;
            gfx.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var path = new GraphicsPath();
            const int r = 8;
            path.AddArc(0, 0, r * 2, r * 2, 180, 90); path.AddArc(31 - r * 2, 0, r * 2, r * 2, 270, 90);
            path.AddArc(31 - r * 2, 31 - r * 2, r * 2, r * 2, 0, 90); path.AddArc(0, 31 - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            using var fill = new SolidBrush(colour);
            gfx.FillPath(fill, path);
            using var font = new Font("Segoe UI", 19, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            gfx.DrawString("g", font, Brushes.White, new RectangleF(0, -3, 32, 32), fmt);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
