using System.Net;
using System.Reflection;
using Grepo.Core.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Grepo.Cli;

/// <summary>
/// Local HTTP API + thin web page (spec 3b ruling 4). Listens on the loopback address only (spec 3 Must 8).
/// The page holds no logic; everything comes from the API so an Avalonia UI can use the same endpoints later.
/// </summary>
public static class WebHost
{
    private sealed record RecycleRequest(string[]? Paths);
    private sealed record FamilyRequest(string[]? Paths, bool AcceptBreaks);

    /// <summary>
    /// Guard for every request that acts (open, ignore, recycle): POST with a custom header (a cross-site page cannot send
    /// it without a CORS preflight, which this server never grants), loopback Host (DNS rebinding), matching Origin.
    /// </summary>
    private static bool Trusted(HttpRequest r) =>
        r.Headers["X-Grepo"] == "1" && (r.Host.Host is "127.0.0.1" or "localhost") &&
        (r.Headers.Origin is not { Count: > 0 } o || o.ToString() == $"http://{r.Host}");

    public static async Task RunAsync(CatalogStore store, int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        var app = builder.Build();

        string page;
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!)
        using (var r = new StreamReader(s)) page = await r.ReadToEndAsync();

        app.MapGet("/", () => Results.Content(page, "text/html; charset=utf-8"));
        app.MapGet("/api/search", async (HttpRequest req) =>
        {
            string? P(string k) => string.IsNullOrWhiteSpace(req.Query[k]) ? null : req.Query[k].ToString();
            var text = P("q") ?? "";             // blank: list by filters only
            bool? restricted = P("restricted") switch { "yes" => true, "no" => false, _ => null };
            var q = new SearchQuery(text, P("kind"), P("format"), P("layer"), restricted, P("root"),
                int.TryParse(P("limit"), out var n) ? Math.Clamp(n, 1, 200) : 50, P("provisional") != "no",
                Offset: int.TryParse(P("offset"), out var off) ? Math.Clamp(off, 0, 1_000_000) : 0, Sort: P("sort"));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var hits = await store.SearchAsync(q);
            return Results.Json(new { query = text, ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1), count = hits.Count, results = hits });
        });
        app.MapGet("/api/facets", async () => Results.Json(await store.FacetsAsync()));
        app.MapGet("/api/status", async () => Results.Json(new
        {
            roots = await store.ListRootsAsync(),
            volumes = await store.ListVolumesAsync(),
        }));

        string? Q(HttpRequest req, string k) => string.IsNullOrWhiteSpace(req.Query[k]) ? null : req.Query[k].ToString();
        int QI(HttpRequest req, string k, int d, int max) => int.TryParse(Q(req, k), out var v) ? Math.Clamp(v, 0, max) : d;

        // Clean-up view (phase 2, read-only).
        app.MapGet("/api/cleanup", async () => Results.Json(await store.CleanupSummaryAsync()));
        app.MapGet("/api/dupes", async (HttpRequest r) => Results.Json(await store.DupesAsync(
            new DupeFilter(Q(r, "under"), Q(r, "kind"), long.TryParse(Q(r, "minBytes"), out var mb) ? mb : 1, Q(r, "name"),
                HideBuild: Q(r, "build") != "show", ShowIgnored: Q(r, "ignored") == "show"),
            QI(r, "limit", 50, 500), QI(r, "offset", 0, 1_000_000))));
        app.MapGet("/api/ignores", async () => Results.Json(await store.ListIgnoresAsync()));
        app.MapGet("/api/overlaps", async (HttpRequest r) => Results.Json(await store.FolderOverlapsAsync(QI(r, "limit", 50, 500))));
        app.MapGet("/api/families", async (HttpRequest r) => Results.Json(await store.FamiliesAsync(Q(r, "kind"), Q(r, "name"), QI(r, "limit", 50, 500))));
        app.MapGet("/api/family", async (HttpRequest r) => Q(r, "name") is { } n
            ? Results.Json(await store.FamilyAsync(n)) : Results.BadRequest(new { error = "name is required" }));
        app.MapGet("/api/backup-only", async (HttpRequest r) => Results.Json(await store.OnlyOnBackupAsync(Q(r, "under"), Q(r, "all") == "yes", QI(r, "limit", 200, 2000))));
        app.MapGet("/api/stale-scratch", async () => Results.Json(await store.StaleScratchAsync()));

        // Code (phase 3, read-only): the same queries agents get over MCP, in the user's view (restricted shown).
        IResult Bad(Exception e) => Results.BadRequest(new { error = e.Message });
        app.MapGet("/api/code/status", async () => Results.Json(await store.CodeStatusAsync()));
        app.MapGet("/api/code/find", async (HttpRequest r) =>
        {
            if (Q(r, "name") is not { } n) return Results.BadRequest(new { error = "name is required" });
            try { return Results.Json(await store.FindCodeAsync(n, Q(r, "from"), Q(r, "scope"), Q(r, "kind"), QI(r, "limit", 30, 200))); }
            catch (ArgumentException e) { return Bad(e); }
        });
        app.MapGet("/api/code/members", async (HttpRequest r) =>
        {
            if (Q(r, "type") is not { } t) return Results.BadRequest(new { error = "type is required" });
            try { return Results.Json(await store.MembersAsync(t, Q(r, "from"), Q(r, "scope"), QI(r, "limit", 200, 1000))); }
            catch (ArgumentException e) { return Bad(e); }
        });
        app.MapGet("/api/code/refs", async (HttpRequest r) =>
        {
            if (Q(r, "symbol") is not { } sym) return Results.BadRequest(new { error = "symbol is required" });
            try { return Results.Json(await store.RefsAsync(sym, Q(r, "from"), Q(r, "scope"), QI(r, "limit", 200, 2000), Q(r, "tests") == "1")); }
            catch (ArgumentException e) { return Bad(e); }
        });
        app.MapGet("/api/code/similar", async (HttpRequest r) =>
        {
            try { return Results.Json(await store.SimilarAsync(Q(r, "name"), Q(r, "signature"), Q(r, "need"), Q(r, "from"), Q(r, "scope"), QI(r, "limit", 10, 50))); }
            catch (ArgumentException e) { return Bad(e); }
        });
        app.MapGet("/api/code/phrases", async (HttpRequest r) =>
        {
            if (Q(r, "text") is not { } t) return Results.BadRequest(new { error = "text is required" });
            try { return Results.Json(await store.PhrasesAsync(t, Q(r, "from"), Q(r, "scope"), QI(r, "limit", 30, 200))); }
            catch (ArgumentException e) { return Bad(e); }
        });

        app.MapGet("/api/code/library", async (HttpRequest r) =>
        {
            if (Q(r, "q") is not { } q) return Results.BadRequest(new { error = "q is required" });
            try { return Results.Json(await store.LibraryAsync(q)); } catch (ArgumentException e) { return Bad(e); }
        });
        // family tree (remove with dependents): the tree, the preview of a selection, recycling it as one batch, the undo list
        app.MapGet("/api/tree", async (HttpRequest r) =>
        {
            try { return Results.Json(await store.FamilyTreeAsync(Q(r, "path") ?? "")); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        app.MapPost("/api/tree/preview", async (HttpRequest r) =>
        {
            FamilyRequest? body;
            try { body = await r.ReadFromJsonAsync<FamilyRequest>(); }
            catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "body must be {\"paths\": [...]}" }); }
            return body?.Paths is { Length: > 0 and <= 300 } ps ? Results.Json(await store.FamilyPreviewAsync(ps)) : Results.BadRequest(new { error = "1 to 300 paths" });
        });
        app.MapGet("/api/tree/replace", async (HttpRequest r) =>
        {
            try { return Results.Json(await store.ReplacementCheckAsync(Q(r, "old") ?? "", Q(r, "new") ?? "")); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        app.MapPost("/api/tree/gitplan", async (HttpRequest r) =>
        {
            FamilyRequest? body;
            try { body = await r.ReadFromJsonAsync<FamilyRequest>(); }
            catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "body must be {\"paths\": [...]}" }); }
            return body?.Paths is { Length: > 0 and <= 300 } ps ? Results.Json(await store.GitPlanAsync(ps)) : Results.BadRequest(new { error = "1 to 300 paths" });
        });
        app.MapPost("/api/tree/recycle", async (HttpRequest r) =>
        {
            if (!Trusted(r)) return Results.StatusCode(403);
            FamilyRequest? body;
            try { body = await r.ReadFromJsonAsync<FamilyRequest>(); }
            catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "body must be {\"paths\": [...]}" }); }
            if (body?.Paths is not { Length: > 0 and <= 300 } ps) return Results.BadRequest(new { error = "1 to 300 paths" });
            try
            {
                var res = await store.RecycleFamilyAsync(ps, body.AcceptBreaks, "you (web page)", Grepo.Core.Actions.RecycleBin.Send, Grepo.Core.Actions.RecycleBin.SendFolder);
                return Results.Json(new { res.Batch, items = res.Items.Select(i => new { path = i.Path, ok = i.Ok, message = i.Message }), res.WithGit });
            }
            catch (InvalidOperationException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        app.MapGet("/api/undo", async () => Results.Json(await store.UndoListAsync()));
        app.MapPost("/api/undo", async (HttpRequest r) =>
        {
            if (!Trusted(r)) return Results.StatusCode(403);
            if (!long.TryParse(Q(r, "id"), out var batch)) return Results.BadRequest(new { error = "which batch? (id)" });
            try
            {
                var res = await store.UndoBatchAsync(batch, "you (web page)", Grepo.Core.Actions.RecycleBin.Restore);
                return Results.Json(res.Select(i => new { path = i.Path, ok = i.Ok, message = i.Message }));
            }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        app.MapGet("/api/linkview", async (HttpRequest r) =>
            Q(r, "path") is { Length: > 0 } lp ? Results.Json(await store.LinkViewAsync(lp)) : Results.BadRequest());
        app.MapGet("/api/links", async (HttpRequest r) =>
            Results.Json(await store.LinksAsync(Q(r, "under"), Q(r, "broken") == "1", Q(r, "kind"), QI(r, "limit", 200, 2000))));
        app.MapGet("/api/docs", async (HttpRequest r) =>
        {
            var q = Q(r, "q");
            if (string.IsNullOrWhiteSpace(q)) return Results.BadRequest("q is required");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var hits = await store.DocsAsync(q, Q(r, "under"), QI(r, "limit", 30, 200));
            return Results.Json(new { results = hits, ms = sw.ElapsedMilliseconds });
        });
        app.MapGet("/api/data", async (HttpRequest r) =>
        {
            var q = Q(r, "q");
            if (string.IsNullOrWhiteSpace(q)) return Results.BadRequest("q is required");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var hits = await store.DataAsync(q, Q(r, "under"), QI(r, "limit", 30, 200));
            return Results.Json(new { results = hits, ms = sw.ElapsedMilliseconds });
        });
        app.MapGet("/api/health", async () => Results.Json(await Health.GetAsync(store)));
        app.MapGet("/api/markings", async (HttpRequest r) => Results.Json(new
        {
            markings = await store.MarkingsAsync(Q(r, "history") == "1"),
            newer = await store.NewerThanMastersAsync(),
        }));
        app.MapPost("/api/mark", async (HttpRequest r) =>
        {
            if (!Trusted(r)) return Results.StatusCode(403);
            try { return Results.Json(await store.MarkAsync(Q(r, "path") ?? "", Q(r, "what") ?? "", Q(r, "reason"), "you (web page)")); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        app.MapPost("/api/unmark", async (HttpRequest r) =>
        {
            if (!Trusted(r)) return Results.StatusCode(403);
            return long.TryParse(Q(r, "id"), out var id) ? Results.Json(new { ok = await store.UnmarkAsync(id, "you (web page)") }) : Results.BadRequest();
        });
        app.MapPost("/api/delete", async (HttpRequest r) =>
        {
            if (!Trusted(r)) return Results.StatusCode(403);
            return Results.Json(await store.DeleteMarkedAsync(Q(r, "path") ?? "", Q(r, "reason"), "you (web page)", Q(r, "confirm") == "1",
                Grepo.Core.Actions.RecycleBin.Send, Grepo.Core.Actions.RecycleBin.SendFolder));
        });
        app.MapGet("/api/leftovers", async (HttpRequest r) => Results.Json(await store.LeftoversAsync(Q(r, "under"), QI(r, "limit", 200, 1000))));
        app.MapGet("/api/branches", async (HttpRequest r) =>
        {
            var (repos, at) = await store.StoredBranchesAsync(Q(r, "refresh") == "1" ? TimeSpan.Zero : TimeSpan.FromHours(2));
            return Results.Json(new { repos, computedAt = at });
        });
        app.MapPost("/api/leftovers/recycle", async (HttpRequest r) =>
        {
            if (!Trusted(r)) return Results.StatusCode(403);
            if (Q(r, "path") is not { Length: > 3 } path) return Results.BadRequest(new { error = "path is required" });
            return Results.Json(await store.RecycleLeftoverAsync(path, Grepo.Core.Actions.RecycleBin.SendFolder));
        });
        app.MapGet("/api/restricted-text", async (HttpRequest r) => Results.Json(await store.RestrictedTextOutsideAsync(QI(r, "min", 2, 1000), 5, QI(r, "limit", 100, 500))));
        app.MapGet("/api/code/drift", async () => Results.Json(await store.DriftAsync()));
        app.MapGet("/api/code/usedby", async (HttpRequest r) =>
        {
            if (Q(r, "target") is not { } t) return Results.BadRequest(new { error = "target is required" });
            try { return Results.Json(await store.UsedByAsync(t)); } catch (ArgumentException e) { return Bad(e); }
        });

        // Open a catalogued path in Explorer or its app. Guards: POST with a custom header (a cross-site page cannot send
        // it without a CORS preflight, which this server never grants), Host must be the loopback address (DNS
        // rebinding), the path must be in the catalog, and only documents/folders are launched (OpenPolicy).
        app.MapPost("/api/open", async (HttpRequest r) =>
        {
            if (!Trusted(r)) return Results.StatusCode(403);
            var path = Q(r, "path");
            if (path == null) return Results.BadRequest(new { error = "path is required" });
            var e = await store.GetEntryAsync(path);
            if (e == null) return Results.NotFound(new { error = "not in the catalog" });
            bool reveal = Q(r, "mode") == "reveal" || !OpenPolicy.CanLaunch(e.Value.Kind, e.Value.Restricted);
            if (!File.Exists(path) && !Directory.Exists(path)) return Results.NotFound(new { error = "no longer on disk (re-index)" });
            var psi = reveal
                ? new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                : e.Value.Kind == "folder"
                    ? new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"")
                    : new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true };
            System.Diagnostics.Process.Start(psi)?.Dispose();
            return Results.Json(new { opened = path, mode = reveal ? "reveal" : "open" });
        });

        // Ignore rules (same guards as open: they change what the page shows).
        app.MapPost("/api/ignores", async (HttpRequest r) =>
        {
            if (!Trusted(r)) return Results.StatusCode(403);
            try { return Results.Json(new { stored = await store.AddIgnoreAsync(Q(r, "rule") ?? "", Q(r, "value") ?? "", Q(r, "note")) }); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        app.MapPost("/api/ignores/remove", async (HttpRequest r) =>
            !Trusted(r) ? Results.StatusCode(403) : Results.Json(new { removed = await store.RemoveIgnoreAsync(QI(r, "id", 0, int.MaxValue)) }));

        // Recycle verified duplicate copies (never a permanent delete; RecycleDuplicatesAsync re-verifies every copy and
        // its keeper before acting). Body: {"paths": [...]}, at most 200 per request.
        app.MapPost("/api/recycle", async (HttpRequest r) =>
        {
            if (!Trusted(r)) return Results.StatusCode(403);
            RecycleRequest? body;
            try { body = await r.ReadFromJsonAsync<RecycleRequest>(); }
            catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "body must be {\"paths\": [...]}" }); }
            if (body?.Paths is not { Length: > 0 and <= 200 } paths) return Results.BadRequest(new { error = "1 to 200 paths" });
            var res = await store.RecycleDuplicatesAsync(paths, Grepo.Core.Actions.RecycleBin.Send, Grepo.Core.Actions.RecycleBin.CannotRecycle);
            return Results.Json(new { recycled = res.Count(x => x.Ok), bytes = res.Sum(x => x.Bytes), results = res });
        });

        Console.Error.WriteLine($"grepo web: http://127.0.0.1:{port}/  (loopback only; Ctrl+C to stop)");
        await app.RunAsync();
    }
}
