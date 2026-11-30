using Grepo.Core.Code;

namespace Grepo.Core.Tests;

public class CapabilityTests
{
    [Theory]
    [InlineData(".docx", "DocumentFormat.OpenXml", true)]
    [InlineData("word", "python-docx", true)]
    [InlineData("excel", "ClosedXML", true)]
    [InlineData("read pdf", "PdfPig", true)]
    [InlineData("read pdf", "QuestPDF", false)]           // generate only
    [InlineData("create pdf", "QuestPDF", true)]
    [InlineData("xlsx", "PdfPig", false)]
    [InlineData("csv", "CsvHelper", true)]
    public void Question_to_libraries(string question, string package, bool expected) =>
        Assert.Equal(expected, Capabilities.Match(question).Any(m => m.Cap.Package == package));

    [Fact]
    public void Multi_format_package_uses_the_right_entry_points()
    {
        var openxml = Capabilities.All.Single(c => c.Package == "DocumentFormat.OpenXml");
        Assert.Equal(new[] { "WordprocessingDocument" }, openxml.CallsFor(".docx"));
        Assert.Equal(new[] { "SpreadsheetDocument" }, openxml.CallsFor(".xlsx"));
    }

    [Fact]
    public void Every_capability_names_a_license() =>
        Assert.All(Capabilities.All, c => Assert.False(string.IsNullOrWhiteSpace(c.License)));
}
