// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using CCPDFReplace.Tests.Support;
using Xunit;

namespace CCPDFReplace.Tests;

/// <summary>
/// Documents what the program deliberately does NOT do (the "Known limitations" in the README).
/// Each test pins the current behaviour. When a limitation is removed on purpose, the test has to be changed
/// together with the code - that is the reminder that the README must be updated too.
/// </summary>
public class LimitationTests
{
    private const string Heading = "BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET";

    [Fact]
    public void Limitation_FilesWithXrefStreams_AreRejected()
    {
        // PDF 1.5 files may store the cross-reference table as a compressed stream. Not supported.
        var doc = DocFactory.Simple(Heading, new DocOptions { Xref = XrefStyle.XrefStream });

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(1, r.Cli.ExitCode);
        Assert.Null(r.Output);
        Assert.Contains("cross-reference streams", r.Cli.StdErr);
    }

    [Fact]
    public void Limitation_CompositeFonts_AreNotSearched()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET", null, new TestFont("F1", "Helvetica", FontKind.Type0));

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(2, r.Cli.ExitCode); // "not found"
    }

    [Fact]
    public void Limitation_TextSplitAcrossTwoOperators_IsNotFound()
    {
        // Many producers write one operator per word or per style. The match has to lie inside ONE operator.
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Inv) Tj (oice:) Tj ET");

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(2, r.Cli.ExitCode);
    }

    [Fact]
    public void Limitation_TextInsideFormXObjects_IsNotFound()
    {
        // A form XObject is a reusable page part that the page draws with "Do". Its content is not searched.
        const string formText = "BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET";
        var doc = DocFactory.Simple("q /Fm1 Do Q", new DocOptions
        {
            ExtraResources = b =>
            {
                int form = b.AddTextStream("/Type /XObject /Subtype /Form /BBox [0 0 595 842]", formText, false);
                return $"/XObject << /Fm1 {form} 0 R >>";
            }
        });

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(2, r.Cli.ExitCode);
    }

    [Fact]
    public void Limitation_ContentStreamsWithOtherFiltersThanFlate_AreNotSearched()
    {
        var doc = DocFactory.Simple(Heading, new DocOptions { AsciiHexContent = true });

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(2, r.Cli.ExitCode);
    }

    [Fact]
    public void Limitation_ResourcesInheritedFromThePageTree_AreNotUsed()
    {
        // The font dictionary sits on the /Pages node instead of on the page. The tool only reads the page itself.
        var doc = DocFactory.Simple(Heading, new DocOptions { InheritResources = true });

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(2, r.Cli.ExitCode);
    }

    [Fact]
    public void Limitation_TheOriginalTextStaysInTheFile_ItIsAnOverlayNotARedaction()
    {
        var doc = DocFactory.Simple(Heading);

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        // A text search or copy&paste in a PDF viewer finds BOTH the old and the new text.
        Assert.Equal("Invoice:Quote:", Verify.LetterText(pdf.GetPage(1)));
    }

    [Fact]
    public void Limitation_ALongerReplacement_DoesNotMoveTheRestOfTheLine()
    {
        // "Invoice" is replaced by a longer word. The text behind it stays where it was, so the two overlap.
        var doc = DocFactory.Simple("BT /F2 12 Tf 72 700 Td (Invoice number:) Tj ET");
        using var original = Verify.Open(doc.Bytes);
        double numberStartsAt = original.GetPage(1).Letters[8].StartBaseLine.X; // the "n" of "number"

        var r = Tool.Replace(doc.Bytes, "Invoice", "Delivery note", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var page = pdf.GetPage(1);
        var box = Assert.Single(Verify.WhiteBoxes(page));
        Assert.True(box.Right < numberStartsAt + 1, "The covering box only spans the original word.");
        var newText = Verify.LastLetters(page, "Delivery note");
        Assert.True(newText[^1].EndBaseLine.X > numberStartsAt, "The longer replacement runs into the text that follows.");
    }

    [Fact]
    public void NonStandardFontWithoutWidthsTable_IsRefused_InsteadOfDrawingABoxOfTheWrongSize()
    {
        // Without /Widths, the width of a font that is not one of the 14 standard fonts is unknown. The program has
        // to stop with an error rather than report success with a covering box that is far too narrow.
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET", null,
                                    new TestFont("F1", "SomeUnknownFont", FontKind.SimpleWithoutWidths));

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(1, r.Cli.ExitCode);
        Assert.Null(r.Output);
        Assert.Contains("/Widths", r.Cli.StdErr);
    }
}
