using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Grepo.Core.Content;
using Grepo.Core.Store;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Grepo.Core.Tests;

public class DocExtractorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "grepo-doc-" + Guid.NewGuid().ToString("N")[..8]);
    public DocExtractorTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    /// <summary>A Word file with a Title paragraph, a heading, body text, a deleted run and a field code.</summary>
    private string Docx(string name)
    {
        var p = Path.Combine(_dir, name);
        using var doc = WordprocessingDocument.Create(p, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var styles = main.AddNewPart<StyleDefinitionsPart>();
        styles.Styles = new W.Styles(
            new W.Style(new W.StyleName { Val = "Title" }) { StyleId = "Title", Type = W.StyleValues.Paragraph },
            new W.Style(new W.StyleName { Val = "heading 1" }, new W.StyleParagraphProperties(new W.OutlineLevel { Val = 0 }))
                { StyleId = "Heading1", Type = W.StyleValues.Paragraph });
        W.Paragraph Para(string? style, params OpenXmlElement[] runs)
        {
            var para = new W.Paragraph(runs);
            if (style != null) para.PrependChild(new W.ParagraphProperties(new W.ParagraphStyleId { Val = style }));
            return para;
        }
        main.Document = new W.Document(new W.Body(
            Para("Title", new W.Run(new W.Text("Cathodic Protection Survey"))),
            Para("Heading1", new W.Run(new W.Text("1. Criteria"))),
            Para(null,
                new W.Run(new W.Text("The -850 mV criterion applies to buried steel.") { Space = SpaceProcessingModeValues.Preserve }),
                new W.DeletedRun(new W.Run(new W.DeletedText("REMOVED SECRET WORDS"))),
                new W.Run(new W.FieldCode(" PAGE ")))));
        doc.PackageProperties.Creator = "A. Author";
        return p;
    }

    [Fact]
    public void Word_text_headings_and_title_without_deleted_text_or_field_codes()
    {
        var d = DocExtractor.Extract(Docx("survey.docx"));
        Assert.Null(d.Err);
        Assert.Equal("Cathodic Protection Survey", d.Title);
        Assert.Equal("A. Author", d.Author);
        Assert.Equal(new[] { "1. Criteria" }, d.Headings);
        Assert.Contains("The -850 mV criterion applies to buried steel.", d.Text);
        Assert.DoesNotContain("REMOVED", d.Text);
        Assert.DoesNotContain("PAGE", d.Text);
    }

    [Fact]
    public void Same_text_in_a_different_file_has_the_same_text_fingerprint()
    {
        var md = Path.Combine(_dir, "notes.md");
        File.WriteAllText(md, "# Notes\n\nCathodic   protection keeps   buried steel from corroding when the potential is held below the criterion.\n" + new string('x', 200));
        var copy = Path.Combine(_dir, "notes copy.md");
        File.WriteAllText(copy, "# Notes\r\n\r\nCathodic protection keeps buried steel from corroding when the potential is held below the criterion.\r\n" + new string('x', 200));
        var a = DocExtractor.Extract(md);
        var b = DocExtractor.Extract(copy);
        Assert.NotNull(a.TextFp);
        Assert.Equal(a.TextFp, b.TextFp);                  // whitespace and line endings do not matter (spec 3b)
        Assert.Equal(new[] { "Notes" }, a.Headings);
        Assert.Equal("Notes", a.Title);
        Assert.NotEmpty(a.Passages);
    }

    [Fact]
    public void Not_a_pdf_and_unknown_formats_are_reported_not_thrown()
    {
        var fake = Path.Combine(_dir, "page.pdf");
        File.WriteAllText(fake, "<html>not a pdf</html>");
        Assert.Equal("not a PDF", DocExtractor.Extract(fake).Err);
        var none = Path.Combine(_dir, "gone.docx");
        Assert.StartsWith("read:", DocExtractor.Extract(none).Err);
    }

    [Fact]
    public void Passages_ignore_case_and_spacing_and_skip_short_sentences()
    {
        var a = DocExtractor.Passages("The pipeline was inspected using an in-line tool in March of that year. Short one.");
        var b = DocExtractor.Passages("THE PIPELINE was   inspected using an in-line tool in March of that year!");
        Assert.Single(a);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Broken_surrogates_are_made_wellformed_and_never_split()
    {
        var bad = "ab\uDC35cd\uD83D";                         // a lone low and a lone high surrogate
        Assert.Equal("ab�cd�", DocExtractor.Wellformed(bad));
        var emoji = new string('a', 3999) + "😀" + new string('b', 5000);   // a pair straddling the chunk edge
        foreach (var c in CatalogStore.Chunks(emoji))
        {
            Assert.False(char.IsLowSurrogate(c[0]));
            Assert.False(char.IsHighSurrogate(c[^1]));
        }
    }

    [Fact]
    public void Chunks_overlap_so_a_phrase_on_a_boundary_is_whole_in_one()
    {
        var words = string.Join(' ', Enumerable.Range(0, 3000).Select(i => "w" + i));
        var phrase = "w1500 w1501 w1502";
        var chunks = CatalogStore.Chunks(words, 1000, 200).ToList();
        Assert.True(chunks.Count > 10);
        Assert.Contains(chunks, c => c.Contains(phrase));
        var all = chunks.SelectMany(c => c.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToHashSet();
        Assert.All(Enumerable.Range(0, 3000), i => Assert.Contains("w" + i, all));          // nothing lost between chunks
        Assert.All(chunks.Skip(1), c => Assert.True(c.Length <= 1000));
    }
}
