using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using A = DocumentFormat.OpenXml.Drawing;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Grepo.Core.Content;

/// <summary>What a document says: title, headings, canonical text, and fingerprints of its text and passages.</summary>
public sealed record DocText(string? Title, string? Author, string? ModifiedBy, IReadOnlyList<string> Headings,
    string Text, int Pages, bool Truncated, string? Err, string? TextFp, long[] Passages);

/// <summary>
/// Document text, read-only and offline (spec 3b, phase 5; libraries from spike S3, rule 1a): .docx/.docm/.dotx with the
/// OpenXml SDK (the run-walking approach of Contoso-Report-Tools' DocxReader: Text, tab and break children of runs, so
/// deleted text and field codes never enter), .pptx slides, .pdf with PdfPig's content-order extractor (S3: same length
/// as pypdf), .md/.txt as text. Every file is opened shared-read so an open document is still readable; nothing is
/// written. Legacy binary .doc/.ppt and .rtf are not extracted (listed, not read).
/// </summary>
public static partial class DocExtractor
{
    /// <summary>Bump when extraction or normalisation changes: every document is read again on the next pass.</summary>
    public const int Version = 1;
    public const int MaxChars = 2_000_000;               // a longer text is cut (flagged), the rest still searchable
    public const long MaxBytes = 200L * 1024 * 1024;     // S3: the worst files took 12-121 s; bigger ones are skipped
    public const int MinFpChars = 200;                   // too little text for a meaningful "same text"

    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".docx", ".docm", ".dotx", ".pptx", ".pptm", ".pdf", ".md", ".markdown", ".txt" };

    public static DocText Extract(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length > MaxBytes) return Fail("too-big");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            return ext switch
            {
                ".docx" or ".docm" or ".dotx" => Word(fs),
                ".pptx" or ".pptm" => Slides(fs),
                ".pdf" => Pdf(fs),
                ".md" or ".markdown" => Plain(fs, markdown: true),
                ".txt" => Plain(fs, markdown: false),
                _ => Fail("format not extracted"),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Fail("read: " + e.Message);
        }
        catch (Exception e)                                              // one bad file never stops a pass
        {
            return Fail("parse: " + e.GetType().Name);
        }
    }

    private static DocText Fail(string err) => new(null, null, null, Array.Empty<string>(), "", 0, false, err, null, Array.Empty<long>());

    // ---------- Word ----------

    private static DocText Word(Stream s)
    {
        using var doc = WordprocessingDocument.Open(s, false);
        var styles = new Dictionary<string, (string Name, int? Outline)>(StringComparer.Ordinal);
        foreach (var st in doc.MainDocumentPart?.StyleDefinitionsPart?.Styles?.Elements<W.Style>() ?? Enumerable.Empty<W.Style>())
            if (st.StyleId?.Value is { Length: > 0 } id)
                styles[id] = (st.StyleName?.Val?.Value ?? id, st.StyleParagraphProperties?.OutlineLevel?.Val?.Value);
        var paras = new List<string>();
        var headings = new List<string>();
        string? styledTitle = null;
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body != null)
            foreach (var p in body.Descendants<W.Paragraph>())
            {
                var text = RunText(p).Trim();
                if (text.Length == 0) continue;
                paras.Add(text);
                var sid = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
                var (name, outline) = sid != null && styles.TryGetValue(sid, out var st) ? st : (sid ?? "", null);
                int? level = p.ParagraphProperties?.OutlineLevel?.Val?.Value ?? outline;
                if (name.Equals("Title", StringComparison.OrdinalIgnoreCase)) styledTitle ??= text;
                else if (level is < 9 || name.StartsWith("heading", StringComparison.OrdinalIgnoreCase)) headings.Add(Clip(text));
            }
        var props = doc.PackageProperties;
        return Done(Blank(props.Title) ?? styledTitle, Blank(props.Creator), Blank(props.LastModifiedBy), headings, paras, 0);
    }

    /// <summary>A paragraph's visible text: Text, tab and break children of its runs (Contoso-Report-Tools DocxReader).</summary>
    private static string RunText(W.Paragraph p)
    {
        var sb = new StringBuilder();
        foreach (var run in p.Descendants<W.Run>())
            foreach (var child in run.ChildElements)
                switch (child)
                {
                    case W.Text t: sb.Append(t.Text); break;
                    case W.TabChar: sb.Append('\t'); break;
                    case W.Break or W.CarriageReturn: sb.Append(' '); break;
                }
        return sb.ToString();
    }

    // ---------- PowerPoint ----------

    private static DocText Slides(Stream s)
    {
        using var doc = PresentationDocument.Open(s, false);
        var part = doc.PresentationPart;
        var paras = new List<string>();
        var headings = new List<string>();
        int n = 0;
        foreach (var sid in part?.Presentation?.SlideIdList?.Elements<DocumentFormat.OpenXml.Presentation.SlideId>() ?? [])
        {
            if (sid.RelationshipId?.Value is not { } rid || part!.GetPartById(rid) is not SlidePart sp) continue;
            n++;
            bool first = true;
            foreach (var ap in sp.Slide?.Descendants<A.Paragraph>() ?? [])
            {
                var text = string.Concat(ap.Descendants<A.Text>().Select(t => t.Text)).Trim();
                if (text.Length == 0) continue;
                paras.Add(text);
                if (first) { headings.Add(Clip(text)); first = false; }   // a slide's first line is its title
            }
        }
        var props = doc.PackageProperties;
        return Done(Blank(props.Title) ?? headings.FirstOrDefault(), Blank(props.Creator), Blank(props.LastModifiedBy), headings, paras, n);
    }

    // ---------- PDF ----------

    private static DocText Pdf(Stream s)
    {
        var head = new byte[1024];
        int got = s.Read(head, 0, head.Length);
        if (Encoding.ASCII.GetString(head, 0, got).IndexOf("%PDF-", StringComparison.Ordinal) < 0) return Fail("not a PDF");
        s.Position = 0;
        using var pdf = PdfDocument.Open(s, new ParsingOptions { UseLenientParsing = true });
        var paras = new List<string>();
        int chars = 0;
        foreach (var page in pdf.GetPages())
        {
            var t = ContentOrderTextExtractor.GetText(page);
            chars += t.Length;
            paras.AddRange(t.Split('\n'));
            if (chars > MaxChars) break;
        }
        var headings = new List<string>();
        if (pdf.TryGetBookmarks(out var bm))
            foreach (var node in bm.GetNodes()) if (!string.IsNullOrWhiteSpace(node.Title)) headings.Add(Clip(node.Title.Trim()));
        var info = pdf.Information;
        var res = Done(Blank(info.Title), Blank(info.Author), null, headings, paras, pdf.NumberOfPages);
        // S3: under ~25 characters a page means a scan without a text layer (OCR is out of scope: listed, not read)
        return pdf.NumberOfPages > 0 && chars < 25 * pdf.NumberOfPages && res.Err == null ? res with { Err = "no text layer (scanned?)" } : res;
    }

    // ---------- text and Markdown ----------

    private static DocText Plain(Stream s, bool markdown)
    {
        var buf = new byte[Math.Min(s.Length, MaxChars * 2L)];
        int n = s.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(buf, 0, n); }
        catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(buf, 0, n); }   // not UTF-8: Windows text
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var lines = text.Split('\n');
        var headings = markdown ? lines.Where(l => MdHeading().IsMatch(l)).Select(l => Clip(l.TrimStart('#', ' ').Trim())).ToList() : new List<string>();
        return Done(markdown ? headings.FirstOrDefault() : null, null, null, headings, lines, 0);
    }

    // ---------- canonical text and fingerprints ----------

    private static DocText Done(string? title, string? author, string? modifiedBy, List<string> headings, IEnumerable<string> paras, int pages)
    {
        var text = Canonical(paras);
        bool cut = text.Length > MaxChars;
        if (cut) text = text[..MaxChars];
        var fp = text.Length >= MinFpChars ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant() : null;
        string? W(string? v) => v is null ? null : Wellformed(v);
        return new DocText(title is null ? null : Clip(Wellformed(title)), W(author), W(modifiedBy),
            headings.Take(500).Select(h => Clip(Wellformed(h))).ToList(), text, pages, cut,
            text.Length == 0 ? "no text" : null, fp, Passages(text));
    }

    /// <summary>
    /// Spec 3b text fingerprint input: Unicode NFC, whitespace runs (tabs, no-break spaces) as one space, each paragraph
    /// trimmed, empty ones dropped, paragraphs joined by single newlines. Extractor output is never hashed directly
    /// (S3: 13/100 matched raw).
    /// </summary>
    public static string Canonical(IEnumerable<string> paragraphs)
    {
        var sb = new StringBuilder();
        foreach (var raw in paragraphs)
        {
            var p = Spaces().Replace(Wellformed(raw).Normalize(NormalizationForm.FormC), " ").Trim();
            if (p.Length == 0) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(p);
        }
        return sb.ToString();
    }

    /// <summary>Lone UTF-16 surrogates (broken PDF text, truncated files) replaced by U+FFFD: PostgreSQL and NFC reject them.</summary>
    public static string Wellformed(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (char.IsHighSurrogate(ch) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { i++; continue; }
            if (char.IsSurrogate(ch) || ch == '\0')
            {
                var sb = new StringBuilder(s.Length);
                for (int j = 0; j < s.Length; j++)
                {
                    char c = s[j];
                    if (char.IsHighSurrogate(c) && j + 1 < s.Length && char.IsLowSurrogate(s[j + 1])) { sb.Append(c).Append(s[++j]); }
                    else if (c == '\0') { }
                    else sb.Append(char.IsSurrogate(c) ? '\uFFFD' : c);
                }
                return sb.ToString();
            }
        }
        return s;
    }

    public const int PassageMinChars = 60, PassageMinWords = 8, MaxPassages = 4000;

    /// <summary>
    /// Fingerprints of the text's sentences (64-bit, sorted, unique): what lets the catalog find a passage of a
    /// restricted document inside another file (spec 3g, bleed). Sentences shorter than 60 characters or 8 words are
    /// too common to mean anything; case and spacing are ignored.
    /// </summary>
    public static long[] Passages(string canonical)
    {
        var set = new HashSet<long>();
        foreach (var sentence in SentenceSplit().Split(canonical))
        {
            var t = sentence.Trim();
            if (t.Length < PassageMinChars) continue;
            var norm = Words().Replace(t.ToLower(CultureInfo.InvariantCulture), " ").Trim();
            if (norm.Count(c => c == ' ') + 1 < PassageMinWords) continue;
            set.Add(BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(norm)), 0));
            if (set.Count >= MaxPassages) break;
        }
        var arr = set.ToArray();
        Array.Sort(arr);
        return arr;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static string Clip(string s)
    {
        if (s.Length <= 300) return s;
        int n = char.IsHighSurrogate(s[298]) ? 298 : 299;                 // never cut a surrogate pair
        return s[..n] + "…";
    }

    [GeneratedRegex(@"[\s   ]+")] private static partial Regex Spaces();
    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+\S")] private static partial Regex MdHeading();
    [GeneratedRegex(@"(?<=[.!?])\s+|\n")] private static partial Regex SentenceSplit();
    [GeneratedRegex(@"[^\p{L}\p{N}]+")] private static partial Regex Words();
}
