// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

namespace CCPDFReplace.Pdf;

/// <summary>
/// Turns the selected matches into the changes of the output file.
///
/// <para><b>The overlay technique.</b> The original text is NOT removed from the page content. Instead, one extra
/// content stream is appended to the page. It is drawn after (on top of) everything else and, for every match,
///   1. paints a white rectangle over the original text, and
///   2. draws the replacement text at the same place, in the same size, using one of the 14 standard PDF fonts.</para>
///
/// <para>The 14 standard fonts (Times, Helvetica, Courier in regular, bold, italic and bold italic, plus Symbol and
/// ZapfDingbats) must be available in every PDF viewer, so they do not have to be embedded. That is why no font
/// file handling is needed.</para>
///
/// <para><b>Consequences</b> (also in the README): the original glyphs are still in the file below the white area
/// (text search and copy/paste still find them; this is no secure redaction); the white rectangle is visible on
/// a coloured background; and the output is not PDF/A conformant, because the new font is not embedded.</para>
///
/// <para><b>Object graph.</b> The new stream and font must be reachable from the page. A page refers to its
/// content (<c>/Contents</c>) and its fonts (<c>/Resources</c> -> <c>/Font</c>) either DIRECTLY (written inline
/// in the page object) or INDIRECTLY (as a reference to another object). Both are common and can be mixed, and
/// an indirectly referenced object may be shared by several pages. Only objects that actually change are written
/// again (see the comments in <see cref="ApplyAndSave"/>).</para>
/// </summary>
public static class OverlayBuilder
{
    /// <summary>
    /// Builds the overlay for <paramref name="selected"/> and writes the output file.
    /// </summary>
    /// <param name="doc">The loaded document (used to resolve objects and to number new objects).</param>
    /// <param name="originalFile">The original bytes (copied unchanged to the output).</param>
    /// <param name="pages">All pages as returned by <see cref="PdfDocument.GetPages"/>.</param>
    /// <param name="selected">The matches to replace.</param>
    /// <param name="replaceText">The replacement text; must be encodable in WinAnsi (checked by the caller).</param>
    /// <param name="outPath">The output file.</param>
    public static void ApplyAndSave(PdfDocument doc, byte[] originalFile,
                                     List<(int Num, PDict Page)> pages,
                                     List<TextMatch> selected, string replaceText, string outPath)
    {
        byte[] replaceBytes = Encodings.WinAnsiEncode(replaceText);
        var pageDictByNum = pages.ToDictionary(p => p.Num, p => p.Page);
        var byPage = selected.GroupBy(m => m.PageObjNum).ToList();

        // New objects get numbers above all existing ones.
        int nextObjNum = doc.HighestObjNum + 1;
        var newObjects = new List<IncrementalWriter.NewObject>();

        // Modified copies of INDIRECT font / resources dictionaries, collected over all pages and written once at
        // the end. If two pages share the same indirect Font dictionary, both pages add their entries to the same
        // copy, instead of the second one overwriting the first.
        var fontCloneByObjNum = new Dictionary<int, PDict>();
        var resCloneByObjNum = new Dictionary<int, PDict>();
        var pageCloneByObjNum = new Dictionary<int, PDict>();

        foreach (var grp in byPage)
        {
            int pageNum = grp.Key;
            if (!pageDictByNum.TryGetValue(pageNum, out var pageDict)) continue;

            // ---------------------------------------------------------------------------------------
            // Step 1: locate /Resources and /Font (each may be direct or indirect) and make copies.
            // The original objects are never modified in memory; copies are changed and then written.
            // ---------------------------------------------------------------------------------------
            var resObj = pageDict.Get("Resources") ?? PNull.Instance;
            bool resIndirect = resObj is PRef;
            int resRefNum = resObj is PRef rr ? rr.Num : -1;
            var resDictOriginal = doc.Resolve(resObj) as PDict ?? new PDict();

            PDict resDictClone;
            if (resIndirect && resCloneByObjNum.TryGetValue(resRefNum, out var existingRes))
                resDictClone = existingRes; // already copied while handling an earlier page
            else
            {
                resDictClone = new PDict();
                foreach (var kv in resDictOriginal.Map) resDictClone.Map[kv.Key] = kv.Value;
                if (resIndirect) resCloneByObjNum[resRefNum] = resDictClone;
            }

            var fontObj = resDictClone.Get("Font") ?? PNull.Instance;
            bool fontIndirect = fontObj is PRef;
            int fontRefNum = fontObj is PRef fr ? fr.Num : -1;
            var fontDictOriginal = doc.Resolve(fontObj) as PDict ?? new PDict();

            PDict fontDictClone;
            if (fontIndirect && fontCloneByObjNum.TryGetValue(fontRefNum, out var existingFont))
                fontDictClone = existingFont;
            else
            {
                fontDictClone = new PDict();
                foreach (var kv in fontDictOriginal.Map) fontDictClone.Map[kv.Key] = kv.Value;
                if (fontIndirect) fontCloneByObjNum[fontRefNum] = fontDictClone;
            }

            // Resource names of the new fonts: CCX1, CCX2, ... - the first names that are not yet in use.
            var existingNames = new HashSet<string>(fontDictClone.Map.Keys);
            string NextFreeName()
            {
                int i = 1;
                while (true)
                {
                    string cand = "CCX" + i;
                    if (!existingNames.Contains(cand)) { existingNames.Add(cand); return cand; }
                    i++;
                }
            }

            // ---------------------------------------------------------------------------------------
            // Step 2: create one new standard-font object per distinct style (bold/italic/serif/mono)
            // and register it in the Font dictionary under a free resource name.
            // ---------------------------------------------------------------------------------------
            var styleToResName = new Dictionary<(bool, bool, bool, bool), string>();
            var resNameOfMatch = new Dictionary<TextMatch, string>();

            foreach (var m in grp)
            {
                var key = (m.Bold, m.ItalicFlag, m.SerifFlag, m.MonoFlag);
                if (!styleToResName.TryGetValue(key, out var resName))
                {
                    string stdFont = PickStandardFont(m.Bold, m.ItalicFlag, m.SerifFlag, m.MonoFlag);

                    // If an equal font object has already been created for this (possibly shared) Font
                    // dictionary - for example while handling an earlier page - reuse it.
                    var already = fontDictClone.Map.FirstOrDefault(kv =>
                        kv.Value is PRef pr && IsSameStandardFont(newObjects, pr.Num, stdFont));

                    if (already.Value is PRef)
                    {
                        resName = already.Key;
                    }
                    else
                    {
                        int fObjNum = nextObjNum++;
                        var fdict = new PDict();
                        fdict.Map["Type"] = new PName("Font");
                        fdict.Map["Subtype"] = new PName("Type1");
                        fdict.Map["BaseFont"] = new PName(stdFont);
                        fdict.Map["Encoding"] = new PName("WinAnsiEncoding");
                        newObjects.Add(new IncrementalWriter.NewObject(fObjNum, fdict, null));

                        resName = NextFreeName();
                        fontDictClone.Map[resName] = new PRef(fObjNum, 0);
                    }
                    styleToResName[key] = resName;
                }
                resNameOfMatch[m] = resName;
            }

            // ---------------------------------------------------------------------------------------
            // Step 3: build the overlay content stream: one q ... Q block per match.
            //
            //   q                         save the graphics state
            //   a b c d e f cm            enter the "run coordinate system" of the original text run
            //   1 1 1 rg                  fill colour white
            //   x y w h re f              white rectangle covering the original text
            //   0 g                       fill colour black
            //   BT                        begin the replacement text
            //   /CCX1 14.04 Tf            standard font, same size as the original
            //   x 0 Td                    move to where the match started (on the baseline)
            //   (Delivery note:) Tj       show the replacement
            //   ET
            //   Q                         restore the graphics state
            //
            // The rectangle spans from the font's descent to its ascent (plus a small margin) vertically, and
            // from the match start to the match end (plus the margin) horizontally. The margin is 4 % of the font
            // size and covers anti-aliasing at the edges of the glyphs.
            // ---------------------------------------------------------------------------------------
            var cw = new PdfByteWriter();
            foreach (var m in grp)
            {
                string resName = resNameOfMatch[m];
                double pad = m.Tfs * 0.04;
                double boxY0 = m.DescentFrac * m.Tfs - pad; // descent is negative: below the baseline
                double boxY1 = m.AscentFrac * m.Tfs + pad;
                double boxX0 = m.LocalStartX - pad;
                double boxW = m.MatchWidth + 2 * pad;
                double boxH = boxY1 - boxY0;

                cw.Write("q\r\n");
                cw.Write($"{Fmt(m.RunMatrix.A)} {Fmt(m.RunMatrix.B)} {Fmt(m.RunMatrix.C)} {Fmt(m.RunMatrix.D)} {Fmt(m.RunMatrix.E)} {Fmt(m.RunMatrix.F)} cm\r\n");
                cw.Write("1 1 1 rg\r\n");
                cw.Write($"{Fmt(boxX0)} {Fmt(boxY0)} {Fmt(boxW)} {Fmt(boxH)} re f\r\n");
                cw.Write("0 g\r\n");
                cw.Write("BT\r\n");
                cw.Write($"/{resName} {Fmt(m.Tfs)} Tf\r\n");
                cw.Write($"{Fmt(m.LocalStartX)} 0 Td\r\n");
                ObjWriter.WriteLiteralString(cw, replaceBytes);
                cw.Write(" Tj\r\n");
                cw.Write("ET\r\n");
                cw.Write("Q\r\n");
            }
            byte[] overlayBytes = cw.ToArray();

            int overlayObjNum = nextObjNum++;
            var overlayDict = new PDict();
            overlayDict.Map["Length"] = new PNum(overlayBytes.Length); // stored uncompressed: tiny and easy to inspect
            newObjects.Add(new IncrementalWriter.NewObject(overlayObjNum, overlayDict, overlayBytes));

            // ---------------------------------------------------------------------------------------
            // Step 4: connect the pieces. Which objects must be written again depends on what is direct
            // and what is indirect:
            //
            //   /Font indirect  -> the Font dictionary object is rewritten (collected in fontCloneByObjNum)
            //                      and /Resources keeps pointing to it.
            //   /Font direct    -> the copy is embedded in the (copied) Resources dictionary.
            //   /Resources indirect -> the Resources object is rewritten.
            //   /Resources direct   -> the copy is embedded in the (copied) page object, so the page is rewritten.
            // ---------------------------------------------------------------------------------------
            PObj newFontValue = fontIndirect ? new PRef(fontRefNum, 0) : fontDictClone;
            resDictClone.Map["Font"] = newFontValue;

            PObj newResValue = resIndirect ? new PRef(resRefNum, 0) : resDictClone;

            // ---------------------------------------------------------------------------------------
            // Step 5: append the overlay stream to /Contents. The page draws its content streams in array order,
            // so the overlay (last) ends up on top. /Contents can have three shapes:
            //   (a) an indirect reference to an ARRAY of streams -> rewrite that array object,
            //   (b) a direct array                                -> rewrite the page with a longer array,
            //   (c) a single stream (reference)                   -> rewrite the page with a two-element array.
            // ---------------------------------------------------------------------------------------
            var contentsRaw = pageDict.Get("Contents") ?? PNull.Instance;
            var resolvedContents = doc.Resolve(contentsRaw);
            PObj newContentsValueForPage;
            bool pageNeedsRewriteForContents;

            if (contentsRaw is PRef contentsRef && resolvedContents is PArr existingArr)
            {
                var newArr = new PArr();
                newArr.Items.AddRange(existingArr.Items);
                newArr.Items.Add(new PRef(overlayObjNum, 0));
                newObjects.Add(new IncrementalWriter.NewObject(contentsRef.Num, newArr, null));
                newContentsValueForPage = contentsRaw; // the reference stays the same; its target has a new revision
                pageNeedsRewriteForContents = false;
            }
            else if (resolvedContents is PArr inlineArr)
            {
                var newArr = new PArr();
                newArr.Items.AddRange(inlineArr.Items);
                newArr.Items.Add(new PRef(overlayObjNum, 0));
                newContentsValueForPage = newArr;
                pageNeedsRewriteForContents = true;
            }
            else
            {
                var newArr = new PArr();
                newArr.Items.Add(contentsRaw);
                newArr.Items.Add(new PRef(overlayObjNum, 0));
                newContentsValueForPage = newArr;
                pageNeedsRewriteForContents = true;
            }

            var pageClone = new PDict();
            foreach (var kv in pageDict.Map) pageClone.Map[kv.Key] = kv.Value;
            pageClone.Map["Resources"] = newResValue;
            pageClone.Map["Contents"] = newContentsValueForPage;

            bool pageNeedsRewrite = pageNeedsRewriteForContents || !resIndirect;
            if (pageNeedsRewrite)
                pageCloneByObjNum[pageNum] = pageClone;
        }

        // The collected copies are written once, after all pages have been handled.
        foreach (var kv in fontCloneByObjNum)
            newObjects.Add(new IncrementalWriter.NewObject(kv.Key, kv.Value, null));
        foreach (var kv in resCloneByObjNum)
            newObjects.Add(new IncrementalWriter.NewObject(kv.Key, kv.Value, null));
        foreach (var kv in pageCloneByObjNum)
            newObjects.Add(new IncrementalWriter.NewObject(kv.Key, kv.Value, null));

        // For a damaged input (objects found by scanning) a complete cross-reference table is written.
        Dictionary<int, (long Offset, int Gen)>? fullTable = null;
        if (doc.Repaired)
        {
            fullTable = new Dictionary<int, (long Offset, int Gen)>();
            foreach (var kv in doc.ObjectOffsets)
                fullTable[kv.Key] = (kv.Value, doc.ObjectGenerations.TryGetValue(kv.Key, out var g) ? g : 0);
        }
        IncrementalWriter.Write(originalFile, doc.Trailer, doc.OriginalStartXref, newObjects, outPath, fullTable);
    }

    private static string Fmt(double v) => ObjWriter.FormatNum(v);

    /// <summary>
    /// True if the new object with number <paramref name="objNum"/> (created earlier in this run) is a font whose
    /// <c>/BaseFont</c> is <paramref name="stdFont"/>. Used to reuse a font object across pages.
    /// </summary>
    private static bool IsSameStandardFont(List<IncrementalWriter.NewObject> newObjects, int objNum, string stdFont)
    {
        var obj = newObjects.FirstOrDefault(o => o.Num == objNum);
        if (obj == null || obj.Value is not PDict d) return false;
        return (d.Get("BaseFont") as PName)?.Value == stdFont;
    }

    /// <summary>
    /// Chooses one of the 14 standard PDF fonts from the style hints of the original font:
    /// monospaced -> Courier, serif -> Times, everything else -> Helvetica (sans-serif), each in the matching
    /// regular / bold / italic (oblique) / bold italic variant. For a Times-Bold original this gives exactly
    /// Times-Bold, which is why the replacement usually looks very close to the original.
    /// </summary>
    private static string PickStandardFont(bool bold, bool italic, bool serif, bool mono)
    {
        string family = mono ? "Courier" : (serif ? "Times" : "Helvetica");
        if (family == "Times")
        {
            if (bold && italic) return "Times-BoldItalic";
            if (bold) return "Times-Bold";
            if (italic) return "Times-Italic";
            return "Times-Roman";
        }
        if (family == "Courier")
        {
            if (bold && italic) return "Courier-BoldOblique";
            if (bold) return "Courier-Bold";
            if (italic) return "Courier-Oblique";
            return "Courier";
        }
        if (bold && italic) return "Helvetica-BoldOblique";
        if (bold) return "Helvetica-Bold";
        if (italic) return "Helvetica-Oblique";
        return "Helvetica";
    }
}
