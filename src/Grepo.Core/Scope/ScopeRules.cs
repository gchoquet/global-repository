namespace Grepo.Core.Scope;

/// <summary>Indexing layer of a file (spec 3d). Skip is never stored.</summary>
public enum Layer { Full, Metadata, Provisional }

/// <summary>Decision for a directory while walking (spec 3d layers 2–4).</summary>
public enum DirDecision { Walk, Skip, Provisional, MetadataOnly }

/// <summary>
/// The scan-scope layers of spec section 3d, as pure functions so they are unit-testable.
/// First matching layer decides. Folder names match case-insensitively, with or without a leading dot.
/// </summary>
public static class ScopeRules
{
    public const long MetadataOnlyBytes = 200L * 1024 * 1024;

    /// <summary>This machine's extra folder names (<see cref="LocalFolderRules"/>), read once from the grepo home folder.</summary>
    public static LocalFolderRules Local { get; set; } = LocalFolderRules.Load();

    // Layer 2: never walked, anywhere.
    private static readonly HashSet<string> AlwaysSkip = new(StringComparer.OrdinalIgnoreCase)
    {
        "$recycle.bin", "system volume information", "onedrivecloudtemp", "config.msi", "$windows.~bt", "$windows.~ws",
        "$sysreset", "$winreagent",
        "tmp", "temp",                       // owner: "totally ignore"
        "actions-runner",                    // tool work folders
        "com.pieces.os",                     // app data parked in Documents
        "_parking-lot",                      // owner: "Ignore parking lots"
        "site-packages",                     // Python environments (spike S2)
    };

    // Layer 2, only inside a code project.
    private static readonly HashSet<string> CodeSkip = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "packages", ".vs", ".git", "__pycache__", ".venv", "venv", "dist", "build", "out",
        "target", "testresults", ".idea", ".pytest_cache", ".mypy_cache", "artifacts",
    };

    /// <summary>
    /// Gitignored folder treatment (owner 2026-11-27, ruling A): skip only build/dependency output; anything else a
    /// .gitignore excludes is still indexed, tagged local-only (not in the repository).
    /// </summary>
    public static bool IsBuildOutputName(string name) => CodeSkip.Contains(name) || CodeSkip.Contains(Norm(name)) || Local.IsSkip(name);

    private static readonly string[] ProjectMarkers =
    {
        ".sln", ".slnx", ".csproj", ".vbproj", ".fsproj", ".vcxproj", "package.json", "pyproject.toml", "setup.py",
    };

    private static readonly HashSet<string> MetadataExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".nupkg", ".bak",
        ".safetensors", ".onnx", ".pt", ".pth", ".ckpt", ".gguf",
    };

    // Secrets (spec 3g): listed by name, never opened.
    private static readonly HashSet<string> SecretExts = new(StringComparer.OrdinalIgnoreCase) { ".pfx", ".key", ".pem", ".snk", ".p12" };

    private static readonly HashSet<string> RestrictedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        // Not "private" (owner 2026-11-29): every match on the drive was a false positive (System.Private.* packages,
        // esp_private / private_include headers, FrontPage _private folders, the Team Private-Product Catalog).
        "confidential", "proprietary",
    };

    public const string MarkerFile = ".grepo-restricted";
    public const int MarkerMax = 160;

    /// <summary>
    /// The marking a <c>.grepo-restricted</c> file in <paramref name="dir"/> states (spec 3g: derived work inherits the
    /// marking): its first non-blank line, e.g. "NDA; party: Company X; until: 2027-12-31"; "restricted" when the
    /// file is empty or cloud-only (never downloaded to read it). Null when there is no marker.
    /// </summary>
    public static string? MarkerRestriction(string dir)
    {
        var p = System.IO.Path.Combine(dir, MarkerFile);
        try
        {
            var fi = new FileInfo(p);
            if (!fi.Exists) return null;
            const FileAttributes cloud = FileAttributes.Offline | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;
            if ((fi.Attributes & cloud) != 0 || fi.Length > 64 * 1024) return "restricted";
            var line = File.ReadLines(p).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
            return string.IsNullOrEmpty(line) ? "restricted" : line.Length > MarkerMax ? line[..MarkerMax] : line;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "restricted"; }
    }

    public static string Norm(string name) => name.StartsWith('.') ? name[1..] : name;

    /// <summary>Layer 2/3/4 decision for a child directory.</summary>
    public static DirDecision ForDirectory(string name, bool inCodeProject, bool parentIsProfileOrOneDriveRoot,
        LocalFolderRules? local = null)
    {
        local ??= Local;
        var n = Norm(name);
        if (AlwaysSkip.Contains(n) || AlwaysSkip.Contains(name)) return DirDecision.Skip;
        if (name.StartsWith('$')) return DirDecision.Skip;
        if (parentIsProfileOrOneDriveRoot && (n.Equals("desktop", StringComparison.OrdinalIgnoreCase) ||
                                              n.Equals("downloads", StringComparison.OrdinalIgnoreCase)))
            return DirDecision.Skip;                                   // owner: "like .temp"
        if (inCodeProject && (CodeSkip.Contains(name) || CodeSkip.Contains(n) || local.IsSkip(name))) return DirDecision.Skip;
        if (n.Equals("scratch", StringComparison.OrdinalIgnoreCase) || local.IsScratch(name) ||
            n.Equals("worktree-snapshots", StringComparison.OrdinalIgnoreCase))
            return DirDecision.Provisional;
        if (!inCodeProject && n.Equals("bin", StringComparison.OrdinalIgnoreCase)) return DirDecision.MetadataOnly;
        return DirDecision.Walk;
    }

    // Backup volumes (spec 3f): OS folders at the volume root are not walked, nor each profile's AppData.
    private static readonly HashSet<string> BackupRootSkip = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "ProgramData", "Recovery", "PerfLogs", "boot", "OneDriveTemp", "Drivers", "langpacks",
    };

    /// <summary>Extra skip for a folder on a backup volume, given its path segments below the volume root.</summary>
    public static bool BackupSkip(IReadOnlyList<string> rel)
    {
        static bool Is(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        if (rel.Count == 1) return BackupRootSkip.Contains(rel[0]) || rel[0].StartsWith("Program Files", StringComparison.OrdinalIgnoreCase);
        if (rel.Count == 2 && Is(rel[0], "Users"))
            return rel[1].StartsWith("Default", StringComparison.OrdinalIgnoreCase) || Is(rel[1], "All Users");
        if (rel.Count == 3 && Is(rel[0], "Users")) return Is(rel[2], "AppData");
        return false;
    }

    /// <summary>OS files on a backup volume: paging/hibernation files and dump logs at the root, registry hives in a profile.</summary>
    public static bool BackupSkipFile(IReadOnlyList<string> rel, string name) =>
        rel.Count == 0 && (name.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) || name.StartsWith("DumpStack", StringComparison.OrdinalIgnoreCase)) ||
        rel.Count == 2 && rel[0].Equals("Users", StringComparison.OrdinalIgnoreCase) && name.StartsWith("ntuser", StringComparison.OrdinalIgnoreCase);

    /// <summary>On a backup volume, Users\&lt;name&gt; and its OneDrive* folders play the profile role (Desktop/Downloads skipped).</summary>
    public static bool IsBackupProfileRoot(IReadOnlyList<string> rel) =>
        rel.Count >= 2 && rel[0].Equals("Users", StringComparison.OrdinalIgnoreCase) &&
        (rel.Count == 2 || rel.Count == 3 && rel[2].StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase));

    public static bool IsProjectMarker(string fileName) =>
        ProjectMarkers.Any(m => m.StartsWith('.') ? fileName.EndsWith(m, StringComparison.OrdinalIgnoreCase)
                                                  : fileName.Equals(m, StringComparison.OrdinalIgnoreCase));

    public static bool IsPythonEnvMarker(string fileName) => fileName.Equals("pyvenv.cfg", StringComparison.OrdinalIgnoreCase);

    public static bool IsSecretFile(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (SecretExts.Contains(ext)) return true;
        if (fileName.StartsWith(".env", StringComparison.OrdinalIgnoreCase)) return true;
        if (fileName.Equals("secrets.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (fileName.StartsWith("appsettings.Production", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool IsSecretFolder(string name) =>
        name.EndsWith("Keys", StringComparison.Ordinal) && name.Length > 4 && char.IsUpper(name[^4]) ||
        name.Equals("keys", StringComparison.OrdinalIgnoreCase);

    /// <summary>Layer for a file given the subtree state.</summary>
    public static Layer ForFile(string fileName, long size, bool cloudOnly, bool provisionalSubtree, bool metadataSubtree)
    {
        if (IsSecretFile(fileName) || cloudOnly || metadataSubtree || size > MetadataOnlyBytes ||
            MetadataExts.Contains(Path.GetExtension(fileName)))
            return Layer.Metadata;
        return provisionalSubtree ? Layer.Provisional : Layer.Full;
    }

    /// <summary>
    /// Restricted suggestion from a name, whole tokens only (spike S3: "NDA" must not match Standards/Secondary/Monday).
    /// Returns the reason, or null.
    /// </summary>
    public static string? RestrictedReason(string name)
    {
        foreach (var tok in Words.DelimitedTokens(name))
        {
            if (tok == "NDA" || tok == "nda") return "NDA";
            // camelCase parts, e.g. "PrivateProduct"
            foreach (var part in Words.Split(tok).Split(' '))
                if (RestrictedWords.Contains(part)) return part.ToLowerInvariant();
        }
        return null;
    }
}
