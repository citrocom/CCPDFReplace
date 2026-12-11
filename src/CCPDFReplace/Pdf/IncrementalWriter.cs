// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

namespace CCPDFReplace.Pdf;

/// <summary>
/// Writes the result file as a PDF "incremental update" (ISO 32000-1, 7.5.6).
///
/// <para>Instead of rewriting the whole document, the original file is copied byte for byte and the changes are
/// APPENDED after it:</para>
/// <code>
///   [ original file, unchanged, ending with %%EOF ]
///   12 0 obj ... endobj          new or replacement objects (an object with an already used number
///   43 0 obj ... endobj          REPLACES the old object with that number)
///   xref                         a new cross-reference section that lists ONLY the objects written above
///   12 1
///   0000578276 00000 n
///   ...
///   trailer
///   &lt;&lt; /Size 44 /Root 22 0 R ... /Prev 577277 &gt;&gt;   /Prev = start of the ORIGINAL xref section
///   startxref
///   578875                       offset of the new "xref" keyword
///   %%EOF
/// </code>
/// A reader starts at the last <c>startxref</c>, reads the new section and then follows <c>/Prev</c> to the old
/// one; for every object number the newest definition wins.
///
/// <para>Why this approach: it is much simpler and safer than rewriting the file. Nothing of the original has to
/// be parsed completely or re-serialized, so nothing can be lost or damaged (fonts, images, metadata and all
/// features the tool does not understand stay byte-identical).</para>
///
/// <para>Side effect: a digitally signed PDF will show "modified after signing", as with any change.</para>
///
/// <para><b>Damaged input files.</b> If the original cross-reference table could not be used (a wrong
/// <c>startxref</c> offset, a truncated table, ...), the objects were found by scanning the file
/// (<see cref="PdfDocument.Repaired"/>). A <c>/Prev</c> pointing to the broken table would make the result
/// unreadable for strict readers, so in that case the new section is a COMPLETE table: it lists every object
/// of the original file at its scanned offset plus the new objects, and the trailer has no <c>/Prev</c>.
/// The original bytes are still copied unchanged; only the appended table is larger.</para>
/// </summary>
public static class IncrementalWriter
{
    /// <summary>
    /// A new or replacement indirect object. Objects are always written with generation number 0.
    /// <list type="bullet">
    ///   <item><c>StreamData == null</c>: an ordinary object; <c>Value</c> (dictionary, array, ...) is serialized as is.</item>
    ///   <item><c>StreamData != null</c>: a stream object; <c>Value</c> MUST be the stream dictionary
    ///         (<see cref="PDict"/>), and the data is written between <c>stream</c> and <c>endstream</c>.</item>
    /// </list>
    /// </summary>
    public sealed record NewObject(int Num, PObj Value, byte[]? StreamData);

    /// <summary>
    /// Copies <paramref name="originalFile"/> to <paramref name="outPath"/> and appends the update.
    /// </summary>
    /// <param name="originalFile">The bytes of the original file (copied unchanged).</param>
    /// <param name="originalTrailer">The trailer of the original file; its entries (/Root, /Info, /ID, ...) are carried over.</param>
    /// <param name="originalStartXref">Offset of the original xref section; becomes <c>/Prev</c>.</param>
    /// <param name="objects">The objects to append, in the order in which they are written.</param>
    /// <param name="outPath">Where to write. It may even be the path of the input file: the input has been read completely before.</param>
    /// <param name="fullTable">Only for a repaired (scanned) input: every object of the original file with its
    /// offset and generation. If given, a complete cross-reference table without <c>/Prev</c> is written.</param>
    public static void Write(byte[] originalFile, PDict originalTrailer, long originalStartXref,
                              List<NewObject> objects, string outPath,
                              IReadOnlyDictionary<int, (long Offset, int Gen)>? fullTable = null)
    {
        using var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write);
        fs.Write(originalFile, 0, originalFile.Length);

        long pos = originalFile.Length;
        var offsets = new Dictionary<int, long>(); // object number -> offset in the NEW file

        // ---- 1. the objects ----
        foreach (var obj in objects)
        {
            long objStart = pos;
            var w = new PdfByteWriter();
            w.Write($"{obj.Num} 0 obj\r\n");
            ObjWriter.Write(obj.Value, w);
            if (obj.StreamData != null)
            {
                // For a stream, the dictionary (with a correct /Length) is followed by the data.
                w.Write("\r\nstream\r\n");
                w.WriteBytes(obj.StreamData);
                w.Write("\r\nendstream\r\nendobj\r\n");
            }
            else
            {
                w.Write("\r\nendobj\r\n");
            }
            var bytes = w.ToArray();
            fs.Write(bytes, 0, bytes.Length);
            offsets[obj.Num] = objStart;
            pos += bytes.Length;
        }

        // ---- 2. the new cross-reference section ----
        // One subsection per object ("N 1" = starting at object N, one entry). That is slightly longer than
        // grouping consecutive numbers, but trivially correct. Each entry is exactly 20 bytes:
        // 10 digits offset, space, 5 digits generation, space, 'n', CR LF.
        long xrefOffset = pos;
        var xw = new PdfByteWriter();
        xw.Write("xref\r\n");
        int maxNum = objects.Count > 0 ? objects.Max(o => o.Num) : 0;
        if (fullTable == null)
        {
            foreach (var obj in objects)
            {
                xw.Write($"{obj.Num} 1\r\n");
                xw.Write($"{offsets[obj.Num]:D10} 00000 n\r\n");
            }
        }
        else
        {
            // Complete table: the original objects at their scanned offsets (the original bytes are an exact
            // prefix of the new file, so the offsets are still valid), overridden by the new objects.
            var entries = new SortedDictionary<int, (long Offset, int Gen)>();
            foreach (var kv in fullTable) entries[kv.Key] = kv.Value;
            foreach (var obj in objects) entries[obj.Num] = (offsets[obj.Num], 0);
            entries.Remove(0);
            if (entries.Count > 0) maxNum = Math.Max(maxNum, entries.Keys.Max());

            // Object 0 is always the head of the list of free objects. Consecutive numbers are grouped into
            // one subsection ("first count"); gaps simply start a new subsection.
            var nums = new List<int> { 0 };
            nums.AddRange(entries.Keys);
            int i = 0;
            while (i < nums.Count)
            {
                int j = i;
                while (j + 1 < nums.Count && nums[j + 1] == nums[j] + 1) j++;
                xw.Write($"{nums[i]} {j - i + 1}\r\n");
                for (int k = i; k <= j; k++)
                {
                    if (nums[k] == 0) xw.Write("0000000000 65535 f\r\n");
                    else xw.Write($"{entries[nums[k]].Offset:D10} {entries[nums[k]].Gen:D5} n\r\n");
                }
                i = j + 1;
            }
        }

        // ---- 3. the trailer ----
        xw.Write("trailer\r\n");
        var newTrailer = new PDict();
        foreach (var kv in originalTrailer.Map) newTrailer.Map[kv.Key] = kv.Value; // /Root, /Info, /ID, ...
        newTrailer.Map.Remove("Prev"); // the original may itself have had a /Prev: replaced by our own below
        newTrailer.Map.Remove("XRefStm");

        // /Size must be larger than the highest object number in the file.
        int origSize = (originalTrailer.Get("Size") as PNum)?.Value is double sz ? (int)sz : 0;
        newTrailer.Map["Size"] = new PNum(Math.Max(origSize, maxNum + 1));
        if (fullTable == null) newTrailer.Map["Prev"] = new PNum(originalStartXref); // complete table: no /Prev

        ObjWriter.Write(newTrailer, xw);
        xw.Write("\r\nstartxref\r\n");
        xw.Write(xrefOffset.ToString());
        xw.Write("\r\n%%EOF\r\n");

        var xbytes = xw.ToArray();
        fs.Write(xbytes, 0, xbytes.Length);
    }
}
