using Grepo.Core.Code;

namespace Grepo.Core.Tests;

public class MsBuildPropsTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "grepo-props-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _proj;

    public MsBuildPropsTests()
    {
        Directory.CreateDirectory(Path.Combine(_repo, "src", "App"));
        File.WriteAllText(Path.Combine(_repo, "Directory.Build.props"), """
<Project>
  <PropertyGroup>
    <MauiVersion>10.0.20</MauiVersion>
    <Shared>1.0.0</Shared>
  </PropertyGroup>
  <PropertyGroup Condition="'$(Configuration)' == 'Debug'">
    <OnlyDebug>9.9.9</OnlyDebug>
  </PropertyGroup>
</Project>
""");
        _proj = Path.Combine(_repo, "src", "App", "App.csproj");
        File.WriteAllText(_proj, """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <Shared>2.0.0</Shared>
    <Chained>$(MauiVersion)</Chained>
  </PropertyGroup>
</Project>
""");
    }

    public void Dispose() { try { Directory.Delete(_repo, true); } catch (IOException) { } }

    [Theory]
    [InlineData("$(MauiVersion)", "10.0.20")]          // from Directory.Build.props above the project
    [InlineData("$(Shared)", "2.0.0")]                 // the project's own value wins
    [InlineData("$(Chained)", "10.0.20")]              // a property naming another
    [InlineData("[$(MauiVersion),)", "[10.0.20,)")]    // inside a range
    [InlineData("$(OnlyDebug)", "$(OnlyDebug)")]       // conditioned: depends on the build, left as written
    [InlineData("$(Unknown)", "$(Unknown)")]
    [InlineData("1.2.3", "1.2.3")]
    public void Expands_versions_from_what_the_project_can_see(string value, string expected) =>
        Assert.Equal(expected, MsBuildProps.Expand(value, _proj, _repo));
}
