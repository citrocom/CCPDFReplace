// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using Xunit;

namespace CCPDFReplace.Tests.Support;

/// <summary>
/// Checks results with PdfPig, a PDF reader that is completely independent of the program under test.
/// If the program writes a structure that only its own reader understands, these checks fail.
/// </summary>
public static class Verify
{
    public static PdfDocument Open(byte[] bytes) => PdfDocument.Open(bytes);

    /// <summary>All characters of the page in drawing order, as one string.</summary>
    public static string LetterText(Page page) => string.Concat(page.Letters.Select(l => l.Value));

    /// <summary>
    /// The letters of the LAST occurrence of <paramref name="text"/> on the page. The replacement is drawn after
    /// everything else, so it is the last one.
    /// </summary>
    public static IReadOnlyList<Letter> LastLetters(Page page, string text)
    {
        var letters = page.Letters.ToList();
        string all = string.Concat(letters.Select(l => l.Value));
        Assert.True(all.Length == letters.Count, "Test helper assumes one character per letter.");
        int idx = all.LastIndexOf(text, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"The text \"{text}\" was not found on the page. Page text: \"{all}\"");
        return letters.GetRange(idx, text.Length);
    }

    /// <summary>Bounding boxes of all white filled shapes on the page (the covering rectangles of the overlay).</summary>
    public static List<PdfRectangle> WhiteBoxes(Page page)
    {
        var result = new List<PdfRectangle>();
        foreach (var path in page.ExperimentalAccess.Paths)
        {
            if (!path.IsFilled || path.FillColor is null) continue;
            var (r, g, b) = path.FillColor.ToRGBValues();
            if (Math.Abs(r - 1) > 1e-6 || Math.Abs(g - 1) > 1e-6 || Math.Abs(b - 1) > 1e-6) continue;
            var box = path.GetBoundingRectangle();
            if (box.HasValue) result.Add(box.Value);
        }
        return result;
    }

    /// <summary>
    /// The bounding box of a rectangle (x0,y0)-(x1,y1) given in the coordinate system of the matrix
    /// <c>[a b c d e f]</c>. Calculated by hand from the PDF specification (x' = ax + cy + e, y' = bx + dy + f).
    /// </summary>
    public static (double Left, double Bottom, double Right, double Top) Transform(
        double[] m, double x0, double y0, double x1, double y1)
    {
        var xs = new List<double>(); var ys = new List<double>();
        foreach (var (x, y) in new[] { (x0, y0), (x1, y0), (x0, y1), (x1, y1) })
        {
            xs.Add(m[0] * x + m[2] * y + m[4]);
            ys.Add(m[1] * x + m[3] * y + m[5]);
        }
        return (xs.Min(), ys.Min(), xs.Max(), ys.Max());
    }

    /// <summary>Asserts that a PdfPig rectangle matches the expected box within the tolerance (in points).</summary>
    public static void AssertBox((double Left, double Bottom, double Right, double Top) expected, PdfRectangle actual, double tolerance = 0.02)
    {
        string msg = $"expected L={expected.Left:F3} B={expected.Bottom:F3} R={expected.Right:F3} T={expected.Top:F3}, " +
                     $"actual L={actual.Left:F3} B={actual.Bottom:F3} R={actual.Right:F3} T={actual.Top:F3}";
        Assert.True(Math.Abs(expected.Left - actual.Left) <= tolerance, "Left: " + msg);
        Assert.True(Math.Abs(expected.Bottom - actual.Bottom) <= tolerance, "Bottom: " + msg);
        Assert.True(Math.Abs(expected.Right - actual.Right) <= tolerance, "Right: " + msg);
        Assert.True(Math.Abs(expected.Top - actual.Top) <= tolerance, "Top: " + msg);
    }

    /// <summary>
    /// The box that the overlay has to cover for a match: from the font's descent to its ascent plus a margin of
    /// 4 % of the font size on every side, and from the start of the match to its end (see README, "How it works").
    /// Calculated from the known font metrics, not taken from the program.
    /// </summary>
    /// <param name="runMatrix">Text matrix x current transformation matrix at the start of the text run.</param>
    /// <param name="startUnits">Distance from the start of the run to the start of the match, in text space units.</param>
    /// <param name="widthUnits">Width of the match, in text space units.</param>
    public static (double Left, double Bottom, double Right, double Top) ExpectedOverlayBox(
        double[] runMatrix, string baseFont, double fontSize, double startUnits, double widthUnits)
    {
        double pad = fontSize * 0.04;
        double y0 = FontMetrics.Descent(baseFont) / 1000.0 * fontSize - pad;
        double y1 = FontMetrics.Ascent(baseFont) / 1000.0 * fontSize + pad;
        return Transform(runMatrix, startUnits - pad, y0, startUnits + widthUnits + pad, y1);
    }

    /// <summary>The original file must be an exact prefix of the result (incremental update).</summary>
    public static void AssertOriginalIsPrefix(byte[] original, byte[] result)
    {
        Assert.True(result.Length > original.Length, "The result must be longer than the original.");
        Assert.True(original.AsSpan().SequenceEqual(result.AsSpan(0, original.Length)),
                    "The first bytes of the result differ from the original file.");
    }
}
