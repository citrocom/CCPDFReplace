// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using System.Text;

namespace CCPDFReplace.Tests.Support;

/// <summary>Where a part of the page is stored: written inline in its parent object, or as an object of its own.</summary>
public enum Placement { Direct, Indirect }

/// <summary>How the page's <c>/Contents</c> entry is built.</summary>
public enum ContentsLayout
{
    /// <summary>One stream, referenced directly.</summary>
    SingleStream,
    /// <summary>An array written inline in the page: <c>/Contents [5 0 R 6 0 R]</c>.</summary>
    DirectArray,
    /// <summary>A reference to an array object: <c>/Contents 7 0 R</c> where object 7 is <c>[5 0 R 6 0 R]</c>.</summary>
    IndirectArray
}

/// <summary>What kind of font dictionary to generate.</summary>
public enum FontKind
{
    /// <summary>A simple Type1 font with /FirstChar, /Widths and a /FontDescriptor (what most PDF producers write).</summary>
    Simple,
    /// <summary>A simple font WITHOUT /Widths. Allowed by the PDF specification for the 14 standard fonts.</summary>
    SimpleWithoutWidths,
    /// <summary>A composite (Type0 / CID) font. Not supported by the tool.</summary>
    Type0
}

/// <summary>A font that a test page uses.</summary>
/// <param name="ResName">The name in the page's font resources, without slash (for example <c>F1</c>).</param>
/// <param name="BaseFont">The PostScript name, for example <c>Times-Bold</c>. Must be one of the 14 standard names so that the second reader can handle it.</param>
public sealed record TestFont(string ResName, string BaseFont, FontKind Kind = FontKind.Simple);

/// <summary>Options for <see cref="DocFactory.Create"/>.</summary>
public sealed record DocOptions
{
    public ContentsLayout Contents { get; init; } = ContentsLayout.SingleStream;
    public Placement Resources { get; init; } = Placement.Indirect;
    public Placement FontDict { get; init; } = Placement.Direct;
    public bool Compress { get; init; } = true;
    /// <summary>All pages share ONE resources object (only with <see cref="Resources"/> = Indirect).</summary>
    public bool ShareResources { get; init; }
    public XrefStyle Xref { get; init; } = XrefStyle.Classic;
    /// <summary>The file identifier (/ID); null for none.</summary>
    public byte[]? Id { get; init; }
    public bool LiteralId { get; init; }
    /// <summary>Encode the content streams with ASCIIHexDecode instead of Flate (a filter the tool does not decode).</summary>
    public bool AsciiHexContent { get; init; }
    /// <summary>Put /Resources on the /Pages node instead of on every page (resources are then inherited).</summary>
    public bool InheritResources { get; init; }
    /// <summary>
    /// Write the real glyph widths of the standard fonts into /Widths (for the sample files, so that they look like
    /// real documents). The default is a simple synthetic table that is easy to calculate with in tests.
    /// </summary>
    public bool RealisticWidths { get; init; }
    /// <summary>
    /// Optional: adds extra objects and returns extra entries for the resources dictionary, for example
    /// <c>/XObject &lt;&lt; /Fm1 12 0 R &gt;&gt;</c>.
    /// </summary>
    public Func<PdfBuilder, string>? ExtraResources { get; init; }
}

/// <summary>A generated document with the object numbers tests may need.</summary>
public sealed record BuiltDoc(byte[] Bytes, int Root, int Size, IReadOnlyList<int> PageObjects,
                              IReadOnlyList<IReadOnlyList<int>> ContentObjects);

/// <summary>
/// Known glyph widths and vertical metrics of the generated fonts. The tests use them to calculate where text
/// has to be, independently of the program under test.
/// </summary>
public static class FontMetrics
{
    /// <summary>Width of a character code in 1/1000 em. (Invented but plausible values; the same for all test fonts.)</summary>
    public static int Width(int code) => code switch
    {
        32 => 278,
        'i' or 'j' or 'l' or '.' or ',' or ':' or ';' or '!' or '\'' => 278,
        'f' or 't' or 'I' or '(' or ')' or '-' or 'r' => 333,
        'm' or 'M' => 833,
        'w' => 722,
        'W' => 944,
        >= 'A' and <= 'Z' => 667,
        _ => 556
    };

    /// <summary>Width of a text in points at the given font size, without any spacing parameters.</summary>
    public static double TextWidth(string text, double fontSize) =>
        text.Sum(c => Width(c)) / 1000.0 * fontSize;

    /// <summary>The ascent (in 1/1000 em) written to the font descriptor.</summary>
    public static int Ascent(string baseFont) =>
        baseFont.StartsWith("Times") ? 683 : baseFont.StartsWith("Courier") ? 629 : 718;

    /// <summary>The descent (negative, in 1/1000 em) written to the font descriptor.</summary>
    public static int Descent(string baseFont) =>
        baseFont.StartsWith("Times") ? -217 : baseFont.StartsWith("Courier") ? -157 : -207;
}

/// <summary>Creates complete test PDFs.</summary>
public static class DocFactory
{
    public static readonly TestFont DefaultBold = new("F1", "Times-Bold");
    public static readonly TestFont DefaultBody = new("F2", "Helvetica");

    /// <summary>A page of one stream with the given content.</summary>
    public static BuiltDoc Simple(string content, DocOptions? options = null, params TestFont[] fonts) =>
        Create(new[] { new[] { content } }, fonts.Length == 0 ? null : fonts, options);

    /// <summary>
    /// Creates a document. <paramref name="pages"/>: for each page, the texts of its content streams
    /// (one text = one stream when the layout is an array; joined by a line feed for a single stream).
    /// </summary>
    public static BuiltDoc Create(IReadOnlyList<string[]> pages, IReadOnlyList<TestFont>? fonts = null, DocOptions? options = null)
    {
        var o = options ?? new DocOptions();
        fonts ??= new[] { DefaultBold, DefaultBody };
        var b = new PdfBuilder();
        int catalog = b.Reserve();
        int pagesNode = b.Reserve();

        // ---- fonts (shared by all pages) ----
        var fontRefs = new List<string>();
        foreach (var f in fonts) fontRefs.Add($"/{f.ResName} {AddFont(b, f, o)} 0 R");
        string fontDictBody = "<< " + string.Join(" ", fontRefs) + " >>";
        string fontEntry = o.FontDict == Placement.Indirect ? $"/Font {b.Add(fontDictBody)} 0 R" : $"/Font {fontDictBody}";
        string extra = o.ExtraResources?.Invoke(b) ?? "";
        string resourcesBody = $"<< {fontEntry} {extra} >>";
        int? sharedResources = o.Resources == Placement.Indirect && o.ShareResources ? b.Add(resourcesBody) : null;

        // ---- pages ----
        var pageNums = new List<int>();
        var contentNums = new List<IReadOnlyList<int>>();
        foreach (var streams in pages)
        {
            var nums = new List<int>();
            string contentsEntry;
            if (o.Contents == ContentsLayout.SingleStream)
            {
                int n = AddContent(b, string.Join("\n", streams), o);
                nums.Add(n);
                contentsEntry = $"/Contents {n} 0 R";
            }
            else
            {
                foreach (var s in streams) nums.Add(AddContent(b, s, o));
                string arr = "[" + string.Join(" ", nums.Select(n => $"{n} 0 R")) + "]";
                contentsEntry = o.Contents == ContentsLayout.DirectArray ? $"/Contents {arr}" : $"/Contents {b.Add(arr)} 0 R";
            }

            string resourcesEntry = o.InheritResources ? ""
                : o.Resources == Placement.Direct ? $"/Resources {resourcesBody}"
                : sharedResources.HasValue ? $"/Resources {sharedResources} 0 R"
                : $"/Resources {b.Add(resourcesBody)} 0 R";

            int page = b.Add($"<< /Type /Page /Parent {pagesNode} 0 R /MediaBox [0 0 595 842] {resourcesEntry} {contentsEntry} >>");
            pageNums.Add(page);
            contentNums.Add(nums);
        }

        string inherited = o.InheritResources ? $" /Resources {resourcesBody}" : "";
        b.Set(pagesNode, $"<< /Type /Pages /Kids [{string.Join(" ", pageNums.Select(n => $"{n} 0 R"))}] /Count {pageNums.Count}{inherited} >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pagesNode} 0 R >>");

        byte[] bytes = b.Build(catalog, o.Xref, o.Id, o.LiteralId);
        return new BuiltDoc(bytes, catalog, b.Count + 1, pageNums, contentNums);
    }

    private static int AddContent(PdfBuilder b, string text, DocOptions o) =>
        o.AsciiHexContent
            ? b.AddTextStream("/Filter /ASCIIHexDecode", Convert.ToHexString(Encoding.Latin1.GetBytes(text)) + ">", false)
            : b.AddTextStream("", text, o.Compress);

    private static int AddFont(PdfBuilder b, TestFont f, DocOptions o)
    {
        switch (f.Kind)
        {
            case FontKind.Type0:
            {
                int desc = b.Add($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{f.BaseFont} " +
                                 "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /DW 1000 >>");
                return b.Add($"<< /Type /Font /Subtype /Type0 /BaseFont /{f.BaseFont} /Encoding /Identity-H /DescendantFonts [{desc} 0 R] >>");
            }
            case FontKind.SimpleWithoutWidths:
                return b.Add($"<< /Type /Font /Subtype /Type1 /BaseFont /{f.BaseFont} /Encoding /WinAnsiEncoding >>");
            default:
            {
                int descriptor = b.Add($"<< /Type /FontDescriptor /FontName /{f.BaseFont} /Flags 32 /FontBBox [-200 -250 1100 950] " +
                                       $"/ItalicAngle 0 /Ascent {FontMetrics.Ascent(f.BaseFont)} /Descent {FontMetrics.Descent(f.BaseFont)} " +
                                       "/CapHeight 650 /StemV 90 /MissingWidth 500 >>");
                int[]? real = o.RealisticWidths ? StandardFontWidths.For(f.BaseFont) : null;
                var widths = new StringBuilder();
                for (int code = 32; code <= 255; code++)
                    widths.Append(real != null ? real[code - 32] : FontMetrics.Width(code)).Append(' ');
                return b.Add($"<< /Type /Font /Subtype /Type1 /BaseFont /{f.BaseFont} /Encoding /WinAnsiEncoding " +
                             $"/FirstChar 32 /LastChar 255 /Widths [{widths}] /FontDescriptor {descriptor} 0 R >>");
            }
        }
    }
}
