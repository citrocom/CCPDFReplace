// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using CCPDFReplace.Tests.Support;
using Xunit;

namespace CCPDFReplace.Tests;

/// <summary>
/// Checks WHERE the replacement is drawn: the covering rectangle and the first letter of the new text are compared
/// with positions calculated by hand from the PDF specification, for text positioned in different ways.
/// </summary>
public class PositionTests
{
    private const double Tolerance = 0.02; // points

    [Fact]
    public void Heading_IsReplacedAtTheSamePositionAndSize()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET");

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Delivery note:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        Verify.AssertOriginalIsPrefix(doc.Bytes, r.Output!);
        using var pdf = Verify.Open(r.Output!);
        var page = pdf.GetPage(1);

        // The new text starts where the old one started, in the same size and in a matching font.
        var letters = Verify.LastLetters(page, "Delivery note:");
        Assert.Equal(72, letters[0].StartBaseLine.X, Tolerance);
        Assert.Equal(700, letters[0].StartBaseLine.Y, Tolerance);
        Assert.Equal(14, letters[0].FontSize, 0.01);
        Assert.Contains("Times-Bold", letters[0].FontName, StringComparison.OrdinalIgnoreCase);

        // The old text is covered by exactly one white rectangle of the expected size.
        var box = Assert.Single(Verify.WhiteBoxes(page));
        var expected = Verify.ExpectedOverlayBox(new double[] { 1, 0, 0, 1, 72, 700 }, "Times-Bold", 14,
                                                 0, FontMetrics.TextWidth("Invoice:", 14));
        Verify.AssertBox(expected, box, Tolerance);
    }

    [Theory]
    [InlineData("oice:")]     // the match starts after the first kerning adjustment and contains the second one
    [InlineData("Invoice:")]  // the match contains both kerning adjustments
    [InlineData("ce:")]       // the match starts after both adjustments
    public void KerningInsideTheText_PositiveAndNegativeAdjustments(string search)
    {
        // In a TJ array, a number moves the next glyph by that many thousandths of the font size to the LEFT
        // (positive) or RIGHT (negative). Here: "Inv" + 0.12 em gap + "oi" + 0.05 em overlap + "ce:".
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td [(Inv) -120 (oi) 50 (ce:)] TJ ET");

        // Expected start of every character, calculated by hand from the specification (ISO 32000-1, 9.4.4).
        var parts = new (string Text, double AdjustmentBefore)[] { ("Inv", 0), ("oi", -120), ("ce:", 50) };
        var starts = new List<double>(); var widths = new List<double>(); var text = "";
        double x = 0;
        foreach (var (t, adj) in parts)
        {
            x += -adj / 1000.0 * 14;
            foreach (char c in t)
            {
                starts.Add(x); widths.Add(FontMetrics.Width(c) / 1000.0 * 14); text += c; x += widths[^1];
            }
        }
        int first = text.IndexOf(search, StringComparison.Ordinal);
        int last = first + search.Length - 1;
        double start = starts[first];
        double width = starts[last] + widths[last] - start; // ends at the end of the LAST glyph

        var r = Tool.Replace(doc.Bytes, search, "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var page = pdf.GetPage(1);
        Assert.Equal(72 + start, Verify.LastLetters(page, "Quote:")[0].StartBaseLine.X, Tolerance);
        var expected = Verify.ExpectedOverlayBox(new double[] { 1, 0, 0, 1, 72, 700 }, "Times-Bold", 14, start, width);
        Verify.AssertBox(expected, Assert.Single(Verify.WhiteBoxes(page)), Tolerance);
    }

    [Fact]
    public void CharacterSpacing_WordSpacing_AndHorizontalScaling_AreIncluded()
    {
        // Tc = 2 is added after EVERY character, Tw = 5 additionally after the space, Tz = 80 % scales all of it.
        var doc = DocFactory.Simple("BT /F2 12 Tf 2 Tc 5 Tw 80 Tz 72 700 Td (Total due:) Tj ET");
        double th = 0.8;
        double before = ("Total ".Sum(c => FontMetrics.Width(c)) / 1000.0 * 12 + 6 * 2 + 5) * th; // "Total " = 6 characters, 1 space
        double width = ("due:".Sum(c => FontMetrics.Width(c)) / 1000.0 * 12 + 4 * 2) * th;

        var r = Tool.Replace(doc.Bytes, "due:", "paid:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var page = pdf.GetPage(1);
        var expected = Verify.ExpectedOverlayBox(new double[] { 1, 0, 0, 1, 72, 700 }, "Helvetica", 12, before, width);
        Verify.AssertBox(expected, Assert.Single(Verify.WhiteBoxes(page)), Tolerance);
    }

    [Fact]
    public void RotatedText_GetsARotatedCoveringBoxAndRotatedReplacement()
    {
        // Text rotated by 90 degrees (reads from bottom to top), starting at (300, 200).
        var doc = DocFactory.Simple("BT /F1 14 Tf 0 1 -1 0 300 200 Tm (Invoice:) Tj ET");

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var page = pdf.GetPage(1);
        var letters = Verify.LastLetters(page, "Quote:");
        Assert.Equal(300, letters[0].StartBaseLine.X, Tolerance);
        Assert.Equal(200, letters[0].StartBaseLine.Y, Tolerance);
        Assert.True(letters[^1].StartBaseLine.Y > letters[0].StartBaseLine.Y + 10, "The new text must run upwards.");
        Assert.True(Math.Abs(letters[^1].StartBaseLine.X - letters[0].StartBaseLine.X) < 0.5, "The new text must stay on a vertical line.");

        var expected = Verify.ExpectedOverlayBox(new double[] { 0, 1, -1, 0, 300, 200 }, "Times-Bold", 14,
                                                 0, FontMetrics.TextWidth("Invoice:", 14));
        Verify.AssertBox(expected, Assert.Single(Verify.WhiteBoxes(page)), Tolerance);
    }

    [Fact]
    public void ScaledCoordinateSystem_IsReproduced()
    {
        // The page scales everything by 0.5 and shifts by (100,100); the text is 20 units high, so 10 points on paper.
        var doc = DocFactory.Simple("q 0.5 0 0 0.5 100 100 cm BT /F1 20 Tf 40 40 Td (Invoice:) Tj ET Q");

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var page = pdf.GetPage(1);
        var letters = Verify.LastLetters(page, "Quote:");
        Assert.Equal(120, letters[0].StartBaseLine.X, Tolerance); // 100 + 0.5 * 40
        Assert.Equal(120, letters[0].StartBaseLine.Y, Tolerance);

        var expected = Verify.ExpectedOverlayBox(new double[] { 0.5, 0, 0, 0.5, 120, 120 }, "Times-Bold", 20,
                                                 0, FontMetrics.TextWidth("Invoice:", 20));
        Verify.AssertBox(expected, Assert.Single(Verify.WhiteBoxes(page)), Tolerance);
    }

    [Theory]
    [InlineData("BT /F1 14 Tf 72 700 Td (A) Tj 0 -20 Td (Invoice:) Tj ET", 72.0, 680.0)]                     // Td moves relative to the line start
    [InlineData("BT /F1 14 Tf 72 700 Td (A) Tj 0 -20 TD (Invoice:) Tj ET", 72.0, 680.0)]                    // TD = Td + leading
    [InlineData("BT /F1 14 Tf 20 TL 72 700 Td (A) Tj T* (Invoice:) Tj ET", 72.0, 680.0)]                    // T* uses the leading
    [InlineData("BT /F1 14 Tf 20 TL 72 700 Td (A) Tj (Invoice:) ' ET", 72.0, 680.0)]                        // ' = T* + Tj
    [InlineData("BT /F1 14 Tf 20 TL 72 700 Td 3 1 (Invoice:) \" ET", 72.0, 680.0)]                         // " = set spacing, T*, Tj
    [InlineData("BT /F1 14 Tf 1 0 0 1 72 680 Tm (Invoice:) Tj ET", 72.0, 680.0)]                           // Tm sets the matrix directly
    [InlineData("q 1 0 0 1 72 0 cm BT /F1 14 Tf 0 680 Td (Invoice:) Tj ET Q", 72.0, 680.0)]                // cm before BT
    [InlineData("BT /F1 14 Tf 72 700 Td (AB) Tj ET BT /F1 14 Tf 72 680 Td (Invoice:) Tj ET", 72.0, 680.0)] // BT resets the matrices
    [InlineData("q 1 0 0 1 10 10 cm Q BT /F1 14 Tf 72 680 Td (Invoice:) Tj ET", 72.0, 680.0)]             // Q restores the earlier state
    public void TextPositioningOperators_AreFollowedCorrectly(string content, double expectedX, double expectedY)
    {
        var doc = DocFactory.Simple(content);

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var letters = Verify.LastLetters(pdf.GetPage(1), "Quote:");
        Assert.Equal(expectedX, letters[0].StartBaseLine.X, Tolerance);
        Assert.Equal(expectedY, letters[0].StartBaseLine.Y, Tolerance);
    }

    [Fact]
    public void TextAfterAnEarlierRun_StartsWhereTheEarlierRunEnded()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (AB) Tj (Invoice:) Tj ET");

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var letters = Verify.LastLetters(pdf.GetPage(1), "Quote:");
        Assert.Equal(72 + FontMetrics.TextWidth("AB", 14), letters[0].StartBaseLine.X, Tolerance);
    }

    [Fact]
    public void FontSizeOfTheOriginalIsUsed()
    {
        var doc = DocFactory.Simple("BT /F2 9.5 Tf 72 700 Td (Invoice:) Tj ET");

        var r = Tool.Replace(doc.Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        Assert.Equal(9.5, Verify.LastLetters(pdf.GetPage(1), "Quote:")[0].FontSize, 0.01);
    }
}
