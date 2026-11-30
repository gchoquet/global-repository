namespace Grepo.Core.Code;

/// <summary>
/// The Global-Repository folder (tools and pinned helper environments): found by walking up from the running build,
/// or, for an installed copy, from grepo-home.txt beside the exe or in the install folder above its version folder.
/// </summary>
public static class GrepoHome
{
    public static string? Find()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "tools", "grepo-ts", "extract.py"))) return d.FullName;
        // beside the exe, or in bin\ above an installed version (bin\versions\<stamp>\grepo.exe, started by the launcher)
        var here = new DirectoryInfo(AppContext.BaseDirectory);
        foreach (var d in new[] { here, here.Parent?.Parent })
            if (d != null && Path.Combine(d.FullName, "grepo-home.txt") is var pointer && File.Exists(pointer))
                return File.ReadAllText(pointer).Trim();
        return null;
    }

    /// <summary>Per-user working folder for indexer copies (never inside an indexed repository or this git folder).</summary>
    public static string WorkRoot =>
        Environment.GetEnvironmentVariable("GREPO_WORK")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "grepo", "work");
}
