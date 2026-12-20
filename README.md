# Global Repository (grepo)

A local catalog of everything on your machine: code, documents, spreadsheets and databases. It answers "do I already
have this?", "where is the document that says…?", "what uses this folder?" and "what can I safely clean up?". It runs
quietly in the background, keeps itself current, and serves the same answers to you (a web page and a tray icon) and to
AI agents (an MCP server).

Everything stays on your machine. grepo only reads your files; the one thing it can do to them is send a copy or a
folder to the Windows Recycle Bin when you click "recycle", after checking it again.

## What it does

- **Find anything by name**, typos and all, across every registered drive and folder; duplicates and "same name,
  different content" families are grouped.
- **Find a document by a phrase in it**: Word, PowerPoint, PDF (with a text layer), Markdown and text files.
- **Find data by its columns**: spreadsheets, CSV, SQLite files and local PostgreSQL databases, by sheet, column and
  unit ("burst pressure psig"); profiles only, never cell values. Each spreadsheet gets a one-line summary of what it
  is for, from its own title and labels, or (when those do not say) from a language model running on this machine,
  marked "[AI]", written only while the GPU is idle (needs Ollama; optional).
- **Reuse code instead of rewriting it**: "is there already something like this?" (adopt / extend / check / build, asked by name or by the job in words), where a
  symbol is used, its tests, which library your code already uses for .docx or .xlsx, and whether the project you are
  working in can already reference it.
- **Know what depends on what**: packages and versions in use, project references, paths written in code and
  scripts, shortcuts, Excel external links and Office hyperlinks, broken links.
- **Clean house safely**: exact duplicates, folder copies, files only on a backup drive, leftover folders (scratch,
  run copies, "old" and "backup" copies) and unmerged branches, each with a recommended action and the evidence.
- **Handle restricted content carefully**: folders marked NDA, confidential or proprietary (by name, or with a
  `.grepo-restricted` file) carry their marking on every answer; text copied out of them into unmarked files is found;
  `grepo check` warns before you share a file that carries a restriction. Secrets files are never opened.

## Rules it follows

- **Local only.** The database and the web page listen on 127.0.0.1; nothing is sent anywhere. No network access while
  indexing.
- **Read-only on your files.** Clean-up only ever sends things to the Recycle Bin, re-checked at the moment of the
  click, and logs it. Nothing is deleted permanently.
- **Light in the background.** Below-normal priority, very-low I/O for its helpers; it pauses on battery and while the
  computer is busy, and resumes where it stopped.
- **Never opened:** secrets files (`appsettings.Production*`, `.env*`, `secrets.json`, `*.pfx`, `*.key`, `*.pem`,
  `*.snk`, `*Keys` folders), OneDrive files that are only in the cloud (never downloaded), network shares.
- **Not catalogued:** `temp` / `tmp` folders (anything in them may be deleted), Desktop, Downloads, system folders,
  build output inside projects, linked git worktrees.
- **Restricted means "handle with care", not "hidden".** You and agents can read restricted content; anything derived
  from it carries the same restriction. Everything in a protected folder is treated as if it might be under the NDA,
  including copies of content that also exists elsewhere.

## Install (Windows 10/11)

This section is written so you can follow it yourself or hand this file to an AI assistant and let it walk you
through. Each step says what it does, what to run, how to check it worked, and what to do when it did not.

> **Note for an AI assistant guiding the setup.** Go one step at a time and run the step's *Check* before moving on;
> do not skip a failed check. Before step 1, ask the user: which drives and folders they want catalogued, whether one
> drive holds backups, and whether PostgreSQL is already installed (and which version). Never ask the user to paste a
> password into the chat: tell them where to type it (the PostgreSQL installer, the `psql` command, `pgpass.conf`) and
> let them do it. Commands are for PowerShell 7 (`pwsh`) unless marked otherwise. Replace `<repo>` with the folder the
> code is in. If a check fails and the *If it fails* line does not cover it, show the user the exact error rather
> than guessing.

### Requirements

| Component | Version | Needed for | Get it | Check it is there |
|---|---|---|---|---|
| Windows | 10 or 11, 64-bit | everything (Recycle Bin, tray icon, scheduled task) | — | `winver` |
| PowerShell | 7.4 or later (`pwsh`) | the install script and the commands below | `winget install Microsoft.PowerShell` | `pwsh -v` |
| git | any recent | getting the code; branch reports | `winget install Git.Git` | `git --version` |
| .NET SDK | 10.0 | building grepo | `winget install Microsoft.DotNet.SDK.10` | `dotnet --list-sdks` shows a `10.` line |
| PostgreSQL | 18 (tested; 16 or later should work), with the `pg_trgm` extension, which the standard installer includes | the catalog database | https://www.postgresql.org/download/windows/ (EDB installer). Keep port 5432 and remember the password you give the `postgres` superuser | `& "C:\Program Files\PostgreSQL\18\bin\psql.exe" --version` |
| Python | 3.12, 64-bit | the code-reading helper (tree-sitter) | `winget install Python.Python.3.12` | `py -3.12 --version` |
| scip-dotnet | 0.2.16 | *optional:* exact C#/VB references (without it they are matched by name) | step 4 below | `<repo>\tools\scip-dotnet\scip-dotnet.exe --version` |
| Ollama | any recent, with one of `qwen3.5:9b`, `qwen2.5:14b`, `qwen3.5:4b`, `hermes3:8b`, `gpt-oss:20b` | *optional:* one-line "[AI]" summaries of spreadsheets, written only while the GPU is idle | https://ollama.com, then e.g. `ollama pull qwen2.5:14b` | `ollama list` |
| Claude Code or another MCP client | any recent | *optional:* letting AI agents ask grepo | https://claude.com/claude-code | `claude --version` |

Disk: the catalog database grows to a few GB for a few hundred thousand files; the code indexer keeps working copies
under `%LOCALAPPDATA%\grepo\work`.

### 1. Get the code

```
git clone https://github.com/gchoquet/global-repository.git D:\global-repository
```

Any folder works; the examples use `D:\global-repository` as `<repo>`. Keep it: the installed program reads its
helpers from there.

*Check:* `<repo>\tools\Install-Grepo.ps1` exists.

### 2. Create the catalog database (once)

grepo uses two PostgreSQL logins, never the superuser: `grepo` owns and writes the catalog; `grepo_reader` can only
read it and is what AI agents use. You choose a password for each.

1. Create the database and logins as the `postgres` superuser (it asks for the superuser password you set when
   installing PostgreSQL). Type your two new passwords in place of `first-password` and `second-password`, keeping the
   inner single quotes:

   ```
   cd <repo>
   & "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -U postgres -v grepo_pw="'first-password'" -v reader_pw="'second-password'" -f tools\setup\grepo-database.sql
   ```

   It prints `CREATE ROLE` twice, `CREATE DATABASE`, `REVOKE`, `GRANT`, a "connected to database" line,
   `CREATE EXTENSION` and `ALTER DEFAULT PRIVILEGES`.

2. Store both passwords where PostgreSQL clients look for them, so grepo never holds a password itself. Create the
   file `%APPDATA%\postgresql\pgpass.conf` (make the `postgresql` folder if needed) with these two lines, using the
   same passwords:

   ```
   127.0.0.1:5432:*:grepo:first-password
   127.0.0.1:5432:grepo:grepo_reader:second-password
   ```

3. *Optional, recommended:* restrict the logins in `pg_hba.conf` (in PostgreSQL's data folder, usually
   `C:\Program Files\PostgreSQL\18\data\`; editing it needs an editor run as administrator). Add these lines **above**
   the existing `host` lines, then restart the PostgreSQL service (`Restart-Service postgresql*` as administrator):

   ```
   host    all     grepo               127.0.0.1/32    scram-sha-256
   host    grepo   grepo_reader        127.0.0.1/32    scram-sha-256
   host    all     grepo,grepo_reader  all             reject
   ```

   `pwsh -File tools\Test-GrepoPgHba.ps1` then checks that each login can reach only what it should.

*Check* (no password prompt should appear; the passwords come from `pgpass.conf`):

```
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -U grepo -d grepo -c "select current_user"
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -U grepo_reader -d grepo -c "select current_user"
```

*If it fails:*
- `password authentication failed`: the password in `pgpass.conf` differs from the one in step 2.1, or the line has a
  typo (five fields separated by colons, no spaces).
- A password prompt appears: `pgpass.conf` is not in `%APPDATA%\postgresql\`, or it is really named
  `pgpass.conf.txt` (turn on file name extensions in Explorer).
- `connection refused`: the PostgreSQL service is not running (`Get-Service postgresql*`) or uses another port.
- `role "grepo" already exists`: step 2.1 ran before; skip it.

### 3. Install the code-reading helper (tree-sitter)

A small Python environment inside the repository that reads source code in 20+ languages. The grammars are downloaded
once, here; indexing never goes online.

```
cd <repo>
py -3.12 -m venv tools\grepo-ts\.venv
tools\grepo-ts\.venv\Scripts\python -m pip install -r tools\grepo-ts\requirements.txt
tools\grepo-ts\.venv\Scripts\python -c "import tree_sitter_language_pack as t; t.configure(t.PackConfig(cache_dir=r'tools\grepo-ts\grammars')); t.download(['arduino','bash','batch','c','cpp','csharp','css','html','javascript','json','markdown','powershell','python','razor','shell','sql','tsql','tsx','typescript','vb','xml','yaml'])"
```

*Check:* `tools\grepo-ts\grammars` is no longer empty.

*If it fails:* `py` not found: Python's launcher was not installed; reinstall Python 3.12 with "py launcher" ticked.
A pip error about building wheels: the Python is 32-bit or not 3.12; use 64-bit 3.12.

### 4. *Optional:* the C#/VB compiler indexer

```
cd <repo>
dotnet tool install scip-dotnet --version 0.2.16 --tool-path tools\scip-dotnet
```

*Check:* `tools\scip-dotnet\scip-dotnet.exe --version` prints `0.2.16` (followed by a build hash). Skip this step if you have no C# or VB code.

### 5. Build and install grepo

```
cd <repo>
pwsh -File tools\Install-Grepo.ps1
```

This builds grepo, installs it under `%LOCALAPPDATA%\grepo\bin`, and records where `<repo>` is (`grepo-home.txt`).
`bin\grepo.exe` is a small launcher; each install goes into its own folder under `bin\versions\`, and the launcher
starts the newest one. Add `%LOCALAPPDATA%\grepo\bin` to your user PATH (Settings › System › About › Advanced system
settings › Environment Variables) so `grepo` works in any new terminal.

*Check:* in a new terminal, `grepo help` lists the commands, and `grepo status` answers without an error (no roots
yet).

*If it fails:* `publish failed`: run `dotnet build <repo>\Grepo.slnx` to see the compiler error; usually the .NET 10
SDK is missing. `grepo` not recognised: the PATH change needs a new terminal. `status` reports a database error: go
back to step 2's check.

### 6. Choose what to catalog and run the first index

Register each drive or folder to catalog, then index. Desktop, Downloads, temp folders, system folders and build
output are left out automatically; OneDrive files that are only in the cloud are listed but never downloaded.

```
grepo paths add D:\
grepo paths add C:\Users\<you>\Documents
grepo index
grepo code index
```

A drive that holds backups is registered with `--backup` (catalogued and compared, never cleaned, its links not
read): `grepo paths add F:\ --backup`.

The first `grepo index` reads every document and can take an hour or two on a large drive; later runs read only what
changed. `grepo code index` reads the source code (minutes per large repository).

*Check:* `grepo status` lists your roots with file counts, and `grepo search readme` finds files.

*If it fails:* `another indexer is running`: the background refresh (step 7) is already working; wait, or look at the
log. A root shows 0 files: the path is wrong or the folder is excluded (see "Rules it follows").

### 7. Start it at logon

The tray icon runs the background refresh (it keeps the catalog current) and the web page. Register it as a scheduled
task:

```powershell
$exe = "$env:LOCALAPPDATA\grepo\bin\grepo.exe"
$a = New-ScheduledTaskAction -Execute "$env:windir\System32\conhost.exe" -Argument "--headless `"$exe`" tray" -WorkingDirectory "$env:LOCALAPPDATA\grepo\bin"
$t = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 5) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName "grepo watch" -Action $a -Trigger $t -Settings $s
Start-ScheduledTask "grepo watch"
```

*Check:* a "g" icon appears in the notification area (it may be under the ^ arrow), and http://127.0.0.1:8017/ opens
the web page.

*If it fails:* no icon: look at `%LOCALAPPDATA%\grepo\watch.log`. The page does not open: another program uses port
8017; add `--port <n>` after `tray` in the task's argument.

### 8. *Optional:* let AI agents use it

For Claude Code:

```
claude mcp add --scope user grepo -- "%LOCALAPPDATA%\grepo\bin\grepo.exe" mcp
```

Other MCP clients: run `grepo mcp` over stdio; see `docs/agents.md`. Agents connect with the read-only `grepo_reader`
login from `pgpass.conf`.

*Check:* in a new Claude Code session, `/mcp` lists `grepo` as connected.

### 9. *Optional:* this machine's own folder names

If a tool of yours creates working folders that grepo should treat as scratch, or as build output to skip, list them
in `<repo>\local-rules.txt` (not committed), `*` as a wildcard:

```
scratch: *.mytool-run-*
skip: .mytool
```

grepo reads it when it starts; restart the tray (or rerun step 5) after a change.

## Everyday use

**The tray icon** (a "g" in the notification area; it may be under the ^ arrow). Its colour says how things are:
blue, up to date; grey, paused (busy computer, battery, or by you); amber, something needs a look; red, the background
refresh is not running. Hover for the status; left-click opens the web page; right-click for:

- *Open Global Repository*
- *Clean-up* and *Branches*: how many folders can be recycled and branches are at risk; click to see them
- *Check for changes now*, *Pause for 1 hour*, *Open the log*, *Exit*

**The web page** (http://127.0.0.1:8017/):

- **Search**: by name (with kind and format filters: choose "document" and the format list offers PDF, Word, Markdown…),
  *in document text* (a phrase inside documents), or *in spreadsheet columns*.
- **Code**: is there already something like this, find a symbol, members, uses and tests, which library handles a file
  type, package versions and drift, what a folder uses and what uses it, broken links.
- **Clean-up**: exact duplicates (recycle the other copies), folder copies, files only on backup, families, *Leftover
  folders* (recycle / review / keep, with the reasons), *Branches* (work only on this machine, unmerged branches),
  stale scratch, ignore rules for duplicates you keep on purpose.
- **Help**: worked examples and what every term means.

A banner under the header appears only when something needs a look (the refresh stopped, a change check is overdue,
the index lock has been held a long time).

**Marking folders**

- `.grepo-restricted` in a folder marks it and everything below; its first line says how, e.g.
  `NDA; party: Company X; until: 2027-12-31`. Put work derived from restricted material in such a folder.
- `.grepo-scratch` in a working folder says who made it and when it can go:
  ```
  owner: my analysis of the Q3 data
  purpose: comparison runs
  delete after: 2026-12-31
  ```
  After that date the Clean-up page recommends recycling it.
- `.grepoignore` in a folder leaves it out of the catalog altogether.

## Command line (most used)

```
grepo search "measurment units"            find by name (typos are fine)
grepo docs "cathodic protection criteria"  documents containing a phrase
grepo data "wall thickness"                spreadsheets and tables with such columns
grepo similar --name ToPsi --need "convert pressure units" --from D:\MyRepo\src
grepo describe export --repo D:\MyRepo      requests for a local model: plain-word descriptions for find-by-need
grepo describe import answers.jsonl        store the model's answers
grepo describe status                        how many descriptions are current, outdated or missing
grepo describe run --repo D:\MyRepo --runner <program> --model <name>   work through them on request
grepo used-by D:\MeasurementUnits         what points at a folder, before moving or deleting it
grepo leftovers                            leftover folders with a recommended action
grepo branches                             unmerged and unpushed work in every repository
grepo check --staged                       before a commit: does anything staged carry a restriction?
grepo mark "D:\Old Projects" archived      mark a folder (everything inside follows; a file can override)
grepo bench --no-build                     speed check: agents' questions quiet and while indexing (~3 min; full run ~15 min)
grepo status                               roots and repositories, fresh or stale
grepo help                                 every command
```

`grepo check --staged` exits with 1 when something is restricted, so it can serve as a git pre-commit hook.

## For AI agents

Agents use the MCP server (`grepo mcp`), which reads the catalog through the read-only login. On connecting they
receive the rules: ask before writing new code (`grepo_similar`), search your own documents before the web, treat
restricted results with care, mark the working folders they create with `.grepo-scratch`, and check `grepo_branches`
before they finish. The full guide is `docs/agents.md`.

## Upkeep

- **The log**: `%LOCALAPPDATA%\grepo\watch.log` (tray menu › Open the log).
- **Updating** after pulling new code: run `pwsh -File tools\Install-Grepo.ps1` again. Nothing needs stopping: the
  tray restarts on the new version, running agent sessions keep theirs until they restart, and old versions are
  removed once nothing uses them (the previous one is kept). To roll back, exit the tray, remove the newest folder
  under `bin\versions\`, and run `Start-ScheduledTask "grepo watch"`.
- **A full re-read** (rarely needed): `grepo index`, `grepo code index --full`.
- **Measuring a cold start** (after a reboot, before using the machine much): `grepo index` and note the time; then
  `grepo status` and check that the number of cloud-only OneDrive files did not change (they must never be downloaded).
- **Uninstalling**: `Unregister-ScheduledTask "grepo watch"`, delete `%LOCALAPPDATA%\grepo`, and drop the `grepo`
  database and its two logins in PostgreSQL.

## More

- `Spec/GlobalRepository00.md`: the specification; `Spec/Roadmap.md`: what is built and what is next;
  `Spec/Decisions.md`: every decision with its reason.
- `docs/agents.md`: the guide for AI agents.

## License

MIT; see `LICENSE`.
