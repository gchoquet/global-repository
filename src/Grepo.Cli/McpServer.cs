using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Grepo.Core.Code;
using Grepo.Core.Store;

namespace Grepo.Cli;

/// <summary>
/// MCP server for agents (spec 3 Must 7, spec 5): the same queries as the CLI, as tools prefixed grepo_ (section 8,
/// item 2). stdio transport, JSON-RPC 2.0, one message per line; stdout carries protocol only, logs go to stderr.
/// Read-only by construction: the store is opened with the grepo_reader login (writes refused by the server) and in
/// agent view (restricted entries carry their handling marking, spec 3g). Each answer carries the repository's commit and whether
/// it moved since indexing (stale), checked at query time (spec 3e trigger 3).
/// </summary>
public static class McpServer
{
    private static readonly string[] Versions = { "2025-06-18", "2025-03-26", "2024-11-05" };

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private const string Instructions = """
Global Repository (grepo): a catalog of the user's code, documents and data on this machine. Ask it BEFORE writing a
helper, a class or a utility: grepo_similar returns the closest existing code with a verdict (adopt = use it as is,
extend = add to it, check = described like your need: read it, build = nothing close) and the reference needed to use
it. Give both "name" and "need": a name alone matches name words only; the need (a capability or the whole task in
words) is matched against what each routine's own comment says. The verdict is a ranking hint: read the candidate
(its "summary" and signature) before adopting it. grepo_find locates symbols by name (typo-tolerant), grepo_members lists a type's members, grepo_refs and
grepo_tests_for show usage and tests, grepo_phrases maps words of a request to identifiers. Before adding a package,
ask grepo_library (which library the user's code already uses for .docx, .xlsx, .pdf and similar, at which version)
and grepo_packages (versions in use, drift). Before moving, renaming or deleting a folder or file, ask grepo_used_by
(repositories and links pointing into it); grepo_deps and grepo_links show what a folder points at and broken links.
grepo_docs finds Word, PowerPoint, PDF, Markdown and text documents by a phrase in them (search the user's own reports
before the web); grepo_data finds spreadsheets and CSV files by their column headers and units (profiles only, no
values); before committing or sharing files, grepo_check says which carry a restriction; grepo_restricted_text lists unmarked files holding passages of restricted documents.
Pass "from" (the repository you are working in) so results are ranked: that repository and what it references first,
then libraries. Definitions come from tree-sitter; C#/VB references are compiler-precise where the repository has an
exact index (precision "compiler"), other references are matched by name (precision "syntax", marked when the
compiler could not resolve a line). A result marked stale comes from a repository whose HEAD moved since it was
indexed: verify before relying on it. "restricted" on a result is a handling marking (NDA, confidential...), not a
ban: you may read and use the content for the user's task, but anything you derive from it (notes, summaries, code,
reports) is under the same restriction: keep it out of commits, shared documents, public places and answers for
anyone without that clearance, and put derived files in a folder holding a .grepo-restricted file (first line: the
marking) so the catalog labels them. Clean up after yourself: when you create a working folder (scratch, a run copy,
a spike), put a .grepo-scratch file in it with lines 'owner: <you or your run>', 'purpose: <why>' and 'delete after:
YYYY-MM-DD', so the user can tell whether it is still needed; before you finish, check grepo_branches for commits that
exist only on this machine and push, merge or report them. Results carry the user's markings: do not build on
"archived" or "superseded" material, prefer the "master" copy, treat "draft" as unfinished; "note: ..." in a result's
match text is the user's own note on that file or a folder above it: read it and follow it. If answers seem slow, the
command `grepo bench` measures speed (about 15 minutes, loads the machine: only when the user asks or agrees).
Full guide: docs/agents.md in the Global Repository folder.
""";

    private static JsonObject Tool(string name, string description, JsonObject props, params string[] required) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object", ["properties"] = props,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
        },
        ["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["openWorldHint"] = false },
    };

    private static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };

    private static JsonObject Scoped(JsonObject o)
    {
        o["from"] = P("string", "Path of the repository (or any file or folder in it) you are working in. Ranks that repository and what it references first, and says whether a reference is present or needed.");
        o["scope"] = new JsonObject
        {
            ["type"] = "string", ["enum"] = new JsonArray("repo", "libraries", "all"),
            ["description"] = "repo: the 'from' repository and what it references; libraries (default with 'from'): plus every repository others reference; all (default without 'from'): everything.",
        };
        o["limit"] = P("integer", "Maximum results.");
        o["compact"] = P("boolean", "One line per hit (verdict score | what | signature | path:line | reference | flags) instead of JSON: about a third of the size.");
        return o;
    }

    private static JsonArray Tools() => new(
        Tool("grepo_similar",
            "Is there already something like this? Give a planned member name (and optionally its signature) or a capability in words. Returns existing symbols ranked with a verdict per rule 1a: adopt (same name, compatible parameters: use it), extend (close: add an overload, member or extension to that type), check (its comment or words match the need: read it before writing a new one), build (nothing close). A need can be a whole task sentence. Call this before writing a helper.",
            Scoped(new JsonObject
            {
                ["name"] = P("string", "Planned member or type name, e.g. ConvertPressure or Units.ToPsi."),
                ["signature"] = P("string", "Planned signature, e.g. \"double ToPsi(double kpa)\"; the parameter count is compared."),
                ["need"] = P("string", "The job in words, short or a whole task sentence, e.g. \"read a docx table\"; matched against names and doc comments."),
            })),
        Tool("grepo_find", "Find a symbol (type, method, function, property) by name or partial name; typo-tolerant. 'Type.Member' narrows by container. Each hit carries 'note': what its file is (doc comment, what it defines).",
            Scoped(new JsonObject { ["name"] = P("string", "Name or partial name."), ["kind"] = P("string", "Optional kind: class, method, function, interface, property, ...") }), "name"),
        Tool("grepo_members", "Members of a type (class, interface, struct, module) with their signatures and lines; give 'types' for several types in one call (an answer per type).",
            Scoped(new JsonObject
            {
                ["type"] = P("string", "Type name, optionally qualified (Namespace.Type)."),
                ["types"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Several type names, answered in one call." },
            })),
        Tool("grepo_refs", "Definition and references of a symbol, with the enclosing method of each reference ('in') and, when several definitions share the name, which one each reference uses ('of'). Precision per reference: compiler (C#/VB with an exact index) or syntax (same name). Qualify as Type.Member or Namespace.Type to narrow.",
            Scoped(new JsonObject { ["symbol"] = P("string", "Symbol name, optionally Type.Member.") }), "symbol"),
        Tool("grepo_tests_for", "Tests that exercise a symbol: test files that reference it, with the test method.",
            Scoped(new JsonObject { ["symbol"] = P("string", "Symbol name.") }), "symbol"),
        Tool("grepo_phrases", "Where does the code already name the words of a request (ids, domain terms)? Matches request words to identifiers.",
            Scoped(new JsonObject { ["text"] = P("string", "Request text or phrase.") }), "text"),
        Tool("grepo_library", "Which library does the user's code already use for a file type or capability (\".docx\", \".xlsx\", \".pdf\", \"read pdf text\")? Repositories and versions, entry points (file, line), the user's own wrapper types; known libraries not yet on the drive are listed with their licence.",
            new JsonObject { ["question"] = P("string", "A file type or capability, e.g. .docx, excel, read pdf.") }, "question"),
        Tool("grepo_packages", "Packages with requested and resolved versions per repository (NuGet, npm, Python incl. undeclared imports). drift=true: packages used at more than one version.",
            new JsonObject { ["name"] = P("string", "Package id."), ["repo"] = P("string", "Repository path."), ["drift"] = P("boolean", "Only packages at several versions.") }),
        Tool("grepo_used_by", "What needs this, before moving, renaming or deleting it: for a path (repository, folder or file), every repository referencing it (kind, evidence file and line, package version) and every link pointing into it (path literals in code and scripts, shortcuts, Excel external links, Word/PowerPoint/Markdown/HTML hyperlinks); for a package name, every repository using it.",
            new JsonObject { ["target"] = P("string", "A path (repository, folder or file) or a package id.") }, "target"),
        Tool("grepo_deps", "What a repository or folder needs: the repositories it references (kind, evidence), its packages with versions, and the paths outside it that its code, shortcuts, Office, Markdown and HTML files point at (with state: catalogued, broken...).",
            new JsonObject { ["repo"] = P("string", "Repository or folder path (or a path inside a repository).") }, "repo"),
        Tool("grepo_links", "Paths that code, scripts, config, shortcuts, Office, Markdown and HTML files point at, with their state (catalogued, exists, broken, drive not present, network (not checked), unresolved (relative)). broken=true lists only links to paths that no longer exist.",
            new JsonObject { ["under"] = P("string", "Only links from files under this folder."), ["broken"] = P("boolean", "Only broken links."),
                ["kind"] = P("string", "path literal, shortcut, excel link, hyperlink, template, linked object."), ["limit"] = P("integer", "Default 100.") }),
        Tool("grepo_search", "Catalog search over every file and folder on the registered paths (code, documents, spreadsheets, data): fuzzy by name, with facets. Returns names, paths and kinds, never contents; 'note' says what each file is (for code: its doc comment's first sentence and what it defines; otherwise what and where, and how many files link to it).",
            new JsonObject
            {
                ["text"] = P("string", "Words of the name; may be misspelled. Blank lists by the filters."),
                ["kind"] = P("string", "folder, code, document, spreadsheet, data, image, media, config, binary, ..."),
                ["format"] = P("string", "e.g. C#, Python, Word, Excel, PDF."),
                ["limit"] = P("integer", "Maximum results (default 20)."),
            }),
        Tool("grepo_docs", "Documents (Word, PowerPoint, PDF, Markdown, text) containing a phrase: path, title, why it matched, the passage around the match, first headings, and how many other files hold the same text. Plain words match as a phrase first, then as all words anywhere; quotes, 'or' and '-word' work as in web search. Restricted documents carry their marking.",
            new JsonObject { ["text"] = P("string", "Phrase or words to find, e.g. cathodic protection criteria."), ["under"] = P("string", "Only documents under this folder."),
                ["limit"] = P("integer", "Default 20.") }, "text"),
        Tool("grepo_data", "Spreadsheets, CSV files, SQLite files and local PostgreSQL databases whose sheet or table names, column headers (with units) or named ranges contain the words, e.g. 'wall thickness' or 'burst pressure psig': each with its profile (sheets, header row, columns with inferred type, unit, filled count and date range, row count). Never cell values. Restricted files carry their marking.",
            new JsonObject { ["text"] = P("string", "Column, unit or sheet words."), ["under"] = P("string", "Only files under this folder."), ["limit"] = P("integer", "Default 20.") }, "text"),
        Tool("grepo_check", "Before you commit, push, publish or send files: which of them carry a restriction (in a restricted or .grepo-restricted folder, a secrets file, or holding passages of a restricted document). Returns findings only, never content. Empty = nothing restricted found.",
            new JsonObject { ["paths"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Files to check (absolute paths)." } }, "paths"),
        Tool("grepo_leftovers", "Leftover folders (scratch areas, run copies, old/backup/'Copy of' folders, folders marked with .grepo-scratch) with a verdict (recycle / review / keep) and the recommended action, from evidence: files that exist nowhere else, links into it, repositories inside, last change, the owner's marker. Read-only: recycling is the user's click on the web page. When you create a working folder, put a .grepo-scratch file in it ('owner: ...', 'purpose: ...', 'delete after: YYYY-MM-DD').",
            new JsonObject { ["under"] = P("string", "Only folders under this one."), ["limit"] = P("integer", "Default 100.") }),
        Tool("grepo_branches", "Per git repository: commits that exist only on this machine, branches not merged into the base, uncommitted changes, with a recommended action each (push, land, delete when fully merged). Read-only; computed by the background watcher (give 'repo' for a fresh answer about one repository).",
            new JsonObject { ["repo"] = P("string", "One repository, checked now.") }),
        Tool("grepo_restricted_text", "Unmarked documents holding passages of a restricted (NDA, confidential...) document: where restricted content may have bled. Shared = sentences of 60+ characters in common, boilerplate excluded.",
            new JsonObject { ["min"] = P("integer", "Minimum shared passages (default 2)."), ["limit"] = P("integer", "Default 100.") }),
        Tool("grepo_status", "Repository partitions: commit indexed, current HEAD, fresh or stale, files and symbols, which are libraries.", new JsonObject()));

    public static async Task<int> RunAsync(CatalogStore store)
    {
        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        Console.Error.WriteLine("grepo mcp: ready (read-only, agent view)");
        string? line;
        while ((line = await stdin.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonNode? msg;
            try { msg = JsonNode.Parse(line); }
            catch (JsonException) { await Send(stdout, Error(null, -32700, "parse error")); continue; }
            if (msg is JsonArray batch)
            {
                var replies = new JsonArray();
                foreach (var m in batch) if (m is JsonObject o && await Handle(store, o) is { } r) replies.Add(r);
                if (replies.Count > 0) await Send(stdout, replies);
                continue;
            }
            if (msg is JsonObject obj && await Handle(store, obj) is { } reply) await Send(stdout, reply);
        }
        return 0;
    }

    private static async Task Send(StreamWriter w, JsonNode n) => await w.WriteLineAsync(n.ToJsonString());

    private static JsonObject Result(JsonNode? id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static async Task<JsonObject?> Handle(CatalogStore store, JsonObject m)
    {
        var id = m["id"];
        var method = m["method"]?.GetValue<string>();
        bool notification = id == null;
        switch (method)
        {
            case "initialize":
            {
                var asked = m["params"]?["protocolVersion"]?.GetValue<string>();
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = Versions.Contains(asked) ? asked : Versions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "grepo", ["title"] = "Global Repository", ["version"] = "0.3.0" },
                    ["instructions"] = Instructions,
                });
            }
            case "ping": return Result(id, new JsonObject());
            case "tools/list": return Result(id, new JsonObject { ["tools"] = Tools() });
            case "tools/call":
            {
                var name = m["params"]?["name"]?.GetValue<string>() ?? "";
                var a = m["params"]?["arguments"] as JsonObject ?? new JsonObject();
                var sw = Stopwatch.StartNew();
                try
                {
                    var answer = await Call(store, name, a);
                    if (answer == null) return Error(id, -32602, $"unknown tool: {name}");
                    var text = answer as string ?? JsonSerializer.Serialize(answer, Json);   // compact answers are text
                    Console.Error.WriteLine($"grepo mcp: {name} {sw.ElapsedMilliseconds} ms");
                    return Result(id, new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                        ["isError"] = false,
                    });
                }
                catch (Exception e) when (e is ArgumentException or Npgsql.NpgsqlException or IOException or InvalidOperationException or FormatException)
                {
                    return Result(id, new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = e.Message }),
                        ["isError"] = true,
                    });
                }
            }
            default:
                return notification ? null : Error(id, -32601, $"method not found: {method}");
        }
    }

    private static string? S(JsonObject a, string k) => a[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static int I(JsonObject a, string k, int d, int max) =>
        a[k] is JsonValue v && (v.TryGetValue<int>(out var i) || (v.TryGetValue<double>(out var dd) && (i = (int)dd) == i)) ? Math.Clamp(i, 1, max) : d;

    private static string Need(JsonObject a, string k) => S(a, k) ?? throw new ArgumentException($"'{k}' is required");

    private static async Task<object?> Call(CatalogStore store, string tool, JsonObject a)
    {
        var from = S(a, "from"); var scope = S(a, "scope");
        bool compact = a["compact"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && cb;
        if (tool == "grepo_members" && a["types"] is JsonArray ts)
        {
            var byType = new Dictionary<string, IReadOnlyList<CodeHit>>();
            foreach (var t in ts.Select(x => x?.GetValue<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Take(50))
                byType[t!] = await store.MembersAsync(t!, from, scope, I(a, "limit", 200, 500));
            if (byType.Count == 0) throw new ArgumentException("'types' needs at least one type name");
            return compact ? Compact.Members(byType) : byType;
        }
        var answer = await Answer(store, tool, a, from, scope);
        return !compact ? answer : answer switch
        {
            SimilarAnswer sa => Compact.Similar(sa),
            RefsAnswer ra => Compact.Refs(ra),
            IEnumerable<CodeHit> hs => Compact.Hits(hs),
            _ => answer,                                          // not a code answer: JSON as usual
        };
    }

    private static async Task<object?> Answer(CatalogStore store, string tool, JsonObject a, string? from, string? scope)
    {
        return tool switch
        {
            "grepo_similar" => await store.SimilarAsync(S(a, "name"), S(a, "signature"), S(a, "need"), from, scope, I(a, "limit", 10, 50)),
            "grepo_find" => await store.FindCodeAsync(Need(a, "name"), from, scope, S(a, "kind"), I(a, "limit", 20, 100)),
            "grepo_members" => await store.MembersAsync(Need(a, "type"), from, scope, I(a, "limit", 200, 500)),
            "grepo_refs" => await store.RefsAsync(Need(a, "symbol"), from, scope, I(a, "limit", 100, 500)),
            "grepo_tests_for" => await store.TestsForAsync(Need(a, "symbol"), from, scope, I(a, "limit", 100, 500)),
            "grepo_phrases" => await store.PhrasesAsync(Need(a, "text"), from, scope, I(a, "limit", 30, 100)),
            "grepo_search" => await store.SearchAsync(new SearchQuery(S(a, "text") ?? "", S(a, "kind"), S(a, "format"), Limit: I(a, "limit", 20, 100))),
            "grepo_status" => await store.CodeStatusAsync(),
            "grepo_library" => await store.LibraryAsync(Need(a, "question")),
            "grepo_packages" => a["drift"] is JsonValue dv && dv.TryGetValue<bool>(out var drift) && drift
                ? await store.DriftAsync() : await store.PackagesAsync(S(a, "name"), S(a, "repo")),
            "grepo_used_by" => await store.UsedByAsync(Need(a, "target")),
            "grepo_deps" => await store.DepsAsync(Need(a, "repo")),
            "grepo_docs" => await store.DocsAsync(Need(a, "text"), S(a, "under"), I(a, "limit", 20, 100)),
            "grepo_data" => await store.DataAsync(Need(a, "text"), S(a, "under"), I(a, "limit", 20, 100)),
            "grepo_check" => await store.CheckRestrictedAsync(a["paths"] is JsonArray ps ? ps.Select(p => p?.GetValue<string>() ?? "").Where(p => p.Length > 0).ToList()
                : throw new ArgumentException("'paths' (an array of file paths) is required")),
            "grepo_leftovers" => await store.LeftoversAsync(S(a, "under"), I(a, "limit", 100, 500)),
            "grepo_branches" => S(a, "repo") is { } br ? await store.BranchesAsync(br, onlyActions: false) : (await store.StoredBranchesAsync(TimeSpan.FromHours(2))).Repos,
            "grepo_restricted_text" => await store.RestrictedTextOutsideAsync(I(a, "min", 2, 1000), 5, I(a, "limit", 100, 500)),
            "grepo_links" => await store.LinksAsync(S(a, "under"), a["broken"] is JsonValue bv && bv.TryGetValue<bool>(out var broken) && broken,
                S(a, "kind"), I(a, "limit", 100, 500)),
            _ => null,
        };
    }
}
