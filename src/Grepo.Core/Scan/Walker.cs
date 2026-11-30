using System.Diagnostics;
using System.IO.Enumeration;
using Grepo.Core.Code;
using Grepo.Core.Scope;

namespace Grepo.Core.Scan;

public sealed record FileRecord(
    string Path, string Name, bool IsDir, long Size, DateTime MtimeUtc, DateTime CreatedUtc,
    Layer Layer, bool CloudOnly, string? Repo, string? Restricted, bool LocalOnly = false, string? ScratchRoot = null);

public sealed class WalkStats
{
    public int Files, Folders, SkippedDirs, InaccessibleDirs, GitRepos, GitErrors, CloudOnly, LocalOnly;
    public double GitSeconds;
    public List<string> GitErrorRepos { get; } = new();
}

/// <summary>
/// Metadata walk of one root (spec 3d, 3e): names, sizes and times from the directory listing; no file is opened, so
/// OneDrive cloud-only files are never downloaded. Applies the scope layers; inside git repositories, asks git itself
/// which paths are ignored (adopt git's .gitignore semantics rather than re-implementing them).
/// </summary>
public sealed class Walker
{
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;

    private readonly HashSet<string> _otherRoots;
    private readonly HashSet<string> _profileAndOneDriveRoots;
    private readonly bool _backup;
    public WalkStats Stats { get; } = new();

    /// <param name="backup">A backup volume (spec 3f): OS folders and AppData are not walked.</param>
    public Walker(IEnumerable<string> otherRoots, bool backup = false)
    {
        _backup = backup;
        _otherRoots = new HashSet<string>(otherRoots.Select(Trim), StringComparer.OrdinalIgnoreCase);
        _profileAndOneDriveRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            _profileAndOneDriveRoots.Add(Trim(profile));
            try
            {
                foreach (var d in Directory.EnumerateDirectories(profile, "OneDrive*"))
                    _profileAndOneDriveRoots.Add(Trim(d));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string Trim(string p) => p.Length > 3 ? p.TrimEnd('\\', '/') : p;

    private sealed record Ctx(string Dir, bool InCode, string? Repo, HashSet<string>? Ignored,
        bool Provisional, bool MetadataOnly, string? Restricted, bool LocalOnly = false, string? ScratchRoot = null);

    private readonly record struct Item(string Name, string FullPath, bool IsDir, long Size, DateTime Mtime,
        DateTime Created, FileAttributes Attr);

    public IEnumerable<FileRecord> Walk(string root)
    {
        root = Trim(Path.GetFullPath(root));
        var stack = new Stack<Ctx>();
        stack.Push(new Ctx(root, false, null, null, false, false,
            ScopeRules.MarkerRestriction(root) ?? ScopeRules.RestrictedReason(System.IO.Path.GetFileName(root))));

        while (stack.Count > 0)
        {
            var ctx = stack.Pop();
            List<Item> items;
            try
            {
                items = List(ctx.Dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Stats.InaccessibleDirs++;
                continue;
            }

            // Python environment: skip the whole folder (spike S2).
            if (items.Any(i => !i.IsDir && ScopeRules.IsPythonEnvMarker(i.Name))) { Stats.SkippedDirs++; continue; }

            bool hasGit = items.Any(i => i.Name.Equals(".git", StringComparison.OrdinalIgnoreCase));
            bool inCode = ctx.InCode || hasGit || items.Any(i => !i.IsDir && ScopeRules.IsProjectMarker(i.Name));
            var repo = ctx.Repo;
            var ignored = ctx.Ignored;
            if (hasGit)
            {
                repo = ctx.Dir;
                ignored = GitIgnored(ctx.Dir);
            }
            var rel = ctx.Dir.Length > root.Length
                ? ctx.Dir[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
            bool parentIsProfileRoot = _profileAndOneDriveRoots.Contains(ctx.Dir) || _backup && ScopeRules.IsBackupProfileRoot(rel);

            foreach (var it in items)
            {
                // Gitignored: skip build/dependency output only; anything else is indexed as local-only (ruling A).
                bool gitIgnored = ignored != null && ignored.Contains(it.FullPath);
                if (gitIgnored && it.IsDir && ScopeRules.IsBuildOutputName(it.Name)) { Stats.SkippedDirs++; continue; }
                // A nested repository answers for itself: the outer repo ignoring the folder does not make the
                // inner repo's tracked files local-only (an outer repo that ignores a sub-folder holding its own .git).
                bool localOnly = (ctx.LocalOnly && !hasGit) || gitIgnored;

                if (it.IsDir)
                {
                    if (_otherRoots.Contains(it.FullPath)) continue;                    // registered separately
                    if (File.Exists(System.IO.Path.Combine(it.FullPath, ".grepoignore"))) { Stats.SkippedDirs++; continue; }   // spec 3d override
                    // a linked git worktree is another checkout of a repository already catalogued: skipped (owner
                    // 2026-11-29); a submodule (.git file under .git/modules) is part of its repository and stays
                    if (GitHead.WorktreeMain(it.FullPath) != null) { Stats.SkippedDirs++; continue; }
                    if ((it.Attr & FileAttributes.ReparsePoint) != 0 && IsLink(it.FullPath)) { Stats.SkippedDirs++; continue; }
                    if (_backup && ScopeRules.BackupSkip(rel.Append(it.Name).ToArray())) { Stats.SkippedDirs++; continue; }
                    var dec = ScopeRules.ForDirectory(it.Name, inCode, parentIsProfileRoot);
                    if (dec == DirDecision.Skip) { Stats.SkippedDirs++; continue; }
                    var scratchRoot = ctx.ScratchRoot ?? (dec == DirDecision.Provisional ? it.FullPath : null);
                    // a .grepo-restricted marker states the marking for its folder (more specific than one inherited
                    // from above, spec 3g); secrets are never relabelled
                    var restricted = ctx.Restricted == "secrets" ? "secrets"
                                     : ScopeRules.MarkerRestriction(it.FullPath) ?? ctx.Restricted ?? ScopeRules.RestrictedReason(it.Name)
                                       ?? (ScopeRules.IsSecretFolder(it.Name) ? "secrets" : null);
                    bool secretSubtree = restricted == "secrets";
                    var child = new Ctx(it.FullPath, inCode, repo, ignored,
                        ctx.Provisional || dec == DirDecision.Provisional,
                        ctx.MetadataOnly || dec == DirDecision.MetadataOnly || secretSubtree,
                        restricted, localOnly, scratchRoot);
                    Stats.Folders++;
                    yield return new FileRecord(it.FullPath, it.Name, true, 0, it.Mtime, it.Created,
                        child.Provisional ? Layer.Provisional : child.MetadataOnly ? Layer.Metadata : Layer.Full,
                        false, repo, restricted, localOnly, scratchRoot);
                    if (localOnly) Stats.LocalOnly++;
                    stack.Push(child);
                }
                else
                {
                    if (_backup && ScopeRules.BackupSkipFile(rel, it.Name)) continue;
                    bool cloud = (it.Attr & (RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline)) != 0;
                    if (cloud) Stats.CloudOnly++;
                    var layer = ScopeRules.ForFile(it.Name, it.Size, cloud, ctx.Provisional, ctx.MetadataOnly);
                    var restricted = ctx.Restricted ?? (ScopeRules.IsSecretFile(it.Name) ? "secrets" : ScopeRules.RestrictedReason(it.Name));
                    Stats.Files++;
                    if (localOnly) Stats.LocalOnly++;
                    yield return new FileRecord(it.FullPath, it.Name, false, it.Size, it.Mtime, it.Created, layer, cloud,
                        repo, restricted, localOnly, ctx.ScratchRoot);
                }
            }
        }
    }

    private static List<Item> List(string dir)
    {
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0, ReturnSpecialDirectories = false,
        };
        var en = new FileSystemEnumerable<Item>(dir,
            (ref FileSystemEntry e) => new Item(e.FileName.ToString(), e.ToFullPath(), e.IsDirectory,
                e.IsDirectory ? 0 : e.Length, e.LastWriteTimeUtc.UtcDateTime, e.CreationTimeUtc.UtcDateTime, e.Attributes),
            opts);
        return en.ToList();
    }

    private static bool IsLink(string dir)
    {
        try { return new DirectoryInfo(dir).LinkTarget != null; }     // junction/symlink; cloud placeholders have none
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>Paths git ignores in this repository (honours nested .gitignore and info/exclude).</summary>
    private HashSet<string>? GitIgnored(string repoDir)
    {
        Stats.GitRepos++;
        var sw = Stopwatch.StartNew();
        try
        {
            var psi = new ProcessStartInfo("git", new[]
            {
                "-c", "core.quotepath=off", "-C", repoDir, "ls-files", "--others", "--ignored", "--exclude-standard",
                "--directory", "-z",
            })
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            using var p = Process.Start(psi)!;
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30_000)) { try { p.Kill(true); } catch { } Fail(repoDir); return null; }
            var stdout = stdoutTask.Result;
            _ = stderrTask.Result;
            if (p.ExitCode != 0) { Fail(repoDir); return null; }
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rel in stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                set.Add(Trim(System.IO.Path.Combine(repoDir, rel.TrimEnd('/').Replace('/', '\\'))));
            return set;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Fail(repoDir);
            return null;
        }
        finally { Stats.GitSeconds += sw.Elapsed.TotalSeconds; }
    }

    private void Fail(string repo)
    {
        Stats.GitErrors++;
        if (Stats.GitErrorRepos.Count < 20) Stats.GitErrorRepos.Add(repo);
    }
}
