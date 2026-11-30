using Grepo.Core.Scope;
using Grepo.Core.Store;

namespace Grepo.Core.Tests;

public class CleanupRulesTests
{
    [Theory]
    [InlineData(@"D:\A\x\y.cs", @"D:\A - Copy\x\y.cs", @"D:\A", @"D:\A - Copy")]
    [InlineData(@"D:\A\y.cs", @"D:\B\z.cs", @"D:\A", @"D:\B")]                // renamed copy: compare the folders
    [InlineData(@"D:\B\x\y.cs", @"C:\Old\x\y.cs", @"C:\Old", @"D:\B")]        // ordered
    public void Diverge_rolls_up_to_where_copies_part(string p1, string p2, string a, string b) =>
        Assert.Equal((a, b), CatalogStore.DivergePair(p1, p2));

    [Fact]
    public void Same_folder_is_not_an_overlap() => Assert.Null(CatalogStore.DivergePair(@"D:\A\y.cs", @"D:\A\z.cs"));

    [Theory]
    [InlineData("folder", null, true)]
    [InlineData("document", null, true)]
    [InlineData("spreadsheet", "NDA", true)]
    [InlineData("code", null, false)]         // .py/.js default handlers can run them: reveal only
    [InlineData("binary", null, false)]
    [InlineData("shortcut", null, false)]
    [InlineData("config", "secrets", false)]
    [InlineData("document", "secrets", false)]
    public void Open_policy(string kind, string? restricted, bool launch) => Assert.Equal(launch, OpenPolicy.CanLaunch(kind, restricted));

    [Fact]
    public void Backup_os_files_skipped()
    {
        Assert.True(ScopeRules.BackupSkipFile(Array.Empty<string>(), "pagefile.sys"));
        Assert.True(ScopeRules.BackupSkipFile(new[] { "Users", "owner" }, "NTUSER.DAT"));
        Assert.False(ScopeRules.BackupSkipFile(new[] { "Users", "owner" }, "notes.docx"));
        Assert.False(ScopeRules.BackupSkipFile(new[] { "Drivers" }, "x.sys"));
    }

    [Theory]
    [InlineData(new[] { "Windows" }, true)]
    [InlineData(new[] { "Program Files (x86)" }, true)]
    [InlineData(new[] { "ProgramData" }, true)]
    [InlineData(new[] { "Users", "Default" }, true)]
    [InlineData(new[] { "Users", "owner", "AppData" }, true)]
    [InlineData(new[] { "Users", "owner", "Documents" }, false)]
    [InlineData(new[] { "Tools" }, false)]
    [InlineData(new[] { "VSProject", "Windows" }, false)]                    // only at the volume root
    public void Backup_os_folders_skipped(string[] rel, bool skip) => Assert.Equal(skip, ScopeRules.BackupSkip(rel));

    [Theory]
    [InlineData("name", "*.PDB", "%.pdb")]
    [InlineData("name", "lib_?.dll", @"lib\__.dll")]              // LIKE's own wildcards are escaped
    [InlineData("folder", @"D:\AgentLab\Custom-UI\publish\", @"D:\AgentLab\Custom-UI\publish")]
    public void Ignore_rules_normalised(string rule, string value, string stored) =>
        Assert.Equal(stored, CatalogStore.NormIgnore(rule, value));

    [Theory]
    [InlineData("content", "abc")]
    [InlineData("folder", "publish")]
    [InlineData("name", @"a\b.dll")]
    [InlineData("other", "x")]
    public void Ignore_rules_rejected(string rule, string value) =>
        Assert.Throws<ArgumentException>(() => CatalogStore.NormIgnore(rule, value));
}
