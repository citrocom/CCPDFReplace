// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using System.Text;
using System.Text.RegularExpressions;
using CCPDFReplace.Tests.Support;
using Xunit;

namespace CCPDFReplace.Tests;

/// <summary>
/// Checks that the result is a valid PDF for every way a page can be built (inline or indirect resources,
/// one stream or many, shared objects, several revisions, ...), and that the original file is preserved.
/// </summary>
public class StructureTests
{
    private const double Tolerance = 0.02;

    // ---------------------------------------------------------------------------------------------------
    // All combinations of page layout
    // ---------------------------------------------------------------------------------------------------

    public static IEnumerable<object[]> PageLayouts()
    {
        foreach (var contents in Enum.GetValues<ContentsLayout>())
            foreach (var resources in Enum.GetValues<Placement>())
                foreach (var fontDict in Enum.GetValues<Placement>())
                    foreach (var compress in new[] { true, false })
                        yield return new object[] { contents, resources, fontDict, compress };
    }

    [Theory]
    [MemberData(nameof(PageLayouts))]
    public void EveryPageLayout_IsHandled(ContentsLayout contents, Placement resources, Placement fontDict, bool compress)
    {
        // The text object is split across two content streams (allowed by the PDF specification: the streams are
        // read as one long stream). For "SingleStream" the two parts are joined into one stream.
        var streams = new[] { "BT /F1 14 Tf 72 700 Td", "(Invoice:) Tj ET" };
        var doc = DocFactory.Create(new[] { streams }, null,
            new DocOptions { Contents = contents, Resources = resources, FontDict = fontDict, Compress = compress });

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Delivery note:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        Verify.AssertOriginalIsPrefix(doc.Bytes, r.Output!);
        using var pdf = Verify.Open(r.Output!);
        Assert.Equal(1, pdf.NumberOfPages);
        var page = pdf.GetPage(1);
        Assert.Equal("Invoice:Delivery note:", Verify.LetterText(page)); // old text first, replacement drawn on top of it
        var letters = Verify.LastLetters(page, "Delivery note:");
        Assert.Equal(72, letters[0].StartBaseLine.X, Tolerance);
        Assert.Equal(700, letters[0].StartBaseLine.Y, Tolerance);
        Assert.Single(Verify.WhiteBoxes(page));
    }

    // ---------------------------------------------------------------------------------------------------
    // Objects shared between pages
    // ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false, Placement.Indirect)] // own resources per page, shared font dictionary
    [InlineData(true, Placement.Direct)]    // ONE shared resources object (the font dictionary sits inside it)
    [InlineData(true, Placement.Indirect)]  // shared resources object AND shared font dictionary
    public void PagesThatShareObjects_AllGetTheirReplacement(bool shareResources, Placement fontDict)
    {
        // If two pages share an object, the changes for BOTH pages have to end up in the same new version of it.
        var pages = new[]
        {
            new[] { "BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET" },
            new[] { "BT /F2 10 Tf 72 500 Td (Invoice:) Tj ET" },
            new[] { "BT /F1 12 Tf 72 300 Td (Invoice:) Tj ET" },
        };
        var doc = DocFactory.Create(pages, null,
            new DocOptions { Resources = Placement.Indirect, ShareResources = shareResources, FontDict = fontDict });

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 0);

        Assert.Equal(0, r.Cli.ExitCode);
        Verify.AssertOriginalIsPrefix(doc.Bytes, r.Output!);
        using var pdf = Verify.Open(r.Output!);
        Assert.Equal(3, pdf.NumberOfPages);
        double[] y = { 700, 500, 300 };
        string[] font = { "Times-Bold", "Helvetica", "Times-Bold" };
        for (int i = 1; i <= 3; i++)
        {
            var page = pdf.GetPage(i);
            var letters = Verify.LastLetters(page, "Quote:");
            Assert.Equal(y[i - 1], letters[0].StartBaseLine.Y, Tolerance);
            Assert.Contains(font[i - 1], letters[0].FontName, StringComparison.OrdinalIgnoreCase);
            Assert.Single(Verify.WhiteBoxes(page));
        }
    }

    [Fact]
    public void AnExistingFontResourceNamedCCX1_IsNotOverwritten()
    {
        // The tool names its fonts CCX1, CCX2, ... A page that already uses such a name must keep its font.
        var fonts = new[] { new TestFont("F1", "Times-Bold"), new TestFont("CCX1", "Courier") };
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET BT /CCX1 10 Tf 72 600 Td (Body text) Tj ET", null, fonts);

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var page = pdf.GetPage(1);
        var body = Verify.LastLetters(page, "Body text");
        Assert.Contains("Courier", body[0].FontName, StringComparison.OrdinalIgnoreCase); // still Courier, not replaced
        Assert.Contains("Times-Bold", Verify.LastLetters(page, "Quote:")[0].FontName, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------------------------------------
    // Font choice
    // ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Times-Roman")]
    [InlineData("Times-Bold")]
    [InlineData("Times-Italic")]
    [InlineData("Times-BoldItalic")]
    [InlineData("Helvetica")]
    [InlineData("Helvetica-Bold")]
    [InlineData("Helvetica-Oblique")]
    [InlineData("Helvetica-BoldOblique")]
    [InlineData("Courier")]
    [InlineData("Courier-Bold")]
    [InlineData("Courier-Oblique")]
    [InlineData("Courier-BoldOblique")]
    public void ReplacementUsesTheStandardFontThatMatchesTheOriginal(string baseFont)
    {
        var doc = DocFactory.Simple("BT /F9 14 Tf 72 700 Td (Invoice:) Tj ET", null, new TestFont("F9", baseFont));

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var letters = Verify.LastLetters(pdf.GetPage(1), "Quote:");
        Assert.Equal(baseFont, letters[0].FontName!.Split('+').Last(), ignoreCase: true);
    }

    [Fact]
    public void SeveralStylesInOneRun_EachKeepsItsOwnReplacementFont()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET BT /F2 10 Tf 72 600 Td (Invoice date) Tj ET");

        var r = Tool.Replace(doc.Bytes, "Invoice", "Quote", 0);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var page = pdf.GetPage(1);
        Assert.Equal(2, Verify.WhiteBoxes(page).Count);
        var all = page.Letters.ToList();
        var quotes = Enumerable.Range(0, all.Count - 4).Where(i => string.Concat(all.Skip(i).Take(5).Select(l => l.Value)) == "Quote").ToList();
        Assert.Equal(2, quotes.Count);
        Assert.Contains("Times-Bold", all[quotes[0]].FontName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Helvetica", all[quotes[1]].FontName, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------------------------------------
    // Which occurrence is replaced
    // ---------------------------------------------------------------------------------------------------

    private static BuiltDoc ThreeMatchesOnTwoPages() => DocFactory.Create(new[]
    {
        new[] { "BT /F1 14 Tf 72 700 Td (Invoice A) Tj ET BT /F1 14 Tf 72 600 Td (Invoice B) Tj ET" },
        new[] { "BT /F1 14 Tf 72 500 Td (Invoice C) Tj ET" },
    });

    [Theory]
    [InlineData(0, new[] { 700, 600 }, new[] { 500 })] // all three
    [InlineData(1, new[] { 700 }, new int[0])]         // the first one
    [InlineData(2, new[] { 600 }, new int[0])]         // the second one
    [InlineData(3, new int[0], new[] { 500 })]         // the third one is on page 2: counted over the whole document
    public void OccurrenceNumber_SelectsTheMatch_CountedOverTheWholeDocument(int occurrence, int[] page1Rows, int[] page2Rows)
    {
        var doc = ThreeMatchesOnTwoPages();

        var r = Tool.Replace(doc.Bytes, "Invoice", "Quote", occurrence);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        AssertReplacedRows(pdf.GetPage(1), page1Rows, "Quote");
        AssertReplacedRows(pdf.GetPage(2), page2Rows, "Quote");
    }

    private static void AssertReplacedRows(UglyToad.PdfPig.Content.Page page, int[] expectedRows, string replacement)
    {
        // The covering boxes (bottom edge is below the baseline) must belong to exactly the expected text rows.
        var boxes = Verify.WhiteBoxes(page);
        Assert.Equal(expectedRows.Length, boxes.Count);
        foreach (int row in expectedRows)
            Assert.Contains(boxes, b => b.Bottom < row && b.Top > row);
        Assert.Equal(expectedRows.Length, CountOccurrences(Verify.LetterText(page), replacement));
    }

    private static int CountOccurrences(string text, string part)
    {
        int n = 0, i = 0;
        while ((i = text.IndexOf(part, i, StringComparison.Ordinal)) >= 0) { n++; i += part.Length; }
        return n;
    }

    [Fact]
    public void TwoMatchesInsideOneTextOperator_AreBothReplaced()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice - Invoice) Tj ET");

        var r = Tool.Replace(doc.Bytes, "Invoice", "Quote", 0);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var page = pdf.GetPage(1);
        var boxes = Verify.WhiteBoxes(page).OrderBy(b => b.Left).ToList();
        Assert.Equal(2, boxes.Count);
        Assert.True(boxes[1].Left > boxes[0].Right, "The two boxes must not overlap.");
    }

    // ---------------------------------------------------------------------------------------------------
    // How strings are written in the content stream
    // ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("<496E766F6963653A> Tj")]                    // hexadecimal string
    [InlineData("(Invo\\151ce:) Tj")]                        // octal escape (\151 = "i")
    [InlineData("(Invoice\\:) Tj")]                          // escaped ordinary character (the backslash is dropped)
    [InlineData("(Inv\\\noice:) Tj")]                        // line continuation: backslash + line feed is removed
    public void StringSyntaxVariants_AreDecoded(string show)
    {
        var doc = DocFactory.Simple($"BT /F1 14 Tf 72 700 Td {show} ET");

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
    }

    [Fact]
    public void EscapedParenthesesInTheOriginal_AreFound()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Price \\(net\\): 10) Tj ET");

        var r = Tool.Replace(doc.Bytes, "Price (net):", "Cost:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
    }

    [Fact]
    public void InlineImage_WithBinaryDataThatBreaksTheSyntax_IsSkipped()
    {
        // The 4 bytes of the image data are "((((": read as PDF syntax they would open a string that swallows the
        // text after the image. The tool has to skip the data up to the closing "EI" instead.
        var doc = DocFactory.Simple(
            "q 10 0 0 10 50 50 cm BI /W 2 /H 2 /CS /G /BPC 8 ID ((((\nEI Q BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET");

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        Assert.Equal(700, Verify.LastLetters(pdf.GetPage(1), "Quote:")[0].StartBaseLine.Y, Tolerance);
    }

    // ---------------------------------------------------------------------------------------------------
    // Files with several revisions, damaged files, identifiers
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public void FileWithSeveralRevisions_UsesTheNewestVersionOfEveryObject()
    {
        // Revision 1 says "Invoice:". Revision 2 replaces the content stream object by one that says "Quote:".
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET", new DocOptions { Compress = false });
        string newContent = "BT /F1 14 Tf 72 700 Td (Quote:) Tj ET";
        byte[] twoRevisions = PdfBuilder.AppendRevision(doc.Bytes, doc.Root, doc.Size,
            new[] { (doc.ContentObjects[0][0], $"<< /Length {newContent.Length} >>\nstream\n{newContent}\nendstream") });

        // The old text is gone in the newest revision ...
        var oldText = Tool.Replace(twoRevisions, "Invoice:", "X", 1);
        Assert.Equal(2, oldText.Cli.ExitCode);

        // ... and the new text can be replaced; the result then has three revisions.
        var r = Tool.Replace(twoRevisions, "Quote:", "Offer:", 1);
        Assert.Equal(0, r.Cli.ExitCode);
        Verify.AssertOriginalIsPrefix(twoRevisions, r.Output!);
        using var pdf = Verify.Open(r.Output!);
        Assert.Equal("Quote:Offer:", Verify.LetterText(pdf.GetPage(1)));
    }

    [Fact]
    public void ResultOfAnEarlierRun_CanBeProcessedAgain()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET BT /F2 10 Tf 72 600 Td (Total: 10) Tj ET");

        var first = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);
        Assert.Equal(0, first.Cli.ExitCode);
        var second = Tool.Replace(first.Output!, "Total:", "Sum:", 1);

        Assert.Equal(0, second.Cli.ExitCode);
        Verify.AssertOriginalIsPrefix(first.Output!, second.Output!);
        using var pdf = Verify.Open(second.Output!);
        var page = pdf.GetPage(1);
        Assert.Equal(2, Verify.WhiteBoxes(page).Count);
        Assert.Equal(700, Verify.LastLetters(page, "Quote:")[0].StartBaseLine.Y, Tolerance);
        Assert.Equal(600, Verify.LastLetters(page, "Sum:")[0].StartBaseLine.Y, Tolerance);
    }

    [Fact]
    public void DamagedStartXref_StillWorks_BecauseTheFileIsScannedForObjects()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET", new DocOptions { Xref = XrefStyle.ClassicBrokenStartXref });

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        Verify.AssertOriginalIsPrefix(doc.Bytes, r.Output!);
        // The overlay stream is stored uncompressed, so it can be found in the appended part of the file.
        string appended = Encoding.Latin1.GetString(r.Output!, doc.Bytes.Length, r.Output!.Length - doc.Bytes.Length);
        Assert.Contains("(Quote:) Tj", appended);
    }

    [Fact]
    public void ResultOfADamagedFile_IsReadableByAStrictReader_BecauseItGetsACompleteXrefWithoutPrev()
    {
        // The broken xref section of the input must not be referenced with /Prev; instead the appended section
        // lists every object. PdfPig does not repair files, so it can only open the result if that is correct.
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET", new DocOptions { Xref = XrefStyle.ClassicBrokenStartXref });

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        string appended = Encoding.Latin1.GetString(r.Output!, doc.Bytes.Length, r.Output!.Length - doc.Bytes.Length);
        Assert.DoesNotContain("/Prev", appended);
        Assert.Contains("0000000000 65535 f", appended);
        using var pdf = Verify.Open(r.Output!);
        var page = pdf.GetPage(1);
        Assert.Equal(700, Verify.LastLetters(page, "Quote:")[0].StartBaseLine.Y, Tolerance);
        Assert.Single(Verify.WhiteBoxes(page));
    }

    [Fact]
    public void ResultOfADamagedFile_CanBeProcessedAgain()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET BT /F2 10 Tf 72 600 Td (Total: 10) Tj ET",
                                    new DocOptions { Xref = XrefStyle.ClassicBrokenStartXref });
        var first = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);
        Assert.Equal(0, first.Cli.ExitCode);

        var second = Tool.Replace(first.Output!, "Total:", "Sum:", 1);

        Assert.Equal(0, second.Cli.ExitCode);
        Verify.AssertOriginalIsPrefix(first.Output!, second.Output!);
        using var pdf = Verify.Open(second.Output!);
        var page = pdf.GetPage(1);
        Assert.Equal(2, Verify.WhiteBoxes(page).Count);
        Assert.Equal(600, Verify.LastLetters(page, "Sum:")[0].StartBaseLine.Y, Tolerance);
    }

    [Theory]
    [InlineData("Helvetica", "Helvetica")]
    [InlineData("Helvetica-Bold", "Helvetica-Bold")]
    [InlineData("Times-Roman", "Times-Roman")]
    [InlineData("Times-BoldItalic", "Times-BoldItalic")]
    [InlineData("Courier", "Courier")]
    [InlineData("Arial", "Helvetica")]             // common alternative names are mapped like PDF viewers do
    [InlineData("Arial,Bold", "Helvetica-Bold")]
    [InlineData("TimesNewRomanPSMT", "Times-Roman")]
    [InlineData("ABCDEF+Helvetica", "Helvetica")]  // subset prefix
    public void StandardFontWithoutWidthsTable_IsMeasuredWithTheBuiltInWidths(string baseFont, string metricsOf)
    {
        // The PDF specification allows leaving out /Widths for the 14 standard fonts. The covering box must
        // still span exactly the matched text. Expected width: Adobe core font metrics (test copy), by hand.
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice number:) Tj ET", null,
                                    new TestFont("F1", baseFont, FontKind.SimpleWithoutWidths));

        var r = Tool.Replace(doc.Bytes, "Invoice", "Quote", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        var table = StandardFontWidths.For(metricsOf)!;
        double width = "Invoice".Sum(c => table[c - 32]) / 1000.0 * 14;
        double pad = 14 * 0.04;
        // The box is read from the appended (uncompressed) overlay stream, not with PdfPig: PdfPig itself cannot
        // open fonts with alternative names such as "Arial" when /Widths is missing. The overlay draws the box in
        // the run coordinate system (here: origin at the start of the text), so x = -pad and w = width + 2 pad.
        string appended = Encoding.Latin1.GetString(r.Output!, doc.Bytes.Length, r.Output!.Length - doc.Bytes.Length);
        var m = Regex.Match(appended, @"1 1 1 rg\r\n(\S+) (\S+) (\S+) (\S+) re f");
        Assert.True(m.Success, "The overlay with the covering box was not found.");
        double x = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        double w = double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("1 0 0 1 72 700 cm", appended);
        Assert.Equal(-pad, x, 0.02);
        Assert.Equal(width + 2 * pad, w, 0.02);
    }

    [Fact]
    public void TextInsertedByAnEarlierRun_CanBeReplacedAgain()
    {
        // The replacement font written by the tool is a standard font without /Widths. A second run must still
        // measure that text correctly (built-in widths) and cover it completely.
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET");
        var first = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);
        Assert.Equal(0, first.Cli.ExitCode);

        var second = Tool.Replace(first.Output!, "Quote:", "Offer:", 1);

        Assert.Equal(0, second.Cli.ExitCode);
        var table = StandardFontWidths.For("Times-Bold")!; // the substitute for the bold serif heading
        double width = "Quote:".Sum(c => table[c - 32]) / 1000.0 * 14;
        double pad = 14 * 0.04;
        using var pdf = Verify.Open(second.Output!);
        var page = pdf.GetPage(1);
        var boxes = Verify.WhiteBoxes(page);
        Assert.Equal(2, boxes.Count);
        Assert.Contains(boxes, b => Math.Abs(b.Left - (72 - pad)) < 0.02 && Math.Abs(b.Right - (72 + width + pad)) < 0.02);
        Assert.Equal("Offer:", string.Concat(Verify.LastLetters(page, "Offer:").Select(l => l.Value)));
    }

    [Fact]
    public void FileIdentifier_IsPreservedByteForByte_EvenWithLineBreaksInIt()
    {
        // 0D 0A is CR LF: a literal string that is read and written again would normally turn this into one LF.
        byte[] id = { 0x0D, 0x0A, 0x41, 0x00, 0xFF, 0x28, 0x29, 0x5C, 0x0A, 0x0D, 0x42, 0x10, 0x11, 0x12, 0x13, 0x14 };
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET", new DocOptions { Id = id, LiteralId = true });

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        string tail = Encoding.Latin1.GetString(r.Output!, doc.Bytes.Length, r.Output!.Length - doc.Bytes.Length);
        var m = Regex.Match(tail, @"/ID\s*\[\s*<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*\]");
        Assert.True(m.Success, "The new trailer must contain the /ID.");
        Assert.Equal(Convert.ToHexString(id), m.Groups[1].Value.ToUpperInvariant());
        Assert.Equal(Convert.ToHexString(id), m.Groups[2].Value.ToUpperInvariant());
    }

    [Fact]
    public void OutputMayBeTheSameFileAsTheInput()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET");
        using var dir = new TempDir();
        string path = dir.Write("same.pdf", doc.Bytes);

        var cli = Cli.Run(path, "Invoice:", "Quote:", "1", path);

        Assert.Equal(0, cli.ExitCode);
        byte[] result = File.ReadAllBytes(path);
        Verify.AssertOriginalIsPrefix(doc.Bytes, result);
        using var pdf = Verify.Open(result);
        Assert.Equal(700, Verify.LastLetters(pdf.GetPage(1), "Quote:")[0].StartBaseLine.Y, Tolerance);
    }
}
