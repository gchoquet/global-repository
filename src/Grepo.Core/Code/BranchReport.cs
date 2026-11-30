using System.Diagnostics;
using System.Globalization;

namespace Grepo.Core.Code;

public sealed record BranchState(string Name, string Tip, string? Upstream, int AheadOfBase, int AheadOfUpstream, bool Merged,
    DateTime? LastCommit, string? Worktree, string Action, string Severity);

public sealed record RepoBranches(string Repo, string? Base, string? Current, int Uncommitted, bool HasRemote,
    IReadOnlyList<BranchState> Branches, IReadOnlyList<string> RepoActions, string? Err);

/// <summary>
/// Unmerged branches and work that exists only on this machine, with a recommended action each (owner 2026-11-29: "we
/// also have the problems of branches that don't get pulled back to the master"). Read-only git: for-each-ref, rev-list,
/// status, worktree list; grepo never deletes, pushes or merges. The vocabulary follows the owner's own repo-hygiene plan
/// (WebPortal docs/plans/repo-hygiene-cleanup-plan.md): a branch fully merged into the base is safe to delete ("nothing is
/// lost"); unmerged work is landed or deleted on purpose; a branch checked out in a worktree needs the worktree removed
/// first. Severity: "risk" (commits only on this machine), "review", "tidy" (safe clean-up), "ok".
/// </summary>
public static class BranchReport
{
    public const int StaleDays = 30;

    public static RepoBranches For(string repo)
    {
        try
        {
            if (!Directory.Exists(Path.Combine(repo, ".git"))) return new RepoBranches(repo, null, null, 0, false, [], [], "not a git repository (no .git folder)");
            // Four git processes per repository (each start costs 0.5-1.5 s here); everything else from the .git files.
            bool hasRemote = HasRemote(repo);
            var current = GitHead.Read(repo).Branch ?? "HEAD";
            // call 1: local branches, and which base candidates exist (origin's default, origin/main|master, main|master)
            var refs = Git(repo, "for-each-ref", "--format=%(refname)%09%(objectname:short)%09%(upstream:short)%09%(upstream:track,nobracket)%09%(committerdate:iso-strict)%09%(symref:short)",
                    "refs/heads/", "refs/remotes/origin/HEAD", "refs/remotes/origin/main", "refs/remotes/origin/master")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t')).Where(p => p.Length >= 6).ToList();
            var remoteRefs = refs.Where(p => p[0].StartsWith("refs/remotes/", StringComparison.Ordinal)).ToDictionary(p => p[0], p => p[5]);
            var locals = refs.Where(p => p[0].StartsWith("refs/heads/", StringComparison.Ordinal)).ToList();
            string? baseRef = remoteRefs.GetValueOrDefault("refs/remotes/origin/HEAD") is { Length: > 0 } oh ? oh
                : remoteRefs.ContainsKey("refs/remotes/origin/main") ? "origin/main"
                : remoteRefs.ContainsKey("refs/remotes/origin/master") ? "origin/master"
                : locals.Any(p => p[0] == "refs/heads/main") ? "main"
                : locals.Any(p => p[0] == "refs/heads/master") ? "master"
                : current == "HEAD" ? null : current;
            var baseLocal = baseRef?.StartsWith("origin/", StringComparison.Ordinal) == true ? baseRef[7..] : baseRef;

            // call 2: commits each branch has that the base does not (0 = fully merged), in one pass
            var ahead = new Dictionary<string, int>(StringComparer.Ordinal);
            if (baseRef != null)
                foreach (var l in Git(repo, "for-each-ref", $"--format=%(refname:short)%09%(ahead-behind:{baseRef})", "refs/heads/").Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    if (l.Split('\t') is [var n, var ab] && ab.Split(' ') is [var a, _] && int.TryParse(a, out var k)) ahead[n] = k;
            // call 3: uncommitted work (tracked changes and new files) on the checked-out branch
            var uncommitted = Git(repo, "status", "--porcelain=v1", "--untracked-files=normal").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            // call 4: worktrees (a branch checked out in one cannot be deleted until it is removed)
            var (worktrees, prunable) = Worktrees(repo);

            var branches = new List<BranchState>();
            foreach (var p in locals)
            {
                var name = p[0]["refs/heads/".Length..];
                var (tip, upstream, track) = (p[1], p[2].Length > 0 ? p[2] : null, p[3]);
                DateTime? last = DateTime.TryParse(p[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : null;
                int aheadUp = TrackCount(track, "ahead");
                int aheadBase = ahead.GetValueOrDefault(name);
                bool isMerged = baseRef != null && aheadBase == 0;
                var wt = worktrees.GetValueOrDefault(name);
                var (action, severity) = Recommend(name, baseLocal, baseRef, current, upstream, hasRemote, aheadBase, aheadUp, isMerged, last, wt, track.Contains("gone"));
                branches.Add(new BranchState(name, tip, upstream, aheadBase, aheadUp, isMerged, last, wt, action, severity));
            }

            var repoActions = new List<string>();
            if (!hasRemote) repoActions.Add("risk: no remote; nothing in this repository is backed up off this machine (add a remote and push)");
            if (uncommitted > 0) repoActions.Add($"review: {uncommitted} uncommitted change{(uncommitted == 1 ? "" : "s")} on {current} (commit them, or discard on purpose)");
            if (prunable > 0) repoActions.Add($"tidy: {prunable} worktree record{(prunable == 1 ? "" : "s")} whose folder is gone (git worktree prune)");
            var order = new Dictionary<string, int> { ["risk"] = 0, ["review"] = 1, ["tidy"] = 2, ["ok"] = 3 };
            return new RepoBranches(repo, baseRef, current, uncommitted, hasRemote,
                branches.OrderBy(b => order[b.Severity]).ThenByDescending(b => b.AheadOfBase).ThenBy(b => b.Name).ToList(), repoActions, null);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return new RepoBranches(repo, null, null, 0, false, [], [], "git: " + e.Message);
        }
    }

    /// <summary>The recommended action for one branch, and how urgent it is.</summary>
    public static (string Action, string Severity) Recommend(string name, string? baseLocal, string? baseRef, string current, string? upstream,
        bool hasRemote, int aheadOfBase, int aheadOfUpstream, bool merged, DateTime? last, string? worktree, bool upstreamGone, DateTime? now = null)
    {
        var today = now ?? DateTime.UtcNow;
        bool stale = last is { } l && (today - l.ToUniversalTime()).TotalDays > StaleDays;
        string since = last is { } s ? $" (last commit {s:yyyy-MM-dd})" : "";
        string unpinned = worktree != null ? $"remove its worktree ({worktree}), then " : "";
        if (name == baseLocal)
        {
            // the base branch itself: its commits that the remote copy lacks exist only here
            int unpushed = baseRef != baseLocal ? aheadOfBase : aheadOfUpstream;
            if (unpushed > 0) return ($"push: {Commits(unpushed)} on {name} {Exist(unpushed)} only on this machine", "risk");
            if (baseRef == baseLocal && hasRemote && upstream == null) return ($"push: {name} has never been pushed to its remote", "risk");
            return (hasRemote ? "ok (base branch)" : "ok (base branch; no remote: see the repository actions)", "ok");
        }
        if (merged)
            return name == current
                ? ($"switch to {baseLocal} and delete {name}: fully merged into {baseRef}, nothing is lost", "tidy")
                : ($"{unpinned}delete: fully merged into {baseRef}, nothing is lost", "tidy");
        string notInBase = $"{Commits(aheadOfBase)} not in {baseRef}";
        if (upstream == null || upstreamGone)
            return ($"push or land: {notInBase}, only on this machine{(upstreamGone ? " (its remote branch was deleted)" : "")}{since}; " +
                    (stale ? "stale: land it, or delete it on purpose" : "push it, then merge or open a PR"), "risk");
        if (aheadOfUpstream > 0)
            return ($"push: {Commits(aheadOfUpstream)} not pushed ({notInBase}){since}; then land it, or delete it on purpose", "risk");
        return stale
            ? ($"review: {notInBase}, pushed, untouched{since}; land it, or {unpinned}delete it if abandoned", "review")
            : ($"land: {notInBase}, pushed{since}; merge or open a PR, or {unpinned}delete it if abandoned", "review");
    }

    private static string Commits(int n) => n == 1 ? "1 commit" : $"{n} commits";
    private static string Exist(int n) => n == 1 ? "exists" : "exist";

    /// <summary>A remote is configured ([remote "..."] in .git/config), pushed to or not.</summary>
    private static bool HasRemote(string repo)
    {
        try { return File.ReadLines(Path.Combine(repo, ".git", "config")).Any(l => l.TrimStart().StartsWith("[remote ", StringComparison.Ordinal)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static int TrackCount(string track, string word)
    {
        // "ahead 3, behind 1" | "ahead 2" | "gone" | ""
        foreach (var part in track.Split(',', StringSplitOptions.TrimEntries))
            if (part.StartsWith(word + " ", StringComparison.Ordinal) && int.TryParse(part[(word.Length + 1)..], out var n)) return n;
        return 0;
    }

    /// <summary>Branch → the worktree folder it is checked out in (other than the main one), and records whose folder is gone.</summary>
    private static (Dictionary<string, string> ByBranch, int Prunable) Worktrees(string repo)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string? path = null;
        bool first = true;
        int prunable = 0;
        foreach (var line in Git(repo, "worktree", "list", "--porcelain").Split('\n'))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal)) path = line[9..].Trim().Replace('/', '\\');
            else if (line.StartsWith("prunable", StringComparison.Ordinal)) prunable++;
            else if (line.StartsWith("branch refs/heads/", StringComparison.Ordinal) && path != null)
            {
                if (!first) map[line[18..].Trim()] = path;
            }
            else if (line.Length == 0 && path != null) first = false;
        }
        return (map, prunable);
    }

    private static string Git(string repo, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(repo);
        psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("core.quotepath=off");
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";                  // read-only: never take the index lock for a status refresh
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start git");
        p.StandardError.ReadToEndAsync();
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return o.Replace("\r", "");
    }
}
