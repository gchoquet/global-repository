namespace Grepo.Core.Code;

/// <summary>
/// The commit a repository's HEAD points to, read from the .git files directly (no process: the query-time staleness
/// check of spec 3e trigger 3 runs on every agent query and must cost microseconds, not a git launch).
/// </summary>
public static class GitHead
{
    public sealed record Head(string? Commit, string? Branch);

    /// <summary>True when the folder is a linked worktree (".git" is a file): a checkout of another repository's branch.</summary>
    public static bool IsWorktree(string repo) => File.Exists(Path.Combine(repo, ".git"));

    public static bool IsRepo(string repo) => Directory.Exists(Path.Combine(repo, ".git"));

    /// <summary>
    /// The main repository of a linked worktree: its ".git" file says "gitdir: &lt;main&gt;/.git/worktrees/&lt;name&gt;".
    /// Null for anything else, a submodule included (its gitdir is under ".git/modules/": part of its repository).
    /// </summary>
    public static string? WorktreeMain(string dir)
    {
        try
        {
            var f = Path.Combine(dir, ".git");
            if (!File.Exists(f)) return null;
            var line = File.ReadLines(f).FirstOrDefault()?.Trim();
            if (line == null || !line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase)) return null;
            var gitdir = line[7..].Trim().Replace('/', Path.DirectorySeparatorChar);
            if (!Path.IsPathRooted(gitdir)) gitdir = Path.GetFullPath(Path.Combine(dir, gitdir));
            var marker = Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar + "worktrees" + Path.DirectorySeparatorChar;
            int at = gitdir.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            return at > 0 ? gitdir[..at] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>
    /// A path inside a linked worktree, as the same path in its main repository (a `from` inside a worktree asks about
    /// the main repository's code); the path unchanged otherwise.
    /// </summary>
    public static string MapWorktree(string path)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            for (var d = Directory.Exists(full) ? full : Path.GetDirectoryName(full); d != null; d = Path.GetDirectoryName(d))
            {
                if (WorktreeMain(d) is { } main) return main + full[d.Length..];
                if (Directory.Exists(Path.Combine(d, ".git"))) break;            // inside an ordinary repository
            }
            return full;
        }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException) { return path; }
    }

    public static Head Read(string repo)
    {
        try
        {
            var gitDir = Path.Combine(repo, ".git");
            if (File.Exists(gitDir))
            {
                var l = ReadText(gitDir).Trim();
                if (!l.StartsWith("gitdir:", StringComparison.Ordinal)) return new(null, null);
                gitDir = Path.GetFullPath(Path.Combine(repo, l[7..].Trim()));
            }
            else if (!Directory.Exists(gitDir)) return new(null, null);

            var head = ReadText(Path.Combine(gitDir, "HEAD")).Trim();
            if (!head.StartsWith("ref:", StringComparison.Ordinal)) return new(head, null);        // detached HEAD
            var refName = head[4..].Trim();
            var branch = refName.StartsWith("refs/heads/", StringComparison.Ordinal) ? refName[11..] : refName;

            var common = gitDir;
            var cd = Path.Combine(gitDir, "commondir");
            if (File.Exists(cd)) common = Path.GetFullPath(Path.Combine(gitDir, ReadText(cd).Trim()));

            foreach (var d in new[] { gitDir, common })
            {
                var f = Path.Combine(d, refName.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(f)) return new(ReadText(f).Trim(), branch);
            }
            var packed = Path.Combine(common, "packed-refs");
            if (File.Exists(packed))
                foreach (var line in ReadText(packed).Split('\n'))
                {
                    var t = line.Trim();
                    if (t.Length > 41 && t[40] == ' ' && t[41..] == refName) return new(t[..40], branch);
                }
            return new(null, branch);                                                                // no commit yet
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(null, null); }
    }

    private static string ReadText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs);
        return r.ReadToEnd();
    }
}
