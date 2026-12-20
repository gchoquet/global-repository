# Global Repository for AI agents

How agent orchestrators, Claude Code and other agents use the Global Repository (`grepo`). This is the interface handoff: what
to call, when, what comes back, and what the answers can and cannot be trusted for.

Measured against the live catalog on 2026-11-29: 6 roots, about 150k files, 62 code partitions (43 of them with a
compiler-exact C#/VB index), 1,494 package references and 24,280 path links.

## 1. What it is, in one paragraph

A local catalog of the user's code, documents and data on this machine, kept current in the background
(`grepo watch`, started at logon). Agents query it through an **MCP server** (`grepo mcp`). It is read-only from the
agent side: the server connects to PostgreSQL with the `grepo_reader` login, which cannot write, and in "agent view",
where every restricted result carries its handling marking (section 6). It never returns whole file contents. It returns names, paths,
lines, signatures and evidence, and the agent opens the file itself when it needs to.

## 2. When to call it

| Before you... | Call | You get |
|---|---|---|
| write a helper, class or utility | `grepo_similar` (name **and** need) | existing candidates with a verdict: adopt / extend / check / build |
| use or change a symbol | `grepo_refs`, `grepo_tests_for`, `grepo_members` | every use (with enclosing method), the tests that exercise it, the type's members |
| add a package for a file format | `grepo_library` | the library the user's code already uses, versions, entry points, the user's own wrappers |
| add or bump a package | `grepo_packages` (`drift: true`) | versions in use per repository; packages used at several versions |
| move, rename or delete a folder or file | `grepo_used_by` | repositories that reference it and links (code literals, shortcuts, Office links) pointing into it |
| plan work in a repository | `grepo_deps`, `grepo_status` | what it references, its packages, paths outside it that it points at; whether its index is fresh |
| find a file or document by name | `grepo_search` | fuzzy, typo-tolerant name search with kinds and formats |
| find what the user's documents say about something | `grepo_docs` | Word, PowerPoint, PDF, Markdown and text files containing a phrase, with the passage around it; search these before the web |
| find data: which spreadsheet, CSV or database table has a column | `grepo_data` | profiles: sheets/tables, columns with type, unit and keys, row counts; never values |
| commit, push, publish or send files | `grepo_check` | which of them are in a restricted folder, are secrets files, or hold passages of a restricted document (findings only) |
| decide whether a folder or branch can go | `grepo_leftovers`, `grepo_branches` | a verdict and a recommended action with the evidence; read-only (recycling is the user's click) |
| finish work derived from a restricted document | `grepo_restricted_text` | unmarked files holding passages of a restricted document (where it may have bled) |
| map a request's words to code | `grepo_phrases` | identifiers that already name the request's words |

The rule that matters most (spec rule 1a): **ask `grepo_similar` before writing new code.** Adopt what exists, else
extend it, else build.

## 3. Connecting

### Claude Code

Already registered user-wide on this machine (every Claude Code session sees the `grepo_*` tools). To register it
on another machine, after installing the copy:

```
claude mcp add --scope user grepo -- "%LOCALAPPDATA%\grepo\bin\grepo.exe" mcp
```

### Any other program

Start `%LOCALAPPDATA%\grepo\bin\grepo.exe mcp` as a child process and speak MCP over stdio: JSON-RPC 2.0, one
message per line, UTF-8. stdout carries protocol only; logs go to stderr. Protocol versions 2025-06-18, 2025-03-26
and 2024-11-05 are accepted. Sequence:

```
→ {"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}
← result.instructions = a short usage note (the same rules as this guide)
→ {"jsonrpc":"2.0","id":1,"method":"tools/list"}
→ {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"grepo_similar",
     "arguments":{"name":"ToPsi","need":"convert pressure units","from":"D:\\GasCalc"}}}
← result.content[0].text = the answer as JSON; result.isError = true when the arguments were wrong
```

Keep one server process for a run: startup costs a few hundred milliseconds, and calls after that take tens of
milliseconds. Several processes may run at once (one per agent); each is independent and read-only.

**Do not use the HTTP API (`grepo serve`, port 8017) or the CLI from an agent.** Both run as the `grepo` login
in the user's view. They show restricted entries in full, and the HTTP API has the clean-up endpoints (recycle,
ignore rules). They exist for the user. The MCP server is the agent interface.

Requirements on the machine: PostgreSQL 18 on 127.0.0.1:5432 with the `grepo` database; a `pgpass.conf` entry for
`grepo_reader` (no password is passed by the agent); `grepo-home.txt` beside the exe naming the Global Repository
folder. `GREPO_READER_CONN` overrides the connection string.

## 4. Tools

All tools are read-only (`readOnlyHint: true`, `openWorldHint: false`). Arguments not listed are ignored.

**Common arguments for the code tools** (`similar`, `find`, `members`, `refs`, `tests_for`, `phrases`):

- `from`: where you are working. **Always pass it, and for .NET pass a path inside the project you are changing**
  (a source file, its folder, or the .csproj itself): `reference` is then decided for that project, not the whole
  repository, and hits it can already compile against rank first. A repository root, or a folder inside no project,
  gives the repository-level answer, marked "(project not known; pass a path inside a project for an exact answer)".
  See `reference` in section 5.
- `scope`: `repo` (the `from` repository and what it references), `libraries` (default with `from`: also every
  repository that others reference), `all` (default without `from`).
- `limit`: maximum results.
- `compact: true`: one line per hit instead of JSON (`verdict score | Container.Symbol (kind, lang, accessibility) |
  signature | path:line | reference | flags`; flags: stale, dirty, test, restricted). About a third of the size;
  `similar` starts with a `verdict: ... | why` line, `refs` with a summary line and then `definitions:` and
  `references:` sections. Use it in planners; use JSON when you need `note`, `uses`, `copies` or `commit`.
- A `from` inside a linked git worktree (a agent run copy) is read as the same path in its main repository;
  worktrees themselves are not catalogued.

| Tool | Arguments | Returns |
|---|---|---|
| `grepo_similar` | `name`, `signature`, `need` (at least one), common | `{verdict, why, candidates[]}`; each candidate has its own `verdict`, `score` (0-1) and `summary` (its own doc comment) |
| `grepo_find` | `name` (required; `Type.Member` narrows), `kind`, common | hits (definitions) |
| `grepo_members` | `type` (`Namespace.Type` allowed) or `types` (several, one call), common | the type and its members; with `types`, an answer per type (compact: a `## Type` section each, "(not found)" when none) |
| `grepo_refs` | `symbol` (required), common | `{symbol, precision, definitions[], total, byRepo, references[], note}` |
| `grepo_tests_for` | `symbol` (required), common | same shape as `refs`, test files only |
| `grepo_phrases` | `text` (required), common | identifiers that name words of the text |
| `grepo_library` | `question` (required): `.docx`, `excel`, `read pdf` | per library: package, ecosystem, role, licence, `onDrive`, repositories with requested/resolved versions, projects, evidence, `entryPoints[]` (production first), the user's wrapper types; known libraries not on the drive, with licence |
| `grepo_packages` | `name`, `repo`, or `drift: true` | package references (requested, resolved, file, line, dev), or packages at several versions with the repositories per version |
| `grepo_used_by` | `target` (required): a path or a package id | `{target, repositories[], packages[], links[]}` |
| `grepo_deps` | `repo` (required): a repository or any folder | `{target, repositories[], packages[], links[]}` |
| `grepo_links` | `under`, `broken`, `kind`, `limit` (default 100) | links: source file, line, kind, literal, resolved target, state |
| `grepo_search` | `text`, `kind`, `format`, `limit` (default 20) | catalog entries: name, path, kind, format, size, mtime, layer, cloudOnly, locations, score, match |
| `grepo_docs` | `text` (required), `under`, `limit` (default 20) | documents: path, title (as stored in the file), format, pages, `restricted`, `match` (the phrase, or all the words not together), `snippet` (the passage, matches in `<b>`), first headings, `sameText` (other files with the same text) |
| `grepo_data` | `text` (required), `under`, `limit` (default 20) | per file or database: `summary` (what it is for: from its own title and labels, or a sentence from the local model marked "[AI]"), `path` (a file, or `postgresql://host:port/db`), `sheets` (sheets or tables: `name`, `rows`, `rowsEstimated`, `headerRow`, `columns`: `name`, `type`, `unit`, `filled`, `from`/`to` for dates, `key` (`pk`, `fk → table.column`), `nullable`), `namedRanges`, `match`, `restricted` |
| `grepo_check` | `paths` (required, array) | findings: `path`, `reason`, `restriction`, `source` (the restricted document), `shared`; empty when nothing is restricted |
| `grepo_restricted_text` | `min` (default 2), `limit` | unmarked files sharing `shared` passages (sentences of 60+ characters, boilerplate excluded) with a restricted `source` |
| `grepo_status` | none | every code partition: commit indexed, HEAD, state, files, symbols, library, used by, exact-reference count |

Caps: `refs` and `tests_for` return up to 100 references by default (500 at most). `total` and `byRepo` always
count all of them. `used_by`, `deps` and `links` show at most 500 links, with a note when more exist.
`grepo_status` is about 24 KB; call it once per run, not per step.

## 5. Reading the answers

Fields on code hits:

| Field | Meaning |
|---|---|
| `repo`, `commit`, `stale` | the partition the hit is in, the commit indexed, and `stale: true` when HEAD moved since indexing (checked at query time). **Stale means: open the file and check before relying on the line.** |
| `dirty` | `true` when the file on disk is no longer the one indexed: saved since (committed or not) or deleted. `stale` covers commits only. Absent when the file is unchanged. Open the file before relying on the line |
| `path`, `line`, `signature`, `kind`, `container`, `lang` | where it is and what it is |
| `summary` | the definition's own doc comment or docstring (up to 600 characters, secrets redacted), when it has one. From a restricted file it is restricted like the file: the hit says so |
| `precision` | on a definition: always `syntax` (tree-sitter). On a reference: `compiler` (C#/VB with an exact index: the compiler resolved this use to this symbol) or one of the syntax labels below |
| `match` | why it matched, in words |
| `reference` | with `from`: whether your code can already use it, or what to add. With a project-level `from` (C#/VB): `present: same project`; `present: project reference in <asker.csproj>:<line>`; `present: through <B.csproj> -> <D.csproj>` (transitive); `present: package <id> <version> in <project>:<line>`; `needed: project reference from <asker.csproj> to <target.csproj>` (same repository; "(or its package)" for another); `needed: InternalsVisibleTo("<asker>") in <target.csproj>` (an internal type); `needed: written in <lang>, not callable from <asker>`. Paths inside your repository are repository-relative with `/`. At repository level: `present: same repository (project not known ...)`, `present: project reference in <file>:<line> (project not known ...)`, `needed: ...` as before |
| `accessibility` | C#/VB definitions: `public`, `internal`, `protected`, `private`, `protected internal`, `private protected`, `friend` (VB), `internal (implicit)` (a top-level type without a modifier), `not public (implicit: internal, or private if nested)`; absent for a member without a modifier and for other languages |
| `uses` | how many **repositories** use this name (a reuse signal, matched by name) |
| `test` | the hit is in a test file |
| `copies` | identical copies of the file elsewhere (prefer the one in a library partition) |
| `note` | what the file is, in one line: for code, the first sentence of its own doc comment and what it defines (`class UnitCatalog (14 members)`, `functions: load, save`, `tests: ...`); for other files (search), what and where, and how many files link to it. Built from the file, no model. On `members` only the type carries it. Restricted files are noted like any other; the marking is on the result |
| `status`, `master` | the user's markings (set on a folder, or a file overriding it): `status` is `active`, `draft`, `final`, `archived` or `superseded`; `master: true` is the copy that counts. **Do not build on `archived` or `superseded` material** (they also rank lower); prefer the `master` copy over other copies; treat `draft` as unfinished. The user's **notes** (free text on a file or a folder above it) appear in the hit's `match` text as `note: <text> (on <path>)`, nearest first: read and follow them. Agents cannot set markings or notes: suggest one to the user |
| `in`, `of` (references) | the enclosing method; which definition the reference uses when several share the name |

Reference precision labels:

- `compiler`: exact.
- `syntax (unresolved by compiler)`: the repository has an exact index but the compiler could not resolve this line
  (often a project that did not load). Treat it as a probable use.
- `syntax (file in no compiled project)`: the file is not part of any project the compiler loaded.
- `syntax (no compiler index yet)`: name match only; the repository has no exact index (not C#/VB, OneDrive,
  never built here, or the exact pass failed).

Verdicts (`grepo_similar`):

- `adopt`: same name and compatible parameters, or every word of the need in its name, type or file. Use it as is.
- `extend`: close (about half the words, or more, in a name). Add an overload, member or extension to that type rather than a copy.
- `check`: found by `need`: its comment and words match, its name does not show it. **Read the candidates before writing
  a new one.** A caller that only acts on `adopt` and `extend` will miss most of what a need finds.
- `build`: nothing close. Writing new code is justified, and the answer is your evidence.

Link states: `catalogued` (the target is in the catalog), `exists (not catalogued)`, `broken` (its folder exists,
the file does not), `not on this machine` (another user's profile or machine), `drive not present`,
`network (not checked)` (never probed), `unresolved (relative)`.

## 6. What it guarantees

- **Read-only.** The MCP login cannot write. No tool changes a file, the catalog or the system.
- **No whole files.** Code answers carry names, paths, lines, signatures and package metadata; `grepo_docs` adds
  the passage around a match (redacted for secret-shaped strings); `grepo_data` never returns cell or row values.
- **Restricted is a handling marking, not a ban** (the user's rule, 2026-11-29). Restricted results (NDA,
  confidential, proprietary, or a folder's `.grepo-restricted` marking such as `NDA; party: Company X`) come back
  like any other, with `restricted` set and the marking in `match`. You may read and use the content for the user's
  task. **Anything you derive from it (notes, summaries, code, reports) is under the same restriction:** keep it out
  of commits, pull requests, shared documents, public places and answers meant for anyone without that clearance.
  Write derived files into a folder holding a `.grepo-restricted` file whose first line is the marking, so the
  catalog labels them like the source. One exception is the user's to judge: an NDA that forbids any third-party
  processing (a cloud model included) makes the read itself the disclosure; if in doubt, ask before opening.
- **Never opened by the indexer**, so never in any answer beyond a name: secrets files
  (`appsettings.Production*`, `.env*`, `secrets.json`, `*.pfx`, `*.key`, `*.pem`, `*.snk`, `*Keys` folders),
  OneDrive cloud-only files, and network shares.
- **Local only.** The database and the web page listen on loopback; nothing is sent off the machine.

## 7. Known limits (read before trusting a verdict)

Found while writing this guide, with real queries:

1. **A need finds only what is described.** `need` is matched (no model at query time) against the words of each
   definition's name, type, file and own doc comment; a routine with no comment is found by its names only, and a
   synonym the comment does not use is not matched. A short capability phrase ("resolve a safe absolute path") does
   much better than a whole task sentence: ask with the phrase when you can, one job per call. A `name` alone still
   matches name words only: `{"name":"ToPsi","from":"D:\\GasCalc"}` returns
   `HeaderDropGasModel.DropPsi` and `PressureHeadConversionsModel.PressurePsi` as "extend"; it does not surface
   the MeasurementUnits `Pressure` type. Adding `"need":"convert pressure units"` does (`UnitConverter.Convert`,
   `MeasurementUnits.Pressure`, score 0.67). **Always give `need` as well as `name`:** both are searched and the candidates merged (better verdict first, then score), so `{"name":"ToPsi","need":"convert pressure units"}` puts `UnitConverter` and `Pressure` first.
2. **The verdict is a ranking hint, not a decision.** `{"need":"read a docx table"}` says "adopt
   `DocxReader.TableDrawsBorders`": the right class, the wrong method. `{"name":"ConvertPressure"}` ranks a Python
   `convert(md_path, pdf_path)` level with `UnitConverter.Convert`. Read the top candidates' signatures (and
   `grepo_members` of the container) before adopting.
3. **Without `from`, third-party clones compete with the user's code.** `grepo_phrases "convert kPa to psi"`
   ranks samples from a cloned framework first. Pass `from`.
4. **A short name can have several definitions** (`UnitCatalog` exists in MeasurementUnits and in
   Contoso-Report-Tools). Each reference says which one it uses (`of`). Qualify the symbol (`MeasurementUnits.UnitCatalog`)
   to get one.
5. **Definitions are syntax-level** in every language. Only C#/VB references are compiler-exact, and only in the 43
   partitions with an exact index. Python, JavaScript and others are matched by name.
6. **Document text: what is read and what is not.** Word (.docx), PowerPoint (.pptx), PDF with a text layer,
   Markdown and text files on the primary roots, not cloud-only, not secrets. Not read: legacy .doc/.ppt, .rtf,
   scanned PDFs (no OCR; flagged). Spreadsheets: .xlsx/.xlsm/.csv/.tsv profiled (header row guessed from the first 12
   rows; types from the first 5,000 data rows; very large sheets' row counts estimated from the used range); legacy
   .xls and binary .xlsb not read. Databases: SQLite files (read-only, immutable); the local PostgreSQL server's other
   databases only once the catalog's login is allowed to connect; SQL Server and Access files not profiled yet. `grepo_restricted_text` matches whole copied
   sentences: a reworded or partly quoted passage is not found.
7. **`reference` per project needs the project file on disk** and reads ProjectReference and PackageReference
   only: a conditional reference (`Condition=...`) counts as always present; a reference added by
   `Directory.Build.props` is not seen (a wrong "needed"); a folder with several project files, none named like the
   folder, gives the repository-level answer. An implicit type's
   accessibility cannot tell a nested private type from a top-level internal one (`not public (implicit ...)`).
8. **Links are read from code, scripts, shortcuts, Office files, Markdown and HTML** (hyperlinks to files; web links
   are ignored). Not from PDFs or plain text yet: `used_by` misses a path written in a PDF or a `.txt` file.
9. **Freshness.** The watcher refreshes a partition a few seconds after its files change, and the full check runs
   every 30 minutes. A result can still lag a save by seconds, and `stale` covers commits only.

## 8. Recipes

**Task runner: before planning** (the runner makes this call itself; no model is involved)

```
tools/call grepo_similar  {"need": "<one job, a short phrase>", "from": "<repository root>", "limit": 8}
→ {"verdict", "why", "from", "candidates": [{"symbol", "container", "path", "line", "signature", "summary",
     "verdict", "score", "reference", "accessibility", "stale", "restricted"}]}
```

- Command line, same answer plus `ms`: `grepo similar --need "<phrase>" --from <root> --limit 8`.
- Keep candidates whose `verdict` is `adopt`, `extend` **or `check`** and whose `reference` starts with `present`; put
  `signature` and `summary` in front of the planner. Dropping `check` drops most of what a need finds.
- One job per call. A short phrase does far better than a whole task text (phase 9 in the Roadmap has the numbers) and
  answers in about 0.1 s; a 50-word text takes about 1 s.
- `limit` counts before your filter: ask for 8 and cut afterwards.

**Descriptions** make a need match words the comments do not use. They are written by the user's local model, on
request: `grepo describe export --repo <folder> --out req.jsonl` writes `{"id","system","user"}` lines; run them
through any model on the machine; `grepo describe import answers.jsonl` reads `{"id","text"}` lines back. Export
again after code changes: only definitions without a description, or with an outdated one, are asked for.

**Descriptions stay fresh without a manual step.** Every time `grepo code index` (or the watcher) reads a file again it
compares what each description was written for, with no model: if only the *body* changed, the description is kept;
if the *signature or doc comment* changed, it is kept but shown as `[AI, outdated] ...` (never as current) and queued;
new definitions are queued; code that was described before (moved, copied, reverted) gets its description back.
`grepo describe status [--repo <folder>]` counts current / outdated / pending. `grepo describe run --repo <folder>
--runner <program> --model <name>` works through the queue on request: it writes up to 100 requests, runs
`<program> <runner-args>` (default `{model} {in} {out}`) which reads `{id,system,user}` lines and writes `{id,text}`
lines, and imports the answers, until the queue is empty, `--minutes` is spent, or (`--when-idle`) the GPU is busy.
Defaults come from `GREPO_DESCRIBE_RUNNER`, `GREPO_DESCRIBE_ARGS`, `GREPO_DESCRIBE_MODEL`. There is no model service:
nothing runs until the command is run. Restricted code is left out unless `--include-restricted`.

**Planner: before planning a change in repository R**

1. `grepo_phrases {text: <request>, from: R}`: which identifiers already name the request's words. These are the
   candidate target files.
2. `grepo_similar {name: <planned member>, need: <capability>, from: R}` for every new member the plan adds. If the
   verdict is adopt or extend, the plan names that symbol instead of a new one.
3. `grepo_tests_for {symbol: <target>, from: R}`: the tests the change should run and extend.

**Dev brief: before writing code**

- `grepo_members {type: <container>, from: R}` to see what the type already offers.
- `grepo_library {question: ".xlsx"}` before adding any file-format package. Use the version already in use
  unless there is a reason not to (`grepo_packages {drift: true}` shows the spread).

**Before moving, renaming or deleting a path P**

- `grepo_used_by {target: P}`. An empty `repositories` and `links` means nothing catalogued points at it. It does
  not cover PDFs, Markdown or paths built at run time (see limits 6 and 8).

**Before a commit, push, publish or message**

- `grepo_check {paths: [...]}` on every file you are about to share (or `grepo check --staged` in the repository).
  A finding means the file is under a restriction: ask the user before it leaves.

**When you create a working folder (scratch, a run copy, a spike)**

- Put a `.grepo-scratch` file in it: `owner: <you or your run>`, `purpose: <why>`, `delete after: YYYY-MM-DD`. The
  catalog then knows who made it and when it can go; without one, another session's working area is left for its
  owner, and the user cannot tell whether it is still needed.
- Before you finish: `grepo_branches {repo}` for commits that exist only on this machine, and merge, push or say so.

**Before relying on a hit**

- `stale: true`, or a `syntax` reference where you expected `compiler`: open the file and check the line.

## 9. Troubleshooting

| Symptom | Cause, fix |
|---|---|
| The `grepo_*` tools are missing in Claude Code | Run `claude mcp list`; re-add with the command in section 3. |
| `isError: true` with "'symbol' is required" | A required argument is missing or blank. |
| Connection refused / password authentication failed | PostgreSQL is not running, or `pgpass.conf` has no `grepo_reader` line. Tell the user; do not try other logins. |
| "tree-sitter helper not found" | `grepo-home.txt` beside the exe is missing or wrong. |
| Answers seem slow, or the user says builds slow down while grepo runs | `grepo bench` (command line, not an MCP tool) measures both: agents' questions quiet and while grepo indexes (target: 95% under 0.5 s), and a build quiet vs while indexing (target: within 10%). It takes about 15 minutes and loads the machine on purpose: **run it only when the user asks or agrees**, never during their other work. `--no-build` skips the build part (about 3 minutes); `--build <project>` times one of the user's builds (on a copy). |
| Everything `stale` or old `indexedAt` | The watcher is not running: Task Scheduler task "grepo watch"; its log is `%LOCALAPPDATA%\grepo\watch.log`. Tell the user; agents cannot re-index (read-only). |

Spec: `Spec/GlobalRepository00.md` (sections 3, 5, 7); decisions: `Spec/Decisions.md`.
