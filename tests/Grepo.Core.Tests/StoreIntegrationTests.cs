using Grepo.Core.Code;
using Grepo.Core.Store;

namespace Grepo.Core.Tests;

/// <summary>
/// End-to-end against the real local PostgreSQL (grepo login, own throwaway schema) and a throwaway folder tree.
/// Covers acceptance 4c (fuzzy + facet filter + why), 4f (scope: bin in repo not walked), 4o (secrets listed by name),
/// and the change check (only changed files written; removed files removed).
/// </summary>
public sealed class StoreIntegrationTests : IAsyncLifetime
{
    private readonly string _schema = "t_" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "grepo-test-" + Guid.NewGuid().ToString("N")[..8]);
    private CatalogStore _store = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        void W(string rel, string text = "x")
        {
            var p = Path.Combine(_dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
        }
        W(@"MeasurementUnits\MeasurementUnits.sln");
        W(@"MeasurementUnits\src\ConvertPressure.cs");
        W(@"MeasurementUnits\bin\Debug\MeasurementUnits.dll");          // inside code project: never walked
        W(@"MeasurementUnits\appsettings.Production.json", "{\"pw\":\"secret\"}");
        W(@"Reports\Pipeline Integrity Summary.xlsx");
        W(@"Reports\Pipeline Integrity Summary.docx");
        W(@"tmp\MeasurementUnits copy.cs");                              // tmp: never indexed
        W(@"scratch\MeasurementUnitsDraft.cs");                          // provisional
        W(@"KM-Review-NDA\findings.docx");                               // restricted suggested
        W(@"Standards\units.md");                                        // not restricted (whole tokens)
        W(@"venvthing\pyvenv.cfg");                                      // Python env: skipped
        W(@"venvthing\lib\module.py");

        // A git repository whose .gitignore hides build output and a folder of notes (ruling A: notes stay, local-only).
        W(@"GitRepo\.gitignore", "build-out/\nnotes/\nobj/\n");
        W(@"GitRepo\Tool.csproj");
        W(@"GitRepo\src\PressureTool.cs");
        W(@"GitRepo\notes\Pressure Notes.docx");
        W(@"GitRepo\obj\PressureTool.dll");
        var init = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", new[] { "-C", Path.Combine(_dir, "GitRepo"), "init", "-q" })
            { UseShellExecute = false, CreateNoWindow = true })!;
        await init.WaitForExitAsync();
        // A repository of its own inside the ignored notes folder: its files are tracked by it, not local-only.
        W(@"GitRepo\notes\InnerRepo\src\InnerHelper.cs");
        var inner = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", new[] { "-C", Path.Combine(_dir, @"GitRepo\notes\InnerRepo"), "init", "-q" })
            { UseShellExecute = false, CreateNoWindow = true })!;
        await inner.WaitForExitAsync();

        _store = new CatalogStore(schema: _schema);
        await Database.Schemas.WaitAsync();
        try { await _store.EnsureSchemaAsync(); }
        finally { Database.Schemas.Release(); }
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        await using (var c = new Npgsql.NpgsqlConnection(CatalogStore.DefaultConnection + ";Pooling=false"))
        {
            await c.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand($"drop schema if exists {_schema} cascade", c);
            await Database.Schemas.WaitAsync();
            try { await cmd.ExecuteNonQueryAsync(); }
            finally { Database.Schemas.Release(); }
        }
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>Spec 3g (owner 2026-11-29): derived work inherits the marking through a .grepo-restricted file.</summary>
    [Fact]
    public async Task A_marker_file_marks_its_folder_and_relabels_unchanged_files()
    {
        var prim = Path.Combine(_dir, "mk");
        var deep = Path.Combine(prim, "AcmeDeepDive");
        Directory.CreateDirectory(Path.Combine(deep, "drafts"));
        File.WriteAllText(Path.Combine(deep, "summary.md"), "# Findings");
        File.WriteAllText(Path.Combine(deep, "drafts", "notes.txt"), "draft");
        File.WriteAllText(Path.Combine(prim, "public.md"), "open");
        var root = await _store.AddRootAsync(prim);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        async Task<string?> R(string name) => (await _store.SearchAsync(new SearchQuery(name, Root: prim))).Single(h => h.Name == name).Restricted;
        Assert.Null(await R("summary.md"));

        // marked after the fact: the unchanged files under it are relabelled on the next scan, and the marking says
        // what the restriction is; files outside stay unmarked
        File.WriteAllText(Path.Combine(deep, ".grepo-restricted"), "\nNDA; party: Acme Pipeline; until: 2027-12-31\n");
        await _store.ScanRootAsync(root, Array.Empty<string>());
        Assert.Equal("NDA; party: Acme Pipeline; until: 2027-12-31", await R("summary.md"));
        Assert.Equal("NDA; party: Acme Pipeline; until: 2027-12-31", await R("notes.txt"));
        Assert.Null(await R("public.md"));
        Assert.Contains("derived from it", (await _store.SearchAsync(new SearchQuery("summary", Root: prim))).Single(h => h.Name == "summary.md").Match);

        // an empty marker still marks; removing it unmarks
        File.WriteAllText(Path.Combine(deep, ".grepo-restricted"), "");
        await _store.ScanRootAsync(root, Array.Empty<string>());
        Assert.Equal("restricted", await R("summary.md"));
        File.Delete(Path.Combine(deep, ".grepo-restricted"));
        await _store.ScanRootAsync(root, Array.Empty<string>());
        Assert.Null(await R("summary.md"));
    }

    /// <summary>Phase 5: a document is found by a phrase in it (2b); restricted text copied into an unmarked file is found (3g).</summary>
    [Fact]
    public async Task Documents_by_phrase_and_restricted_text_outside_its_folder()
    {
        var prim = Path.Combine(_dir, "docs");
        void W(string rel, string text) { var p = Path.Combine(prim, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        const string boiler = "This report is furnished to the council members under the terms of the research agreement in force.";
        const string s1 = "The anomaly at girth weld 1140 grew by twelve percent between the two in-line inspections.";
        const string s2 = "Acme recommends excavating the joint before the next pressure cycle season begins in spring.";
        W(@"Acme-NDA\findings.md", $"# Findings\n\n{boiler} {s1} {s2} The coating was intact elsewhere along the segment.");
        W(@"notes\my-summary.md", $"# Summary\n\nFrom the meeting.\n{s1} {s2}");      // derived, not marked: bleed (whole sentences copied)
        W(@"notes\one-line.md", $"# Aside\n\n{s1} Nothing else here is shared with anything at all.");   // one passage only
        for (int i = 0; i < 6; i++) W($@"public\report{i}.md", $"# Report {i}\n\n{boiler} Unique closing text number {i} for this report only.");
        W(@"public\cp.md", "# Cathodic protection\n\nThe -850 mV criterion for cathodic protection applies to buried steel pipelines.");
        var root = await _store.AddRootAsync(prim);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        var r = await _store.RefreshDocsAsync();
        Assert.Equal(10, r.Read);
        Assert.Equal(0, (await _store.RefreshDocsAsync()).Read);            // unchanged: nothing read again

        // 2b: found by a phrase, with why and the passage around it; words apart rank after the phrase
        var hits = await _store.DocsAsync("cathodic protection criterion", prim);
        Assert.Equal(Path.Combine(prim, @"public\cp.md"), hits[0].Path);
        Assert.Contains("<b>", hits[0].Snippet);
        Assert.Equal("Cathodic protection", hits[0].Title);
        var nda = Assert.Single(await _store.DocsAsync("girth weld 1140", prim), h => h.Path.Contains("Acme-NDA"));
        Assert.Contains("restricted (NDA)", nda.Match);

        // 3g: the summary holds two passages of the NDA findings; the boilerplate (in 7 texts) does not count, and one
        // shared sentence is below the minimum
        var bleed = await _store.RestrictedTextOutsideAsync();
        var hit = Assert.Single(bleed);
        Assert.Equal((Path.Combine(prim, @"notes\my-summary.md"), 2, "NDA"), (hit.Path, hit.Shared, hit.SourceRestriction));
        Assert.Equal(Path.Combine(prim, @"Acme-NDA\findings.md"), hit.Source);

        // the check before sharing works on files not catalogued yet: a new draft with copied passages, a new file in
        // the NDA folder, and a clean file
        W(@"drafts\email.txt", $"Hi all,\n{s1}\n{s2}\nThanks.");
        W(@"Acme-NDA\new-note.md", "Nothing copied, but it lives in the NDA folder.");
        W(@"drafts\clean.md", "# Plan\n\nThe next survey starts in May and covers the north segment only, nothing else.");
        var check = await _store.CheckRestrictedAsync(new[] { @"drafts\email.txt", @"Acme-NDA\new-note.md", @"drafts\clean.md" }.Select(x => Path.Combine(prim, x)));
        Assert.Equal(2, check.Count);
        var mail = check.Single(f => f.Path.EndsWith("email.txt"));
        Assert.Equal((2, "NDA", Path.Combine(prim, @"Acme-NDA\findings.md")), (mail.Shared, mail.Restriction, mail.Source));
        Assert.Contains("restricted folder (NDA)", check.Single(f => f.Path.EndsWith("new-note.md")).Reason);

        // marked after the fact (.grepo-restricted): no longer reported
        File.WriteAllText(Path.Combine(prim, "notes", ".grepo-restricted"), "NDA; party: Acme");
        await _store.ScanRootAsync(root, Array.Empty<string>());
        Assert.Empty(await _store.RestrictedTextOutsideAsync());
    }

    /// <summary>Phase 5, 4d: a spreadsheet's profile (columns, types, units, rows) is found by its column words, never its values.</summary>
    [Fact]
    public async Task Spreadsheets_found_by_column_words_with_profiles_and_no_values()
    {
        var prim = Path.Combine(_dir, "data");
        Directory.CreateDirectory(Path.Combine(prim, "Acme-NDA"));
        File.WriteAllLines(Path.Combine(prim, "joints.csv"), new[] { "Joint,Wall thickness [in],Burst pressure (psig)", "J-1,0.375,2150", "J-2,0.5,2890" });
        File.WriteAllLines(Path.Combine(prim, "Acme-NDA", "rates.csv"), new[] { "Station,Flow, MMSCFD", "Alpha,12.5", "Beta,13" });
        File.WriteAllText(Path.Combine(prim, "~$joints.xlsx"), "lock file");
        var root = await _store.AddRootAsync(prim);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        var r = await _store.RefreshDataAsync();
        Assert.Equal((2, 0), (r.Read, r.Errors));                     // the ~$ lock file is not read
        Assert.Equal(0, (await _store.RefreshDataAsync()).Read);

        var hit = Assert.Single(await _store.DataAsync("wall thickness", prim));
        Assert.Equal(Path.Combine(prim, "joints.csv"), hit.Path);
        var cols = Assert.Single(hit.Sheets).Columns;
        Assert.Equal(new[] { ("Wall thickness [in]", "number", "in"), ("Burst pressure (psig)", "integer", "psig") },
            cols.Skip(1).Select(c => (c.Name, c.Type, c.Unit)));
        Assert.Equal(2, hit.Sheets[0].Rows);
        Assert.DoesNotContain("2150", System.Text.Json.JsonSerializer.Serialize(hit));   // no values
        Assert.Contains("restricted (NDA)", Assert.Single(await _store.DataAsync("flow", prim)).Match);
    }

    /// <summary>owner 2026-11-29: a linked git worktree is skipped (another checkout of a catalogued repository); a submodule stays.</summary>
    [Fact]
    public async Task Linked_worktrees_are_skipped_and_map_to_their_main_repository()
    {
        var prim = Path.Combine(_dir, "wt");
        var main = Path.Combine(prim, "Main");
        Directory.CreateDirectory(Path.Combine(main, "src"));
        File.WriteAllText(Path.Combine(main, "src", "Tool.cs"), "class Tool { }");
        string Git(string dir, params string[] a)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(dir);
            foreach (var x in a) psi.ArgumentList.Add(x);
            using var p = System.Diagnostics.Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); p.WaitForExit(); return o;
        }
        Git(main, "init", "-q");
        Git(main, "-c", "user.email=t@t", "-c", "user.name=t", "add", "-A");
        Git(main, "-c", "user.email=t@t", "-c", "user.name=t", "commit", "-q", "-m", "first");
        Git(main, "worktree", "add", "-q", Path.Combine(prim, "Main.run-1"), "-b", "run1");
        Assert.Equal(main, GitHead.WorktreeMain(Path.Combine(prim, "Main.run-1")), ignoreCase: true);
        // a submodule's .git file points under .git/modules: part of its repository, kept
        Directory.CreateDirectory(Path.Combine(main, "lib"));
        File.WriteAllText(Path.Combine(main, "lib", ".git"), "gitdir: ../.git/modules/lib\n");
        File.WriteAllText(Path.Combine(main, "lib", "Lib.cs"), "class Lib { }");
        Assert.Null(GitHead.WorktreeMain(Path.Combine(main, "lib")));

        var root = await _store.AddRootAsync(prim);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        var tools = await _store.SearchAsync(new SearchQuery("Tool", Root: prim));
        Assert.Equal(Path.Combine(main, "src", "Tool.cs"), Assert.Single(tools, h => h.Name == "Tool.cs").Path);   // the worktree copy is not catalogued
        Assert.Contains(await _store.SearchAsync(new SearchQuery("Lib", Root: prim)), h => h.Name == "Lib.cs");
        Assert.Equal(Path.Combine(main, "src", "Tool.cs"), GitHead.MapWorktree(Path.Combine(prim, "Main.run-1", "src", "Tool.cs")), ignoreCase: true);
        Assert.Equal(Path.Combine(main, "src"), GitHead.MapWorktree(Path.Combine(main, "src")), ignoreCase: true);
        foreach (var f in Directory.EnumerateFiles(prim, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
    }

    /// <summary>Phase 5b: an old copy with nothing unique is recommended for the Recycle Bin and recycled; one with unique work is not.</summary>
    [Fact]
    public async Task Leftovers_get_a_verdict_and_only_safe_ones_are_recycled()
    {
        var prim = Path.Combine(_dir, "lo");
        void W(string rel, string text, int ageDays = 30)
        {
            var p = Path.Combine(prim, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
            File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-ageDays));
        }
        W(@"Proj\a.cs", "class A { }"); W(@"Proj\b.cs", "class B { }");
        W(@"Proj-old\a.cs", "class A { }"); W(@"Proj-old\b.cs", "class B { }");                 // an identical old copy
        W(@"Proj-old\bin\Debug\x.dll", "build output, rebuilt on demand");                     // regenerable, not unique work
        W(@"Notes - Copy\idea.md", "an idea written only here");                               // unique
        var root = await _store.AddRootAsync(prim);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        await _store.FingerprintAsync();

        var all = await _store.LeftoversAsync(prim);
        var old = all.Single(l => l.Path.EndsWith("Proj-old"));
        Assert.Equal(("recycle", 0), (old.Verdict, old.Unique));
        var notes = all.Single(l => l.Path.EndsWith("Notes - Copy"));
        Assert.Equal(("review", 1), (notes.Verdict, notes.Unique));
        Assert.Equal(new[] { "idea.md" }, notes.UniqueSample);

        var sent = new List<string>();
        string? Fake(string p, long _) { sent.Add(p); Directory.Delete(p, true); return null; }
        var refused = await _store.RecycleLeftoverAsync(notes.Path, Fake);
        Assert.False(refused.Ok);
        Assert.Contains("exists nowhere else", refused.Message);
        var ok = await _store.RecycleLeftoverAsync(old.Path, Fake);
        Assert.True(ok.Ok, ok.Message);
        Assert.Equal(new[] { old.Path }, sent);
        Assert.Empty(await _store.SearchAsync(new SearchQuery("a.cs", Root: Path.Combine(prim, "Proj-old"))));   // gone from the catalog
        Assert.True(File.Exists(Path.Combine(prim, @"Proj\a.cs")));
    }

    /// <summary>Phase 6: markings on folders flow down (nearest wins); a master is kept and protected; delete is an action.</summary>
    [Fact]
    public async Task Folder_markings_flow_down_protect_masters_and_delete_safely()
    {
        var prim = Path.Combine(_dir, "mk6");
        void W(string rel, string text, int ageDays = 10)
        {
            var p = Path.Combine(prim, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
            File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-ageDays));
        }
        W(@"Library\L52111.md", "# Report\n\nThe approved text of the report.", ageDays: 20);
        W(@"Old\L52111.md", "# Report\n\nThe approved text of the report.", ageDays: 30);     // identical copy
        W(@"Old\keep.md", "an old file kept active on purpose");
        W(@"Old\gone.txt", "old stuff nobody needs");
        W(@"Drafts\L52111.md", "# Report\n\nAn edited text, saved outside the library.", ageDays: 1);   // newer, different
        W(@"Scripts\load.ps1", $"Get-Content '{Path.Combine(prim, @"Old\gone.txt")}'");
        var root = await _store.AddRootAsync(prim);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        await _store.FingerprintAsync();
        // a script outside points at Old\gone.txt (path literals are read in code repositories; set here directly)
        await using (var c = new Npgsql.NpgsqlConnection(CatalogStore.DefaultConnection + ";Pooling=false"))
        {
            await c.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand($"insert into {_schema}.path_link(src, line, kind, literal, target, relative, state) values (@s, 1, 'path literal', @t, @t, false, 'catalogued')", c);
            cmd.Parameters.AddWithValue("s", Path.Combine(prim, @"Scripts\load.ps1"));
            cmd.Parameters.AddWithValue("t", Path.Combine(prim, @"Old\gone.txt"));
            await cmd.ExecuteNonQueryAsync();
        }

        await _store.MarkAsync(Path.Combine(prim, "Library"), "master", "the team library", "test");
        await _store.MarkAsync(Path.Combine(prim, "Library"), "final", null, "test");
        await _store.MarkAsync(Path.Combine(prim, "Old"), "archived", null, "test");
        await _store.MarkAsync(Path.Combine(prim, @"Old\keep.md"), "active", "still used", "test");
        Assert.Throws<ArgumentException>(() => _store.MarkAsync(Path.Combine(prim, "Old"), "obsolete", null, "test").GetAwaiter().GetResult());

        var marks = await _store.LiveMarkingsAsync();
        Assert.Equal(("final", true), (marks.For(Path.Combine(prim, @"Library\L52111.md")).Status, marks.For(Path.Combine(prim, @"Library\L52111.md")).Master));
        Assert.Equal("archived", marks.For(Path.Combine(prim, @"Old\gone.txt")).Status);
        Assert.Equal("active", marks.For(Path.Combine(prim, @"Old\keep.md")).Status);          // the nearest marking wins
        Assert.Null(marks.For(Path.Combine(prim, @"Drafts\L52111.md")).Status);

        // search: the marking is on the result, and archived copies come after the others
        var hits = await _store.SearchAsync(new SearchQuery("L52111", Root: prim));
        Assert.Equal(Path.Combine(prim, @"Library\L52111.md"), hits[0].Path);
        Assert.True(hits[0].Master);

        // duplicates: the master is the copy kept; recycling it is refused
        var set = (await _store.DupesAsync(new DupeFilter(Under: prim))).Items.Single(g => g.Name == "L52111.md");
        Assert.Equal(Path.Combine(prim, @"Library\L52111.md"), set.Keep);
        var refused = Assert.Single(await _store.RecycleDuplicatesAsync(new[] { Path.Combine(prim, @"Library\L52111.md") }, _ => null));
        Assert.Contains("master", refused.Message);

        // a newer, different copy outside the master folder is reported
        var newer = Assert.Single(await _store.NewerThanMastersAsync());
        Assert.Equal((Path.Combine(prim, @"Library\L52111.md"), Path.Combine(prim, @"Drafts\L52111.md")), (newer.Master, newer.Newer));

        // delete as an action: never a master; something pointing at it needs a confirmation; then the Recycle Bin
        string? FakeFile(string p) { File.Delete(p); return null; }
        string? FakeFolder(string p, long _) { Directory.Delete(p, true); return null; }
        Assert.Contains("master", (await _store.DeleteMarkedAsync(Path.Combine(prim, "Library"), null, "test", true, FakeFile, FakeFolder)).Message);
        var pointed = await _store.DeleteMarkedAsync(Path.Combine(prim, @"Old\gone.txt"), "junk", "test", false, FakeFile, FakeFolder);
        Assert.False(pointed.Ok);
        Assert.Equal(new[] { Path.Combine(prim, @"Scripts\load.ps1") }, pointed.PointedAtBy);
        var ok = await _store.DeleteMarkedAsync(Path.Combine(prim, @"Old\gone.txt"), "junk", "test", true, FakeFile, FakeFolder);
        Assert.True(ok.Ok, ok.Message);
        Assert.False(File.Exists(Path.Combine(prim, @"Old\gone.txt")));

        // linked both ways (owner 2026-11-30): what links to it breaks, what only it links to is orphaned
        W(@"Wiki\index.md", "# Wiki\n\n[guide](guide.md) and [shared](../Library/L52111.md)");
        W(@"Wiki\guide.md", "the guide");
        W(@"Notes\see-also.md", "[the index](../Wiki/index.md), [a copy](../Copy/L52111.md)");
        W(@"Copy\L52111.md", "# Report\n\nThe approved text of the report.", ageDays: 20);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        await _store.RefreshLinksAsync();
        var view = await _store.LinkViewAsync(Path.Combine(prim, @"Wiki\index.md"));
        Assert.Equal(new[] { Path.Combine(prim, @"Notes\see-also.md") }, view.LinkedFrom.Select(l => l.Source));
        Assert.Equal(new[] { Path.Combine(prim, @"Library\L52111.md"), Path.Combine(prim, @"Wiki\guide.md") }, view.LinksTo.Select(l => l.Target).Order());
        Assert.Equal(new[] { Path.Combine(prim, @"Library\L52111.md"), Path.Combine(prim, @"Wiki\guide.md") }, view.OnlyLinkedFromHere.Order());
        var sure = await _store.DeleteMarkedAsync(Path.Combine(prim, @"Wiki\index.md"), null, "test", false, FakeFile, FakeFolder);
        Assert.False(sure.Ok);
        Assert.Contains("1 file links to it (they would break)", sure.Message);
        Assert.Contains("2 files it links to have no other link (they would be orphaned)", sure.Message);
        // the folder as a whole: its own internal link does not count, the link from Notes does
        var folderView = await _store.LinkViewAsync(Path.Combine(prim, "Wiki"));
        Assert.Equal(new[] { Path.Combine(prim, @"Library\L52111.md") }, folderView.OnlyLinkedFromHere);
        // a duplicate copy that others link to is kept; an unlinked copy goes
        await _store.FingerprintAsync();
        var linkedCopy = Assert.Single(await _store.RecycleDuplicatesAsync(new[] { Path.Combine(prim, @"Copy\L52111.md") }, _ => null));
        Assert.Contains("link to this copy", linkedCopy.Message);
        var unlinked = Assert.Single(await _store.RecycleDuplicatesAsync(new[] { Path.Combine(prim, @"Old\L52111.md") }, _ => null));
        Assert.True(unlinked.Ok, unlinked.Message);

        // undo keeps the history
        var live = await _store.MarkingsAsync();
        Assert.True(await _store.UnmarkAsync(live.Single(m => m.Path.EndsWith("keep.md")).Id, "test"));
        Assert.Equal("archived", (await _store.LiveMarkingsAsync()).For(Path.Combine(prim, @"Old\keep.md")).Status);
        Assert.Contains(await _store.MarkingsAsync(history: true), m => m.Path.EndsWith("keep.md") && m.UndoneAt != null);
    }

    /// <summary>Links are never read on a backup or inside a tool cache (owner 2026-11-30: 509k of 544k links were these).</summary>
    [Fact]
    public async Task Links_skip_backups_and_tool_caches()
    {
        var prim = Path.Combine(_dir, "lk-prim");
        var bk = Path.Combine(_dir, "lk-backup");
        void W(string dir, string rel, string text) { var p = Path.Combine(dir, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        W(prim, @"Docs\guide.md", "[spec](spec.md)");
        W(prim, @"Docs\spec.md", "# Spec");
        W(prim, @".gradle\caches\doc\index.html", "<a href=\"page.html\">p</a>");
        W(bk, @"Docs\guide.md", "[spec](spec.md)");
        W(bk, @"Docs\spec.md", "# Spec");
        foreach (var (dir, role) in new[] { (prim, (string?)null), (bk, "backup") })
            await _store.ScanRootAsync(await _store.AddRootAsync(dir, role), Array.Empty<string>());
        await _store.RefreshLinksAsync();

        var links = await _store.LinksAsync(_dir, limit: 1000);
        Assert.Contains(links, l => l.Source == Path.Combine(prim, @"Docs\guide.md"));
        Assert.DoesNotContain(links, l => l.Source.StartsWith(bk + "\\", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(links, l => l.Source.Contains(@"\.gradle\"));
    }

    /// <summary>Broken links that are findable by an exact rule are "moved (found)" (owner 2026-11-30); ambiguous ones stay broken.</summary>
    [Fact]
    public async Task Findable_broken_links_are_moved_with_the_file()
    {
        var prim = Path.Combine(_dir, "mv");
        void W(string rel, string text) { var p = Path.Combine(prim, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        W(@"Archive\annual budget 2021.xlsx", "x");                               // the only one of that name
        W(@"Web\style.css", "x");                                                 // the only one too, but too generic
        W(@"Lib\RPT-0042-R01 Fatigue of Plain and Welds.pdf", "x");         // retitled in the same folder
        W(@"A\notes.txt", "x"); W(@"B\notes.txt", "x");                          // two notes.txt: ambiguous
        W(@"Docs\list.md", string.Join("\n",
            "[a](<../Old/annual budget 2021.xlsx>)",
            "[b](<../Lib/RPT-0042-R01 Fatigue of Plain Dents and Welds.pdf>)",
            "[c](../Lib/gone.pdf)",
            "[d](../Old/notes.txt)",
            "[e](../Old/style.css)"));
        await _store.ScanRootAsync(await _store.AddRootAsync(prim), Array.Empty<string>());
        await _store.RefreshLinksAsync();

        var l = (await _store.LinksAsync(Path.Combine(prim, "Docs"))).ToDictionary(x => x.Line);
        Assert.Equal((CatalogStore.StateMoved, Path.Combine(prim, @"Archive\annual budget 2021.xlsx")), (l[1].State, l[1].Found));
        Assert.Equal((CatalogStore.StateMoved, Path.Combine(prim, @"Lib\RPT-0042-R01 Fatigue of Plain and Welds.pdf")), (l[2].State, l[2].Found));
        Assert.Equal((CatalogStore.StateBroken, (string?)null), (l[3].State, l[3].Found));
        Assert.Equal((CatalogStore.StateBroken, (string?)null), (l[4].State, l[4].Found));
        Assert.Equal((CatalogStore.StateBroken, (string?)null), (l[5].State, l[5].Found));
    }

    /// <summary>Family tree (owner 2026-11-30): dependents recursively, each once; the preview's breaks; one batch; undo.</summary>
    [Fact]
    public async Task Family_tree_preview_recycle_and_undo()
    {
        var prim = Path.Combine(_dir, "fam");
        void W(string rel, string text) { var p = Path.Combine(prim, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        W(@"Lib\base.md", "# Base");
        W(@"Guides\a.md", "[base](../Lib/base.md)");                       // a depends on base
        W(@"Guides\b.md", "[a](a.md) and [base](../Lib/base.md)");           // b depends on a and on base
        W(@"Other\c.md", "[b](../Guides/b.md)");                             // c depends on b
        W(@"Other\free.md", "nothing links here");
        var root = await _store.AddRootAsync(prim);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        await _store.RefreshLinksAsync();

        var tree = await _store.FamilyTreeAsync(Path.Combine(prim, "Lib"));
        string R(string p) => Path.Combine(prim, p);
        Assert.Equal(new[] { (R("Lib"), 0), (R(@"Guides\a.md"), 1), (R(@"Guides\b.md"), 1), (R(@"Other\c.md"), 2) },
            tree.Nodes.Select(n => (n.Path, n.Depth)).OrderBy(x => x.Depth).ThenBy(x => x.Path));
        Assert.Contains(R(@"Guides\a.md"), tree.Nodes.Single(n => n.Path == R(@"Guides\b.md")).AlsoUnder);   // shown once, noted twice

        // ticking Lib alone breaks a and b; ticking Lib and Guides leaves c broken; ticking all breaks nothing
        Assert.Equal(new[] { R(@"Guides\a.md"), R(@"Guides\b.md") }, (await _store.FamilyPreviewAsync(new[] { R("Lib") })).Breaks.Select(b => b.From).Order());
        var p2 = await _store.FamilyPreviewAsync(new[] { R("Lib"), R(@"Guides\a.md"), R(@"Guides\b.md") });
        Assert.Equal(new[] { R(@"Other\c.md") }, p2.Breaks.Select(b => b.From));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _store.RecycleFamilyAsync(new[] { R("Lib") }, false, "test", _ => null, (_, _) => null));

        // recycle the whole family as one batch (a stand-in bin that moves items aside), then undo it
        var bin = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(bin);
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? Send(string p) { var to = Path.Combine(bin, Guid.NewGuid().ToString("N")); if (Directory.Exists(p)) Directory.Move(p, to); else File.Move(p, to); moved[p] = to; return null; }
        var all = new[] { R("Lib"), R(@"Guides\a.md"), R(@"Guides\b.md"), R(@"Other\c.md") };
        Assert.Empty((await _store.FamilyPreviewAsync(all)).Breaks);
        var done = await _store.RecycleFamilyAsync(all, false, "test", Send, (p, _) => Send(p));
        Assert.All(done.Items, i => Assert.True(i.Ok, i.Message));
        Assert.False(Directory.Exists(R("Lib")));
        Assert.True(File.Exists(R(@"Other\free.md")));
        var batch = Assert.Single(await _store.UndoListAsync(), b => b.Id == done.Batch);
        Assert.Equal(4, batch.Items);

        var undone = await _store.UndoBatchAsync(done.Batch, "test", (p, _) => { if (Directory.Exists(moved[p])) Directory.Move(moved[p], p); else File.Move(moved[p], p); return null; });
        Assert.All(undone, u => Assert.True(u.Ok, u.Message));
        Assert.True(File.Exists(R(@"Lib\base.md")) && File.Exists(R(@"Other\c.md")));
        Assert.NotNull((await _store.UndoListAsync()).Single(b => b.Id == done.Batch).UndoneAt);
        await Assert.ThrowsAsync<ArgumentException>(() => _store.UndoBatchAsync(done.Batch, "test", (_, _) => null));
    }

    [Fact]
    public async Task Replacement_check_maps_links_and_anchors_into_the_new_parent()
    {
        var prim = Path.Combine(_dir, "repl");
        void W(string rel, string text) { var p = Path.Combine(prim, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        W(@"Old\guide.md", "# Guide\n\n## Set up\n\n## Use it");
        W(@"Old\extra.md", "# Extra");
        W(@"New\guide.md", "# Guide\n\n## Set up\n\nno second heading here");
        W(@"Docs\a.md", "[setup](../Old/guide.md#set-up) and [use](../Old/guide.md#use-it) and [extra](../Old/extra.md)");
        var root = await _store.AddRootAsync(prim);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        await using (var c = new Npgsql.NpgsqlConnection(CatalogStore.DefaultConnection + ";Pooling=false"))
        {
            await c.OpenAsync();
            foreach (var (lit, target) in new[] { ("../Old/guide.md#set-up", @"Old\guide.md"), ("../Old/guide.md#use-it", @"Old\guide.md"), ("../Old/extra.md", @"Old\extra.md") })
            {
                await using var cmd = new Npgsql.NpgsqlCommand($"insert into {_schema}.path_link(src, line, kind, literal, target, relative, state) values (@s, 1, 'markdown link', @l, @t, true, 'catalogued')", c);
                cmd.Parameters.AddWithValue("s", Path.Combine(prim, @"Docs\a.md"));
                cmd.Parameters.AddWithValue("l", lit);
                cmd.Parameters.AddWithValue("t", Path.Combine(prim, target));
                await cmd.ExecuteNonQueryAsync();
            }
        }

        var r = await _store.ReplacementCheckAsync(Path.Combine(prim, "Old"), Path.Combine(prim, "New"));
        Assert.False(r.Full);
        var byLit = r.Links.ToDictionary(l => l.Literal);
        Assert.Equal(("ok", "../New/guide.md#set-up"), (byLit["../Old/guide.md#set-up"].State, byLit["../Old/guide.md#set-up"].NewLiteral));
        Assert.Equal("missing anchor", byLit["../Old/guide.md#use-it"].State);
        Assert.Equal("missing target", byLit["../Old/extra.md"].State);
        Assert.Contains("1 anchor(s) missing", r.Verdict);
        await Assert.ThrowsAsync<ArgumentException>(() => _store.ReplacementCheckAsync(Path.Combine(prim, "Old"), Path.Combine(prim, @"Old\guide.md")));

        Assert.Equal("set-up", CatalogStore.Slug("Set up"));
        Assert.Equal("whats-new-v2", CatalogStore.Slug("What's new: v2"));
        Assert.Null(CatalogStore.HasAnchor(Path.Combine(prim, @"New\guide.md").Replace(".md", ".docx"), "x"));
    }

    [Fact]
    public async Task Notes_flow_down_and_reach_answers()
    {
        var prim = Path.Combine(_dir, "notes");
        Directory.CreateDirectory(Path.Combine(prim, "Reports"));
        File.WriteAllText(Path.Combine(prim, @"Reports\L52111.md"), "# Report");
        var root = await _store.AddRootAsync(prim);
        await _store.ScanRootAsync(root, Array.Empty<string>());

        await _store.MarkAsync(Path.Combine(prim, "Reports"), "note", "reports for the 2026 cycle", "test");
        await _store.MarkAsync(Path.Combine(prim, @"Reports\L52111.md"), "note", "first draft", "test");
        await _store.MarkAsync(Path.Combine(prim, @"Reports\L52111.md"), "note", "sent to the committee", "test");   // replaces, kept in history
        await Assert.ThrowsAsync<ArgumentException>(() => _store.MarkAsync(Path.Combine(prim, "Reports"), "note", "  ", "test"));

        var e = (await _store.LiveMarkingsAsync()).For(Path.Combine(prim, @"Reports\L52111.md"));
        Assert.Equal(new[] { $@"sent to the committee (on {prim}\Reports\L52111.md)", $@"reports for the 2026 cycle (on {prim}\Reports)" }, e.Notes);
        Assert.Null(e.Status);
        var hit = (await _store.SearchAsync(new SearchQuery("L52111", Root: prim))).Single(h => h.Path.EndsWith(".md"));
        Assert.Contains("note: sent to the committee", hit.Match);
        Assert.Contains("note: reports for the 2026 cycle", hit.Match);
        Assert.Contains(await _store.MarkingsAsync(history: true), m => m.Kind == "note" && m.Value == "first draft" && m.UndoneAt != null);
    }

    [Fact]
    public async Task Exact_git_plan_edits_what_stays_then_removes_and_commits()
    {
        var repo = Path.Combine(_dir, "gitplan");
        void W(string rel, string text) { var p = Path.Combine(repo, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        W(@"Lib\Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        W(@"App\App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"..\\Lib\\Lib.csproj\" /></ItemGroup></Project>");
        W(@"Tests\Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup></Project>");
        W("Repo.sln", "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Lib\", \"Lib\\Lib.csproj\", \"{11111111-1111-1111-1111-111111111111}\"\nEndProject\n"
            + "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"App\", \"App\\App.csproj\", \"{22222222-2222-2222-2222-222222222222}\"\nEndProject\n");
        W("Repo.slnx", "<Solution><Project Path=\"Lib/Lib.csproj\" /><Project Path=\"Tests/Tests.csproj\" /></Solution>");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));                      // GitRoot only looks for .git
        var root = await _store.AddRootAsync(repo);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        string R(string p) => Path.Combine(repo, p);

        var plan = Assert.Single((await _store.GitPlanAsync(new[] { R("Lib") })).Repos);
        Assert.Equal(repo, plan.Repo);
        var cmds = plan.Steps.Select(s => s.Command).ToList();
        Assert.Equal(new[]
        {
            $"dotnet sln \"{R("Repo.sln")}\" remove \"{R(@"Lib\Lib.csproj")}\"",
            $"dotnet sln \"{R("Repo.slnx")}\" remove \"{R(@"Lib\Lib.csproj")}\"",
            $"dotnet remove \"{R(@"App\App.csproj")}\" reference \"{R(@"Lib\Lib.csproj")}\"",
            $"dotnet remove \"{R(@"Tests\Tests.csproj")}\" reference \"{R(@"Lib\Lib.csproj")}\"",
            $"git -C \"{repo}\" rm -r -- \"Lib\"",
        }.Order(), cmds.Take(5).Order());
        Assert.StartsWith("dotnet ", cmds[0]);                                        // edits first, then git rm, add, commit
        Assert.Equal($"git -C \"{repo}\" rm -r -- \"Lib\"", cmds[4]);
        Assert.StartsWith($"git -C \"{repo}\" add -- ", cmds[5]);
        Assert.Equal(new HashSet<string> { "\"App\\App.csproj\"", "\"Repo.sln\"", "\"Repo.slnx\"", "\"Tests\\Tests.csproj\"" },
            cmds[5][(cmds[5].IndexOf("-- ") + 3)..].Split(' ').ToHashSet());
        Assert.Equal($"git -C \"{repo}\" commit -m \"Remove Lib\"", cmds[6]);

        // removing the tests too: nothing edits the tests project any more, and the repository root itself is never planned
        var both = Assert.Single((await _store.GitPlanAsync(new[] { R("Lib"), R("Tests") })).Repos);
        Assert.DoesNotContain(both.Steps, s => s.Command.StartsWith($"dotnet remove \"{R(@"Tests\Tests.csproj")}\""));
        Assert.Contains(both.Steps, s => s.Command == $"dotnet sln \"{R("Repo.slnx")}\" remove \"{R(@"Tests\Tests.csproj")}\"");
        var whole = Assert.Single((await _store.GitPlanAsync(new[] { repo })).Repos);
        Assert.Empty(whole.Steps);
        Assert.Contains("is the repository itself", Assert.Single(whole.ByHand));
        Assert.Equal(new[] { Path.Combine(_dir, "notes-free") }, (await _store.GitPlanAsync(new[] { Path.Combine(_dir, "notes-free") })).NotInGit);
    }

    [Fact]
    public async Task Index_search_and_change_check()
    {
        var root = await _store.AddRootAsync(_dir);
        var first = await _store.ScanRootAsync(root, Array.Empty<string>());
        Assert.Equal(0, first.Changed);
        Assert.Equal(0, first.Removed);

        // 4c: misspelled search finds MeasurementUnits, says why.
        var hits = await _store.SearchAsync(new SearchQuery("measurment unit"));
        Assert.Contains(hits, h => h.Name == "MeasurementUnits" && h.Kind == "folder");
        Assert.All(hits, h => Assert.False(string.IsNullOrEmpty(h.Match)));

        // camelCase split: "convert pressure"
        Assert.Contains(await _store.SearchAsync(new SearchQuery("convrt presure")), h => h.Name == "ConvertPressure.cs");

        // 4c: facet filter narrows.
        var sheets = await _store.SearchAsync(new SearchQuery("pipeline integrity", Kind: "spreadsheet"));
        Assert.Single(sheets);
        Assert.Equal("Pipeline Integrity Summary.xlsx", sheets[0].Name);

        // 4f: bin inside a code project is not walked; tmp never indexed; Python env skipped.
        Assert.DoesNotContain(await _store.SearchAsync(new SearchQuery("measurement units dll")), h => h.Name.EndsWith(".dll"));
        Assert.DoesNotContain(await _store.SearchAsync(new SearchQuery("measurement units copy")), h => h.Path.Contains(@"\tmp\"));
        Assert.Empty(await _store.SearchAsync(new SearchQuery("module", Format: "Python")));

        // provisional scratch copy is indexed but labelled provisional, and can be excluded.
        var draft = await _store.SearchAsync(new SearchQuery("measurement units draft"));
        Assert.Contains(draft, h => h.Layer == "provisional");
        Assert.DoesNotContain(await _store.SearchAsync(new SearchQuery("measurement units draft", IncludeProvisional: false)),
            h => h.Layer == "provisional");

        // 4o (secrets half): listed by name, metadata only, restricted = secrets.
        var secret = Assert.Single(await _store.SearchAsync(new SearchQuery("appsettings production")));
        Assert.Equal("metadata", secret.Layer);
        Assert.Equal("secrets", secret.Restricted);

        // restricted suggestion by whole token, inherited by contents; "Standards" is not restricted.
        Assert.Equal("NDA", (await _store.SearchAsync(new SearchQuery("findings"))).Single().Restricted);
        Assert.Null((await _store.SearchAsync(new SearchQuery("units", Format: "Markdown"))).Single().Restricted);

        // Ruling A: gitignored non-build content is indexed as local-only; gitignored build output is not walked.
        var notes = Assert.Single(await _store.SearchAsync(new SearchQuery("pressure notes", Kind: "document")));
        Assert.True(notes.LocalOnly);
        Assert.False((await _store.SearchAsync(new SearchQuery("pressure tool", Kind: "code"))).Single(h => h.Name == "PressureTool.cs").LocalOnly);
        Assert.DoesNotContain(await _store.SearchAsync(new SearchQuery("pressure tool dll")), h => h.Name.EndsWith(".dll"));
        Assert.False((await _store.SearchAsync(new SearchQuery("inner helper"))).Single(h => h.Name == "InnerHelper.cs").LocalOnly);

        // Change check: nothing changed -> nothing written.
        var again = await _store.ScanRootAsync(root, Array.Empty<string>());
        Assert.Equal((0, 0, 0), (again.Added, again.Changed, again.Removed));

        // One file changed, one removed, one added.
        File.AppendAllText(Path.Combine(_dir, @"Reports\Pipeline Integrity Summary.docx"), "more");
        File.SetLastWriteTimeUtc(Path.Combine(_dir, @"Reports\Pipeline Integrity Summary.docx"), DateTime.UtcNow.AddMinutes(1));
        File.Delete(Path.Combine(_dir, @"Standards\units.md"));
        File.WriteAllText(Path.Combine(_dir, @"Reports\New Analysis.pdf"), "x");
        var third = await _store.ScanRootAsync(root, Array.Empty<string>());
        Assert.Equal(1, third.Added);                 // the new pdf
        Assert.Equal(1, third.Removed);               // units.md
        Assert.Equal(1, third.Changed);               // the docx only (folders count by existence)
        Assert.Contains(await _store.SearchAsync(new SearchQuery("new analysis")), h => h.Name == "New Analysis.pdf");
    }

    /// <summary>Phase 2 (read-only clean-up): acceptance 4a (without master marks), 4b, 4m; folder overlaps; stale scratch.</summary>
    [Fact]
    public async Task Clean_house()
    {
        var prim = Path.Combine(_dir, "ch-primary");
        var bk = Path.Combine(_dir, "ch-backup");
        void W(string root, string rel, string text, DateTime? mtime = null)
        {
            var p = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
            if (mtime != null) File.SetLastWriteTimeUtc(p, mtime.Value);
        }
        var report = "Integrity report body " + new string('r', 300_000);      // > 128 KB: exercises the full-hash stage
        W(prim, @"Reports\Integrity Report.docx", report, DateTime.UtcNow.AddDays(-2));
        W(prim, @"Archive\Integrity Report.docx", report, DateTime.UtcNow.AddDays(-5));
        W(prim, @"tmp\Integrity Report.docx", report);                         // never indexed
        W(prim, @"scratch\Integrity Report.docx", report);                     // provisional: promoted, not a duplicate
        W(prim, @"Old\Integrity Report.docx", "a different revision");          // 4b: same name, different content
        W(prim, @"Tool\src\Calc.cs", "class Calc { }");                        // whole-tree copy below
        W(prim, @"Tool\src\Units.cs", "class Units { }");
        W(prim, @"Tool - Copy\src\Calc.cs", "class Calc { }");
        W(prim, @"Tool - Copy\src\Units.cs", "class Units { }");
        W(prim, @"OldScratch\scratch\idea.md", "old idea", DateTime.UtcNow.AddDays(-90));   // stale scratch
        W(bk, @"Reports\Integrity Report.docx", report);                       // backup copy of a primary file
        W(bk, @"Lost\Field Notes 2019.docx", "only here");                     // 4m: only on backup

        var pr = await _store.AddRootAsync(prim);
        var br = await _store.AddRootAsync(bk, role: "backup");
        Assert.Equal("backup", br.Role);
        await _store.ScanRootAsync(pr, new[] { bk });
        await _store.ScanRootAsync(br, new[] { prim });
        var h = await _store.FingerprintAsync();
        Assert.True(h.FullHashed >= 3, $"full hashed {h.FullHashed}");
        Assert.Equal(0, h.Errors);

        // 4a: the duplicates list holds the two ordinary copies only (no tmp, no scratch, no backup); repo/recency order.
        var d = await _store.DupesAsync(under: prim);
        var g = Assert.Single(d.Items, x => x.Name == "Integrity Report.docx");
        Assert.Equal(2, g.Copies);
        Assert.Equal(Path.Combine(prim, @"Reports\Integrity Report.docx"), g.Keep);       // most recently changed first
        Assert.DoesNotContain(g.Locations, l => l.Path.Contains(@"\scratch\") || l.Path.StartsWith(bk));

        // 4a/4b: the family has two members (never merged); scratch and backup copies are listed apart.
        var fam = await _store.FamilyAsync("Integrity Report.docx");
        Assert.Equal(2, fam.Contents);
        Assert.Equal(2, fam.Members.Single(m => m.Locations.Count == 2).Locations.Count);
        Assert.Contains(fam.OtherLocations, l => l.Note == "scratch (provisional)");
        Assert.Contains(fam.OtherLocations, l => l.Note == "backup copy");

        // Promoted scratch is hidden from search; backup copies are hidden unless asked for.
        var s = await _store.SearchAsync(new SearchQuery("integrity report", Root: prim));
        Assert.DoesNotContain(s, x => x.Layer == "provisional");
        Assert.Equal(2, s.Single().Contents);
        Assert.DoesNotContain(await _store.SearchAsync(new SearchQuery("field notes")), x => x.Path.StartsWith(bk));
        Assert.Contains(await _store.SearchAsync(new SearchQuery("field notes", IncludeBackup: true)), x => x.OnBackup);

        // 4m: only-on-backup lists the lost file, not the backup copy of a primary file.
        var b = await _store.OnlyOnBackupAsync(under: bk);
        Assert.Contains(b.Groups, x => x.Path == Path.Combine(bk, "Lost"));
        Assert.DoesNotContain(b.Groups, x => x.Path == Path.Combine(bk, "Reports"));

        // Whole-tree copy rolls up to the two folders.
        var o = await _store.FolderOverlapsAsync();
        var tool = Assert.Single(o, x => x.A.EndsWith(@"\Tool") && x.B.EndsWith(@"\Tool - Copy"));
        Assert.Equal((2, 2, 100.0, 100.0), (tool.SharedFilesA, tool.SharedFilesB, tool.CoveredA, tool.CoveredB));

        // Stale scratch: listed for clean-up, out of default search, still found with an explicit filter.
        Assert.Contains(await _store.StaleScratchAsync(), x => x.Folder.EndsWith(@"OldScratch\scratch"));
        Assert.Empty(await _store.SearchAsync(new SearchQuery("idea", Root: prim)));
        Assert.Single(await _store.SearchAsync(new SearchQuery("idea", Root: prim, Layer: "provisional")));

        // A changed file loses its fingerprint until re-hashed.
        File.AppendAllText(Path.Combine(prim, @"Archive\Integrity Report.docx"), "edit");
        await _store.ScanRootAsync(pr, new[] { bk });
        Assert.DoesNotContain((await _store.DupesAsync(under: prim)).Items, x => x.Name == "Integrity Report.docx");
    }

    /// <summary>owner 2026-11-28: browse by filters only, build output hidden, ignore rules, recycling verified duplicates.</summary>
    [Fact]
    public async Task Clean_up_actions()
    {
        var prim = Path.Combine(_dir, "ca");
        void W(string rel, string text)
        {
            var p = Path.Combine(prim, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
        }
        W(@"A\report.pdf", "same report");
        W(@"B\report.pdf", "same report");
        W(@"C\report.pdf", "same report");
        W(@"Logs1\run.log", "same log");
        W(@"Logs2\run.log", "same log");
        W(@"Loose\Helper.cs", "class Helper { }");
        W(@"Repo\.gitignore", "publish/\n");
        W(@"Repo\Repo.csproj", "<Project />");
        W(@"Repo\src\Helper.cs", "class Helper { }");                       // tracked in a repository
        W(@"Repo\publish\x64\lib.pdb", "symbols");                          // build output (gitignored publish)
        W(@"Repo\publish\arm64\lib.pdb", "symbols");
        var init = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", new[] { "-C", Path.Combine(prim, "Repo"), "init", "-q" })
            { UseShellExecute = false, CreateNoWindow = true })!;
        await init.WaitForExitAsync();
        var root = await _store.AddRootAsync(prim);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        await _store.FingerprintAsync();

        // Browse: no name words, filters only.
        var docs = await _store.SearchAsync(new SearchQuery("", Kind: "document", Root: prim));
        var rep = Assert.Single(docs, h => h.Name == "report.pdf");
        Assert.Equal(3, rep.Locations);
        Assert.Contains(await _store.SearchAsync(new SearchQuery("  ", Format: "C#", Root: prim)), h => h.Name == "Helper.cs");

        // Build output is hidden by default and shown on request, marked.
        DupeFilter F(bool build = true, bool ign = false) => new(Under: prim, HideBuild: build, ShowIgnored: ign);
        var d = await _store.DupesAsync(F());
        Assert.DoesNotContain(d.Items, g => g.Name == "lib.pdb");
        Assert.All(Assert.Single((await _store.DupesAsync(F(build: false))).Items, g => g.Name == "lib.pdb").Locations,
            l => Assert.Equal("build output", l.Note));

        // Ignore rules: a set (content), a folder, a name pattern; shown again on request; removable.
        var repFp = d.Items.Single(g => g.Name == "report.pdf").Fp;
        // The clean-up totals are stored by the fingerprint pass and never served stale: an ignore rule drops them.
        static int Groups(System.Text.Json.JsonElement s) => s.GetProperty("duplicates").GetProperty("groups").GetInt32();
        var before = await _store.CleanupSummaryAsync();
        Assert.Equal(before.GetProperty("computedAt").GetDateTime(), (await _store.CleanupSummaryAsync()).GetProperty("computedAt").GetDateTime());
        await _store.AddIgnoreAsync("content", repFp, "reference copies");
        Assert.Equal(Groups(before) - 1, Groups(await _store.CleanupSummaryAsync()));
        Assert.DoesNotContain((await _store.DupesAsync(F())).Items, g => g.Name == "report.pdf");
        Assert.True((await _store.DupesAsync(F(ign: true))).Items.Single(g => g.Name == "report.pdf").Ignored);
        await _store.AddIgnoreAsync("folder", Path.Combine(prim, "Logs2") + "\\");
        Assert.DoesNotContain((await _store.DupesAsync(F())).Items, g => g.Name == "run.log");
        foreach (var r in await _store.ListIgnoresAsync()) Assert.True(await _store.RemoveIgnoreAsync(r.Id));
        await _store.AddIgnoreAsync("name", "*.LOG");
        Assert.DoesNotContain((await _store.DupesAsync(F())).Items, g => g.Name == "run.log");
        Assert.Contains((await _store.DupesAsync(F())).Items, g => g.Name == "report.pdf");
        Assert.Throws<ArgumentException>(() => CatalogStore.NormIgnore("folder", "relative\\path"));

        // Recycle (fake bin: delete). Asking for every copy recycles none: a keeper must remain outside the request.
        var recycled = new List<string>();
        string? Bin(string p) { recycled.Add(p); File.Delete(p); return null; }
        string P(string rel) => Path.Combine(prim, rel);
        var all = await _store.RecycleDuplicatesAsync(new[] { P(@"A\report.pdf"), P(@"B\report.pdf"), P(@"C\report.pdf") }, Bin);
        Assert.All(all, r => Assert.False(r.Ok));
        Assert.Empty(recycled);

        // A changed copy is refused; two of three go, the third is the proved keeper; then the last copy is refused.
        File.SetLastWriteTimeUtc(P(@"C\report.pdf"), DateTime.UtcNow.AddMinutes(5));
        Assert.Contains("changed", (await _store.RecycleDuplicatesAsync(new[] { P(@"C\report.pdf") }, Bin)).Single().Message);
        await _store.ScanRootAsync(root, Array.Empty<string>());
        await _store.FingerprintAsync();
        var two = await _store.RecycleDuplicatesAsync(new[] { P(@"B\report.pdf"), P(@"C\report.pdf") }, Bin);
        Assert.All(two, r => { Assert.True(r.Ok, r.Message); Assert.Equal(P(@"A\report.pdf"), r.Kept); });
        Assert.True(File.Exists(P(@"A\report.pdf")));
        var after = await _store.DupesAsync(F());
        Assert.DoesNotContain(after.Items, g => g.Name == "report.pdf");
        Assert.Equal(after.Groups, Groups(await _store.CleanupSummaryAsync()));    // recomputed after the recycle
        var last = Assert.Single(await _store.RecycleDuplicatesAsync(new[] { P(@"A\report.pdf") }, Bin));
        Assert.False(last.Ok);
        Assert.True(File.Exists(P(@"A\report.pdf")));

        // Tracked in a repository: refused (git owns it); the loose copy may go, keeping the tracked one.
        Assert.Contains("git", (await _store.RecycleDuplicatesAsync(new[] { P(@"Repo\src\Helper.cs") }, Bin)).Single().Message);
        var loose = Assert.Single(await _store.RecycleDuplicatesAsync(new[] { P(@"Loose\Helper.cs") }, Bin));
        Assert.True(loose.Ok, loose.Message);
        Assert.Equal(P(@"Repo\src\Helper.cs"), loose.Kept);
        Assert.Equal(3, recycled.Count);
    }
}
