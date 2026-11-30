using System.Text.RegularExpressions;

namespace Grepo.Core.Code;

/// <summary>Which extractor reads which file (spike S2), and which files are tests.</summary>
public static class CodeLang
{
    /// <summary>Bump when extraction output changes: files parsed by an older version are parsed again.</summary>
    public const int ExtractorVersion = 3;                  // 3: imports (2026-11-28)

    private static readonly Dictionary<string, string> ByExt = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp", [".vb"] = "vb",
        [".py"] = "python", [".pyi"] = "python",
        [".ts"] = "typescript", [".mts"] = "typescript", [".tsx"] = "tsx",
        [".js"] = "javascript", [".mjs"] = "javascript", [".cjs"] = "javascript", [".jsx"] = "javascript",
        [".c"] = "c", [".h"] = "cpp", [".cpp"] = "cpp", [".cc"] = "cpp", [".cxx"] = "cpp", [".hpp"] = "cpp", [".hh"] = "cpp",
        [".ino"] = "arduino",
        [".ps1"] = "powershell", [".psm1"] = "powershell",
        [".sh"] = "bash",
        [".bas"] = "vb6", [".cls"] = "vb6", [".frm"] = "vb6",      // regex extractor: the grammar fails on VB6 (S2)
        [".sql"] = "sql",                                          // regex extractor: 97% error trees (S2)
    };

    public static IReadOnlyCollection<string> Extensions => ByExt.Keys;

    public static string? For(string ext) => ByExt.TryGetValue(ext, out var l) ? l : null;

    /// <summary>Compiler-precise indexers exist for these (scip-dotnet, spike S1); everything else is syntax-level.</summary>
    public static bool IsDotNet(string lang) => lang is "csharp" or "vb";

    private static readonly Regex Generated = new(
        @"(\.(Designer|g|g\.i|generated|AssemblyInfo)\.(cs|vb)$|ModelSnapshot\.cs$|^AssemblyInfo\.(cs|vb)$|\.min\.js$|\.bundle\.js$|_pb2(_grpc)?\.py$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Generated code by file name (EF migration designers and model snapshots, WinForms designers, source generators,
    /// minified bundles, protobuf stubs): never a helper to reuse, and it floods references (one EF model snapshot held
    /// 11k). Files whose header says auto-generated are dropped by the helper as well.
    /// </summary>
    public static bool IsGenerated(string path) => Generated.IsMatch(Path.GetFileName(path));

    private static readonly Regex TestFile = new(
        @"(^test_.*\.py$|_test\.py$|^conftest\.py$|Tests?\.(cs|vb)$|\.(test|spec)\.[cm]?[jt]sx?$|\.Tests?\.ps1$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A test file: by name, or under a folder named test/tests, or a *.Tests / *.UnitTests project folder.</summary>
    public static bool IsTest(string path)
    {
        var name = Path.GetFileName(path);
        if (TestFile.IsMatch(name)) return true;
        foreach (var seg in path.Split('\\'))
        {
            if (seg.Equals("test", StringComparison.OrdinalIgnoreCase) || seg.Equals("tests", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("__tests__", StringComparison.OrdinalIgnoreCase)
                || seg.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) || seg.EndsWith(".UnitTests", StringComparison.OrdinalIgnoreCase)
                || seg.EndsWith(".IntegrationTests", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
