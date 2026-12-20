using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grepo.Core.Store;

// grepo — Global Repository CLI (spec section 5). JSON on stdout; exit code 0 on success.
var json = new JsonSerializerOptions
{
    WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
};
void Out(object o) => Console.WriteLine(JsonSerializer.Serialize(o, json));
int Fail(string msg, int code = 1) { Console.Error.WriteLine(JsonSerializer.Serialize(new { error = msg }, json)); return code; }

string? Opt(string[] a, string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
bool Flag(string[] a, string name) => a.Contains(name);
string[] Positional(string[] a) {
    var l = new List<string>();
    for (int i = 0; i < a.Length; i++) { if (a[i].StartsWith("--")) { if (i + 1 < a.Length && !a[i + 1].StartsWith("--") && !IsBool(a[i])) i++; continue; } l.Add(a[i]); }
    return l.ToArray();
}
static bool IsBool(string flag) => flag is "--no-provisional" or "--restricted" or "--unrestricted" or "--backup" or "--no-hash"
    or "--folders" or "--all" or "--show-build" or "--show-ignored" or "--full" or "--agent" or "--no-precise" or "--drift" or "--broken" or "--refresh" or "--no-docs" or "--staged" or "--confirm" or "--history" or "--no-build" or "--no-load" or "--preview" or "--git-plan" or "--replace" or "--include-restricted" or "--when-idle";
int IntOpt(string[] a, string name, int dflt) => int.TryParse(Opt(a, name), out var v) ? v : dflt;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine("""
grepo — Global Repository: a local catalog of your code, documents and data (README.md; agents: docs/agents.md)

  grepo paths add <path> [--backup] | paths list | paths remove <path>
  grepo volumes [set-role <letter|path> primary|backup [--mirror-of <letter>]]
  grepo index [--root <path>] [--backup] [--no-hash]
                                                  change check (only new/changed files written), then fingerprints
  grepo fingerprint                               content fingerprints where sizes collide (low priority)
  grepo dupes [--under <path>] [--kind ..] [--name ..] [--min-bytes N] [--limit N] [--offset N]
              [--show-build] [--show-ignored]   build output (gitignored binaries, publish/runtimes) is hidden by default
  grepo ignore list | ignore add content|folder|name <value> [--note ..] | ignore remove <id>
                                                  duplicates you intend to keep (a set, a folder, a name pattern like *.pdb)
  grepo dupes --folders [--limit N]               folders holding the same files (whole-tree copies)
  grepo families [--kind ..] [--name ..] [--limit N] | grepo family <name>
  grepo backup-only [--under <path>] [--all]      files on a backup volume whose content is on no primary volume
  grepo stale-scratch                             scratch folders unchanged for 30 days
  grepo cleanup                                   clean-up summary
  grepo search ["<text>"] [--kind ..] [--format ..] [--layer full|metadata|provisional]
               [--restricted|--unrestricted] [--root <path>] [--limit N] [--offset N] [--sort newest|largest|name]
               [--no-provisional]                  no text: everything matching the filters
  grepo facets
  grepo status                                    roots, volumes and code partitions (fresh / stale at their commits)

Code (repository partitions; definitions from tree-sitter; C#/VB references compiler-precise via scip-dotnet,
other languages matched by name):
  grepo code index [--repo <path>] [--full] [--no-precise]
                                                  parse new and changed code files of git repositories on primary roots;
                                                  C#/VB repositories whose code changed are indexed precisely (on a copy)
  grepo find <name> [--kind ..] [--scope repo|libraries|all] [--from <repo path>] [--limit N]
  grepo members <type> | grepo refs <symbol> | grepo tests-for <symbol>      (same --scope / --from)
  grepo similar --name <member> [--signature "<sig>"] | --need "<capability in words>"  [--from <repo path>]
                                                  closest existing code with a verdict: adopt, extend or build (rule 1a)
  grepo describe export --repo <folder> [--out f] | import <f>   plain-word descriptions, written by a local model
  grepo describe status [--repo <folder>] | run --repo <folder> [...]   what is outdated or missing; work through it now
  grepo phrases "<request text>" [--from <repo path>]
  --agent                                         agent view: restricted results carry their handling marking
  grepo library ".docx" | "read pdf"              which libraries handle a file type: repos, versions, entry points, wrappers
  grepo packages [--name <pkg>] [--repo <path>] [--drift]
                                                  packages with requested and resolved versions; --drift: several versions
  grepo deps <repo path> | grepo used-by <repo path | package>
                                                  dependency edges out / in, with kind, evidence (file, line) and version
  grepo docs "<phrase>" [--under <folder>] [--limit n]   documents containing a phrase (Word, PowerPoint, PDF, Markdown, text)
  grepo docs index [--under <folder>] [--parallel 3]  read document text now (also part of index and the watcher's check)
  grepo data "<column words>" [--under <folder>]   spreadsheets, CSV, SQLite files and local PostgreSQL tables with such columns (profiles, no values)
  grepo data summarise [--minutes 30]            the local model (Ollama) writes a one-line purpose for spreadsheets whose own labels do not say; only while the GPU is idle
  grepo data index [--under <folder>] [--parallel 3]  profile them now (also part of index and the watcher's check)
  grepo mark <folder|file> master|active|draft|final|archived|superseded [--reason ..]
                                                  your markings: on a folder they apply to everything inside, a file can override
  grepo mark <folder|file> delete [--reason ..] [--confirm]   to the Recycle Bin after the checks (never a master)
  grepo mark list [--history] | mark undo <id> | mark newer    markings, history, newer copies outside master folders
  grepo bench [--runs 100] [--build <project|solution>] [--no-build] [--no-load]
                                                  speed check (about 15 min, best when you are away): agents' questions
                                                  quiet and while grepo indexes (target: 95% under 0.5 s), and a build quiet
                                                  vs while indexing (target: within 10%); builds a copy, writes nothing new
  grepo tree <file|folder|project folder>         its family tree: everything that depends on it (links, project
                                                  references, repositories using its code), recursively
  grepo tree --preview <path>...                  what removing those would break (recycle them from Clean-up > Family tree)
  grepo tree --git-plan <path>...                 the exact commands to remove git-tracked items (grepo never runs them)
  grepo tree --replace <old> <new>                is <new> a full replacement for <old>? what its dependents use, links, references (read-only)
  grepo undo [<batch>]                            the undo list; put a batch back from the Recycle Bin
  grepo tray [--port 8017]                        the watcher and the web page in one process, with a notification-area icon
  grepo leftovers [--under <folder>]              leftover folders (scratch, run copies, old/backup copies, owner-marked): verdict and recommended action
  grepo branches [--repo <path>] [--all]         unmerged branches, unpushed commits, uncommitted work: a recommended action each (read-only)
  grepo check <file>... | --staged               before sharing: exit 1 if a file is in a restricted folder or holds restricted passages
  grepo restricted-text [--min 2] [--common 5]    unmarked files holding passages of a restricted document
  grepo links <file|folder>                       both ways: what links to it or uses its code (breaks if it goes), what it
                                                  links to, and what only it links to (orphaned if it goes)
  grepo links [--under <folder>] [--broken] [--kind "path literal"|shortcut|"excel link"|hyperlink|template]
                                                  paths that code, shortcuts and Office files point at, with state;
                                                  --refresh re-reads changed files (index and code index do it too)
  grepo mcp                                       MCP server on stdio for agents (read-only login grepo_reader)
  grepo watch [--interval 30] [--quiet 5]         keep catalog and code fresh: file watcher (code partitions refresh
                                                  seconds after changes settle) + change check every N minutes;
                                                  below-normal priority, pauses on battery, one per user

  grepo serve [--port 8017]                       thin web page on 127.0.0.1 only

Connection: GREPO_CONN (default Host=127.0.0.1;Database=grepo;Username=grepo; password from pgpass.conf)
""");
    return 0;
}

if (args[0] == "mcp")
{
    // Agents: read-only login, agent view (restricted = handling marking). Never creates or changes anything.
    await using var reader = new CatalogStore(Environment.GetEnvironmentVariable("GREPO_READER_CONN") ?? CatalogStore.ReaderConnection)
        { AgentView = true };
    return await Grepo.Cli.McpServer.RunAsync(reader);
}

await using var store = new CatalogStore() { AgentView = args.Contains("--agent") };
try
{
    await store.EnsureSchemaAsync();
    var cmd = args[0];
    var rest = args[1..];
    switch (cmd)
    {
        case "paths":
        {
            var sub = rest.FirstOrDefault() ?? "list";
            if (sub == "add" && rest.Length > 1) { Out(await store.AddRootAsync(rest[1], Flag(rest, "--backup") ? "backup" : null)); return 0; }
            if (sub == "remove" && rest.Length > 1) { Out(new { removed = await store.RemoveRootAsync(rest[1]) }); return 0; }
            if (sub == "list") { Out(await store.ListRootsAsync()); return 0; }
            return Fail("usage: grepo paths add|list|remove <path>", 2);
        }
        case "volumes":
        {
            if (rest.Length >= 3 && rest[0] == "set-role")
            {
                if (rest[2] is not ("primary" or "backup")) return Fail("role must be primary or backup", 2);
                var v = await store.SetVolumeRoleAsync(rest[1], rest[2]);
                if (v == null) return Fail($"volume not found for {rest[1]}");
                if (Opt(rest, "--mirror-of") is { } m) { await store.SetMirrorAsync(rest[1], m); v = (await store.ListVolumesAsync()).Single(x => x.Guid == v.Guid); }
                Out(v); return 0;
            }
            Out(await store.ListVolumesAsync()); return 0;
        }
        case "index":
        {
            await using var ilock = await store.AcquireIndexLockAsync(TimeSpan.FromHours(1));
            if (ilock == null) return Fail("another indexer (grepo watch or index) has been running for an hour; try later");
            var roots = await store.ListRootsAsync();
            var only = Opt(rest, "--root");
            var targets = only == null ? roots.Where(r => r.Role == "primary" || Flag(rest, "--backup")).ToList()
                : roots.Where(r => r.Path.TrimEnd('\\').Equals(Path.GetFullPath(only).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)).ToList();   // drive roots are stored as "D:\"
            if (targets.Count == 0) return Fail(only == null ? "no primary roots registered (grepo paths add <path>)" : $"not a registered root: {only}");
            var sw = Stopwatch.StartNew();
            var results = new List<ScanResult>();
            foreach (var r in targets)
            {
                Console.Error.WriteLine($"indexing {r.Path} ...");
                results.Add(await store.ScanRootAsync(r, roots.Where(x => x.Id != r.Id).Select(x => x.Path)));
            }
            HashResult? hashes = null;
            if (!Flag(rest, "--no-hash")) hashes = await store.FingerprintAsync(m => Console.Error.WriteLine(m), recheckOriginals: Flag(rest, "--backup"));
            var links = await store.RefreshLinksAsync(m => Console.Error.WriteLine(m));
            DocsRefresh? docs = Flag(rest, "--no-docs") ? null : await store.RefreshDocsAsync(m => Console.Error.WriteLine(m));
            DataRefresh? data = Flag(rest, "--no-docs") ? null : await store.RefreshDataAsync(m => Console.Error.WriteLine(m));
            DataRefresh? databases = Flag(rest, "--no-docs") ? null : await store.RefreshServerDatabasesAsync(m => Console.Error.WriteLine(m));
            Out(new { totalSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2), roots = results, fingerprints = hashes, links, docs, data, databases });
            return 0;
        }
        case "fingerprint": Out(await store.FingerprintAsync(m => Console.Error.WriteLine(m), recheckOriginals: true)); return 0;
        case "dupes":
            if (Flag(rest, "--folders")) { Out(await store.FolderOverlapsAsync(IntOpt(rest, "--limit", 30))); return 0; }
            Out(await store.DupesAsync(new DupeFilter(Opt(rest, "--under"), Opt(rest, "--kind"),
                long.TryParse(Opt(rest, "--min-bytes"), out var mb) ? mb : 1, Opt(rest, "--name"),
                HideBuild: !Flag(rest, "--show-build"), ShowIgnored: Flag(rest, "--show-ignored")),
                IntOpt(rest, "--limit", 20), IntOpt(rest, "--offset", 0)));
            return 0;
        case "ignore":
        {
            var pos = Positional(rest);
            switch (pos.FirstOrDefault())
            {
                case "add" when pos.Length >= 3:
                    try { Out(new { stored = await store.AddIgnoreAsync(pos[1], string.Join(' ', pos[2..]), Opt(rest, "--note")) }); return 0; }
                    catch (ArgumentException e) { return Fail(e.Message, 2); }
                case "remove" when pos.Length == 2 && int.TryParse(pos[1], out var rid):
                    Out(new { removed = await store.RemoveIgnoreAsync(rid) }); return 0;
                case null or "list": Out(await store.ListIgnoresAsync()); return 0;
                default: return Fail("usage: grepo ignore list | add content|folder|name <value> [--note ..] | remove <id>", 2);
            }
        }
        case "families": Out(await store.FamiliesAsync(Opt(rest, "--kind"), Opt(rest, "--name"), IntOpt(rest, "--limit", 30))); return 0;
        case "family":
        {
            var name = string.Join(' ', Positional(rest));
            if (string.IsNullOrWhiteSpace(name)) return Fail("usage: grepo family <name>", 2);
            Out(await store.FamilyAsync(name)); return 0;
        }
        case "backup-only": Out(await store.OnlyOnBackupAsync(Opt(rest, "--under"), Flag(rest, "--all"), IntOpt(rest, "--limit", 50))); return 0;
        case "stale-scratch": Out(await store.StaleScratchAsync()); return 0;
        case "cleanup": Out(await store.CleanupSummaryAsync()); return 0;
        case "search":
        {
            var text = string.Join(' ', Positional(rest));
            var q = new SearchQuery(text, Opt(rest, "--kind"), Opt(rest, "--format"), Opt(rest, "--layer"),
                Flag(rest, "--restricted") ? true : Flag(rest, "--unrestricted") ? false : null,
                Opt(rest, "--root"), int.TryParse(Opt(rest, "--limit"), out var n) ? n : 20, !Flag(rest, "--no-provisional"),
                Offset: IntOpt(rest, "--offset", 0), Sort: Opt(rest, "--sort"));
            var sw = Stopwatch.StartNew();
            var hits = await store.SearchAsync(q);
            Out(new { query = text, ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1), count = hits.Count, results = hits });
            return 0;
        }
        case "facets": Out(await store.FacetsAsync()); return 0;
        case "status":
        {
            var roots = await store.ListRootsAsync();
            Out(new
            {
                roots = roots.Select(r => new
                {
                    r.Path, r.Role, r.VolumeLabel, r.Entries, r.LastScan, r.LastScanSeconds,
                    cloudOnly = r.CloudOnly,                            // must not change after a run: never downloaded
                    state = r.LastScan == null ? "never indexed" : "indexed",
                }),
                volumes = await store.ListVolumesAsync(),
                code = await store.CodeStatusAsync(),
            });
            return 0;
        }
        case "code" when rest.FirstOrDefault() == "index":
        {
            await using var ilock = await store.AcquireIndexLockAsync(TimeSpan.FromHours(1));
            if (ilock == null) return Fail("another indexer (grepo watch or index) has been running for an hour; try later");
            var ex = Grepo.Core.Code.CodeExtractor.Locate(out var problem);
            if (ex == null) return Fail(problem);
            Grepo.Core.Code.ScipIndexer? scip = null;
            if (!Flag(rest, "--no-precise"))
            {
                scip = Grepo.Core.Code.ScipIndexer.Locate(out var sp);
                if (scip == null) Console.Error.WriteLine($"compiler-precise C#/VB skipped: {sp}");
            }
            var sw = Stopwatch.StartNew();
            var res = await store.IndexCodeAsync(ex, Opt(rest, "--repo"), Flag(rest, "--full"), m => Console.Error.WriteLine(m), scip: scip);
            Out(new
            {
                totalSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2), repos = res.Count,
                files = res.Sum(r => r.Files), parsed = res.Sum(r => r.Parsed), symbols = res.Sum(r => r.Symbols),
                refs = res.Sum(r => r.Refs), errors = res.Sum(r => r.Errors),
                descriptions = res.Where(r => r.Descriptions != null).Aggregate(new DescriptionCheck(), (a, r) => a.Plus(r.Descriptions!)),
                results = res.Where(r => r.Parsed > 0 || r.Removed > 0 || r.Precise != null || Opt(rest, "--repo") != null),
            });
            return 0;
        }
        case "find":
        {
            var name = string.Join(' ', Positional(rest));
            if (string.IsNullOrWhiteSpace(name)) return Fail("usage: grepo find <name>", 2);
            var sw = Stopwatch.StartNew();
            var hits = await store.FindCodeAsync(name, Opt(rest, "--from"), Opt(rest, "--scope"), Opt(rest, "--kind"), IntOpt(rest, "--limit", 20));
            Out(new { query = name, ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1), count = hits.Count, results = hits });
            return 0;
        }
        case "members":
        {
            var name = string.Join(' ', Positional(rest));
            if (string.IsNullOrWhiteSpace(name)) return Fail("usage: grepo members <type>", 2);
            Out(await store.MembersAsync(name, Opt(rest, "--from"), Opt(rest, "--scope"), IntOpt(rest, "--limit", 200)));
            return 0;
        }
        case "refs" or "tests-for":
        {
            var name = string.Join(' ', Positional(rest));
            if (string.IsNullOrWhiteSpace(name)) return Fail($"usage: grepo {cmd} <symbol>", 2);
            Out(await store.RefsAsync(name, Opt(rest, "--from"), Opt(rest, "--scope"), IntOpt(rest, "--limit", 200), cmd == "tests-for"));
            return 0;
        }
        case "similar":
        {
            var sw = Stopwatch.StartNew();
            var a = await store.SimilarAsync(Opt(rest, "--name"), Opt(rest, "--signature"), Opt(rest, "--need"),
                Opt(rest, "--from"), Opt(rest, "--scope"), IntOpt(rest, "--limit", 10));
            Out(new { ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1), a.Verdict, a.Why, a.From, a.Candidates });
            return 0;
        }
        case "describe":
        {
            // plain-word descriptions for find-by-need: grepo writes the requests, a model on this machine answers them
            var args2 = Positional(rest).ToList();
            if (args2 is ["export"] && Opt(rest, "--repo") is { } under)
            {
                var path = Opt(rest, "--out") ?? "describe-requests.jsonl";
                DescribeExport done;
                await using (var w = new StreamWriter(path))
                    done = await store.ExportDescriptionsAsync(under, w, Flag(rest, "--include-restricted"), IntOpt(rest, "--limit", int.MaxValue));
                Out(new { requests = done.Requests, file = Path.GetFullPath(path), done.RestrictedLeftOut, done.RestrictedIncluded,
                    note = done.RestrictedIncluded > 0 ? "the file holds restricted code: keep it, and the answers, in a restricted folder" : null });
                return 0;
            }
            if (args2 is ["import", var answers])
            {
                using var from = new StreamReader(answers);
                Out(await store.ImportDescriptionsAsync(from, Opt(rest, "--model")));
                return 0;
            }
            if (args2 is ["status"])
            {
                Out(await store.DescribeStatusAsync(Opt(rest, "--repo")));
                return 0;
            }
            if (args2 is ["run"] && Opt(rest, "--repo") is { } folder)
            {
                // a model on this machine, on request only: any program that reads {id,system,user} lines and writes {id,text} lines
                var runner = Opt(rest, "--runner") ?? Environment.GetEnvironmentVariable("GREPO_DESCRIBE_RUNNER");
                var rargs = Opt(rest, "--runner-args") ?? Environment.GetEnvironmentVariable("GREPO_DESCRIBE_ARGS") ?? "{model} {in} {out}";
                var model = Opt(rest, "--model") ?? Environment.GetEnvironmentVariable("GREPO_DESCRIBE_MODEL");
                if (runner == null || model == null)
                    return Fail("describe run needs --runner <program> and --model <name> (or GREPO_DESCRIBE_RUNNER / GREPO_DESCRIBE_MODEL); --runner-args defaults to \"{model} {in} {out}\"", 2);
                var minutes = IntOpt(rest, "--minutes", 0);
                var ran = await store.DescribeRunAsync(folder, runner, rargs, model, IntOpt(rest, "--batch", 100),
                    minutes > 0 ? TimeSpan.FromMinutes(minutes) : null, Flag(rest, "--when-idle"), Flag(rest, "--include-restricted"),
                    m => Console.Error.WriteLine(m));
                Out(ran);
                return 0;
            }
            return Fail("usage: grepo describe export --repo <folder> [--out <file>] [--limit n] [--include-restricted]  |  grepo describe import <answers.jsonl> [--model <name>]  |  grepo describe status [--repo <folder>]  |  grepo describe run --repo <folder> --runner <program> --model <name> [--runner-args \"{model} {in} {out}\"] [--batch n] [--minutes n] [--when-idle] [--include-restricted]", 2);
        }
        case "phrases":
        {
            var text = string.Join(' ', Positional(rest));
            if (string.IsNullOrWhiteSpace(text)) return Fail("usage: grepo phrases \"<request text>\" [--from <repo>]", 2);
            Out(await store.PhrasesAsync(text, Opt(rest, "--from"), Opt(rest, "--scope"), IntOpt(rest, "--limit", 30)));
            return 0;
        }
        case "links":
        {
            if (Positional(rest) is [var lpath])
            {
                // grepo links <file|folder>: both directions, and what removing it would break or orphan
                var v = await store.LinkViewAsync(lpath);
                Out(new { v.Path, warning = v.Any ? v.Warning() : "nothing links to it, and nothing would be orphaned", v.LinkedFrom, v.CodeUsers, v.LinksTo, v.OnlyLinkedFromHere });
                return 0;
            }
            if (Flag(rest, "--refresh"))
            {
                await using var llock = await store.AcquireIndexLockAsync(TimeSpan.FromMinutes(30));
                if (llock == null) return Fail("another indexer is running; try later");
                Out(await store.RefreshLinksAsync(m => Console.Error.WriteLine(m))); return 0;
            }
            Out(await store.LinksAsync(Opt(rest, "--under"), Flag(rest, "--broken"), Opt(rest, "--kind"), IntOpt(rest, "--limit", 200))); return 0;
        }
        case "docs":
        {
            if (rest.FirstOrDefault() == "index")
            {
                await using var dlock = await store.AcquireIndexLockAsync(TimeSpan.FromHours(1));
                if (dlock == null) return Fail("another indexer is running; try later");
                Out(await store.RefreshDocsAsync(m => Console.Error.WriteLine(m), IntOpt(rest, "--parallel", 3), under: Opt(rest, "--under"))); return 0;
            }
            var dq = string.Join(' ', Positional(rest));
            if (string.IsNullOrWhiteSpace(dq)) return Fail("usage: grepo docs \"<phrase>\" [--under <folder>] [--limit n]  |  grepo docs index [--under <folder>]", 2);
            Out(await store.DocsAsync(dq, Opt(rest, "--under"), IntOpt(rest, "--limit", 20))); return 0;
        }
        case "data":
        {
            if (rest.FirstOrDefault() == "summarise" || rest.FirstOrDefault() == "summarize")
            {
                // option B by hand: the local model writes purposes for spreadsheets whose own labels do not say
                var (model, why) = await Grepo.Core.Content.LocalModel.LocateAsync();
                if (model == null) return Fail("local model not available: " + why);
                Out(await store.SummariseSpreadsheetsAsync(model, TimeSpan.FromMinutes(IntOpt(rest, "--minutes", 30)), m => Console.Error.WriteLine(m)));
                return 0;
            }
            if (rest.FirstOrDefault() == "index")
            {
                await using var xlock = await store.AcquireIndexLockAsync(TimeSpan.FromHours(1));
                if (xlock == null) return Fail("another indexer is running; try later");
                var files = await store.RefreshDataAsync(m => Console.Error.WriteLine(m), IntOpt(rest, "--parallel", 3), under: Opt(rest, "--under"));
                var servers = Opt(rest, "--under") == null ? await store.RefreshServerDatabasesAsync(m => Console.Error.WriteLine(m)) : null;
                Out(new { files, servers }); return 0;
            }
            var xq = string.Join(' ', Positional(rest));
            if (string.IsNullOrWhiteSpace(xq)) return Fail("usage: grepo data \"<column or sheet words>\" [--under <folder>]  |  grepo data index [--under <folder>]", 2);
            Out(await store.DataAsync(xq, Opt(rest, "--under"), IntOpt(rest, "--limit", 20))); return 0;
        }
        case "check":
        {
            // Before something leaves: exit 1 when a file is in a restricted folder or holds restricted passages, so a
            // git pre-commit hook can run `grepo check --staged` (spec 3g, item 4).
            var paths = Positional(rest).ToList();
            if (Flag(rest, "--staged"))
            {
                string Git(params string[] a)
                {
                    var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                    foreach (var x in a) psi.ArgumentList.Add(x);
                    using var g = Process.Start(psi)!;
                    var o = g.StandardOutput.ReadToEnd();
                    g.WaitForExit();
                    return o;
                }
                var top = Git("rev-parse", "--show-toplevel").Trim();
                if (top.Length == 0) return Fail("--staged: not inside a git repository");
                paths.AddRange(Git("diff", "--cached", "--name-only", "--diff-filter=ACMR", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Select(f => Path.Combine(top, f.Replace('/', Path.DirectorySeparatorChar))));
            }
            if (paths.Count == 0) return Fail("usage: grepo check <file>... | grepo check --staged", 2);
            var findings = await store.CheckRestrictedAsync(paths, IntOpt(rest, "--min", 2));
            foreach (var f in findings)
                Console.Error.WriteLine($"RESTRICTED  {f.Path}: {f.Reason}" + (f.Source != null ? $" ({f.Source})" : ""));
            Console.Error.WriteLine(findings.Count == 0 ? $"grepo check: {paths.Count} file(s), nothing restricted" :
                $"grepo check: {findings.Count} of {paths.Count} file(s) carry a restriction; anything derived from restricted content is under the same restriction");
            return findings.Count == 0 ? 0 : 1;
        }
        case "tree":
        {
            // grepo tree <path>: everything that depends on it, recursively (its family tree)
            // grepo tree --preview <p1> <p2> ...: what removing those would break
            var tp = Positional(rest);
            if (Flag(rest, "--preview")) { Out(await store.FamilyPreviewAsync(tp)); return 0; }
            if (Flag(rest, "--git-plan")) { Out(await store.GitPlanAsync(tp)); return 0; }
            if (Flag(rest, "--replace"))
            {
                if (tp.Length != 2) return Fail("usage: grepo tree --replace <old> <new>", 2);
                try { Out(await store.ReplacementCheckAsync(tp[0], tp[1])); return 0; }
                catch (ArgumentException e) { return Fail(e.Message, 2); }
            }
            if (tp.Length != 1) return Fail("usage: grepo tree <file|folder|project folder>  |  grepo tree --preview|--git-plan <path>...", 2);
            Out(await store.FamilyTreeAsync(tp[0])); return 0;
        }
        case "undo":
        {
            // grepo undo: the undo list; grepo undo <batch>: put that batch back from the Recycle Bin
            var up = Positional(rest);
            if (up.Length == 0) { Out(await store.UndoListAsync()); return 0; }
            if (!long.TryParse(up[0], out var bid)) return Fail("usage: grepo undo [<batch number>]", 2);
            Out((await store.UndoBatchAsync(bid, Environment.UserName + " (command line)", Grepo.Core.Actions.RecycleBin.Restore))
                .Select(x => new { x.Path, x.Ok, x.Message }));
            return 0;
        }
        case "mark":
        {
            // grepo mark <path> master|active|draft|final|archived|superseded|delete [--reason ..] [--confirm]
            // grepo mark list [--history] | grepo mark undo <id> | grepo mark newer
            var pos = Positional(rest);
            var who = Environment.UserName + " (command line)";
            if (pos.Length == 0 || pos[0] == "list") { Out(await store.MarkingsAsync(Flag(rest, "--history"))); return 0; }
            if (pos[0] == "newer") { Out(await store.NewerThanMastersAsync()); return 0; }
            if (pos[0] == "undo" && pos.Length > 1 && long.TryParse(pos[1], out var mid)) { Out(new { undone = await store.UnmarkAsync(mid, who) }); return 0; }
            if (pos.Length < 2) return Fail("usage: grepo mark <path> master|active|draft|final|archived|superseded|delete [--reason ..] [--confirm]  |  grepo mark <path> note --reason \"the note\"", 2);
            if (pos[1].Equals("delete", StringComparison.OrdinalIgnoreCase))
            {
                var d = await store.DeleteMarkedAsync(pos[0], Opt(rest, "--reason"), who, Flag(rest, "--confirm"),
                    Grepo.Core.Actions.RecycleBin.Send, Grepo.Core.Actions.RecycleBin.SendFolder);
                Out(d); return d.Ok ? 0 : 1;
            }
            Out(await store.MarkAsync(pos[0], pos[1], Opt(rest, "--reason"), who)); return 0;
        }
        case "leftovers":
            Out(await store.LeftoversAsync(Opt(rest, "--under"), IntOpt(rest, "--limit", 200))); return 0;
        case "branches":
            Out(await store.BranchesAsync(Opt(rest, "--repo"), onlyActions: !Flag(rest, "--all"))); return 0;
        case "restricted-text":
            Out(await store.RestrictedTextOutsideAsync(IntOpt(rest, "--min", 2), IntOpt(rest, "--common", 5), IntOpt(rest, "--limit", 100))); return 0;
        case "library":
        {
            var q = string.Join(' ', Positional(rest));
            if (string.IsNullOrWhiteSpace(q)) return Fail("usage: grepo library \".docx\"", 2);
            Out(await store.LibraryAsync(q)); return 0;
        }
        case "packages":
            if (Flag(rest, "--drift")) { Out(await store.DriftAsync()); return 0; }
            Out(await store.PackagesAsync(Opt(rest, "--name"), Opt(rest, "--repo"))); return 0;
        case "deps" or "used-by":
        {
            var t = string.Join(' ', Positional(rest));
            if (string.IsNullOrWhiteSpace(t)) return Fail($"usage: grepo {cmd} <repo path{(cmd == "used-by" ? " | package" : "")}>", 2);
            Out(cmd == "deps" ? await store.DepsAsync(t) : await store.UsedByAsync(t)); return 0;
        }
        case "watch":
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            return await Grepo.Cli.Watcher.RunAsync(store, TimeSpan.FromMinutes(IntOpt(rest, "--interval", 30)),
                TimeSpan.FromSeconds(IntOpt(rest, "--quiet", 5)), cts.Token);
        }
        case "bench":
            Out(await Grepo.Cli.Bench.RunAsync(store, IntOpt(rest, "--runs", 100), Opt(rest, "--build"), Flag(rest, "--no-build"), Flag(rest, "--no-load")));
            return 0;
        case "bench-load": return await Grepo.Cli.Bench.LoadAsync(store);       // internal: the indexing load for bench
        case "tray":
        {
            // the watcher and the web page in one process, with a notification-area icon (the logon task runs this)
            var port = int.TryParse(Opt(rest, "--port"), out var tp) ? tp : 8017;
            return Grepo.Cli.TrayHost.Run(store, port, TimeSpan.FromMinutes(IntOpt(rest, "--interval", 30)), TimeSpan.FromSeconds(IntOpt(rest, "--quiet", 5)));
        }
        case "serve":
        {
            var port = int.TryParse(Opt(rest, "--port"), out var p) ? p : 8017;
            await Grepo.Cli.WebHost.RunAsync(store, port);
            return 0;
        }
        default:
            return Fail($"unknown command '{cmd}' (grepo help)", 2);
    }
}
catch (Npgsql.NpgsqlException e)
{
    return Fail($"database: {e.Message}{(e.InnerException != null ? " (" + e.InnerException.Message + ")" : "")}");
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
{
    return Fail(e.Message);
}
