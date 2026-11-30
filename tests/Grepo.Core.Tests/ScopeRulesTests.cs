using Grepo.Core.Scope;

namespace Grepo.Core.Tests;

public class ScopeRulesTests
{
    [Theory]
    [InlineData("tmp")]
    [InlineData(".tmp")]
    [InlineData("Temp")]
    [InlineData(".temp")]
    [InlineData("_parking-lot")]
    [InlineData("$RECYCLE.BIN")]
    [InlineData("System Volume Information")]
    [InlineData("actions-runner")]
    [InlineData("com.pieces.os")]
    [InlineData("site-packages")]
    public void Always_skipped(string name) =>
        Assert.Equal(DirDecision.Skip, ScopeRules.ForDirectory(name, inCodeProject: false, parentIsProfileOrOneDriveRoot: false));

    [Theory]
    [InlineData("bin")]
    [InlineData("obj")]
    [InlineData("node_modules")]
    [InlineData(".vs")]
    [InlineData("__pycache__")]
    public void Build_output_skipped_only_inside_code_project(string name)
    {
        Assert.Equal(DirDecision.Skip, ScopeRules.ForDirectory(name, inCodeProject: true, parentIsProfileOrOneDriveRoot: false));
        Assert.NotEqual(DirDecision.Skip, ScopeRules.ForDirectory(name, inCodeProject: false, parentIsProfileOrOneDriveRoot: false));
    }

    [Fact]
    public void Bin_outside_code_project_is_metadata_only() =>
        Assert.Equal(DirDecision.MetadataOnly, ScopeRules.ForDirectory("bin", false, false));

    [Theory]
    [InlineData("Desktop")]
    [InlineData("Downloads")]
    public void Desktop_and_downloads_skipped_only_under_profile(string name)
    {
        Assert.Equal(DirDecision.Skip, ScopeRules.ForDirectory(name, false, parentIsProfileOrOneDriveRoot: true));
        Assert.Equal(DirDecision.Walk, ScopeRules.ForDirectory(name, false, parentIsProfileOrOneDriveRoot: false));
    }

    [Theory]
    [InlineData("scratch")]
    [InlineData(".scratch")]
    [InlineData("worktree-snapshots")]
    public void Provisional(string name) =>
        Assert.Equal(DirDecision.Provisional, ScopeRules.ForDirectory(name, false, false, LocalFolderRules.None));

    /// <summary>This machine's tool folders come from local-rules.txt, not from the shipped code (owner 2026-11-30).</summary>
    [Fact]
    public void Local_rules_add_scratch_and_skip_names()
    {
        var local = LocalFolderRules.Parse("# a comment\nscratch: *.mytool-run-*\r\nskip: .mytool\nnonsense line\nother: x\n");
        Assert.Equal(new[] { "*.mytool-run-*" }, local.Scratch);
        Assert.Equal(new[] { ".mytool" }, local.Skip);
        Assert.Equal(DirDecision.Provisional, ScopeRules.ForDirectory("Reports.MyTool-Run-20261126", false, false, local));
        Assert.Equal(DirDecision.Walk, ScopeRules.ForDirectory("Reports.MyTool-Run-20261126", false, false, LocalFolderRules.None));
        Assert.Equal(DirDecision.Skip, ScopeRules.ForDirectory(".mytool", true, false, local));
        Assert.Equal(DirDecision.Walk, ScopeRules.ForDirectory(".mytool", false, false, local));      // only inside code
        Assert.Equal(@"^.*\.mytool-run-.*$", LocalFolderRules.PosixRegex("*.mytool-run-*"));
    }

    [Theory]
    [InlineData("appsettings.Production.json", true)]
    [InlineData("appsettings.Production.EU.json", true)]
    [InlineData("appsettings.json", false)]                    // owner: appsettings is ok
    [InlineData("appsettings.Development.json", false)]
    [InlineData(".env", true)]
    [InlineData(".env.local", true)]
    [InlineData("secrets.json", true)]
    [InlineData("signing.pfx", true)]
    [InlineData("id.key", true)]
    [InlineData("cert.pem", true)]
    [InlineData("Strong.snk", true)]
    [InlineData("report.docx", false)]
    public void Secret_files(string name, bool secret) => Assert.Equal(secret, ScopeRules.IsSecretFile(name));

    [Fact]
    public void Secret_files_are_metadata_only() =>
        Assert.Equal(Layer.Metadata, ScopeRules.ForFile("appsettings.Production.json", 100, false, false, false));

    [Theory]
    [InlineData("KM-Incident_Review-NDA", "NDA")]
    [InlineData("vendor nda 2024", "NDA")]
    [InlineData("Team Private-Product Catalog", null)]          // owner 2026-11-29: "private" is not a restriction
    [InlineData("esp_private", null)]
    [InlineData("System.Private.Uri.dll", null)]
    [InlineData("Confidential", "confidential")]
    [InlineData("ProprietaryData", "proprietary")]
    [InlineData("Standards", null)]                              // spike S3: substring "nda" must not match
    [InlineData("Secondary", null)]
    [InlineData("Monday", null)]
    [InlineData("Agenda", null)]
    [InlineData("Nda", null)]                                    // mixed case token is not an NDA marker
    public void Restricted_names_match_whole_tokens(string name, string? expected) =>
        Assert.Equal(expected, ScopeRules.RestrictedReason(name));

    [Theory]
    [InlineData("PrimeKeys", true)]
    [InlineData("keys", true)]
    [InlineData("Hotkeys", false)]
    [InlineData("Monkeys", false)]
    public void Secret_folders(string name, bool secret) => Assert.Equal(secret, ScopeRules.IsSecretFolder(name));

    [Theory]
    [InlineData("x.zip")]
    [InlineData("db.bak")]
    [InlineData("model.safetensors")]
    public void Archives_backups_and_weights_are_metadata_only(string name) =>
        Assert.Equal(Layer.Metadata, ScopeRules.ForFile(name, 10, false, false, false));

    [Fact]
    public void Large_and_cloud_only_files_are_metadata_only()
    {
        Assert.Equal(Layer.Metadata, ScopeRules.ForFile("big.docx", ScopeRules.MetadataOnlyBytes + 1, false, false, false));
        Assert.Equal(Layer.Metadata, ScopeRules.ForFile("cloud.docx", 10, cloudOnly: true, false, false));
        Assert.Equal(Layer.Full, ScopeRules.ForFile("normal.docx", 10, false, false, false));
        Assert.Equal(Layer.Provisional, ScopeRules.ForFile("draft.docx", 10, false, provisionalSubtree: true, false));
    }
}

public class WordsTests
{
    [Theory]
    [InlineData("ConvertPressure.cs", "convert pressure cs")]
    [InlineData("MeasurementUnits", "measurement units")]
    [InlineData("HTTPServerConfig", "http server config")]
    [InlineData("Contoso-Report-Tools", "contoso report tools")]
    [InlineData("GasCalc.Excel", "gas calc excel")]
    [InlineData("get_allocations", "get allocations")]
    public void Splits_names_into_words(string input, string expected) => Assert.Equal(expected, Words.Split(input));
}
