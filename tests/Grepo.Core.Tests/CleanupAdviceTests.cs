using Grepo.Core.Code;
using Grepo.Core.Store;

namespace Grepo.Core.Tests;

/// <summary>Phase 5b: recommended actions for branches and leftover folders (pure rules).</summary>
public class CleanupAdviceTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    private static (string Action, string Severity) B(string name, bool merged = false, int ahead = 0, int aheadUp = 0, string? upstream = "origin/x",
        string? worktree = null, int ageDays = 1, bool gone = false, string baseRef = "origin/main", bool hasRemote = true, string current = "main") =>
        BranchReport.Recommend(name, baseRef.Replace("origin/", ""), baseRef, current, upstream, hasRemote, ahead, aheadUp, merged,
            Now.AddDays(-ageDays), worktree, gone, Now);

    [Fact]
    public void Merged_branches_are_safe_to_delete_and_worktrees_come_first()
    {
        Assert.Equal(("delete: fully merged into origin/main, nothing is lost", "tidy"), B("feat-a", merged: true));
        Assert.StartsWith("remove its worktree (D:\\wt), then delete", B("feat-b", merged: true, worktree: "D:\\wt").Action);
        Assert.StartsWith("switch to main and delete feat-c", B("feat-c", merged: true, current: "feat-c").Action);
    }

    [Fact]
    public void Work_only_on_this_machine_is_a_risk()
    {
        var local = B("feat-d", ahead: 3, upstream: null);
        Assert.Equal("risk", local.Severity);
        Assert.Contains("3 commits not in origin/main, only on this machine", local.Action);
        Assert.Contains("(its remote branch was deleted)", B("feat-e", ahead: 1, gone: true).Action);
        Assert.Equal(("push: 2 commits not pushed (5 commits not in origin/main) (last commit 2026-11-28); then land it, or delete it on purpose", "risk"),
            B("feat-f", ahead: 5, aheadUp: 2));
        Assert.Equal(("push: 4 commits on main exist only on this machine", "risk"), B("main", ahead: 4));
        Assert.Equal(("push: main has never been pushed to its remote", "risk"), B("main", baseRef: "main", upstream: null));
        Assert.Equal("ok", B("main", baseRef: "main", upstream: null, hasRemote: false).Severity);
    }

    [Fact]
    public void Pushed_unmerged_work_is_landed_or_reviewed_when_stale()
    {
        Assert.StartsWith("land: 2 commits not in origin/main, pushed", B("feat-g", ahead: 2).Action);
        var stale = B("feat-h", ahead: 2, ageDays: 90);
        Assert.Equal("review", stale.Severity);
        Assert.Contains("untouched", stale.Action);
    }

    private static (string Verdict, string Action) L(int files = 3, int unique = 0, int refs = 0, int ageDays = 30, string kind = "leftover name",
        string folder = "D:\\x\\proj-old", string[]? repos = null, string? owner = null, int? deleteInDays = null) =>
        CatalogStore.LeftoverVerdict(folder, kind, files, unique, new[] { "a.txt", "b.txt" }, refs, refs > 0 ? "D:\\y\\run.ps1" : null,
            repos ?? Array.Empty<string>(), Now.AddDays(-ageDays), owner, owner != null ? "spike" : null,
            deleteInDays is int d ? Now.AddDays(d) : null, Now);

    [Fact]
    public void Leftover_verdicts_follow_the_evidence()
    {
        Assert.Equal("recycle", L().Verdict);                                     // nothing unique, quiet, unreferenced
        Assert.Equal("keep", L(refs: 2).Verdict);                                  // something points into it
        Assert.Contains("D:\\y\\run.ps1", L(refs: 2).Action);
        Assert.Equal("keep", L(ageDays: 1).Verdict);                               // in use
        Assert.Equal("review", L(ageDays: 3).Verdict);                             // nothing unique, not yet quiet a week
        Assert.Equal("review", L(unique: 2).Verdict);
        Assert.Contains("2 files exist nowhere else (e.g. a.txt, b.txt", L(unique: 2).Action);
        Assert.Contains("1 file exists nowhere else", L(unique: 1).Action);
        Assert.Equal("review", L(repos: new[] { "D:\\x\\proj-old" }).Verdict);    // a repository: check branches first
        Assert.Equal("review", L(kind: "scratch area", folder: "D:\\p\\.scratch").Verdict);   // another session's area
        Assert.Contains("ask its owner", L(kind: "scratch area", folder: "D:\\p\\.scratch").Action);
    }

    [Fact]
    public void An_owner_marker_decides_when_it_can_go()
    {
        Assert.Equal("keep", L(unique: 5, owner: "agent run 42", deleteInDays: 3).Verdict);
        var due = L(unique: 5, owner: "agent run 42", deleteInDays: -1);
        Assert.Equal("recycle", due.Verdict);
        Assert.Contains("declared it disposable", due.Action);
        Assert.Contains("(agent run 42: spike)", due.Action);
    }

    [Theory]
    [InlineData(@"ConformCore\tests\bin\Debug\net8.0\X.dll", true)]
    [InlineData(@".pio\build\firmware.bin", true)]
    [InlineData(@"src\main.cpp", false)]
    [InlineData(@"bin", false)]                                                    // a file named bin, not a folder
    public void Build_output_is_regenerable(string relative, bool regenerable) => Assert.Equal(regenerable, CatalogStore.Regenerable(relative));

    [Fact]
    public void Scratch_marker_is_read()
    {
        var dir = Path.Combine(Path.GetTempPath(), "grepo-mk-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, ".grepo-scratch"), "owner: agent run 2026-11-28\npurpose: QA worktree copy\ndelete after: 2026-12-15\n");
            var (owner, purpose, after) = CatalogStore.ReadScratchMarker(dir);
            Assert.Equal(("agent run 2026-11-28", "QA worktree copy"), (owner, purpose));
            Assert.Equal(new DateTime(2026, 12, 15), after!.Value.ToLocalTime().Date);
        }
        finally { Directory.Delete(dir, true); }
    }
}
