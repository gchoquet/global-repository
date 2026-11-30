# Global Repository — specification (handoff)

Status: READY FOR HANDOFF (2026-11-27). Written in the Orchestrator thread (Orchestrator roadmap item 2.228); the build moves
to its own session. Section 8 open item 9 (B or C, settled by dogfooding) does not block the spike.
Owner: the repository owner. Consumers: Orchestrator (the owner's coding-agent orchestrator; first), Claude Code sessions, any tool that can call a CLI, HTTP or MCP.

## 1. Purpose

A **global library catalog** over the drives and folders the user registers: code, documents, spreadsheets, data files
and databases, described by facets (section 3b), searchable by the user (web UI) and by agents (MCP, CLI). Two jobs:
1. **Reuse:** find the right existing code or library before writing new code, so reuse is the easy path and hand-rolled
   duplicates are caught before they are written. Libraries meant for reuse (example: `MeasurementUnits`) are found from
   any project, not only from the projects that already reference them.
2. **Know what you have:** which library handles .docx / .xlsx / .pdf, what data each spreadsheet holds, which copy of a
   document is the master, what is duplicated (clean-up), and, downstream, the source inventory for master compendiums,
   gap analyses and RAG (section 3c).

The owner, 2026-11-27: "do we need a 'repository analyst' to better help identify 'the correct file/class'? This could almost be
a database with a 'retrieval overlay'. A 'global repository analyst' could help reduce hand rolled over reused." Then: "I'm
thinking at a 'Drive' or 'multiple paths' level, not at a project level. The project level data would be in there but
'libraries' intended for reuse (e.g., MeasurementUnits) could be more readily reused." Then: "It is useful to Orchestrator but
not limited. ... make a new folder on the D: (Global-Repository) OR use an open source version." Then: "My preference is
a tool that (1) can handle any coding language, (2) isn't necessarily limited to code alone (e.g., what is my .docx,
.xls?, and .pdf library). As to build or adopt: (1) reuse if an exact match of functionality (adopt). (2) extend if
possible (overload extensions), else (3) build (or convert). This applies to existing code on my drive as well as 'well
supported open source libraries'."

## 1a. The reuse rule (owner, 2026-11-27) — governs both this project and every answer it gives

1. **Adopt** when something matches the needed functionality exactly.
2. **Extend** when something comes close: add to it (overloads, extension methods, a subclass, a plugin) without
   changing what it already does.
3. **Build** (or **convert** an existing implementation from another language or library) only when neither applies.

The candidates are, equally: existing code on the user's registered paths, and well-supported open-source libraries.
This rule decides how this project itself is made (section 4), and it is the verdict the tool returns (section 3, query
"is there already something like this").

## 2. Evidence (why)

From Orchestrator runs (details in Orchestrator `docs/roadmap.md`, items 2.197, 2.226, 2.227, 2.228):
- A planner chose the wrong target twice on one request (invented a style name; used a document variable instead of the
  table the code already handles). The facts were in the code; nothing put them in front of it.
- An agent spent 30 turns looking for a parser that did not exist; another twice invented the format a parser reads.
- Nine consecutive automated changes put new logic inline instead of reusing or extracting a helper.
- 1,330 tool refusals in 322 runs; a large share are edits aimed at the wrong place or at names that do not exist.

## 3. Requirements

**Must**
1. **Registered paths.** The user registers drives or folders. Inside them:
   - **Code** is indexed from git repositories (and folders with a solution or project file). Skip `bin`, `obj`,
     `node_modules`, `.git`, build output, and projects that no solution lists (spikes), unless registered explicitly.
   - **Documents, spreadsheets, data files and databases** are indexed wherever they sit on a registered path.
   - **What is walked, skipped, provisional or metadata-only** is set by the scan-scope layers in section 3d:
     `tmp`/`temp` folders are never indexed; `scratch` folders are provisional.
2. **Partitioned by repository.** Each repository is a partition, refreshed incrementally per file by content hash, and
   stamped with the git commit it reflects. A stale partition is reported as stale, never served as fact.
3. **Any language.** Every language on the registered paths is indexed: at least types, functions, members and
   references by a general parser (tree-sitter class, which covers most languages), and compiler-precise definitions and
   references where a precise indexer exists (C# and VB via Roslyn first; SCIP indexers exist for several others). Each
   answer says which precision it has.
3a. **Not only code: capabilities and documents.**
   - **Capability catalog:** which libraries the user's code depends on and what each is for, so "what is my .docx /
     .xlsx / .pdf library?" is answered from evidence: packages and references in project files (NuGet, npm, pip, ...),
     the code that calls them, and the file types they read or write. Answer example: "for .docx, OpenXML SDK, used in
     repos A and B, entry points X and Y; also a wrapper in repo C".
   - **Well-supported open-source libraries** are candidates too (rule 1a): a library not yet used can be suggested,
     with its license and how widely it is used, marked as not yet on the drive.
   - **Documents** on registered paths (.docx, .xlsx, .pdf, .md and similar): title, headings and text indexed for
     search, so specs, reports and data files can be found beside the code that reads them.
4. **Libraries.** A repository is a library when other indexed repositories reference it (project reference, package, or
   a path reference such as `..\MeasurementUnits`), or when the user marks it. The mark can be removed.
5. **Query scopes, in this order:** (a) the current repository and what it references; (b) libraries on all registered
   paths; (c) everything, only when asked.
6. **Queries** (each answer carries file, line, repository, commit and the reason it matched):
   - find a symbol by name or partial name;
   - members and signature of a type; definition and references of a symbol;
   - "where does the code already name this phrase or id" (words from a request matched to identifiers and text);
   - "is there already something like this": given a planned member name and signature (or a capability in words, such
     as "read a .docx table"), the closest existing symbols and libraries, each with a **verdict from rule 1a: adopt,
     extend, or build**, the evidence for it, and how to reference it (reference already present, or the project or
     package reference needed);
   - "which library handles X" over the capability catalog (3a);
   - tests that exercise a symbol (tests that reference it);
   - rank by use: a symbol referenced by many repositories ranks above one used once.
7. **Interfaces:** a CLI (JSON out), an MCP server for agents, and a local HTTP API with a web UI on it (section 3b), all
   from the same core.
8. **Local and private.** Index and store on the user's machine only. No network calls for indexing or querying (a
   suggestion of an open-source library not on the drive comes from a locally kept list, refreshed only on request). The
   store holds code and document excerpts, so it lives in a dedicated `grepo` database on the local PostgreSQL server
   (section 3g), never inside an indexed repository and never in the Global-Repository git folder, which is pushed to
   GitHub (section 8, item 3). The catalog accepts connections from the local machine only: its web UI listens on
   loopback, and its PostgreSQL logins are limited to loopback by `pg_hba.conf` (section 3g). The shared server's
   `listen_addresses` is left to the other applications that use it (section 8, item 12).
9. **Windows first** (D: and C: paths, long paths, CRLF), and must not need Docker to run.
10. **Deterministic.** Same tree, same answers. A model may be added later only on top (for example, cached one-line
    summaries per class), never as the source of a fact.
11. **Dependencies are data.** Every dependency on a folder, file or library is stored in the dataset as an edge with
    its kind, evidence (file, line) and, for packages, the version used; queryable in both directions (section 3f).
12. **Clean-up actions** (ignore, delete, merge) go through impact report, backup gate, execution and verification,
    and roll downhill to dependents and consumers (section 3f).

**Should**
- Full-text search across partitions (trigram or similar) for non-symbol text.
- (Moved to Must: refresh and maintenance are specified in section 3e.)
- A "what changed in libraries since date" query, so consumers can notice a better helper appeared.

**Won't (for now)**
- Embeddings or a vector store. Add only if a measurement shows name, reference and text retrieval missing the right
  file (metric in section 6).
- Editing code. Code changes from a clean-up action are a plan for the user or a coding agent (section 3f), never
  made by the catalog.

## 3b. Catalog model (agreed with the owner 2026-11-27; rulings at the end of this section)

The owner: "I would like a 'global library catalog' with 'meta data' markers (code, document, spreadsheet, database) or
categories/subcategories (code; C#, Code; C++, Document; pdf). Worth fleshing out more before a build. What is helpful to
efficiently find what you or I would be looking for?" / "Maybe last revised data? Path? How do we handle exact duplicates?
If there is a name match but different content do we merge? keep separate?" / "We might want a UI over the database
'library' and a corresponding API (MCP?) interface for agentic agents to use as a tool. In the UI, I'm thinking a 'fuzzy
search' capability as well as me manually overwriting existing text ('This is the master')."

**Facets, not one tree** (an item sits in several at once):

| Facet | Examples | Filled by |
|---|---|---|
| Kind | code, document, spreadsheet, database, data file, image, config | derived |
| Format / language | C#, C++, Python, SQL; pdf, docx, md; xlsx, csv; SQL Server, SQLite | derived |
| Handles (code) | reads xlsx, writes docx, reads pdf text, queries SQL Server | derived (packages + calls) |
| Domain | engineering units, reporting, document conformance, ... | suggested, confirmed by the user |
| Source | on my drive / open source, not yet on the drive | derived |
| Status | authoritative (master), working, draft, archived, duplicate of X | user (tool may suggest) |
| Restricted | no / yes, with how (NDA, confidential, secrets, ...) | suggested, confirmed by the user (section 3g) |

**Fields per entry:** name, restricted (yes/no) and restriction (how, section 3g), one-line purpose, capability tags (verb + object + format), public entry points (code), path(s),
repository and commit, last revised (git commit date for code; document properties when present; file time last),
created, author / last modified by (when recorded), size, content fingerprint, text fingerprint (extracted text only),
language/framework, dependencies, license, references in/out, tests that cover it, used-by count. Spreadsheets: sheet
names, column headers, named ranges. Databases: tables, columns, keys. Documents: title, headings, text.

**Identity: content vs. location.**
- One entry per distinct content (fingerprint); each entry lists every location holding it.
- Exact duplicates (same fingerprint, any name): one entry, many locations. Primary location shown first: (1) marked
  master by the user, (2) inside a git repository or library over a loose copy, (3) most used, (4) most recently changed.
- Same text, different file (e.g. a re-saved .docx): matched by the text fingerprint, shown as "same text".
- Same name, different content: NEVER merged. Separate entries linked as a **family**, ordered by last revised, with
  similarity, a short difference summary, and which member is used. Code: same type name in two repositories is a
  possible fork; a near-copy of a library type gets the rule-1a suggestion to consolidate. A merge is only ever a
  proposed change the user approves, never done by the catalog.
- The catalog never moves, renames or deletes files on its own. A duplicates report lists candidates; the user acts on
  them through the clean-up actions of section 3f (impact report, backup gate, verification).

**User overrides ("This is the master").** Stored as their own layer, never written into derived data, so re-indexing
cannot erase them. An override wins; it records who, when and an optional reason, and can be undone. The derived value is
kept underneath so drift is visible ("marked master on 12/01; a newer copy with different text appeared 12/09").
Overridable: master/status, domain, one-line purpose, description, synonyms.

**Search.** Fuzzy (typo-tolerant, partial words, code names split into words: `ConvertPressure` = "convert pressure"),
a user-editable synonym list (xls = xlsx = Excel; units = UOM), facet filters beside the box. Rank: text match, then use,
then status (master first), then recency. Each result says why it matched; a family shows as one grouped row.
Mechanics (spike S4): a split-words column (`ConvertPressure.cs` → "convert pressure cs") searched with `pg_trgm`
word similarity; same-name rows grouped **before** the top-k cut (otherwise replicas of one folder fill the list);
prefix match as fallback for query words of 4 letters or fewer (too few trigrams); PostgreSQL full-text with the
`english` configuration for prose and `simple` for identifiers (english stems "engineering" to "engin").
**Text fingerprint** (spike S3): computed over a canonical normalised text (field codes and deleted/tracked text
removed, whitespace collapsed, Unicode NFC, paragraph breaks as single newlines); raw extractor output differs between
libraries (13/100 matched) and must never be hashed directly.

**Interfaces (one core):** a local web UI served by the tool (browser on localhost; no install, no dependency on any
other app's UI) over a local HTTP API; an MCP server for agents; a CLI for scripts. Agents are read-only by default and
may PROPOSE overrides (e.g. "this looks like the master"), which wait in the UI for the user to accept or reject.

**Model use:** facts are derived deterministically. A model may write suggested one-line purposes or domains, cached per
fingerprint and shown as suggested until the user confirms or overrides them.

**RULED 2026-11-27 (owner):**
1. **Domains:** "Use if already exists, otherwise propose domains." Seed from categories already present (folder names,
   existing tags, project areas); where none exist, the tool proposes domains for the user to confirm.
2. **Data:** "searchable enough to tell what type of data is in each spreadsheet/file." Each spreadsheet, data file and
   database table gets a **data profile**: sheet/table names, column headers, inferred column types and units, row
   count, date range where a date column exists, and a one-line description of what the data is. Not a full index of
   every cell value.
3. **Duplicates:** "if exact duplicates, it is an opportunity to 'clean house'." The duplicates report is a first-class
   UI view (a clean-up list: which copies, where, which one to keep by the primary-location order), with the user acting
   on it; the catalog itself still never deletes. **`tmp` folders:** "folders I intend as 'this could be deleted at any
   time without loss' so duplicates in there can safely be ignored." Superseded by the scan-scope ruling of the same day
   (section 3d): `tmp`/`temp` folders are not indexed at all; `scratch` folders are provisional.
4. **UI:** "localhost is sometimes a pain. I like the concept of 'keep it thin' at least for the first pass but I
   wouldn't rule out an Avalonia UI in the future." Then: "start with a web page on localhost." First pass: a thin web
   page served by the tool on localhost. Keep the UI a thin client of the HTTP API (no logic in the page) so an Avalonia
   UI can be added later on the same API.

## 3c. Downstream use: master compendiums, gap analysis and RAG

The owner, 2026-11-27: "one of the long term goals of Orchestrator (in addition to code development) is to make 'master
compendium/gap analysis documents' which then can be used to make a master RAG model(s)."

The catalog is the source inventory for that work, so it must keep what a compendium and a RAG corpus need:
- **Corpus selection by facet:** every document and data source in a domain, by kind, format and status.
- **One copy per content:** the content and text fingerprints let a corpus take each source once (duplicate chunks skew
  retrieval), and the master copy wins.
- **Provenance:** each source keeps its original path, title, author, date and version, so a compendium cites the
  original source, not itself, and a RAG answer can point back to it.
- **Change tracking:** what changed since a date, so a compendium or RAG index is refreshed for changed sources only.
- **Gap analysis input:** coverage per domain (which topics have sources, which have none, which rely on one old
  source), and families whose members disagree. These are the raw material of a gap analysis.
- **Not in scope here:** writing compendiums, chunking or embedding for RAG. Those are consumers (Orchestrator workflows); this
  catalog only supplies the selection, de-duplication, provenance and change feed.

## 3d. Scan scope (ruled 2026-11-27, owner; quotes in section 8, items 4-6)

Scope is all of D: plus the known C: code, document and OneDrive folders, made tractable by layers applied in order.
The first layer that matches a folder or file decides; per-folder overrides (a `.grepoignore` file or a UI toggle) win
over all layers. Folder names match case-insensitively, with or without a leading dot.

| Layer | Matches | Treatment |
|---|---|---|
| 1. Roots | `D:\`, `C:\VSProject`, `C:\Users\<user>\source\repos`, `C:\Users\<user>\Documents`, `C:\Users\<user>\OneDrive`, `C:\Users\<user>\OneDrive - <org>` (section 8, item 6) | walked |
| 2. Skip | System: `$RECYCLE.BIN`, `System Volume Information`, `OneDriveCloudTemp`. Disposable: `tmp`, `temp` (owner: "totally ignore"), and the user's `Desktop` and `Downloads` (owner: "like .temp"). Inside a code project (under a git repository, or beside a solution/project file): `bin`, `obj`, `node_modules`, `packages`, `.vs`, `.git`, `__pycache__`, `.venv`/`venv`, `dist`, `build`, `out`, `target`, `TestResults`, `artifacts`, `.orchestrator`. **Gitignored content** (section 8, item 13): only gitignored build/dependency output (these names) is skipped; everything else a `.gitignore` excludes is indexed and tagged **local-only** (not in the repository). Tool work folders: `actions-runner`. App data parked in Documents: `com.pieces.os` (found in the 2026-11-27 survey). Parking lots: `_parking-lot` (owner: "Ignore parking lots"). | never walked, never indexed |
| 3. Provisional | `scratch` folders. Repository run copies (`*.orchestrator-run-*`) and snapshot folders (`worktree-snapshots`, found under `C:\VSProject\_archive`, ~12k C# files). | indexed, status **provisional** (below) |
| 4. Metadata only | Secrets files (section 3g): `appsettings.Production*.json`, `.env*`, `secrets.json`, `*.pfx`, `*.key`, `*.pem`, `*.snk`, folders named like `*Keys`. Archives (`.zip`, `.7z`, ...), database backups (`.bak`), model weights, any file over 200 MB, OneDrive cloud-only placeholders, `bin` folders **outside** a code project | name, path, size, dates only; no text extraction; placeholders never opened (opening one downloads it) |
| 5. Everything else | | fully indexed |

**`bin` (the owner's question):** skipped inside a code project, where it is build output (and usually gitignored already);
outside a project (e.g. a portable tool's own `bin`) it is metadata only, not skipped, so the tool is still findable.

**Provisional (`scratch`).** The owner: scratch content "may or may not be usable and if usable we will ultimately move it
somewhere else", and is "only useful while the .scratch evaluation is active". So:
- Indexed and searchable, ranked last, labelled provisional; never a primary location; never in the duplicates report.
- **Promoted:** when a scratch file's content (fingerprint) also appears outside scratch, it was moved on; the scratch
  copy is hidden from search and shown only among the promoted entry's locations.
- **Active window:** a scratch folder is active while anything in it changed within the last 30 days (configurable).
  After that it drops out of default search (still found with an explicit filter) and appears on a **stale-scratch**
  list in the clean-up view, for the user to promote or delete. The catalog never deletes.

**Deep and large folders (tactical).**
- No fixed depth limit (it would silently miss real files).
- **First-run survey:** a fast pass counts files and bytes per folder before the full index; any folder over ~20,000
  files or ~5 GB is listed for the user to include or skip once, and the answer is saved in the configuration.
- **Hash on size collision only:** content fingerprints are computed only for files sharing an exact size with another
  file, so multi-GB folders cost almost nothing for duplicate detection. Built (phase 2) in two stages: a quick
  fingerprint (SHA-256 of size + first and last 64 KB; the whole file when 128 KB or less), then a full SHA-256 only
  where quick fingerprints of one size collide. Never for cloud-only placeholders (reading downloads them) or secrets
  (never opened). Runs in Windows background mode (low CPU and I/O priority). A fingerprint is kept only while size
  and modified time are unchanged.
- **`.grepoignore`** (built, phase 2): a folder containing a file named `.grepoignore` is not walked. First use: the
  spike copies of real repositories under `Spike\S1\work` etc. (owner 2026-11-27: "some of the entries point to our
  Global-repository folder (spike test)"; they had reappeared as local-only under item 13). Patterns inside the
  file are a later extension.
- **Git worktrees** (a `.git` file, not a folder) are indexed as branches of their parent repository, not as copies.
- **Third-party clones** on the drive (e.g. `D:\ScottPlot`) are indexed with Source = "open source, on the drive":
  reuse candidates, not the user's own code. Detected deterministically from the git origin owner where a remote
  exists.
- **Python environments** are skipped wherever they sit, named or not: any folder containing `pyvenv.cfg`, or a
  `site-packages` / `Lib\site-packages` tree (spike S2 found an unmarked venv of ~11k files under
  `D:\NVIDIA\physicsnemo`).
- **Extraction guards** (spike S3): a per-file timeout (default 60 s) and size guard; a magic-byte check before
  extracting (4 of 2,485 corpus "PDFs" were HTML or text; one extractor reported an HTML file as a success); PDFs with
  under ~25 characters per page are flagged **no text layer** (8 in the corpus; OCR later, never in the cloud).

## 3e. Refresh and maintenance (ruled 2026-11-27, owner; section 8, item 7)

The owner: "I like something that is 'light weight in the background'. Light weight being computationally efficient rather
than minimal utility." Agents never write the index (section 3b: read-only, section 3 Must 10: deterministic); they may
only nudge a refresh (`grepo index --repo <path>`).

**Measured baseline (2026-11-27, warm cache, read-only walk applying the section 3d skip layer, no file opened):**

| Root | Files | Size | Walk time |
|---|---|---|---|
| `D:\` | 112,875 | 194 GB | 4.9 s |
| `C:\VSProject` | 79,781 | 8.6 GB | 3.2 s |
| OneDrive - <org> (21,855 cloud-only) | 50,072 | 187 GB | 1.7 s |
| Documents, source\repos, personal OneDrive | ~1,500 | 0.3 GB | ~0 s |
| **Total** | **244,200** | **390 GB** | **9.9 s** |

Cold cache (after reboot) is expected to be 3-10x slower; the spike measures it. Largest folders: `D:\NVIDIA` 35.6k,
`D:\LegacyModel` 22.5k, `C:\VSProject\_parking-lot` 51.8k, `C:\VSProject\_archive` 21.9k files.

**Two kinds of work, two costs.**
- **Change check (recurring, cheap):** list every in-scope file's size and modified time (the directory listing returns
  them without opening the file; ~10 s for the whole scope), then re-read only files whose size or time changed.
  Unchanged files are never opened or hashed.
- **Full extraction (one-time, expensive):** text, data profiles and code parsing for every file. Runs at first index and
  again only on demand or when an extractor version changes (then only for files that extractor handles). Resumable if
  interrupted. Measured per core (spike S3): about 5 .docx/s, 3 .pdf/s, 1 .xlsx/s; the 2.5k-PDF report corpus takes
  about 15 minutes single-threaded and parallelises across cores at low priority.

**Triggers (all feed the same incremental indexer):**
1. **File watcher** (`ReadDirectoryChangesW`), debounced ~5 s: near-real-time for the user's saves. Can drop events under
   heavy churn and sees nothing while stopped; trigger 2 covers both.
2. **Change check** every 30 minutes and at logon (configurable).
3. **On query:** for a repository partition, compare `HEAD` with the stamped commit; if it moved, refresh the files from
   `git diff --name-only <stamped>..HEAD` (seconds) or, if that cannot finish quickly, answer marked stale (Must 2).
4. **On demand:** `grepo index [--repo <path>] [--full]`.

**Lightweight in the background.**
- Runs as a per-user background process started at logon by Task Scheduler: no Windows service install, no admin, no
  Docker (Must 9).
- Below-normal CPU priority and very-low I/O priority, so the user's work and agents (including overnight agents) are
  served first. Pauses on battery or when the CPU is busy, resumes where it stopped.
- Optional speed-up for the spike to evaluate: the NTFS change journal (USN) lists changed files without walking, but
  normally needs admin; never a requirement.

## 3f. Dependencies, volumes and clean-up actions (2026-11-27, owner)

The owner: "We should have in our 'dataset' if there are dependencies on a folder/file/library and what they are. Where a
code project uses a library (NuGet), we should track what version is used? I know that when we run this for the first
time we will find lots of items that need 'cleanup' and in the dog fooding process, we will find things that do/don't
work. Note that I have an F: (that currently is an outdated mirror of my c:) plus have 'backpack' drives available that
we can use as 'full backups' before we go deleting anything major. Not A; I know cleanup will be required. B or C TBD."

**Dependency edges (stored, not computed at action time).** One row per edge: from (entry and location), to (entry,
package, or path), kind, evidence (file, line), version (packages), precision (compiler / parser / heuristic). Kinds:
- code: project reference, package reference, solution entry, path reference (`..\MeasurementUnits`), import/using;
- path literals: absolute or relative path strings in code, config and scripts, `.lnk` targets, Excel external links,
  Word/PDF hyperlinks, each resolved to the entry it points at (unresolved ones are kept and reported as broken);
- catalog: master marks, family membership, consumer corpora (Orchestrator, RAG) that selected the entry.
Queried both ways: `grepo deps` (what this needs) and `grepo used-by` (what needs this). An edge into a folder is any
edge into an entry inside it.

**Undeclared Python packages** (spike S5): 35 repo/library pairs import python-docx, PyMuPDF or openpyxl with no
requirements entry, so Python usage is also read from `import` statements (tree-sitter), marked "imported, version
unknown".

**Package versions.** Requested version from `PackageReference`, `Directory.Packages.props` (central management),
`packages.config`, `package.json`, `requirements*.txt`/`pyproject.toml`; resolved version from lock files
(`packages.lock.json`, `package-lock.json`, `poetry.lock`) and from `obj\project.assets.json`, which is read as a named
exception to the section 3d `obj` skip. Views: which repos use package X and at which version; **drift** (same package,
several versions across repos); behind the newest version in the locally kept list (section 3 Must 8, refreshed only on
request). Capability answers (Must 3a, "what is my .docx library") include the versions in use.

**Volumes and roles.** Volumes are identified by volume GUID/serial, never by drive letter (C: and F: are both labelled
"OS"; backpack drives change letters).
- **primary** (default): C:, D:.
- **backup**: `F:` (1.86 TB, 510 GB used; a bootable hot backup of an older C:, with Windows, Program Files and Users;
  kept, never a clean-up target, section 8 item 10) and the backpack drives when attached. Any backup volume satisfies
  the backup gate below; `F:` counts only for files whose copy there is newer than their last change, so a refresh of
  `F:` or a backpack backup comes first before a mega clean-up. Not watched; checked on demand or when attached. The section 3d skip layer applies,
  plus OS folders (`Windows`, `Program Files*`, `ProgramData`, `$*`, `Users\*\AppData`). Content is fingerprinted only
  where size collides with a primary file. A backup copy is never a primary location and never in the duplicates report.
  View: **only on backup**, the files whose content exists nowhere on a primary volume (informational: what C: or D:
  has lost since that backup; the user may recover any of it).
  Built (phase 2): a backup volume may name the primary drive it mirrors (`F:` mirrors `C:`). Each backup file gets a
  state: **present** (same content on a primary volume), **only**, **unverified** (a same-size primary copy could not
  be read, e.g. cloud-only), or **at-original** (no content match in the catalog, but the mirrored original path
  still holds a file of the same size: it lives on C: outside the registered roots, so it is not lost). The view
  lists only and unverified, grouped by folder with drill-down. Backup walk skips, besides section 3d: `Windows`,
  `Program Files*`, `ProgramData`, `Recovery`, `PerfLogs`, `boot`, `OneDriveTemp`, `Drivers`, `langpacks` at the
  volume root, `Users\Default*`, `Users\All Users`, `Users\*\AppData`; Desktop and Downloads as on a primary.
  Backup entries are hidden from search unless asked for.

**Clean-up actions (ignore, delete, merge), one pipeline:** proposed → impact report → backup gate (if major) →
approved → executed → verified. Each step is recorded in the override layer with who, when, why.
1. **Impact report:** every edge into the target, entries whose only copy is in it, master marks and families
   affected, consumer corpora affected, and the blind spots it cannot see (scheduled tasks, other machines, shared
   OneDrive links), stated as such.
2. **Backup gate.** An action is **major** if it touches more than 100 files or 1 GB, anything inside a git repository,
   anything with inbound edges, or is a merge. Before a major action executes, every affected file must have a
   fingerprint-matching copy on an attached backup volume, taken after its last change. If not, the action is blocked
   and the UI offers a backup plan (a `robocopy` command for the affected folders to a chosen backpack drive), then
   re-checks. The verified backup (volume id, time) is stored with the action.
3. **Execution, by action:**
   - **ignore:** disk untouched. Default *hide* (out of search, still indexed, so edges into it still resolve);
     *exclude* (not walked) only when nothing points into it. Masters inside fall to the next primary location, flagged.
   - **delete:** blocked while edges point into the target (the report names what must change first).
   - **merge A into B:** a migration plan of file moves plus reference rewrites (file, line, old → new). Same name,
     different content becomes a family and the user chooses per file (section 3b). Changes inside a git repository go
     through a commit with tests, by the user or a coding agent.
4. **Verify:** re-index the affected partitions; the count of broken edges must not exceed the impact report's. Any new
   broken edge is flagged with file and line.
5. **Roll downhill:** the change feed (section 3c) emits removed / moved / merged events; a **tombstone** (old path → new
   path, or "deleted on <date>, copies remain at X") keeps citations in compendiums and RAG answers resolvable.
   Executed actions keep an undo journal (Recycle Bin item or reverse move).

**Execution tier (section 8, item 9).** Not A (read-only). First build is **B**: the UI itself sends to the Recycle Bin
exact duplicates outside git repositories with no inbound edges; every other action executes as a plan (a PowerShell
script or a coding-agent task) that the user or an agent runs, then the catalog verifies. **C** (the UI executes moves
and reference rewrites) is decided by dogfooding, per action type: plans are machine-executable, so promoting a type is
a switch, not a rebuild. Evidence for a promotion: the type's plans executed with zero verify failures over a run of
uses (suggested: 20); each promotion is the owner's call.

**First run and dogfooding.** The first index will surface a large clean-up backlog. The clean-up view orders it in
batches by payoff (bytes reclaimed by exact duplicates first, then only-on-backup recoveries, then families and drift).
A dogfood log beside this spec records what did and did not work per action type; it feeds spec changes and the
promotion evidence above.

## 3g. Restricted content, secrets, catalog store and databases (2026-11-27, owner)

The owner: "I like a 'this is restricted' field in our database as well as 'how it is restricted'. appsettings is ok but
appsettings.production is not (secrets only in the production version). Even then, appsettings isn't really the type of
content we are looking for. We are looking for 'library' type files. I don't see value in a backup to the catalog. The
catalog should reflect what we have 'now'. ... this will be built into Orchestrator. ... SQLite is fine but we are tending to
standardize on PostgreSQL (either is fine by me)."

**Restricted.** Every entry and folder has `restricted` (yes / no) and `restriction` (how: NDA, confidential,
customer-owned, export-controlled, personal, secrets, or free text, with an optional party and end date). Suggested
from folder and file names and document markings, matched as whole tokens, never substrings (spike S3: a
case-insensitive "NDA" matches Standards, Secondary, Monday): `NDA` case-sensitive or `nda` as a separate word,
`Confidential`, `Proprietary` (not `Private`: the owner 2026-11-29, every match was a false positive); anything ambiguous is listed for review, not marked; confirmed by the user;
inherited by everything below a restricted folder unless overridden.

**A restriction is a handling marking, not access control** (owner 2026-11-29, superseding "agents get metadata
only"). "The concern is not that the agent read something restricted, the concern is that read will bleed into
something that could be exposed to someone that doesn't have the clearance ... if my task is to do a deep dive on the
contents of a restricted file for the associated company, I need to be careful of the derived content and who sees
that information." So:
1. Agents get restricted content like any other (excerpts, notes, signatures), and **every answer carries the
   marking** (restriction, party, end date when known); the MCP instructions say that content derived from it is
   under the same restriction. Exception, a contract question for the user: an NDA that forbids any third-party
   processing (a cloud model included) makes the read itself the disclosure.
2. Secrets stay apart (below): credentials, not information to handle with care; never opened, stored or returned.
3. **Derived work inherits the marking.** A folder holding a `.grepo-restricted` file is restricted, with everything
   below it; the file's first line is the marking (e.g. `NDA; party: Company X; until: 2027-12-31`). Put a deep dive
   on a restricted file in such a folder and the catalog labels it like the source.
4. **Bleed is caught where exposure happens** (phase 5, then right after): text fingerprints find passages of a
   restricted document in a file that is not marked; a check before a commit, push, publish or shared feed warns
   when it carries marked files or restricted passages.
Example on this machine: a folder named like `D:\Example-Review-NDA`.

**Secrets.** Secrets files are metadata only and never opened (section 3d, layer 4), and are marked restricted =
secrets: `appsettings.Production*.json` (owner: secrets live only in the production version), `.env*`, `secrets.json`,
`*.pfx`, `*.key`, `*.pem`, `*.snk`, and folders named like `*Keys` (e.g. `F:\ProductKeys`). As a second line of defence,
any excerpt the catalog stores is scanned for secret-shaped strings (connection strings with passwords, private keys,
API-key patterns) and the string is replaced with `[redacted]`.

**Config is not the target.** the owner: "We are looking for 'library' type files." Ordinary config (`appsettings.json`,
`*.config`, `*.yml`, ...) is not text-indexed for search; it is read only for dependency edges (package references,
path literals, connection targets, section 3f) and listed by name.

**No catalog backup** (ruled). The catalog reflects what is on disk now and is rebuilt from disk. Accepted consequence:
if the store is lost, user overrides (master marks, domains, synonyms, restrictions, proposals, action history) are
lost with it and are re-entered as needed.

**Store: PostgreSQL** (owner: either is fine; standardizing on PostgreSQL). PostgreSQL 18 is already installed and
running on this machine (`postgresql-x64-18`), so it adds no install, admin step or Docker (Must 9). A dedicated
`grepo` database, partitioned by repository; `pg_trgm` for fuzzy and typo-tolerant search (section 3b) and PostgreSQL
full-text search for documents. Measured (spike S4, 250k rows): fuzzy name search p50 17 ms, p95 49 ms; with a
concurrent writer p95 54 ms; no blocking. SQLite FTS5 (fallback) p95 142 ms with hand-built fuzzy ranking.
**Access:** the catalog never uses the `postgres` superuser. Created 2026-11-27: login `grepo` (owns database
`grepo`, no superuser/createdb/createrole) and login `grepo_reader` (CONNECT on `grepo`, SELECT on grepo's tables by
default privileges; writes refused, verified), each with its own line in the user's `pgpass.conf`; `pg_trgm` installed
in `grepo`. **Local only, per login, without touching the shared server setting:** these lines go at the top of
`pg_hba.conf` (admin edit, then `select pg_reload_conf();`, no restart):
```
host  grepo  grepo,grepo_reader  127.0.0.1/32  scram-sha-256
host  grepo  grepo,grepo_reader  ::1/128       scram-sha-256
host  all    grepo,grepo_reader  all           reject
```
The third line also stops the grepo logins from reaching any other database on the server (the other applications' databases). Server as found 2026-11-27: PostgreSQL 18.6,
`listen_addresses = '*'` but pg_hba accepts only 127.0.0.1/::1 with scram-sha-256 and the firewall has no inbound rule
for 5432, so only local connections succeed; ssl off (local only).

**Databases as catalog content.** Two kinds:
- **File databases** (`.sqlite`/`.db`, `.mdf`, `.accdb`) found on registered paths: tables, columns, keys, row counts and
  a data profile (section 3b ruling 2), read-only.
- **Server databases**, registered explicitly (`grepo db add <name> <connection>`): the local PostgreSQL 18 server and
  a local SQL Server instance (both seen running 2026-11-27). Read-only access with a read-only
  login or Windows authentication; credentials come from Windows Credential Manager or `pgpass`, never stored in the
  catalog. Same profile as file databases; refreshed by the change check (schema and row counts only).

**Query speed and concurrency** (default, set without a ruling). Agents' queries return in under 0.5 s at the 95th
percentile on the measured scope (section 3e); readers never wait on the indexer (it writes in short transactions per
file); several sessions and Orchestrator may query at once. The spike measures both.

## 4. Build or adopt — candidates for a spike

No single open-source tool found (2026-11-27 search) does all of section 3. Candidates, to verify in the spike (licenses
NOT yet confirmed; Apache/MIT/BSD are fine, copyleft needs the owner's OK):

| Candidate | What it gives | Likely gap |
|---|---|---|
| SCIP format + `scip-dotnet` (Sourcegraph; Roslyn-based C# and VB indexer, a .NET global tool) | Precise definitions and references for C#, in a documented format | Indexer only; store, scopes and queries are ours |
| Zoekt (trigram code search) | Fast full-text search over many repositories | No symbol semantics on its own |
| Sourcebot (self-hosted, uses Zoekt, cross-repo navigation) | Multi-repo search UI, MCP | Docker-first; check license and C# precision |
| Sourcegraph (self-hosted) | Full code intelligence with SCIP | Heavy; key features not open source |
| Glean (Meta) | Code fact store with a query language; has a `scip-dotnet` path | Heavy to run on Windows |
| Serena (language-server based MCP tools) | Precise symbol tools via language servers | One project at a time; no global store |
| Narsil MCP, Code Index MCP, codeix (tree-sitter MCP servers) | Multi-repo symbol extraction (Narsil: repeated `--repos`) | Syntax-level, not compiler-precise for C# |
| Aider repo map (method) | Rank symbols by reference graph | A method to reuse, not a service |

**Decision rule for this project: section 1a.** Adopt a tool that matches section 3 exactly; else extend the closest one
(a plugin, an added indexer, a query layer on its store) without forking its behaviour; else build, converting proven
pieces where possible. The spike applies the rule to each requirement, not only to the whole: the likely outcome is a mix
(for example, adopt tree-sitter grammars and SCIP indexers, adopt a document text extractor, build the store and queries).

**Coordinator's expectation before the spike:** no candidate matches exactly (none covers documents and a capability
catalog), so the choice is between extending the closest multi-repository tool and composing: tree-sitter for every
language, SCIP indexers where precise ones exist (`scip-dotnet` for C#), a document text extractor, a package/reference
reader for the capability catalog, a PostgreSQL store (section 3g) partitioned by repository, the Aider-style reference ranking, and a
query layer exposed as CLI and MCP. Additional candidates to check for documents: Apache Tika (text from .docx/.xlsx/.pdf),
and local document-search tools. Licenses to verify for each.

**Spike (first task of the build thread):** on real repositories (a library such as `MeasurementUnits`, a solution that
references it, and at least one non-C# repository) plus a folder of .docx/.xlsx/.pdf files, measure for the shortlist:
languages covered and precision per language; definitions and references across a project reference; whether "what is
my .docx library?" is answerable; document text found; time and size to index; refresh time after one file changes;
Windows run without Docker; license. Apply rule 1a per requirement, record the decision and the rejected options with
reasons.

## 5. Interfaces (draft)

CLI, JSON output, exit code 0 on success:
```
grepo paths add <path> [--library] | grepo paths list | grepo paths remove <path>
grepo index [--repo <path>] [--full]
grepo find <name> [--scope repo|libraries|all] [--from <repo path>]
grepo members <type> | grepo refs <symbol> | grepo tests-for <symbol>
grepo phrases "<request text>" --from <repo path>
grepo similar --name <member> [--signature "<sig>"] | --need "<capability in words>"  --from <repo path>
grepo library "<file type or capability>"      # e.g. ".docx", "read pdf text"
grepo docs "<phrase>"                          # document search
grepo search "<text>" [--kind ..] [--format ..] [--domain ..] [--status ..]   # fuzzy, faceted (what the UI calls)
grepo profile <file or table>                  # data profile of a spreadsheet, data file or table
grepo dupes [--domain ..]                      # clean-up list (scratch copies excluded)
grepo family <entry>                           # same-name / near-same members, differences, which is used
grepo mark <entry> master|status|domain <value> [--reason ".."]   # user override; agents may only `grepo propose`
grepo deps <entry> | grepo used-by <entry>    # dependency edges out / in, with kind, evidence and version
grepo packages [--drift] [--name <pkg>]      # packages per repo, requested and resolved versions; drift across repos
grepo volumes                                # registered volumes, role (primary/backup), id, last seen
grepo db add <name> <connection> | grepo db list    # server databases to catalog (read-only)
grepo restrict <entry|folder> <how> [--party ..] [--until ..] | grepo unrestrict <entry|folder>
grepo impact <folder|entry> --action ignore|delete|merge [--into <folder>]   # impact report, no change made
grepo status            # partitions, commit, stale or fresh
```
Web UI (localhost, thin client of the HTTP API): search box with facet filters, result list with "why it matched",
entry page (fields, locations, family, data profile, overrides with history), clean-up view, proposals waiting for the
user.
**Open links** (owner 2026-11-27: "a hyperlink such that the hyperlink would open the folder/file in explorer, word,
excel, etc."): every path in the page opens on click; "show" reveals it in Explorer. Folders, documents,
spreadsheets, images and media open with their default app; code, scripts, binaries, shortcuts and secrets are only
revealed (a default handler can run a `.py` or `.js`). Guards: POST with a custom header (a cross-site page cannot send
it without a CORS preflight, never granted), loopback Host only (DNS rebinding), and the path must be in the catalog.
Dark mode: dropdowns use the page colours (owner: "light grey on white background").
**Browse by filters** (owner 2026-11-28): a blank name box lists everything that passes the filters (kind, format,
layer, restricted, folder), newest first or by size or name, 50 per page. **Help tab**: worked examples plus search
and clean-up glossaries.
**Clean-up actions** (owner 2026-11-28: "delete or recycle from that page", "'ignore' settings for 'verified ok
duplicates'"), pulled forward from phase 6 for exact duplicates only:
- *Filters*: name contains, kind, folder, minimum size; build output hidden by default. Build output means gitignored
  binaries and symbol files, and anything in a gitignored `publish` or `runtimes` folder (owner: "different publish
  versions of the same file (e.g., libSkiaSharp.pdb)").
- *Ignore rules* (`dupe_ignore`): one set by fingerprint ("mark OK"), a folder, or a file-name pattern. A set is
  hidden once fewer than two copies are left that are not ignored. "Show ignored" brings them back, dimmed; rules can
  be removed. A rule never touches a file.
- *Recycle*: Windows Recycle Bin only, never a permanent delete. Checked at the moment of the action, one copy at a
  time; otherwise refused:
  - the copy is a primary, catalogued file, not cloud-only, and not tracked in a git repository;
  - it still has the catalog's size and time;
  - its full SHA-256 equals the set's fingerprint;
  - another copy outside the request exists and its full SHA-256 matches too, so the last copy can never go;
  - the file fits that drive's Recycle Bin and the bin is on, because otherwise the shell would destroy the file.

  Every attempt goes to `action_log`. The page asks for a second click to confirm.
MCP: the same queries as tools, read-only. Every result: `repo`, `commit`, `path`, `line`, `symbol`, `kind`, `match`
(why it matched), `reference` (present / needed: the reference to add).
**Code queries as built (2026-11-28, phase 3 first cut).**
- *Partitions*: git repositories on primary roots whose folder is fully indexed. Not partitions: linked worktrees,
  scratch copies, backup volumes, gitignored code (local-only), generated code (`*.Designer.cs`, model snapshots,
  `*.g.cs`, minified bundles, `<auto-generated` headers). Identical definitions in copies collapse to one answer.
- *Precision*: definitions from tree-sitter for every language (container and signature line; VB6 and SQL by line
  rules, S2). References: C#/VB `compiler` (scip-dotnet on a lean mirror copy; the exact symbol, across
  repositories); other languages, and C#/VB lines the compiler left unresolved, by name (`syntax`, marked as such),
  counted only in the defining repository and those that reference it. A capitalized receiver (`UnitCatalog.Get`)
  counts as a use of the type. Repositories under OneDrive (or holding cloud-only files) are never copied, so they stay
  at `syntax`. `grepo status` shows per repository whether the exact index is fresh and what share of name uses the
  compiler resolved.
- *Folder partitions*: a folder with a solution but no git is a partition (`fresh (no git)`), refreshed by file changes.
- *Libraries and packages* (phase 4): `grepo library ".docx"` lists the libraries for a file type (local capability
  table with licences: verify before adopting one not on the drive), the repositories using each with requested and
  resolved versions, entry points (file, line) and the user's own wrapper types; `grepo packages [--drift]`,
  `grepo deps`, `grepo used-by`. Python packages count from imports too ("imported, version unknown").
- *Links* (phase 4): `grepo used-by <folder or file>` lists what points at it (path literals in code and scripts, shortcuts,
  Excel external links, Word/PowerPoint hyperlinks) with file, line and state; `grepo links --broken` lists links to paths
  that no longer exist. Only files the catalog may read are read; network targets are never probed.
- *Freshness*: `grepo watch` refreshes a partition seconds after its files change (a commit included) and runs the
  change check every 30 minutes; the exact C#/VB pass at most once per interval. Started at logon (Task Scheduler,
  registered 2026-11-29); pauses on battery and while the CPU is busy.
- *Notes*: every result says what its file is in one line, without a model: for code, the first sentence of its own
  doc comment and what it defines; for other files, what and where, and how many files link to it. How agents use
  all of this: `docs/agents.md`.
- *Ranking*: the `from` repository first, then what it references (project, path or package reference), then
  libraries, then the rest; within that, by match and by use (how many repositories reference the name).
- *Verdicts*: adopt = same name and compatible parameter count (or every word of a need in the name, its type or its
  file); extend = close, or the same name with other parameters, or a match the caller cannot reach (private;
  internal or protected from another repository); build = nothing close. Test code is never a candidate.
- *Staleness*: each answer carries the commit it was indexed at and `stale` when the repository's HEAD has moved,
  read from the `.git` files at query time (no git process).
- *Agents*: `grepo mcp` (stdio) uses the read-only `grepo_reader` login and the agent view: restricted results come
  back with their content and their handling marking, and the instructions say derived content inherits it (section
  3g). Stored signature lines and notes are redacted for secret-shaped strings.

## 6. Acceptance

1. Index two registered paths with at least one library and one consumer; `grepo status` shows both fresh at their commits.
2. From the consumer, `grepo similar` for a planned member that duplicates a library helper returns that helper first with
   the verdict "adopt", and the reference it needs or that it is already referenced; for a near match, "extend" with the
   type to extend.
2a. `grepo library ".docx"` (and .xlsx, .pdf) names the libraries the indexed code uses for that file type, with the repos and
   entry points as evidence.
2b. A non-C# repository's functions are found by name; a .docx/.pdf on a registered path is found by a phrase in it.
3. Changing one file and re-indexing touches only that partition and finishes in seconds.
4. A partition whose repository moved to a new commit is reported stale until refreshed.
4a. Catalog: a document present in four places (one under a `tmp` folder, one under a `scratch` folder) shows as one
   entry with three locations (the `tmp` copy is never indexed; the `scratch` copy is marked provisional); the clean-up
   view lists the two ordinary copies only; marking one master survives a full re-index, and the UI flags it when a
   newer copy with different text appears.
4b. Two files with the same name and different content are two entries in one family, never merged.
4c. A misspelled search ("measurment unit") finds `MeasurementUnits`; a facet filter (kind = spreadsheet, domain = X)
   narrows the result; each result says why it matched.
4d. A spreadsheet's data profile names its sheets, columns, inferred types and row count, without listing cell values.
4e. An agent's proposed override waits in the UI and takes effect only when the user accepts it.
4f. Scan scope: a `bin` folder inside a repository is not walked; a OneDrive cloud-only file is listed by name without
   being downloaded; a `scratch` folder untouched past the active window appears on the stale-scratch list and drops out
   of default search.
4g. Refresh: with the service stopped, a document is saved on a registered path; after the next logon the change check
   picks it up without a full run, and files whose size and modified time did not change are not opened.
4h. Refresh: while a full extraction runs at low priority, an agent's build on the same machine is not measurably slower
   (spike measures both, with and without the indexer).
4i. Dependencies: `grepo used-by` on a library returns each consuming repo with kind, evidence (file, line) and, for
   a package, the requested and resolved version; `grepo packages --drift` lists a package used at two versions.
4j. Impact: `grepo impact` on a folder that a script names by absolute path lists that script and line; ignore (hide)
   leaves that edge resolved; delete is blocked until the edge is gone.
4k. Backup gate: a major delete is blocked until a fingerprint-matching copy exists on an attached backup volume; after
   the backup plan runs it proceeds, and the backup is recorded with the action.
4l. Roll downhill: after a merge, re-index shows no new broken edges, the change feed carries a moved event, and the
   old path resolves through its tombstone.
4m. Volumes: a file present only on `F:` appears on the only-on-backup list; `F:` copies never appear as duplicates.
4n. Restricted: an entry under a folder marked restricted (NDA, or a `.grepo-restricted` marker) is found by an agent
   query with its content and its marking on every answer; a file outside any marked folder that contains a passage
   of a restricted document is reported as such (phase 5).
4o. Secrets: `appsettings.Production.json` and a `.pfx` are listed by name only and never opened; a password in an
   ordinary config or code excerpt is stored as `[redacted]`.
4p. Databases: a table in the local PostgreSQL server and one in an `.sqlite` file each show columns, keys and row
   count; no credential is stored in the catalog.
4q. Speed: agent queries return under 0.5 s (95th percentile) while a change check is running.
5. Orchestrator measurement after integration: the share of runs whose planned target file is the file the tests end up
   exercising goes up against the transcripts of 2026-10-14 to 11-26 (baseline to compute in the spike).

## 7. Orchestrator integration (stays in the Orchestrator thread)

Orchestrator consumes this; it does not own it. Planned uses: the planner's first call gets ranked candidate files and
classes with evidence; a plan that adds a member resembling an existing helper is sent back naming it; Dev and QA briefs
name the helpers to call. Today's per-run pieces (`SymbolIndex`, `HelperCatalog`, `RequestLiteralFacts`) stay until the
service answers the same questions, then become clients of it.

**Adoption is Orchestrator's job (owner, 2026-11-27: "this will be built into Orchestrator").** Orchestrator enforces "ask the
catalog before writing a helper" in its own planner and briefs; this project only has to make the answer fast and
right. Other Claude Code sessions may call the MCP tools, but nothing here forces them to.

## 8. Open for the owner

1. ~~Folder vs. open source~~ RULED 2026-11-27: rule 1a (adopt exact, else extend, else build or convert), applied by
   the spike per requirement.
1b. ~~Not limited to code~~ RULED 2026-11-27: a global library catalog with facets (code, document, spreadsheet,
   database; then format/language), the capability catalog, document search and data profiles (section 3b).
2. ~~Name of the CLI and the product~~ RULED 2026-11-27: product **Global Repository**, CLI **`grepo`**; MCP tools
   are prefixed `grepo_` (e.g. `grepo_find`). The owner: "Should be unique enough that it is intuitive. Your call." Chosen
   over `gr` (too short, likely to collide with another tool, cryptic as an MCP prefix) and over a new brand name (would
   no longer match the `D:\Global-Repository` folder).
3. ~~Git / GitHub~~ RULED 2026-11-27: `D:\Global-Repository` is its own git repository with a private GitHub remote,
   like Orchestrator. Consequence: the index store (code and document excerpts) defaults to the user profile and is never
   committed; if placed in this folder it is gitignored (section 3, Must 8).
4. ~~Disposable folder names~~ RULED 2026-11-27: see section 3d. The owner: "B plus 'gitignore' folders and any other
   'known folders' that should be excluded ... some folders get very deep. Do we automatically exclude all bin folders?
   We need to be tactical." Then: "I would totally ignore .tmp/.temp folders. .scratch folders are a different story in
   that 'there may be something we want to keep there' but .scratch implies 'may or may not be usable and if usable we
   will ultimately move it somewhere else'. Thus .scratch files are only useful while the .scratch evaluation is active."
5. ~~OneDrive~~ RULED 2026-11-27: included. The owner: "OneDrive would be useful to keep." Files present on disk are indexed
   normally; cloud-only placeholders are metadata-only and never opened (section 3d, layer 4).
6. ~~Other C: roots~~ RULED 2026-11-27: none beyond layer 1 of section 3d. The owner: "I treat desktop and downloads like
   .temp", so `Desktop` and `Downloads` are skipped like `tmp`/`temp` (section 3d, layer 2), including the copies that
   OneDrive folder backup may place under a OneDrive root. More roots are added with `grepo paths add`.
7. ~~Refresh model~~ RULED 2026-11-27: section 3e. The owner: "I like something that is 'light weight in the background'.
   Light weight being computationally efficient rather than minimal utility"; accepted the section 3e proposal.
8. ~~`_parking-lot`~~ RULED 2026-11-27: skipped (section 3d, layer 2). The owner: "Ignore parking lots." This removes
   51,846 files from `C:\VSProject` (section 3e baseline). `_archive` folders get the suggested status **archived**
   (user may override).
9. Execution tier, B or C (section 3f): the owner, 2026-11-27: "Not A; I know cleanup will be required. B or C TBD." Build B
   first; dogfooding supplies the evidence for promoting action types toward C, each promotion the owner's call.
10. ~~`F:` role~~ RULED 2026-11-27: **backup**, kept as a bootable hot backup of C:, never wiped. The owner: "f: I would like
   to be a 'hot backup' to c: (although it is out of date, I could still pull the C: and the machine would boot on F:).
   My only point is I have multiple backup options should we want to back up prior to 'mega house cleaning'."

11. ~~Gap review~~ RULED 2026-11-27 (section 3g): restricted field with how; secrets files metadata only
   (`appsettings.Production*`, not `appsettings.json`); config read for dependencies only; no catalog backup; adoption
   by agents is built into Orchestrator (section 7); store on PostgreSQL; databases catalogued (file and local servers).

12. ~~D1, decision gate after the spikes~~ RULED 2026-11-27. The owner: "C# for this app. But I'm ok with python 'helper
   tools'." / "I like a grepo login concept as proposed." / "For this app, it should be local machine only. But I have
   some other applications that need access to other servers." So: the core is C#/.NET; Python is allowed for helper
   tools run as separate processes (first one: tree-sitter extraction, until a .NET binding is verified); `grepo` and
   `grepo_reader` logins created; local-only is enforced per login in `pg_hba.conf` (section 3g), and the shared
   server's `listen_addresses = '*'` is left as is for the other applications.

13. ~~Gitignored content that is not build output~~ RULED 2026-11-27: **A**, index it, tagged local-only. Evidence:
   on D:, `.gitignore` hid 40,776 non-build files (1,803 documents), e.g. `LegacyModel\docs\VB6` (16,932
   files of legacy VB6), a personal work folder under `docs` (5,469), `AgentLab\corpus`. "Don't commit" is not "no value".
14. GitHub: private repository `<owner>/global-repository` created 2026-11-27 and set as `origin` (owner: "Make a new
   repository on <owner> that is private. Later we will consider making this repository open source."). No commit
   or push yet (owner: "let's build out more before we commit"). Open-sourcing later implies: keep personal paths and
   data out of committed files (spike outputs are already gitignored).

## 9. Handoff notes for the build session

- Read this whole file first; quotes from the owner are the source of each requirement, rulings are final unless the owner reopens
  them.
- First task: the spike in section 4. Record the rule-1a verdict per requirement and the rejected options with reasons,
  in this folder.
- Working style carried over from the Orchestrator thread: the owner decides when to stop; ask only for decisions that are the owner's
  (give options, a one-line reason each, and a recommendation); verify against real data, never fake green; keep the
  record (this spec and a decisions log) current with each change.
