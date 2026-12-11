// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using System.IO.Compression;
using System.Text;

namespace CCPDFReplace.Tests.Support;

/// <summary>How the cross-reference data of a generated PDF is written.</summary>
public enum XrefStyle
{
    /// <summary>A classic <c>xref</c> table and <c>trailer</c> (PDF 1.4 style). The normal, supported case.</summary>
    Classic,

    /// <summary>A classic table, but the <c>startxref</c> offset is wrong. The file is damaged; readers have to repair it.</summary>
    ClassicBrokenStartXref,

    /// <summary>A cross-reference STREAM (PDF 1.5 style) and no <c>trailer</c> keyword. Not supported by the tool.</summary>
    XrefStream
}

/// <summary>
/// A minimal PDF writer for test files. It only knows what the tests need: numbered objects, streams
/// (optionally Flate-compressed), a classic xref table or an xref stream, and appending a revision.
/// It is deliberately independent of the program under test, so the tests do not check the tool with its own code.
/// </summary>
public sealed class PdfBuilder
{
    private static readonly Encoding Latin1 = Encoding.Latin1;

    // Index i holds the body of object number i + 1 (the text between "N 0 obj" and "endobj").
    private readonly List<byte[]?> _bodies = new();

    /// <summary>Reserves an object number whose body is set later (needed for forward references).</summary>
    public int Reserve() { _bodies.Add(null); return _bodies.Count; }

    /// <summary>Adds an object and returns its number.</summary>
    public int Add(string body) { _bodies.Add(Latin1.GetBytes(body)); return _bodies.Count; }

    /// <summary>Sets the body of a reserved object.</summary>
    public void Set(int num, string body) => _bodies[num - 1] = Latin1.GetBytes(body);

    /// <summary>Adds a stream object. <paramref name="dictEntries"/> are extra dictionary entries; /Length and /Filter are added.</summary>
    public int AddStream(string dictEntries, byte[] data, bool flate)
    {
        byte[] payload = flate ? Deflate(data) : data;
        string head = $"<< {dictEntries} {(flate ? "/Filter /FlateDecode " : "")}/Length {payload.Length} >>\nstream\n";
        _bodies.Add(Concat(Latin1.GetBytes(head), payload, Latin1.GetBytes("\nendstream")));
        return _bodies.Count;
    }

    /// <summary>Adds a stream whose content is the given text (one byte per character, Latin-1).</summary>
    public int AddTextStream(string dictEntries, string text, bool flate) =>
        AddStream(dictEntries, Latin1.GetBytes(text), flate);

    /// <summary>The number of objects so far.</summary>
    public int Count => _bodies.Count;

    /// <summary>Writes the file.</summary>
    /// <param name="rootNum">Object number of the document catalog.</param>
    /// <param name="style">How to write the cross-reference data.</param>
    /// <param name="id">Optional file identifier (/ID). Written as two equal hex strings.</param>
    /// <param name="literalId">Write the /ID as literal strings with octal escapes instead of hex (so that it can contain CR/LF).</param>
    public byte[] Build(int rootNum, XrefStyle style = XrefStyle.Classic, byte[]? id = null, bool literalId = false)
    {
        var ms = new MemoryStream();
        void W(string s) { var b = Latin1.GetBytes(s); ms.Write(b, 0, b.Length); }

        W("%PDF-1.4\n");
        ms.Write(new byte[] { (byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n' }); // "binary file" marker comment

        var offsets = new long[_bodies.Count + 1];
        for (int i = 0; i < _bodies.Count; i++)
        {
            if (_bodies[i] == null) throw new InvalidOperationException($"Object {i + 1} was reserved but never set.");
            offsets[i + 1] = ms.Position;
            W($"{i + 1} 0 obj\n");
            ms.Write(_bodies[i]!, 0, _bodies[i]!.Length);
            W("\nendobj\n");
        }

        int size = _bodies.Count + 1;
        string idEntry = IdEntry(id, literalId);
        long xrefPos = ms.Position;

        if (style == XrefStyle.XrefStream)
        {
            // Entries: 1 byte type, 4 bytes offset, 1 byte generation  ->  /W [1 4 1].
            int xrefObjNum = size;
            var entries = new MemoryStream();
            void Entry(int type, long off, int gen)
            {
                entries.WriteByte((byte)type);
                entries.WriteByte((byte)(off >> 24)); entries.WriteByte((byte)(off >> 16));
                entries.WriteByte((byte)(off >> 8)); entries.WriteByte((byte)off);
                entries.WriteByte((byte)gen);
            }
            Entry(0, 0, 255);
            for (int n = 1; n < size; n++) Entry(1, offsets[n], 0);
            Entry(1, xrefPos, 0); // the xref stream itself
            W($"{xrefObjNum} 0 obj\n<< /Type /XRef /Size {size + 1} /W [1 4 1] /Root {rootNum} 0 R{idEntry} /Length {entries.Length} >>\nstream\n");
            ms.Write(entries.ToArray());
            W("\nendstream\nendobj\n");
            W($"startxref\n{xrefPos}\n%%EOF\n");
        }
        else
        {
            W($"xref\n0 {size}\n0000000000 65535 f \n");
            for (int n = 1; n < size; n++) W($"{offsets[n]:D10} 00000 n \n"); // each entry is exactly 20 bytes
            long startXref = style == XrefStyle.ClassicBrokenStartXref ? xrefPos + 7 : xrefPos;
            W($"trailer\n<< /Size {size} /Root {rootNum} 0 R{idEntry} >>\nstartxref\n{startXref}\n%%EOF\n");
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Appends a revision (an "incremental update") to an existing file: the given objects replace objects with
    /// the same numbers, followed by a new xref section and a trailer that points back with /Prev.
    /// </summary>
    public static byte[] AppendRevision(byte[] original, int rootNum, int size,
                                         IReadOnlyList<(int Num, string Body)> objects, byte[]? id = null)
    {
        long prev = ReadStartXref(original);
        var ms = new MemoryStream();
        ms.Write(original, 0, original.Length);
        void W(string s) { var b = Latin1.GetBytes(s); ms.Write(b, 0, b.Length); }

        var offsets = new List<long>();
        foreach (var (num, body) in objects)
        {
            offsets.Add(ms.Position);
            W($"{num} 0 obj\n{body}\nendobj\n");
        }
        long xrefPos = ms.Position;
        W("xref\n");
        for (int i = 0; i < objects.Count; i++) W($"{objects[i].Num} 1\n{offsets[i]:D10} 00000 n \n");
        W($"trailer\n<< /Size {size} /Root {rootNum} 0 R /Prev {prev}{IdEntry(id, false)} >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return ms.ToArray();
    }

    /// <summary>Reads the offset after the last <c>startxref</c> keyword.</summary>
    public static long ReadStartXref(byte[] file)
    {
        string tail = Latin1.GetString(file, Math.Max(0, file.Length - 64), Math.Min(64, file.Length));
        int p = tail.LastIndexOf("startxref", StringComparison.Ordinal);
        var digits = new string(tail[(p + 9)..].SkipWhile(char.IsWhiteSpace).TakeWhile(char.IsDigit).ToArray());
        return long.Parse(digits);
    }

    private static string IdEntry(byte[]? id, bool literal)
    {
        if (id == null) return "";
        if (literal)
        {
            // Octal escapes (\ddd) decode to exactly the given bytes, even for CR, LF, parentheses and zero bytes.
            string s = string.Concat(id.Select(b => "\\" + Convert.ToString(b, 8).PadLeft(3, '0')));
            return $" /ID [({s})({s})]";
        }
        string hex = Convert.ToHexString(id);
        return $" /ID [<{hex}><{hex}>]";
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data, 0, data.Length);
        return output.ToArray();
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var all = new byte[parts.Sum(p => p.Length)];
        int pos = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, all, pos, p.Length); pos += p.Length; }
        return all;
    }
}
