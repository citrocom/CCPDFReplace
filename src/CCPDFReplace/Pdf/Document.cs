// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using System.IO.Compression;

namespace CCPDFReplace.Pdf;

/// <summary>
/// A loaded PDF file: where every object lives, the trailer, and helpers to resolve references, decompress
/// streams and walk the page tree.
///
/// <para><b>How a PDF file is organized</b> (the part that matters here):</para>
/// <code>
///   %PDF-1.4
///   1 0 obj ... endobj          the objects, in any order
///   2 0 obj ... endobj
///   ...
///   xref                        the cross-reference table: a lookup table "object number -> byte offset"
///   0 3
///   0000000000 65535 f          entry for object 0 (free)
///   0000000017 00000 n          object 1 starts at byte 17
///   0000000081 00000 n          object 2 starts at byte 81
///   trailer
///   &lt;&lt; /Size 3 /Root 1 0 R &gt;&gt;   the trailer dictionary: /Root points to the document catalog
///   startxref
///   1234                        byte offset of the "xref" keyword above
///   %%EOF
/// </code>
/// A reader starts at the END of the file: it reads <c>startxref</c>, jumps to the xref table, reads the
/// trailer and from <c>/Root</c> finds the page tree. If the file was changed by an "incremental update", the
/// trailer has a <c>/Prev</c> entry that points to the previous xref section; the sections form a chain.
///
/// <para><b>Limitation (version 1):</b> only classic xref tables are read. Compressed cross-reference streams
/// and object streams (<c>/Type /XRef</c>, <c>/Type /ObjStm</c>, introduced with PDF 1.5) are NOT supported.
/// Files that use them produce a clear error message instead of a possibly damaged result.</para>
/// </summary>
public sealed class PdfDocument
{
    /// <summary>The complete original file. Never modified; the output file starts with an exact copy of it.</summary>
    public byte[] File = Array.Empty<byte>();

    /// <summary>Object number -> byte offset of the object ("N G obj") in <see cref="File"/>.</summary>
    public readonly Dictionary<int, int> ObjectOffsets = new();

    /// <summary>Objects that have already been parsed, by object number.</summary>
    private readonly Dictionary<int, PObj> _cache = new();

    /// <summary>The trailer dictionary of the NEWEST xref section (<c>/Root</c>, <c>/Info</c>, <c>/ID</c>, ...).</summary>
    public PDict Trailer = new();

    /// <summary>The highest object number in use. New objects are numbered above it.</summary>
    public int HighestObjNum;

    /// <summary>
    /// The byte offset that the original file's last <c>startxref</c> points to. The incremental update
    /// writes it into the <c>/Prev</c> entry of its own trailer, so that the old xref section stays reachable.
    /// </summary>
    public long OriginalStartXref;

    /// <summary>
    /// True if the cross-reference table of the file was unusable (for example a wrong <c>startxref</c> offset)
    /// and the objects were found by scanning the whole file instead. The old xref section cannot be trusted
    /// then, so the incremental update must not point to it with <c>/Prev</c>: it writes a COMPLETE
    /// cross-reference table instead (see <see cref="IncrementalWriter"/>).
    /// </summary>
    public bool Repaired;

    /// <summary>Generation numbers of the objects found by the scan (only filled when <see cref="Repaired"/> is true).</summary>
    public readonly Dictionary<int, int> ObjectGenerations = new();

    /// <summary>
    /// Loads a PDF from its bytes.
    /// </summary>
    /// <exception cref="InvalidDataException">The trailer could not be found (for example: the file uses
    /// compressed cross-reference streams, or is not a PDF at all).</exception>
    public static PdfDocument Load(byte[] file)
    {
        var doc = new PdfDocument { File = file };

        // Preferred way: follow startxref -> xref table -> /Prev chain. This is exact and fast.
        bool ok = false;
        try { ok = doc.TryParseXrefChain(); }
        catch { ok = false; }

        // Fallback for damaged files (wrong offsets, truncated xref table, ...): ignore the xref tables,
        // scan the whole file for "N G obj" markers and take the last "trailer" dictionary.
        if (!ok || doc.ObjectOffsets.Count == 0)
        {
            doc.ObjectOffsets.Clear();
            doc.BruteForceScan();
            doc.FindTrailerByKeywordScan();
            doc.Repaired = true;
        }

        if (doc.ObjectOffsets.Count > 0) doc.HighestObjNum = doc.ObjectOffsets.Keys.Max();

        if (doc.Trailer.Map.Count == 0)
            throw new InvalidDataException(
                "Could not find the PDF trailer. The file may use compressed cross-reference streams " +
                "(PDF 1.5 and later), which this version of the tool does not support.");

        return doc;
    }

    // ---------- classic xref table (the preferred, precise way) ----------

    /// <summary>
    /// Reads the xref chain, starting at the offset given by the last <c>startxref</c>, newest section first.
    /// Returns false if the structure is not a classic xref table (for example an xref stream).
    /// </summary>
    private bool TryParseXrefChain()
    {
        long startXrefVal = FindLastKeywordNumber("startxref", 9);
        if (startXrefVal <= 0 || startXrefVal >= File.Length) return false;

        var visited = new HashSet<long>(); // protects against a /Prev loop in a malicious file
        long? current = startXrefVal;
        bool first = true;

        while (current.HasValue)
        {
            long off = current.Value;
            if (off < 0 || off >= File.Length) return !first;
            if (!visited.Add(off)) break;

            var lex = new Lexer(File, (int)off);
            var tok = lex.Next();
            if (tok.Type != TokType.Keyword || tok.Text != "xref")
                return false; // probably a cross-reference STREAM (PDF 1.5+): not supported

            // The table consists of subsections. Each starts with "firstObjectNumber count" and is followed by
            // exactly <count> entries of the form "offset generation n|f" ('n' = in use, 'f' = free).
            while (true)
            {
                int save = lex.Pos;
                var t1 = lex.Next();
                if (t1.Type != TokType.Number) { lex.Pos = save; break; } // reached the "trailer" keyword
                var t2 = lex.Next();
                if (t2.Type != TokType.Number) return false;

                int startNum = (int)t1.Num;
                int count = (int)t2.Num;
                for (int i = 0; i < count; i++)
                {
                    var e1 = lex.Next();
                    var e2 = lex.Next();
                    var e3 = lex.Next();
                    if (e1.Type != TokType.Number || e2.Type != TokType.Number || e3.Type != TokType.Keyword)
                        return false;
                    int objNum = startNum + i;

                    // "Newest wins": sections are read newest to oldest, so an object that is already known keeps
                    // its (newer) offset. Free entries ('f') are ignored; an object that a later update has
                    // deleted therefore stays readable. That is harmless for reading page content.
                    if (e3.Text == "n" && !ObjectOffsets.ContainsKey(objNum))
                        ObjectOffsets[objNum] = (int)e1.Num;
                }
            }

            var trailerTok = lex.Next();
            if (trailerTok.Type != TokType.Keyword || trailerTok.Text != "trailer") return false;
            var dictTok = lex.Next();
            var val = ObjParser.ParseValue(lex, dictTok);
            if (val is not PDict tdict) return false;

            // Only the newest trailer is relevant for /Root, /Info and /ID.
            if (first) { Trailer = tdict; OriginalStartXref = off; first = false; }

            // /Prev points to the previous xref section (present when the file was updated incrementally).
            current = tdict.Get("Prev") is PNum pn ? (long)pn.Value : null;
        }

        return ObjectOffsets.Count > 0;
    }

    // ---------- fallback: scan the whole file for "N G obj" ----------

    /// <summary>
    /// Rebuilds <see cref="ObjectOffsets"/> without the xref table by searching the whole file for the
    /// pattern "number number obj". If an object number occurs several times, the LAST occurrence wins,
    /// because it belongs to the newest revision of the file.
    /// </summary>
    private void BruteForceScan()
    {
        var buf = File;
        int i = 0;
        while (i < buf.Length - 3)
        {
            // Find the keyword "obj" (not part of "endobj" - that is checked by the delimiter test below
            // and by requiring digits in front of it).
            if (buf[i] == 'o' && buf[i + 1] == 'b' && buf[i + 2] == 'j' &&
                (i + 3 >= buf.Length || IsDelimOrWhite(buf[i + 3])))
            {
                // Walk backwards: first the generation number, then the object number.
                int p = i - 1;
                while (p >= 0 && IsWhite(buf[p])) p--;
                int genEnd = p + 1;
                while (p >= 0 && buf[p] >= '0' && buf[p] <= '9') p--;
                int genStart = p + 1;
                if (genStart < genEnd)
                {
                    while (p >= 0 && IsWhite(buf[p])) p--;
                    int numEnd = p + 1;
                    while (p >= 0 && buf[p] >= '0' && buf[p] <= '9') p--;
                    int numStart = p + 1;
                    if (numStart < numEnd && (numStart == 0 || IsDelimOrWhite(buf[numStart - 1])))
                    {
                        int num = int.Parse(Lexer.Latin1(buf, numStart, numEnd - numStart));
                        int gen = int.Parse(Lexer.Latin1(buf, genStart, genEnd - genStart));
                        ObjectOffsets[num] = numStart; // a later occurrence overwrites an earlier one
                        ObjectGenerations[num] = gen;
                    }
                }
            }
            i++;
        }
    }

    /// <summary>Fallback: takes the dictionary after the LAST "trailer" keyword as the trailer.</summary>
    private void FindTrailerByKeywordScan()
    {
        int lastTrailerPos = LastIndexOf(File, Ascii("trailer"));
        if (lastTrailerPos >= 0)
        {
            var lex = new Lexer(File, lastTrailerPos + 7);
            var tok = lex.Next();
            if (tok.Type == TokType.DictStart)
            {
                var val = ObjParser.ParseValue(lex, tok);
                if (val is PDict d)
                {
                    Trailer = d;
                    OriginalStartXref = FindLastKeywordNumber("startxref", 9);
                }
            }
        }
    }

    /// <summary>Finds the last occurrence of <paramref name="keyword"/> and returns the number after it (0 if none).</summary>
    private long FindLastKeywordNumber(string keyword, int keywordLen)
    {
        int p = LastIndexOf(File, Ascii(keyword));
        if (p < 0) return 0;
        var lex = new Lexer(File, p + keywordLen);
        var tok = lex.Next();
        return tok.Type == TokType.Number ? (long)tok.Num : 0;
    }

    private static bool IsWhite(byte b) => b == 0 || b == 9 || b == 10 || b == 12 || b == 13 || b == 32;

    private static bool IsDelimOrWhite(byte b) =>
        IsWhite(b) || b == '(' || b == ')' || b == '<' || b == '>' || b == '[' || b == ']' || b == '/' || b == '%';

    private static byte[] Ascii(string s)
    {
        var b = new byte[s.Length];
        for (int i = 0; i < s.Length; i++) b[i] = (byte)s[i];
        return b;
    }

    /// <summary>Index of the last occurrence of <paramref name="needle"/> in <paramref name="hay"/>, or -1.</summary>
    private static int LastIndexOf(byte[] hay, byte[] needle)
    {
        for (int i = hay.Length - needle.Length; i >= 0; i--)
        {
            bool ok = true;
            for (int j = 0; j < needle.Length; j++) if (hay[i + j] != needle[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    /// <summary>Index of the first occurrence of <paramref name="needle"/> in <paramref name="hay"/> at or after <paramref name="start"/>, or -1.</summary>
    private static int IndexOf(byte[] hay, byte[] needle, int start)
    {
        for (int i = start; i <= hay.Length - needle.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < needle.Length; j++) if (hay[i + j] != needle[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    // ---------- object access ----------

    /// <summary>
    /// Parses the object that starts at <paramref name="offset"/> ("N G obj ... endobj").
    /// For streams the length of the data is resolved here.
    /// </summary>
    public PObj ReadObjectAt(int offset)
    {
        var lex = new Lexer(File, offset);
        lex.Next(); // object number
        lex.Next(); // generation number
        lex.Next(); // the keyword "obj"
        var val = ObjParser.ParseValue(lex);
        if (val is PStream s)
            s.DataLen = ResolveLength(s.Dict);
        return val;
    }

    /// <summary>
    /// Reads the <c>/Length</c> of a stream. It may be a direct number or an indirect reference to a number
    /// object. Returns -1 if it cannot be determined (the caller then searches for <c>endstream</c>).
    /// </summary>
    private int ResolveLength(PDict dict)
    {
        var lenObj = dict.Get("Length");
        if (lenObj is PNum n) return (int)n.Value;
        if (lenObj is PRef r && GetObject(r.Num) is PNum n2) return (int)n2.Value;
        return -1;
    }

    /// <summary>Returns object number <paramref name="num"/> (parsed once, then cached), or null if it does not exist.</summary>
    public PObj? GetObject(int num)
    {
        if (_cache.TryGetValue(num, out var cached)) return cached;
        if (!ObjectOffsets.TryGetValue(num, out int off)) return null;
        var obj = ReadObjectAt(off);
        _cache[num] = obj;
        return obj;
    }

    /// <summary>
    /// Follows indirect references until a real object is reached. A direct object is returned unchanged.
    /// A dangling reference gives <see cref="PNull"/>. The loop counter protects against reference cycles.
    /// </summary>
    public PObj Resolve(PObj obj)
    {
        int guard = 0;
        while (obj is PRef r && guard++ < 64)
        {
            var next = GetObject(r.Num);
            if (next == null) return PNull.Instance;
            obj = next;
        }
        return obj;
    }

    /// <summary>
    /// Returns the decoded data of a stream.
    ///
    /// Only <c>FlateDecode</c> (zlib/deflate - the filter used for practically all page content) is
    /// implemented, using <see cref="ZLibStream"/> from the .NET base class library. A stream without a filter is
    /// returned as it is. Other filters (LZW, ASCII85, ...) are NOT decoded: a stream that uses only such a filter
    /// is returned still encoded, so the content scanner finds no text in it (and reports nothing). If a
    /// FlateDecode filter is combined with another one (for example <c>[/ASCII85Decode /FlateDecode]</c>), the
    /// zlib decoder fails with an exception and the caller skips the page with a warning.
    /// </summary>
    public byte[] GetStreamBytes(PStream s)
    {
        // The /Length entry in the dictionary can be wrong in damaged files. If it points beyond the end of the
        // file (or is unknown), search for the "endstream" keyword instead.
        int len = s.DataLen;
        if (len < 0 || s.DataStart + len > File.Length)
        {
            int es = IndexOf(File, Ascii("endstream"), s.DataStart);
            if (es >= 0)
            {
                int end = es;
                while (end > s.DataStart && (File[end - 1] == '\n' || File[end - 1] == '\r')) end--;
                len = end - s.DataStart;
            }
            else len = 0;
        }
        var raw = new byte[len];
        Array.Copy(File, s.DataStart, raw, 0, len);

        // /Filter is either a single name or an array of names.
        var filterObj = Resolve(s.Dict.Get("Filter") ?? PNull.Instance);
        bool flate = filterObj is PName fn && fn.Value == "FlateDecode";
        if (!flate && filterObj is PArr fa)
            flate = fa.Items.Any(it => Resolve(it) is PName pn && pn.Value == "FlateDecode");

        if (!flate) return raw;

        using var input = new MemoryStream(raw);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        zlib.CopyTo(outMs);
        return outMs.ToArray();
    }

    /// <summary>
    /// Returns all pages in document order, each as (object number, page dictionary).
    ///
    /// The pages are the leaves of the page tree: the catalog (<c>/Root</c>) points to a <c>/Pages</c> node whose
    /// <c>/Kids</c> are either further <c>/Pages</c> nodes or <c>/Page</c> objects. The object number of each
    /// page is kept because the incremental update has to rewrite that very object.
    /// </summary>
    /// <exception cref="InvalidDataException">The trailer has no valid <c>/Root</c> entry.</exception>
    public List<(int Num, PDict Page)> GetPages()
    {
        var result = new List<(int, PDict)>();
        var root = Resolve(Trailer.Get("Root") ?? PNull.Instance) as PDict
            ?? throw new InvalidDataException("The trailer does not contain a valid /Root entry.");
        var pagesRootObj = root.Get("Pages") ?? PNull.Instance;

        var visited = new HashSet<int>();
        void Walk(PObj nodeObj)
        {
            int num = nodeObj is PRef r ? r.Num : -1;
            if (num >= 0 && !visited.Add(num)) return; // protects against cycles in a damaged page tree
            if (Resolve(nodeObj) is not PDict node) return;

            var type = node.Get("Type") as PName;
            if (type?.Value == "Page") { result.Add((num, node)); return; }

            if (Resolve(node.Get("Kids") ?? PNull.Instance) is PArr kids)
                foreach (var k in kids.Items) Walk(k);
        }
        Walk(pagesRootObj);
        return result;
    }
}
