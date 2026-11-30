using System.Text.RegularExpressions;
using Npgsql;

namespace Grepo.Core.Store;

/// <summary>One command of a git plan and why it is there.</summary>
public sealed record GitStep(string Command, string Why);

/// <summary>The steps for one repository, in the order to run them, and what needs a person (no exact command).</summary>
public sealed record GitRepoPlan(string Repo, IReadOnlyList<GitStep> Steps, IReadOnlyList<string> ByHand);

/// <summary>The exact git plan for removing git-tracked items; <see cref="NotInGit"/>: items no repository tracks.</summary>
public sealed record GitPlan(IReadOnlyList<GitRepoPlan> Repos, IReadOnlyList<string> NotInGit);

/// <summary>
/// The exact git plan (owner 2026-11-30, roadmap phase 6 "next for the family tree" item 3). grepo never recycles files
/// git manages and never runs git itself; for those it writes the commands, in order and copyable: first the edits that
/// keep what stays building (`dotnet remove … reference …` in every project that references a removed project,
/// `dotnet sln … remove …` in every solution that lists one, in this repository and in others), then `git rm`, then
/// staging the edited files and the commit, one per repository. What has no exact command (a DLL built in a removed
/// project and referenced by HintPath) is listed to do by hand.
/// </summary>
public sealed partial class CatalogStore
{
    private static readonly Regex SlnProject = new(@"^Project\(""[^""]*""\)\s*=\s*""[^""]*""\s*,\s*""([^""]+\.(?:cs|vb|fs)proj)""", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex SlnxProject = new(@"<Project\s+Path\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The folder holding <c>.git</c> (a folder, or a file for a linked worktree) at or above the path.</summary>
    public static string? GitRoot(string path)
    {
        for (var d = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path).Directory; d != null; d = d.Parent)
        {
            var g = System.IO.Path.Combine(d.FullName, ".git");
            if (Directory.Exists(g) || File.Exists(g)) return d.FullName.TrimEnd('\\');
        }
        return null;
    }

    private static string Q(string s) => "\"" + s + "\"";

    /// <summary>The projects a solution file lists (full paths).</summary>
    public static IEnumerable<string> SolutionProjects(string solution, string text)
    {
        var dir = System.IO.Path.GetDirectoryName(solution)!;
        var rx = solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? SlnxProject : SlnProject;
        foreach (Match m in rx.Matches(text))
            yield return System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, m.Groups[1].Value.Replace('/', '\\')));
    }

    public async Task<GitPlan> GitPlanAsync(IEnumerable<string> selection)
    {
        var sel = Normalise(selection);
        var notInGit = new List<string>();
        var plans = new Dictionary<string, (List<GitStep> Edits, List<GitStep> Removes, List<string> Edited, List<string> Names, List<string> ByHand)>(StringComparer.OrdinalIgnoreCase);
        (List<GitStep> Edits, List<GitStep> Removes, List<string> Edited, List<string> Names, List<string> ByHand) For(string repo) =>
            plans.TryGetValue(repo, out var p) ? p : plans[repo] = (new(), new(), new(), new(), new());

        await using var c = await _ds.OpenConnectionAsync();
        async Task<List<string>> FilesIn(string repo, string exts)
        {
            var list = new List<string>();
            await using var cmd = new NpgsqlCommand($@"select path from entry where not is_dir and lower(ext) in ({exts})
  and starts_with(lower(path), lower(@r) || '\') and path !~* '\\(bin|obj|node_modules|\.git)\\'", c);
            cmd.Parameters.AddWithValue("r", repo);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) list.Add(r.GetString(0));
            return list;
        }
        static string? Read(string f) { try { return File.ReadAllText(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } }
        bool Going(string p) => sel.Any(s => Under(p, s));

        foreach (var repo in sel.Select(p => (Path: p, Repo: GitRoot(p))).GroupBy(x => x.Repo ?? "", StringComparer.OrdinalIgnoreCase))
        {
            if (repo.Key == "") { notInGit.AddRange(repo.Select(x => x.Path)); continue; }
            var plan = For(repo.Key);
            foreach (var (p, _) in repo)
            {
                if (p.Equals(repo.Key, StringComparison.OrdinalIgnoreCase))
                {
                    plan.ByHand.Add($"{p} is the repository itself: check `grepo branches` for unpushed work, then delete the folder by hand");
                    continue;
                }
                var rel = System.IO.Path.GetRelativePath(repo.Key, p);
                plan.Removes.Add(new GitStep($"git -C {Q(repo.Key)} rm -r -- {Q(rel)}", $"removes {rel} from the repository (history keeps it)"));
                plan.Names.Add(System.IO.Path.GetFileName(p));
            }

            // the projects going, and who still refers to them: this repository's projects and solutions
            var projects = await FilesIn(repo.Key, "'.csproj', '.vbproj', '.fsproj'");
            var removed = projects.Where(Going).ToList();
            if (removed.Count == 0) continue;
            var removedSet = new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase);
            foreach (var sln in await FilesIn(repo.Key, "'.sln', '.slnx'"))
            {
                if (Going(sln) || Read(sln) is not { } text) continue;
                foreach (var proj in SolutionProjects(sln, text).Where(removedSet.Contains).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    plan.Edits.Add(new GitStep($"dotnet sln {Q(sln)} remove {Q(proj)}", $"{System.IO.Path.GetFileName(sln)} lists {System.IO.Path.GetFileName(proj)}"));
                    if (!plan.Edited.Contains(sln, StringComparer.OrdinalIgnoreCase)) plan.Edited.Add(sln);
                }
            }
            var referrers = projects.Where(q => !Going(q)).Select(q => (Repo: repo.Key, Project: q)).ToList();

            // projects in other repositories that use this one (the code edges say which to read)
            await using (var cmd = new NpgsqlCommand(@"
select distinct e.evidence from code_edge e join code_repo tr on tr.id = e.to_repo join code_repo fr on fr.id = e.from_repo
where (lower(tr.path) = lower(@r) or starts_with(lower(tr.path), lower(@r) || '\') or starts_with(lower(@r), lower(tr.path) || '\')) and fr.id <> tr.id", c))
            {
                cmd.Parameters.AddWithValue("r", repo.Key);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    if (r.GetString(0) is var q && !Going(q) && GitRoot(q) is { } other && !other.Equals(repo.Key, StringComparison.OrdinalIgnoreCase))
                        referrers.Add((other, q));
            }
            foreach (var (qRepo, q) in referrers.Distinct())
            {
                if (Read(q) is not { } text) continue;
                var dir = System.IO.Path.GetDirectoryName(q)!;
                string Full(string s) => System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, s.Trim().Replace('/', '\\')));
                var target = For(qRepo);
                foreach (Match m in ProjectRef.Matches(text))
                    if (Full(m.Groups[1].Value) is var t && removedSet.Contains(t))
                    {
                        target.Edits.Add(new GitStep($"dotnet remove {Q(q)} reference {Q(t)}",
                            $"{System.IO.Path.GetFileName(q)} references {System.IO.Path.GetFileName(t)}" + (qRepo.Equals(repo.Key, StringComparison.OrdinalIgnoreCase) ? "" : " (another repository)")
                            + ": its code that uses it must change too (see the breaks)"));
                        if (!target.Edited.Contains(q, StringComparer.OrdinalIgnoreCase)) target.Edited.Add(q);
                    }
                foreach (Match m in HintPathRx.Matches(text))
                    if (Full(m.Groups[1].Value) is var t && Going(t))
                        target.ByHand.Add($"{q} uses {System.IO.Path.GetFileName(t)}, built in what is removed (HintPath): point it at a replacement or remove the reference by hand");
            }
        }

        var result = new List<GitRepoPlan>();
        foreach (var (repo, p) in plans.OrderBy(x => x.Value.Removes.Count == 0).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var steps = new List<GitStep>(p.Edits);
            steps.AddRange(p.Removes);
            if (p.Edited.Count > 0)
                steps.Add(new GitStep($"git -C {Q(repo)} add -- {string.Join(" ", p.Edited.Select(f => Q(System.IO.Path.GetRelativePath(repo, f))))}", "stages the edited project and solution files"));
            if (steps.Count > 0)
            {
                var msg = p.Names.Count > 0 ? "Remove " + string.Join(", ", p.Names) : "Drop references to removed projects";
                steps.Add(new GitStep($"git -C {Q(repo)} commit -m {Q(msg)}", "one commit for this repository (check `git status` first: nothing else should be staged)"));
            }
            if (steps.Count > 0 || p.ByHand.Count > 0) result.Add(new GitRepoPlan(repo, steps, p.ByHand));
        }
        return new GitPlan(result, notInGit);
    }
}
