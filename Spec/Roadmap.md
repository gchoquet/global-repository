# Global Repository (`grepo`) — roadmap

Companion to `GlobalRepository00.md` (the spec). Written 2026-11-27. Each phase ends with something the owner can **use**,
and lists the spec acceptance tests (section 6) it closes. Phases are ordered by value and by risk: the spikes in
phase 0 go first because any one of them could change the stack.

Rule for every phase: secure > reliable > useful > usable > fast. Restricted/secrets handling (spec 3g) ships **with**
the first phase that stores text excerpts, never after it.

## Phase 0 — Spikes (roadblock questions)

Each spike answers one question that could block or reshape the build, on real data, read-only, with numbers.
Results go to `D:\global-repository\Spike\<id>\FINDINGS.md`; the decision is recorded in `Decisions.md` with the
rule-1a verdict (adopt / extend / build) and rejected options with reasons.

| Id | Question (roadblock if "no") | Real data | Exit |
|---|---|---|---|
| S1 | Does `scip-dotnet` give compiler-precise C# definitions and references **across a project reference**, on Windows, without Docker? Time, size, license. | `D:\MeasurementUnits` (library) + `D:\GasCalc` or `D:\CalcToolkit` (consumers) | a reference in the consumer resolves to the definition in the library |
| S2 | Does tree-sitter (Python or .NET bindings) extract types/functions/members for every language on the drive? Which languages exist, coverage per language, speed, license. | language census of D: + C:\VSProject; parse a Python repo (e.g. `D:\django-spike`) and one more non-C# repo | function found by name in a non-C# repo (acceptance 2b, first half) |
| S3 | Can we extract text, headings and data profiles from .docx / .xlsx / .pdf locally, without Java or Docker, fast enough? Candidates: OpenXML SDK + PdfPig (.NET), python-docx / openpyxl / pypdf or pdfminer (Python), Apache Tika (needs Java). Throughput, failure rate, license. | sample of `D:\ReportCorpus` (skip restricted folders) | phrase found in a .docx/.pdf; spreadsheet profile without cell values (2b, 4d) |
| S4 | Can we use the local PostgreSQL 18 (`postgresql-x64-18`)? Access without a stored password, `pg_trgm` available, listens on loopback only, fuzzy query "measurment unit" over ~250k names under 0.5 s. | synthetic table from the section 3e walk (names and paths only) | 4c (fuzzy half) and 4q measured |
| S5 | Is "what is my .docx library?" answerable from project files: packages, requested and resolved versions (`project.assets.json`), and the calling code? | all .csproj / packages.config / package.json on D: + C:\VSProject | `grepo library ".docx"` answer drafted by hand from the data (2a), drift list (4i) |
| S6 | Is the background cost real-world light? Cold-cache walk time (after a reboot), OneDrive placeholders never hydrated (cloud-only count unchanged), watcher event loss under churn. | section 3e scope | numbers in spec 3e replaced with measured cold values |
| S7 | Orchestrator baseline for acceptance 5 (share of runs whose planned target file is the file the tests exercise, 2026-10-14..11-26). | Orchestrator transcripts | baseline number (Orchestrator thread may own this) |

**Decision gate D1 (end of phase 0), the owner's call with a recommendation:** core language and stack (C#/.NET vs
Python vs mixed), per-requirement adopt/extend/build verdicts, and any requirement the spikes show must change.

## Phase 1 — "Find it" (metadata catalog)

Usable result: fuzzy search for **any file in scope by name, path and facets**, from CLI and a thin localhost page.
- Scan scope layers (3d), volumes by id (3f), `grepo paths`, `grepo volumes`, `grepo index` (on demand only).
- Store on PostgreSQL (3g); size + mtime change check (3e) so re-runs are seconds.
- Facets: kind, format, source, status (derived); restricted fields present (suggested from names), secrets files
  metadata-only from day one.
- `grepo search` (fuzzy, synonyms seed list, why it matched), `grepo status`; web page v1: search box + facets.
- Closes: 4c, 4f, 4o (secrets half), part of 1.

## Phase 2 — "Clean house" (duplicates, read-only)

**Status 2026-11-27: built (read-only), first real run done.** 305,859 files fingerprinted (22,401 fully, 182 GB read
once, low priority); 0 secrets or cloud-only files opened. Duplicates: 16,963 sets, 41.4 GB reclaimable. Families:
9,203. `F:` walked as backup (265k files; OS folders, AppData, paging files and hives skipped): 4,492 files (83.8 GB)
only on backup, mostly `.ollama` models and OneDrive files whose live copy is cloud-only (unverified); 221,082 still
at their original C: path outside the roots. Stale scratch: `C:\VSProject\_archive\worktree-snapshots` (2.8 GB).
Change check with no changes: ~52 s for all primary roots plus fingerprints and backup states. Web: Clean-up tab
(duplicates, folder copies, only on backup with drill-down, families, stale scratch); every path opens on click.
Tests 82/82. Summary endpoint stored after each fingerprint pass 2026-11-29 (7.4 s to under 15 ms). "private" dropped as a
restricted word 2026-11-29 (owner): a report catalog folder with "Private" in its name is open to agents.

**2026-11-28 (the owner's feedback):**
- Search with a blank name box lists by filters.
- A Help tab with worked examples and glossaries.
- Clean-up filters, with build output hidden by default (356 sets, 3.5 GB of rebuilt files).
- Ignore rules: mark OK, folder, name pattern, with show-ignored.
- **Recycle verified duplicates**: pulled forward from phase 6, Recycle Bin only, re-verified at action time, the last
  copy can never go.

Tests 90/90.

Usable result: the **clean-up list** the owner can act on by hand, safely.
- Content fingerprints on size collision; text fingerprints for documents later (phase 4).
- Entries per content with all locations; primary-location order; `scratch` provisional rules; `tmp` never present.
- Families by name (same name, different content), never merged.
- Backup volumes: `F:` and backpack drives; **only on backup** list.
- Web: clean-up view (batches by bytes reclaimed), `grepo dupes`, `grepo family`.
- Closes: 4a (without master marks), 4b, 4m.

## Phase 3 — "Reuse it" (code intelligence)

Usable result: **Orchestrator and agents ask before writing a helper** (MCP server live).
- Partitions per repository with commit stamp and staleness (2, 4); tree-sitter for all languages; `scip-dotnet` for
  C# (per D1).
- Libraries detected from references; scopes repo → libraries → all.
- `find`, `members`, `refs`, `tests-for`, `phrases`, `similar` with adopt / extend / build verdicts.
- MCP server (read-only) with the same queries; query-time git staleness check (3e trigger 3).
- Closes: 1, 2, 2b (code half), 3, 4, 4q.

**Built 2026-11-28 (first cut, syntax precision).** `grepo code index`, `find`, `members`, `refs`, `tests-for`,
`similar`, `phrases`, `status` (code partitions) and `grepo mcp` (tools `grepo_similar`, `grepo_find`,
`grepo_members`, `grepo_refs`, `grepo_tests_for`, `grepo_phrases`, `grepo_search`, `grepo_status`). Measured on the
real drives: 30 partitions, 5,753 files, 85.8k symbols, 308k references; first parse 69 s, check with nothing changed
8 s; agent queries p50 21 ms, p95 46 ms, also while a change check runs (4q). Real checks: `similar IsRegistered` from
CalcToolkit → adopt `UnitCatalog.IsRegistered` in MeasurementUnits, reference present (2); `newBookmarkName` found
in ConformAddin TypeScript (2b); Custom-UI reported stale after another session committed (4). Generated code skipped.
**Compiler-precise C#/VB, folder partitions, Code tab, `grepo watch` added 2026-11-28** (decisions log). Measured 2026-11-28: 43 of 62 partitions have an exact index (1.54M compiler occurrences); the compiler resolves 86-100% of name uses in most (ProductSuite 96%, CalcToolkit 96%, MeasurementUnits 87%), lower where projects do not fully load (AnalysisApp 57%, the MS Agent Framework clone 51%, this repository 55%); 5 OneDrive partitions skipped by rule; 1 failure (FlowAnalysisLib: scip-dotnet itself crashes); a full exact pass takes 46 min, mirrors 1.4 GB.
`grepo watch` registered at logon 2026-11-29 (Task Scheduler, per-user). Per-file summary notes 2026-11-29 (doc comment + outline, no model; 11,011 code files). Agent guide `docs/agents.md`. Still to do in phase 3: projects that were never built here stay at
syntax precision until they are (`dotnet build` once); Orchestrator adopting the tools (Orchestrator thread). MCP server registered user-wide in Claude Code 2026-11-28 (installed copy in
`%LOCALAPPDATA%\grepo\bin`; update with `pwsh -File tools\Install-Grepo.ps1`, see phase 6 "versioned install").

### Phase 3 follow-up — `reference` per project, not per repository (requested by the owner 2026-11-29; items 1-5 built 2026-11-29)

**Problem (reproduced 2026-11-29).** `grepo_find {"name":"Finding","from":"D:/ReportTools/ConformCore/Contoso.Reports.Core"}`
returns `Contoso.DocTools.Rules.Finding` (`ConformCore\Contoso.DocTools\Rules\Finding.cs`) with `"reference":"present: same
repository"`. Wrong for the caller: `Contoso.Reports.Core.csproj` has no ProjectReference to `Contoso.DocTools.csproj`, so
Contoso.Reports.Core cannot use the type. A Orchestrator planner that used it failed to build three times (CS0246). `reference`
is decided per repository, and one repository holds several projects that cannot all see each other.

**Required.**
1. Resolve the asking project: `from` is a project file, or a path inside one (nearest .csproj/.vbproj walking up).
2. Decide `reference` from that project's ProjectReferences (followed transitively) and PackageReferences, for every
   code tool that takes `from` (similar, find, members, refs, tests_for, phrases). Values: `present: same project`;
   `present: project reference in <asker.csproj>:<line>` (direct); `present: through <A.csproj> -> <B.csproj>`
   (transitive); `present: package <id> <version> in <asker.csproj>:<line>`; `needed: project reference from
   <asker.csproj> to <target.csproj>` (same repository, not referenced); `needed: package <id>` / `needed: ...` as today
   for other repositories.
3. With a project-level `from`, rank `present` hits ahead of `needed` ones; keep `needed` hits (evidence for "extend"
   or "add a reference").
4. Repository-level `from` (a repository root, or a folder inside no project) keeps today's answer but says so:
   `present: same repository (project not known; pass a path inside a project for an exact answer)`.
5. `accessibility` (public/internal/...) on C#/VB definitions; an internal type is usable only from its own assembly or
   one named in `InternalsVisibleTo` (`needed: InternalsVisibleTo ...`). If costly, ship 1-4 first and list 5 as a
   known limit.

**Acceptance.**
- The repro returns `needed: project reference from ConformCore/Contoso.Reports.Core/Contoso.Reports.Core.csproj to
  ConformCore/Contoso.DocTools/Contoso.DocTools.csproj` for `Contoso.DocTools.Rules.Finding`, ranked below any reachable `Finding`.
- A fixture repository with three projects (A references B, C unreferenced) gives, from inside A: B's types `present:
  project reference in A.csproj:<line>`, C's types `needed: project reference from A.csproj to C.csproj`, A's own types
  `present: same project`; a transitive case (A -> B -> D) gives `present: through`.
- `from` = the repository root keeps today's values, with the "(project not known ...)" wording.
- `docs/agents.md`: the `reference` row in section 5 and the limits in section 7 updated.

**Built 2026-11-29.** `ProjectGraph` (asker = a project file or the nearest project above `from`; ProjectReferences
followed transitively across repositories; PackageReferences, which flow transitively; InternalsVisibleTo from items
and attributes). All six code tools. Reachable hits ranked first. `accessibility` on C#/VB hits (an internal type
answers `needed: InternalsVisibleTo(...)`). A hit in another language answers `needed: written in <lang>, not callable
from <asker>` (found on the repro: TypeScript `Finding` interfaces had said "present: same repository"). Acceptance:
the repro now returns `needed: project reference from ConformCore/Contoso.Reports.Core/Contoso.Reports.Core.csproj to
ConformCore/Contoso.DocTools/Contoso.DocTools.csproj`, ranked 17th, behind every reachable `Finding`; the A/B/C/D fixture test
passes (same project, direct with line, through, needed, InternalsVisibleTo, repository-level wording);
`docs/agents.md` sections 4, 5 and 7 updated. Known limits: conditional references count as present; references from
Directory.Build.props are not seen.

**Lower priority: built 2026-11-29** (all four; details in the decisions log).
- Skip linked git worktrees in the catalog (a folder whose `.git` is a file): 7 leftover
  `D:\Projects\ReportTools.orchestrator-run-*` copies are catalogued today; a `from` inside a worktree maps to its main
  repository.
- `compact: true`: one line per hit (`verdict score | signature | path:line | reference`) instead of ~600 characters of
  JSON repeating repo, commit and stale on every candidate.
- `grepo_members` with a list of types, answered in one call.
- `dirty: true` on hits in files changed but not committed since indexing (`stale` covers commits only).

## Phase 4 — "Know what it depends on" (dependencies and capabilities)

Usable result: **"what is my .docx library?"** and **"what uses this?"** answered with evidence and versions.
- Dependency edges (3f): project/package/path references, path literals, `.lnk`, Excel external links, hyperlinks.
- Package requested/resolved versions, drift view; capability catalog; local open-source list.
- `deps`, `used-by`, `packages --drift`, `library`.
- Closes: 2a, 4i.

**First cut built 2026-11-28** (decisions log): `grepo library`, `packages [--drift]`, `deps`, `used-by`, the same as
MCP tools and in the Code tab. Measured 2026-11-28: 1,494 package references (50 of 62 MSBuild-property versions expanded; the 12 left are SDK-defined, `$(MauiVersion)`); 58 packages at more than one version; `library .docx` names DocumentFormat.OpenXml and python-docx (4 repositories each). Links: 24,280 from 21,571 files (first read 138 s, 5 s when nothing changed): 13,165 catalogued, 6,860 broken (e.g. a master listing workbook whose photo folder is gone), the rest on other machines, shares or absent drives. Path literals, `.lnk` targets, Excel external
links and Office hyperlinks built the same day; Markdown and HTML hyperlinks to files built 2026-11-30 (inline, angle-bracket
and reference links, `href`; web addresses ignored): 22,312 sources, 574k links, first read about 222 s. Of those, 544k
came from HTML, 509k of it on the backup volume F: (`.gradle` 443k, `.julia` 30k, a OneDrive copy 35k). **Decided
2026-11-30 (owner): links are never read on a backup volume nor inside a tool cache** (`.gradle`, `.julia`, `.nuget`,
`.dotnet`, `.platformio`, `.m2`, `.cargo`, `.rustup`, `.npm`); the source query also took the role from the root only,
missing F:'s volume role (fixed). After: 21,532 sources, 59.7k links, 20 s; 6,712 broken. Spot check the same day: 4,928 are two copies of a
master listing workbook linking to a photo folder found nowhere (left as is, owner); ~350 have a same-named file
elsewhere (a "probably moved to" hint is a later idea); 423 are deployment paths in scripts. Reader fixes (version 3):
an apostrophe no longer ends a double-quoted `href`, template placeholders (`$css$`, `{{`) are skipped, a Markdown
link to a missing `x.html` beside `x.md` (docfx) points at the `.md`. Broken now 6,512. Then two exact rules
(owner): "moved (found)" when exactly one file has the same distinctive name (10+ characters with a letter; never a
secrets file) or the link's folder holds exactly one file with the same leading report number, kept visible with the
found path because the link still needs repointing (162); code/script paths outside every catalogued folder are
"outside the catalog (not checked)" (297). Broken now 6,055, of which ~5,350 are that workbook's dead photo/data links and the
old IE-cache links; ~700 others. Still to do: PDF hyperlinks, paths in plain text, catalog edges (master marks, families, consumer corpora); the "behind the newest version" view
(needs the local list refreshed on request).

## Phase 5 — "Read it" (documents, data, databases)

Usable result: **find a document by a phrase in it; know what data a spreadsheet or table holds.**
- Restricted enforcement for agents and secret redaction ship here, before any excerpt is stored (3g).
- Document text and headings, text fingerprints ("same text"), full-text search.
- Data profiles for spreadsheets, data files, SQLite files, and the local PostgreSQL / SQL Server databases.
- Closes: 2b (document half), 4d, 4n, 4o, 4p.

**Increment 1 built 2026-11-29: document text.** Reused (found with grepo itself): ReportTools' DocxReader run
walking for Word text (deleted text and field codes never enter), spike S3's PdfPig content-order extraction, AgentLab's
fixed-size overlapping chunks. .docx/.pptx/.pdf/.md/.txt on the primary roots (full layer, not cloud-only, not
secrets): title, headings, canonical text (spec 3b), text fingerprint, sentence fingerprints; stored redacted in 4,000-
character chunks with PostgreSQL full text (english). `grepo docs "<phrase>"`, MCP `grepo_docs`, Search tab "in
document text"; `grepo restricted-text` / `grepo_restricted_text` (restricted passages in unmarked files, spec 3g).
Read by `index`, `docs index` and the watcher's change check (background mode, gated, resumable).

**Increments 2-3 built 2026-11-29: data profiles.** Reused: ReportTools' XlsxTableReader rules (shared strings
resolved, columns from cell references), streaming with OpenXmlReader. .xlsx/.xlsm/.csv/.tsv: sheets, header row,
columns with inferred type (integer/number/date/text/boolean/mixed), unit from the header, filled count, date range,
rows (estimated from the used range past 5,000 rows); named ranges. SQLite files (read-only, immutable, header
checked): tables, columns, primary/foreign keys, row counts. Local PostgreSQL databases from their system catalogs
(no table read, estimated rows, no stored credential). One store and search: `grepo data "<column words>"`, MCP
`grepo_data`, Search tab "in spreadsheet columns". **Future enhancements (owner 2026-11-30; not scheduled):** the
catalog's login may not connect to the other local PostgreSQL databases (pg_hba.conf); SQL Server (a local
instance) needs a login choice; not read: .xls, .xlsb, Access .mdb/.accdb, SQL Server .mdf/.bak files.

**Check before sharing built 2026-11-29 (spec 3g item 4):** `grepo check <files> | --staged` (exit 1 on a finding, for
a git pre-commit hook) and MCP `grepo_check`: a file in a restricted or `.grepo-restricted` folder, a secrets file, or
one holding 2+ passages of a restricted document (boilerplate excluded) is reported; works on files not yet
catalogued. Not installed as a hook anywhere (a per-repository change: the owner's call per repository).

## Phase 5b — "What can go?" (recommended actions; requested by the owner 2026-11-29; built 2026-11-29)

Usable result: **every leftover folder and unmerged branch says what to do with it, and why.** Agents create folders
and branches and do not clean house; a peer moved "junk" into D:	mp, next to live work and backups.
- **Leftovers:** scratch folders, run copies (`*.orchestrator-run-*`), "-old-", "backup", "Copy of" folders, and folders an
  agent marked with a `.grepo-scratch` file (owner, purpose, delete after). Verdict per folder from evidence: unique
  files (no identical copy elsewhere), references into it (links, project references), git state, last change, the
  marker. Recommended action: recycle (nothing unique, nothing points at it), review (lists what is unique), keep
  (referenced, unpushed work, recent). One-click recycle to the Recycle Bin, re-checked at the moment of the action,
  logged; automatic per rule later, the owner's call per rule.
- **Branches:** per repository, branches not merged into the default branch, commits not pushed, uncommitted changes,
  prunable worktrees, no remote. Recommended action per branch: delete (merged), push (commits only on this machine),
  open a PR or delete (pushed, not merged), review (stale). grepo never deletes or pushes a branch; it says what to do.
- Junk goes to the Recycle Bin, never a holding folder; temp folders stay ignored (the owner's convention).
- Also: watcher health on the web page (last change check, warning when it stopped).

**Built 2026-11-29.** `grepo branches` / MCP `grepo_branches` / Clean-up › Branches: four read-only git calls per
repository (ahead-behind in one pass), stored by the watcher's change check (about 40 s over 54 repositories).
Measured: 23 repositories with something to do: 12 at risk (e.g. one repository with 55 commits on main not pushed, ReportTools
`dogfood/project-team-table` 10 never pushed, 6 repositories without a remote), 7 to review, 32 merged branches safe to
delete. `grepo leftovers` / MCP `grepo_leftovers` / Clean-up › Leftover folders with "recycle folder" (re-checked, one
restorable Recycle Bin item, logged): 22 folders in 9 s; build output does not count as unique; the `.grepo-scratch`
owner marker. **Tray** (owner: "can we put this in systray?"): `grepo tray` runs the watcher and the web page in one
process with a notification-area icon (status tooltip; open, clean-up and branch counts, check now, pause an hour,
log, exit); the logon task now starts it. Left: the CLAUDE.md line asking agents to leave `.grepo-scratch` markers
(the owner's approval); automatic recycling per rule (later, the owner's call per rule).

## Phase 6 — "Clean house, for real" (actions, tier B)

Usable result: **one-click Recycle Bin for safe duplicates; plans for everything else.**
- Impact report, backup gate (robocopy plan to a backpack drive), execution tier B, verify, tombstones, change feed,
  undo journal, dogfood log.
- Overrides layer with history: master marks, status, domain, purpose, synonyms, restriction; agent proposals queue.
- Closes: 4a (master half), 4e, 4j, 4k, 4l.

**Markings built 2026-11-29** (owner: folder defaults, file overrides; statuses active, draft, final, archived,
superseded; delete as an action; warn about newer copies outside master folders). `marking` table with history (undo
keeps the record); folder markings flow down, the nearest wins. Effects: master = the copy kept in duplicate sets,
refused by recycling, shown as the search result for its name, a leftover holding one is kept; archived and superseded
rank lower and carry "do not build on it" for agents; every search, code, document and data answer carries
`status` / `master`. Delete: Recycle Bin after checks (never a master or a folder holding one, never git-tracked files or
a repository, never a backup volume; a second explicit click when something points into it), action_log. Newer copies
of masters: Clean-up › Markings, `grepo mark newer`, the tray's Clean-up line. Interfaces: Clean-up › Markings (mark,
history, undo), "mark…" on every search result, `grepo mark`. Not built (owner: only if it adds value): backup gate,
tombstones and change feed; domain, synonyms; restriction confirm/clear (owner: a protected folder's content is always
treated as restricted); agents' proposals queue (later).

**Speed bench built 2026-11-29** (`grepo bench`, owner: yes). 4q: seven kinds of agent questions (search, find, members,
refs, similar, docs, data), terms sampled from the catalog with a fixed seed, through the agents' read-only login,
quiet and while a separate grepo process indexes at the watcher's priority (walks every primary root, reads document
text); pass = 95th percentile under 0.5 s for every kind. 4h: a build of a copy (grepo's own solution by default,
`--build <path>`), twice quiet and twice while indexing, alternated; pass = within 10%. First trial (10 per kind, no
build): overall p95 0.36 s quiet, 0.40 s while indexing, but `docs` p95 1.4 s quiet, 1.6 s loaded: fails 4q. Fixed (see
Decisions): common-word document searches 5.7 s -> 0.09 s. Bench after the fix (50 per kind, no build): p95 0.27 s quiet,
0.28 s while indexing; slowest kind refs 0.37 s; docs 0.14 s: **4q passes**. The owner's full run 2026-11-30 05:40
(0.80 s / 0.75 s, every kind about twice as slow; builds 9-13 s quiet) ran while other sessions' test suites held the
machine at 75-90% CPU: not a fair test. The bench now waits for the whole machine to be quiet (CPU under 20%, up to 10
minutes), records the CPU of each phase, and labels a phase "not a fair test" when other programs were busy (over 25%
quiet, 40% while indexing) or the quiet builds alone vary by more than 10%. **Closed 2026-11-30 (owner: done):** 4q
passed (fair run, every kind). 4h met by design (below-normal CPU, very-low I/O, full pause above 75% CPU), with real
evidence: during the owner's run the watcher paused at 90% CPU for 8 minutes while other sessions' tests ran, and builds
during the worst-case load (gate off) were no slower than quiet ones (9.6-10.1 s vs 9.2-13.1 s). Not formally measured
within 10%; re-run `grepo bench` on an idle machine if the machine ever feels sluggish while grepo works.

**Dependencies before removal (impact report) built 2026-11-30** (owner: only for code and documents with internal
hyperlinks; both directions; an extra "are you sure" when deleting a parent). Parent = what is depended on; its
children (dependents) are files linking to it, projects referencing it (`ProjectReference`) and repositories using its
code; the other direction is what only it links to, which would be orphaned. `grepo links <path>`, "links…" on every
search result, the delete warning panel. Delete and recycle ask "are you sure?" when either list is non-empty; a
duplicate copy that other files link to is never the one recycled (master first, then a copy nothing links to).

**Family tree, step 1 built 2026-11-30** (the owner's use cases: A remove a parent and its dependents; B/D replace a parent
with a better one; C remove selected dependents only; E, keeping orphans for history, dropped). Clean-up › Family tree,
`grepo tree <path>`, `grepo tree --preview <paths>`: every dependent, recursively, each shown once ("also depends on"),
with a checkbox; the preview lists every dependency the remaining items would lose, and recycling waits until there
are none or "I accept these breaks" is ticked. One recycle = one batch (`action_batch`) on the undo list; "undo"
restores the batch from the Recycle Bin (`$I` record → original path; refused when something is already at the place).
Never recycled here: masters, git-tracked files (listed as "remove it with git"), backup volumes, a `.git` repository.
Checked on D:\Projects\ReportTools: Contoso.Reports.Core has 7 dependents, all git-tracked, matching the hand analysis; a real
Recycle Bin round trip is a test. Same day (owner on the walk-through): the tree folds, showing only the picked item's
own dependents, with "▸ N that depend on it" per row to open the next level and "tick it with everything below" for a
whole branch; the preview still counts folded levels and offers "show in tree". Fixed: a dependent in another
repository is now the referencing project, kept only when its project file points into the pick (project reference,
a DLL built there, or a package named after a project there). Before, it was the whole repository (its "grandchildren"
were anything linking anywhere into it), and an absolute project reference was dropped. EosLib now shows
ReportGeneration's test harness and the four analysis scripts that run it, and no longer shows LegacyModel.

**Items 1-3 below built 2026-11-30** (owner: "work off the priorities on the roadmap"). Each tree row: note…, mark…
(an inline form; saving keeps what is open and ticked), git plan (git-tracked) or recycle… (ticks only that row and
shows its preview), repoint… shown as coming. Notes are a third marking kind (`note`, one per path, replacing keeps
history, undo in Clean-up › Markings); every note on the path and the folders above it reaches the tree, search, code,
document and data answers as `note: <text> (on <path>)` in the match text; the MCP instructions and `docs/agents.md`
tell agents to read and follow them. Git plan: `grepo tree --git-plan <paths>`, "git plan" per row and for the ticked
set; per repository, in order: `dotnet remove <project> reference <removed>` for every project that stays (other
repositories included, through the code edges), `dotnet sln <solution> remove <removed>` for every .sln/.slnx listing
one, `git rm -r`, `git add` of the edited files, one commit; a DLL built in a removed project and used by HintPath is
listed "by hand"; the repository root itself is never planned. Checked on real data: Contoso.Reports.Api.Tests (4
commands); EosLib (3 references and its solution in CalcToolkit, plus the test harness in ReportGeneration with its own
commit). Tests: notes flow down and reach answers; the plan for a three-project fixture.

**Item 4, increment a (read-only replacement check) built 2026-11-30** (owner: go). "repoint…" on a tree row, or
`grepo tree --replace <old> <new>`: every symbol the dependents use from the old one (compiler index where there is one,
else by name in files the compiler did not index), each `present` / `differs` (same name and type, another signature)
/ `moved` (the name is in another type or module) / `missing` / `not indexed` (the replacement has no code index: no
false "missing"), with uses and where; every link from a dependent into the old one mapped into the new one, with its
anchor checked (Markdown headings and ids, HTML ids; Office bookmarks not read) and the new link text in the same
style; the project references to swap as `dotnet remove` / `dotnet add` commands. Verdict: full replacement or what is
short. Nothing is edited. Real data: a spike's Contoso.Crypto → the main project's copy under C:\VSProject: full replacement (11 symbols
present, 3 references to swap); Custom-UI's Orchestrator.Core → the dogfood workspace's copy: not a replacement (an older
copy: 325 symbols missing, e.g. PromptIntent and PlanArtifact, confirmed absent on disk), 4 s. Increment b (rewriting
document links, backups first, one undo batch, verified) **tabled 2026-11-30** (owner: "dog food more and see if it is a
real issue"); pick it up only if repointing links by hand turns out to be a real chore.

**Next for the family tree (raised by the owner 2026-11-30 on the ReportTools walk-through; order and scope the owner's call):**
1. *Per-row actions.* Each row gets its own actions instead of one button under the preview: **note…**, **mark…**
   (master / status, the existing markings), **recycle** (when allowed) or **git plan** (when git-tracked), and
   **repoint…** (step 2; shown as "coming" until built).
2. *Notes.* A free note on any file or folder, kept with history (who, when), inherited from a folder like markings;
   shown in the tree, links, search results and agent answers. Markings' one-line reason stays for the status's why.
3. *Exact git plan.* For git-tracked rows: the `git rm` command, the lines to remove from solution files (`.sln`,
   `.slnx`) and from other projects' `<ProjectReference>`, then the commit, all copyable. grepo never runs git itself.
   In ReportTools every row is git-tracked, so today the page can only list them.
4. *Step 2: replacement (B/D).* Pick the new parent. Full-replacement check: for code, every symbol the dependents use
   from the old parent must exist in the new one (a conversion list, via references, where names or signatures
   differ); for documents, every anchor or bookmark linked to must exist in the new target. Repoint: documents
   rewritten with a backup first; code changes given as a list (or a git plan), not edited silently. Verify the
   dependents now resolve to the new parent, then offer to recycle the old one through the family tree.

**Versioned install built 2026-11-30.** `bin\grepo.exe` is a small launcher that starts the newest
`bin\versions\<stamp>\grepo.exe`; `tools\Install-Grepo.ps1` installs a new version without stopping running agent
sessions (they keep theirs), restarts the tray and removes versions nothing uses (keeps one for rollback).

## Phase 7 — "Always current" (background)

Usable result: **nobody runs `grepo index` any more.**
- Per-user process at logon (Task Scheduler), file watcher, 30-minute change check, low CPU/IO priority, pause on
  battery or busy CPU; resumable full extraction.
- Closes: 4g, 4h.

**Built 2026-11-29** (phase 3 watcher, registered at logon): yields on battery and while the machine's CPU is above
75% (3-second probe, at most once a minute, at most an hour at a time), between cycles and between the steps of a long
pass (each repository, each fingerprint batch); every step is saved before the next, so a stopped pass resumes where
it stopped (tested); an exact C#/VB pass owed by an earlier run is remembered (`precise_due`) instead of being lost;
helper processes (tree-sitter, scip-dotnet) at very-low I/O priority (measured: 0 vs 2 normal). Left: one repository's
exact pass (minutes) cannot pause midway; content extraction for documents arrives with phase 5.

## Phase 8 — Grow (driven by dogfooding)

- Promote action types toward tier C, one at a time, on evidence (spec 3f; the owner's call each time).
- Domains (seeded, proposed, confirmed), model-suggested purposes cached per fingerprint, "what changed since date",
  compendium / RAG feeds (3c), Orchestrator measurement (acceptance 5).
- Optional: USN journal speed-up; Avalonia UI on the same API.

## Phase 9 — "Find it by need" (requested by the owner 2026-12-20; ahead of the other open items)

Usable result: **an agent that describes a job in its own words is shown the existing routine, and is asked at the right
moment whether it wanted to or not.** Any LLM that speaks MCP can use it.

**Evidence (2026-12-20).** 15 one-method tasks, each with an existing documented helper that the wording does not name.
`grepo_similar`, given each whole task sentence as `need`, had the expected helper in its top 8 for **0 of 15** (3 returned
a related one). The tool expects a planned name or short capability, so that is not yet a fair baseline. In the same test,
matching the request's words against summaries found 4; a local model choosing from a one-line catalog of 759 helpers
found 14; given the right helper, two local models called it 14 of 15 times. Finding it is the gap.

1. **Matching by meaning.** First a fair baseline: the 15 tasks as short capability phrases. Then spike plain-word
   descriptions per symbol, in the words a caller would use, written once by a local model and searched with the
   existing fuzzy/full-text search. Compare with a model choosing from a narrowed catalog. Spike with numbers before
   building. Descriptions of restricted files carry the restriction.
2. **Trigger.** The search runs as a fixed step instead of relying on an instruction: a hook for coding agents that
   fires before a new routine is written, and a documented call a task runner can make before planning. A hook is
   installed only with the owner's go.

**Acceptance.** On the 15 tasks, the expected helper is in the top 8 for clearly more than the fair baseline (target 12),
query p95 stays under 0.5 s with no model call at query time, and the trigger is shown firing on a real edit.

### Built 2026-12-20

- **Why a whole task sentence found nothing.** A need was matched against the words of symbol *names* only; no
  definition's comment was searched at all, and a long sentence's filler words filled the candidate list.
- **A need now searches what each definition says about itself**: name (counted three times), type, file, its own doc
  comment or docstring, and a plain-word description when one was written. One query, BM25 ranking in SQL, no model.
  A routine the asker cannot call ranks after one it can. New verdict `check` (found by need, not by name: read it);
  `adopt` and `extend` keep their old meaning. Hits carry `summary`; a restricted file's hit carries its marking.
- **Descriptions** (`grepo describe export` / `import`): grepo writes one request per public definition, a model on
  this machine answers, grepo reads the answers. Kept by a key of the code and its comment, so a re-parse or a move
  keeps them and a change asks again. Restricted files are left out of requests unless asked for.

**Measured** (expected routine in the top 8 of `grepo_similar`, of 15; evidence with names in `private-issues/`, P-001).
Phrases and sentences: a short capability phrase written by a model from the task, and the whole task sentence.
Set A is the 15 tasks above (another repository). Set B is 15 public static methods drawn at random from this
repository, each task written by a model from the code with its comments removed; no ranking rule or prompt was
changed after seeing it.

| | before | doc comments | with descriptions |
|---|---|---|---|
| set A, phrase | 4 | 8 | **12** |
| set A, sentence | 0 | 3 | 7 |
| set B, phrase | 4 | 5 | 8 |
| set B, sentence | 2 | 4 | 12 |

- **Latency** (MCP, warm, 165k definitions): phrases p95 0.16 s; 18-word sentences p95 0.47 s; **50-word sentences
  median 0.64 s, p95 0.85 s on a quiet machine (1.4 s on a busy one): over the 0.5 s target.** The cost grows with the
  number of distinct words.
- **Limits of the measurement.** 30 tasks, two repositories, one phrasing each. In set A only that repository's
  definitions had descriptions (other catalogued code had comments only), which favours it. Requests were written by one
  local model and descriptions by another; neither saw the other's text.
- **Open:** (a) ~~descriptions are not written automatically~~ (see "Fresh descriptions" below; scheduling the run is
  the owner's call); (b) the latency of very long needs; (c) the hook for
  coding agents is **deferred** (owner 2026-12-20: see how the call performs in a task runner first); (d) a runner that
  keeps only `adopt` and `extend` sees little of this (set A: 3 of 15 phrases and 0 of 15 sentences pass that filter;
  12 and 4 with `check` kept, in its top 5).
- **Fresh descriptions (built 2026-12-20, owner-approved follow-up).** When a description is written grepo keeps what it
  was written for (`code_desc_state`: a hash of the signature line + doc comment, a hash of the whitespace-normalised
  body, per definition identified by container, name, kind and nth of that name in the file). Whenever a file is read
  again, a cheap check with no model: the same code described before (moved, copied, reverted) gets its description
  back; **body changed only** keeps the description and re-stamps; **signature or doc comment changed** keeps the
  description but marks it outdated: results show `[AI, outdated]`, never `[AI]`, and the definition is queued; a new
  definition is queued. `grepo code index` prints the counts. `grepo describe status` counts current/outdated/pending.
  `grepo describe run` drains the queue on request with any program that reads `{id,system,user}` lines and writes
  `{id,text}` lines (the bench-calls route on llama.cpp here; no project name is in the product): batches of 100, stops
  when empty, out of time (`--minutes`) or, with `--when-idle`, when the GPU is busy. **No always-on model service.**
  Rules version 4 forces one pass over all files to fill the new state (no re-parse).
  **Measured** by checking out real histories into a throwaway schema, describing everything at the first commit, then
  re-reading after each later commit (Custom-UI, read-only clone): 12 consecutive commits touching code: 11 descriptions
  re-stamped, **0 outdated**, ~384 new definitions queued. A 60-commit span read after every 5th commit: **45 re-stamped,
  10 outdated (82% kept by the cheap check)**, 292 new queued; read once after all 60: 30 re-stamped, 7 outdated.
  This repository's Phase 9 commit (a large change): 6 re-stamped, 1 outdated, 27 new. So a round of edits mostly adds
  code (queue = new definitions), a small share changes a described signature or comment, and bodies alone never cost a
  model call. A container's body counts as changed when one of its members is edited, so the re-stamp counts include
  the classes around an edit (harmless: they keep their description).
  Open: (a) running `describe run` on a schedule or after the watcher's index (owner's call: needs a runner path and
  model name configured); (b) a one-line change to a routine's comment-free body that changes what it does keeps a
  description that may no longer be true (accepted by design: a body edit alone never costs a model call); (c) a renamed routine loses its state until the
  same code is seen again (its description returns by code hash if the body is unchanged).
- **Tests (fixed the same day):** database tests failed now and then with "The I/O operation has been aborted because of
  either a thread exit or an application request". The test runner's default ran what follows an `await` on a thread made
  for that step, which then ended, and Windows aborted the socket read still pending from it. Reproduced outside the
  tests (2 of 600 rounds with such threads, 0 of 600 on the thread pool). `xunit.runner.json` now keeps the threads
  (`parallelAlgorithm: aggressive`). The command line, MCP server, web page and tray do not run on threads that end,
  so users were not affected; a program that calls the store from such a thread would be.
- **Rough edge found installing:** `Install-Grepo.ps1` reported a changed launcher (which needs every grepo process
  stopped) although its source had not changed (seen twice more the same day), probably because the launcher build is not byte-for-byte repeatable.
  The new version was installed beside the old ones and only the tray restarted. The script should compare sources or
  versions, not file hashes.

## Design item: off limits, per asking project (owner 2026-12-20; not built, not scheduled)

Which parts of the catalog a model may see, reuse or change, decided by who is asking. To be designed before anything
is built.

- **Levels.** *Hidden*: never returned in a search or a suggestion, and file tools refuse it. *Look, don't copy*:
  readable and marked, not offered for reuse. *Look, don't touch*: readable and reusable, not editable. Today grepo has
  part of the second (restriction markings, a handling note) and records secrets files by name only.
- **Per asking project.** One project may use a library another must never see.
- **Per asker.** A local model may see what a cloud model should not: what a cloud model reads leaves the machine.
- **A hidden result says something was withheld**, without contents, so the model does not conclude nothing exists and
  write its own copy.
- **One list, enforced where the reading happens.** grepo controls only what grepo returns. Enforcement belongs in the
  tools of whatever runs the model (a task runner's guard layer, a coding agent's deny rules), all fed from the one list.

## Publish — public repository (owner 2026-11-30)

grepo goes public only when all three hold:
1. **Sensitive information removed.** No personal or machine detail in what ships or in its history: user and machine
   paths, employer folder, project and document names quoted in the spec and decisions log, test fixtures; no secrets
   (scan every file and the history). Likely a fresh history (one clean first commit) rather than the local one.
   The owner's name in LICENSE stays (the owner's request).
2. **Something others could find useful.** Runs on someone else's machine: roots, logins and install not tied to
   this one; a README for a stranger (what it is, setup, the first three things to try).
3. **An offsite backup.** The code exists somewhere other than this PC before (and independent of) going public.

**Published 2026-11-30:** https://github.com/gchoquet/global-repository, one fresh first commit (no earlier history),
committed with the GitHub no-reply address; checked before (`tools/Check-Public.ps1`, `grepo check --staged`) and
after (a fresh clone scanned against the deny list). Still open: try the README on a clean machine. Phase 5's future
enhancements and phase 8 were not needed for it.

## Status

| Phase | State |
|---|---|
| 0 | S1–S5 done 2026-11-27, no roadblock (`Spike\S*\FINDINGS.md`); S6 needs a reboot; S7 belongs to the Orchestrator thread; D1 ruled (C# core, Python helpers, grepo logins created) |
| 1 | **Built 2026-11-27** (C# `src\Grepo.Core`, `src\Grepo.Cli` = `grepo.exe`, 60 tests green). 6 roots, ~150k entries: first index 29 s, change check with nothing changed 10 s; fuzzy search 130–300 ms; web page on 127.0.0.1:8017. Gitignored non-build content indexed as local-only (46.8k entries; ~200k entries total, full change check 40 s). Private GitHub origin set; first commit deferred by the owner |
| 2 | **Built 2026-11-27**; recycle and ignore rules added 2026-11-28 (see the phase 2 section): fingerprints, duplicates (41.4 GB in 16,963 sets), folder copies, families, `F:` only-on-backup, stale scratch, clean-up tab, open links. 82 tests green. Closes 4b, 4m; 4a without master marks (phase 6) |
| 3 | **Built 2026-11-28** (see the phase 3 section): partitions (git and solution folders), `similar` with verdicts, refs (compiler-precise for C#/VB in 43 of 62 partitions), tests-for, phrases, Code tab, `grepo watch`, MCP server on the read-only login, registered user-wide. 199 tests green (2026-11-29). Closes 1, 2, 2b (code half), 3, 4, 4q; watcher registered at logon 2026-11-29; `reference` per project built 2026-11-29 (lower-priority items open) |
| 4 | **First cut built 2026-11-28**: packages and versions, drift, library (capability table), deps / used-by. Closes 2a, 4i at first-cut level; path links (code literals, shortcuts, Office links) with broken-link report; PDF and plain-text links pending |
| 7 | **Built 2026-11-29** (see the phase 7 section): watcher at logon, yields on battery or busy CPU mid-pass, resumable, very-low I/O helpers |
| 5 | **Increments 1-3 built 2026-11-29** (see the phase 5 section): document text and search, data profiles (spreadsheets, CSV, SQLite, local PostgreSQL), check before sharing. Future enhancements (not scheduled): other local PostgreSQL databases and SQL Server; .xls, .xlsb, Access |
| 5b | **Built 2026-11-29**: leftover folders, branches, tray |
| 6 | **In progress**: markings (2026-11-29), speed bench and speed acceptance closed (2026-11-30), dependencies before removal and family tree step 1 with undo (2026-11-30), versioned install (2026-11-30). Per-row actions, notes and the exact git plan built 2026-11-30; replacement check (step 2a, read-only) built 2026-11-30. Repointing documents (step 2b) tabled until dogfooding shows a need. Not built (owner: only if it adds value): backup gate, tombstones, change feed, domains, synonyms, agents' proposals queue |
| 8 | not started |
| 9 | **Matching by need built 2026-12-20** (phrases 4→12 of 15 with descriptions, 4→8 with comments alone). Open: automatic descriptions, latency of very long needs; hook deferred |
| Publish | **Public 2026-11-30** (github.com/gchoquet/global-repository); README not yet tried on a clean machine |
