using Grepo.Core.Store;

namespace Grepo.Core.Tests;

/// <summary>
/// A project in another repository is a dependent only when its project file really points into what was picked
/// (found on the Report-Tools walk-through 2026-11-30: Report-Generation's test harness, which references PipelineToolkit's
/// ContosoEos with an absolute path, was dropped; HydraulicModel projects using a different PipelineToolkit DLL
/// were let in, as a whole repository).
/// </summary>
public class FamilyProjectFileTests
{
    private const string Eos = @"D:\Toolkit\eos\src\ContosoEos";

    [Fact]
    public void An_absolute_project_reference_into_the_picked_project_counts()
    {
        var text = @"<Project><ItemGroup><ProjectReference Include=""D:\Toolkit\eos\src\ContosoEos\ContosoEos.csproj"" /></ItemGroup></Project>";
        Assert.Equal("project reference in test harness.csproj to ContosoEos.csproj",
            CatalogStore.ProjectFileUses(@"D:\Reports\analysis\eos_harness\test harness.csproj", text, Eos, null));
    }

    [Fact]
    public void A_relative_project_reference_resolves_from_the_project_folder()
    {
        var text = @"<ProjectReference Include=""..\..\..\Toolkit\eos\src\ContosoEos\ContosoEos.csproj"" />";
        Assert.NotNull(CatalogStore.ProjectFileUses(@"D:\Other\src\App\App.csproj", text, Eos, null));
    }

    [Fact]
    public void A_dll_built_elsewhere_in_the_same_repository_does_not_count()
    {
        var text = @"<Reference Include=""CalcToolkit""><HintPath>D:\Toolkit\src\CalcToolkit\bin\Release\net48\CalcToolkit.dll</HintPath></Reference>";
        Assert.Null(CatalogStore.ProjectFileUses(@"D:\Hydraulic\spikes\check\check.csproj", text, Eos, null));
        Assert.Equal("assembly reference in check.csproj to CalcToolkit.dll (built there)",
            CatalogStore.ProjectFileUses(@"D:\Hydraulic\spikes\check\check.csproj", text, @"D:\Toolkit\src\CalcToolkit", null));
    }

    [Fact]
    public void A_package_counts_only_when_named_after_a_project_there()
    {
        var text = @"<PackageReference Include=""ContosoEos"" Version=""1.0.0"" /><PackageReference Include=""ClosedXML"" Version=""0.105.0"" />";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ContosoEos" };
        Assert.Equal("package reference in App.csproj to ContosoEos", CatalogStore.ProjectFileUses(@"D:\Other\App\App.csproj", text, Eos, names));
        Assert.Null(CatalogStore.ProjectFileUses(@"D:\Other\App\App.csproj", text, Eos, new HashSet<string> { "Something" }));
        Assert.Null(CatalogStore.ProjectFileUses(@"D:\Other\App\App.csproj", text, Eos, null));
    }
}
