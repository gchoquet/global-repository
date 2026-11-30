using System.IO.Compression;
using System.Text;
using Grepo.Core.Code;

namespace Grepo.Core.Tests;

public class LinkExtractorTests
{
    [Fact]
    public void Path_literals_in_code_with_their_lines()
    {
        var code = """
using System;
class A {
  string a = "D:\\Data\\x.csv";
  string b = @"C:\Tools\y.exe";
  string c = "\\\\srv\\share\\f.txt";
  string d = @"\\srv\share\g.txt";
  string e = "../Lib/z.json";
  string f = $"D:\\{folder}\\x";
  string g = "https://example.com/D:/x";
  string h = "C:\\";
  string i = "copy to D:\\x";
}
""";
        var found = LinkExtractor.FromText(code, @"D:\Repo\src\A.cs").ToList();
        Assert.Equal(new[]
        {
            (3, @"D:\Data\x.csv", false), (4, @"C:\Tools\y.exe", false), (5, @"\\srv\share\f.txt", false),
            (6, @"\\srv\share\g.txt", false), (7, @"D:\Repo\Lib\z.json", true),
        }, found.Select(f => (f.Line, f.Target!, f.Relative)));
        Assert.All(found, f => Assert.Equal(LinkExtractor.KindCode, f.Kind));
    }

    [Theory]
    [InlineData(@"D:\\x\\y", @"D:\x\y")]          // escaped (C#, JSON, Python)
    [InlineData(@"D:\x\y", @"D:\x\y")]            // verbatim / raw
    [InlineData(@"D:/x/y", @"D:\x\y")]
    [InlineData(@"\\\\srv\\share", @"\\srv\share")]
    [InlineData(@"\\srv\share", @"\\srv\share")]
    public void Unescape(string raw, string expected) => Assert.Equal(expected, LinkExtractor.Unescape(raw));

    [Theory]
    [InlineData(@"F:\Users\g\.gradle\caches\x\index.html", true)]
    [InlineData(@"C:\Users\g\.julia\packages\A\docs\a.md", true)]
    [InlineData(@"D:\repo\docs\gradle.md", false)]
    [InlineData(@"D:\repo\.nuget", false)]   // the cache folder itself is not inside a cache
    public void Tool_caches(string path, bool expected) => Assert.Equal(expected, LinkExtractor.InToolCache(path));

    [Theory]
    [InlineData("file:///C:/Docs/a%20b.docx", @"C:\Docs\a b.docx", false)]
    [InlineData(@"file:///C:\Docs\x.xlsx", @"C:\Docs\x.xlsx", false)]
    [InlineData("file://srv/share/b.xlsx", @"\\srv\share\b.xlsx", false)]
    [InlineData(@"file:///\\srv\share\c.xlsx", @"\\srv\share\c.xlsx", false)]
    [InlineData("../Sheets/c.xlsx", @"D:\Work\Sheets\c.xlsx", true)]
    [InlineData("Book2.xlsx", @"D:\Work\Reports\Book2.xlsx", true)]
    [InlineData(@"D:\Other\d.docx#Section", @"D:\Other\d.docx", false)]
    [InlineData("https://example.com/a.docx", null, false)]
    [InlineData("mailto:someone@example.com", null, false)]
    [InlineData("#_Toc123", null, false)]
    [InlineData("/Users/someone/Book.xlsx", null, false)]
    [InlineData("../../../:x:/s/TeamSite/EYoXf9Rei?e=EUc2z4", null, false)]      // SharePoint sharing link
    public void Office_targets(string raw, string? expected, bool relative)
    {
        var (t, rel) = LinkExtractor.OfficeTarget(raw, @"D:\Work\Reports");
        Assert.Equal(expected, t);
        if (t != null) Assert.Equal(relative, rel);
    }

    [Fact]
    public void External_relationships_of_an_office_file()
    {
        var f = Path.Combine(Path.GetTempPath(), "grepo-links-" + Guid.NewGuid().ToString("N")[..8] + ".xlsx");
        try
        {
            using (var zip = ZipFile.Open(f, ZipArchiveMode.Create))
            {
                void Part(string name, string xml) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(xml); }
                const string ns = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
                Part("_rels/.rels", $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"r\" Type=\"{ns}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
                Part("xl/externalLinks/_rels/externalLink1.xml.rels",
                    $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"{ns}/externalLinkPath\" Target=\"file:///D:/Rates/Rates%202024.xlsx\" TargetMode=\"External\"/></Relationships>");
                Part("xl/worksheets/_rels/sheet1.xml.rels",
                    $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    $"<Relationship Id=\"rId1\" Type=\"{ns}/hyperlink\" Target=\"https://example.com\" TargetMode=\"External\"/>" +
                    $"<Relationship Id=\"rId2\" Type=\"{ns}/hyperlink\" Target=\"..\\Notes\\n.docx\" TargetMode=\"External\"/>" +
                    $"<Relationship Id=\"rId3\" Type=\"{ns}/drawing\" Target=\"../drawings/drawing1.xml\"/></Relationships>");
            }
            var found = LinkExtractor.FromOffice(f);
            var dir = Path.GetDirectoryName(f)!;
            Assert.Equal(new[]
            {
                (LinkExtractor.KindExcel, @"D:\Rates\Rates 2024.xlsx"),
                (LinkExtractor.KindHyperlink, Path.GetFullPath(Path.Combine(dir, @"..\Notes\n.docx"))),
            }, found.Select(x => (x.Kind, x.Target!)).OrderBy(x => x.Item1));
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void Not_a_zip_yields_nothing()
    {
        var f = Path.GetTempFileName();
        try { File.WriteAllText(f, "encrypted or damaged"); Assert.Empty(LinkExtractor.FromOffice(f)); }
        finally { File.Delete(f); }
    }

    /// <summary>A minimal shell link (MS-SHLLINK): header, no ID list, LinkInfo with a local base path.</summary>
    private static byte[] Lnk(string basePath, string suffix = "")
    {
        var header = new byte[0x4C];
        BitConverter.GetBytes(0x4C).CopyTo(header, 0);
        BitConverter.GetBytes(0x2).CopyTo(header, 0x14);                                  // HasLinkInfo
        var b = Encoding.Latin1.GetBytes(basePath + "\0");
        var s = Encoding.Latin1.GetBytes(suffix + "\0");
        const int hdr = 0x1C;
        var li = new byte[hdr];
        BitConverter.GetBytes(hdr + b.Length + s.Length).CopyTo(li, 0);
        BitConverter.GetBytes(hdr).CopyTo(li, 4);
        BitConverter.GetBytes(0x1).CopyTo(li, 8);                                         // VolumeIDAndLocalBasePath
        BitConverter.GetBytes(hdr).CopyTo(li, 0x0C);                                      // VolumeID (not read)
        BitConverter.GetBytes(hdr).CopyTo(li, 0x10);                                      // LocalBasePath
        BitConverter.GetBytes(hdr + b.Length).CopyTo(li, 0x18);                           // CommonPathSuffix
        return header.Concat(li).Concat(b).Concat(s).ToArray();
    }

    [Fact]
    public void Shortcut_targets()
    {
        Assert.Equal(@"D:\Projects\Report.docx", LinkExtractor.ShortcutTarget(Lnk(@"D:\Projects\Report.docx")));
        Assert.Equal(@"D:\Projects\Sub", LinkExtractor.ShortcutTarget(Lnk(@"D:\Projects\", "Sub")));
        Assert.Null(LinkExtractor.ShortcutTarget(new byte[10]));
        Assert.Null(LinkExtractor.ShortcutTarget(Lnk(@"D:\x").Take(0x50).ToArray()));    // truncated
    }

    [Fact]
    public void Markdown_and_html_hyperlinks_to_files_only()
    {
        var md = """
            # Index
            See [Report A](reports/A.docx "the A report") and [B](<../shared/B report.pdf>).
            Web: [site](https://example.org/x.md), [mail](mailto:x@y.z), [anchor](#top), [same page](#a-b).
            [ref]: D:\Library\C.xlsx
            <a href="file:///D:/Library/D%20E.md#part">D</a> <a href='http://x/y.html'>web</a>
            """;
        var found = LinkExtractor.FromMarkup(md, @"D:\Docs\index.md").ToList();
        Assert.Equal(new[]
        {
            (2, @"D:\Docs\reports\A.docx"), (2, @"D:\shared\B report.pdf"), (4, @"D:\Library\C.xlsx"), (5, @"D:\Library\D E.md"),
        }, found.Select(f => (f.Line, f.Target!)));
        Assert.All(found, f => Assert.Equal(LinkExtractor.KindHyperlink, f.Kind));
    }

    /// <summary>Spot check of broken links (2026-11-30): an apostrophe cut a double-quoted href short, template variables
    /// read as files, and a docfx page's link to its built .html counted as broken.</summary>
    [Fact]
    public void Markup_false_breaks()
    {
        var html = """<link href="Smith's%20Blog_files/a.css"> <link href="$css$"> <a href="{{ url }}">x</a>""";
        Assert.Equal(new[] { @"D:\Saved\Smith's Blog_files\a.css" },
            LinkExtractor.FromMarkup(html, @"D:\Saved\page.htm").Select(f => f.Target!));

        var dir = Path.Combine(Path.GetTempPath(), "grepo-lx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "articles"));
        try
        {
            File.WriteAllText(Path.Combine(dir, @"articles\ref.md"), "# Ref");
            var found = LinkExtractor.FromMarkup("[ref](articles/ref.html#x) [gone](articles/gone.html)", Path.Combine(dir, "index.md"));
            Assert.Equal(new[] { Path.Combine(dir, @"articles\ref.md"), Path.Combine(dir, @"articles\gone.html") }, found.Select(f => f.Target!));
            // an HTML page's link to .html is not redirected
            Assert.Equal(Path.Combine(dir, @"articles\ref.html"),
                LinkExtractor.FromMarkup("<a href=\"articles/ref.html\">r</a>", Path.Combine(dir, "index.htm")).Single().Target);
        }
        finally { Directory.Delete(dir, true); }
    }
}
