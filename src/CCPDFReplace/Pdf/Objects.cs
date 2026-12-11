// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using System.Globalization;

namespace CCPDFReplace.Pdf;

// =================================================================================================
// The PDF object model
//
// A PDF file is a collection of "objects" of eight basic types: null, boolean, number, string, name,
// array, dictionary and stream. Any object can be given a number and then be referred to from other
// objects with an "indirect reference" ("12 0 R" = object number 12, generation 0).
//
// The classes below mirror those types. They form a small, mutable tree that is built by ObjParser
// and written back by ObjWriter.
// =================================================================================================

/// <summary>Base class of all PDF objects.</summary>
public abstract class PObj { }

/// <summary>The PDF <c>null</c> object (a singleton).</summary>
public sealed class PNull : PObj
{
    /// <summary>The one and only instance.</summary>
    public static readonly PNull Instance = new();
    private PNull() { }
}

/// <summary>A boolean (<c>true</c> / <c>false</c>).</summary>
public sealed class PBool : PObj
{
    public bool Value;
    public PBool(bool v) { Value = v; }
}

/// <summary>A number. PDF distinguishes integers and reals; both are kept as <see cref="double"/> here.</summary>
public sealed class PNum : PObj
{
    public double Value;
    public PNum(double v) { Value = v; }
}

/// <summary>A name object such as <c>/Font</c>. The value is stored without the leading slash.</summary>
public sealed class PName : PObj
{
    public string Value;
    public PName(string v) { Value = v; }
}

/// <summary>
/// The raw bytes of a PDF string (literal or hexadecimal). The bytes are not decoded to text here, because
/// their meaning depends on the context (for example the encoding of the current font).
/// </summary>
public sealed class PStr : PObj
{
    public byte[] Bytes;
    public PStr(byte[] b) { Bytes = b; }
}

/// <summary>An array of objects.</summary>
public sealed class PArr : PObj
{
    public List<PObj> Items = new();
}

/// <summary>A dictionary: a map from names to objects.</summary>
public sealed class PDict : PObj
{
    /// <summary>The entries. Keys are stored WITHOUT the leading slash (<c>"Type"</c>, not <c>"/Type"</c>).</summary>
    public Dictionary<string, PObj> Map = new();

    /// <summary>Returns the value for <paramref name="key"/>, or null if the key is not present.</summary>
    public PObj? Get(string key) => Map.TryGetValue(key, out var v) ? v : null;
}

/// <summary>An indirect reference such as <c>12 0 R</c>.</summary>
public sealed class PRef : PObj
{
    /// <summary>The object number being referred to.</summary>
    public int Num;

    /// <summary>The generation number (0 in practically all files).</summary>
    public int Gen;

    public PRef(int num, int gen) { Num = num; Gen = gen; }
}

/// <summary>
/// A stream object: a dictionary followed by a block of (usually compressed) binary data between the
/// keywords <c>stream</c> and <c>endstream</c>. Page content, fonts and images are streams.
///
/// The data itself is NOT copied; only its position and length in the source file are remembered.
/// <see cref="PdfDocument.GetStreamBytes"/> extracts and decodes it on demand.
/// </summary>
public sealed class PStream : PObj
{
    /// <summary>The stream dictionary (<c>/Length</c>, <c>/Filter</c>, ...).</summary>
    public PDict Dict = new();

    /// <summary>Offset of the first data byte in the source file.</summary>
    public int DataStart;

    /// <summary>Length of the encoded data in bytes, or -1 if unknown (resolved later from <c>/Length</c>).</summary>
    public int DataLen = -1;
}

/// <summary>
/// Recursive-descent parser that turns a token stream from the <see cref="Lexer"/> into a tree of
/// <see cref="PObj"/> objects.
/// </summary>
public static class ObjParser
{
    /// <summary>Parses one value, starting with the next token of the lexer.</summary>
    public static PObj ParseValue(Lexer lex)
    {
        var tok = lex.Next();
        return ParseValue(lex, tok);
    }

    /// <summary>
    /// Parses one value whose first token <paramref name="tok"/> has already been read.
    /// This overload exists because callers (for example the content-stream scanner) have to look at the
    /// first token to decide whether the next thing is an operand or an operator.
    /// </summary>
    public static PObj ParseValue(Lexer lex, Tok tok)
    {
        switch (tok.Type)
        {
            case TokType.Number:
            {
                // Lookahead for an indirect reference. "12 0 R" consists of three tokens, and the first
                // two look exactly like two plain numbers. Only the trailing keyword R decides.
                // If it is not "num num R", the lexer is rewound so that the second number is not lost.
                int posAfterFirst = lex.Pos;
                var t2 = lex.Next();
                if (t2.Type == TokType.Number)
                {
                    var t3 = lex.Next();
                    if (t3.Type == TokType.Keyword && t3.Text == "R")
                        return new PRef((int)tok.Num, (int)t2.Num);
                    lex.Pos = posAfterFirst;
                    return new PNum(tok.Num);
                }
                lex.Pos = posAfterFirst;
                return new PNum(tok.Num);
            }
            case TokType.Name: return new PName(tok.Text);
            case TokType.LiteralString: return new PStr(tok.Bytes);
            case TokType.HexString: return new PStr(tok.Bytes);
            case TokType.ArrayStart:
            {
                var arr = new PArr();
                while (true)
                {
                    var t = lex.Next();
                    if (t.Type == TokType.ArrayEnd || t.Type == TokType.Eof) break;
                    arr.Items.Add(ParseValue(lex, t));
                }
                return arr;
            }
            case TokType.DictStart:
            {
                var dict = new PDict();
                while (true)
                {
                    var t = lex.Next();
                    if (t.Type == TokType.DictEnd || t.Type == TokType.Eof) break;
                    if (t.Type != TokType.Name) continue; // tolerate damaged dictionaries: skip stray tokens
                    string key = t.Text;
                    var val = ParseValue(lex);
                    dict.Map[key] = val;
                }

                // A dictionary directly followed by the keyword "stream" is a stream object.
                // The data starts after the end-of-line that follows the keyword (CRLF or LF; a lone CR is
                // not allowed by the specification, but a CR alone is tolerated here as well).
                int save = lex.Pos;
                var t2 = lex.Next();
                if (t2.Type == TokType.Keyword && t2.Text == "stream")
                {
                    int p = lex.Pos;
                    if (p < lex.Buffer.Length && lex.Buffer[p] == '\r') p++;
                    if (p < lex.Buffer.Length && lex.Buffer[p] == '\n') p++;
                    lex.Pos = p;
                    return new PStream { Dict = dict, DataStart = p };
                }
                lex.Pos = save;
                return dict;
            }
            case TokType.Keyword:
                if (tok.Text == "true") return new PBool(true);
                if (tok.Text == "false") return new PBool(false);
                return PNull.Instance; // "null", or an unknown keyword at a value position
            default:
                return PNull.Instance;
        }
    }
}

/// <summary>
/// A minimal byte-buffer writer. Text is written one character to one byte (Latin-1), so every byte value
/// 0-255 can be written without any encoding detour. All PDF syntax is ASCII anyway.
/// </summary>
public sealed class PdfByteWriter
{
    private readonly MemoryStream _ms = new();

    /// <summary>Writes a string, one byte per character (characters above U+00FF are truncated).</summary>
    public void Write(string s)
    {
        var bytes = new byte[s.Length];
        for (int i = 0; i < s.Length; i++) bytes[i] = (byte)s[i];
        _ms.Write(bytes, 0, bytes.Length);
    }

    /// <summary>Writes raw bytes unchanged.</summary>
    public void WriteBytes(byte[] b) => _ms.Write(b, 0, b.Length);

    /// <summary>Number of bytes written so far.</summary>
    public int Position => (int)_ms.Position;

    /// <summary>Returns everything written so far.</summary>
    public byte[] ToArray() => _ms.ToArray();
}

/// <summary>Serializes a <see cref="PObj"/> tree back to PDF syntax.</summary>
public static class ObjWriter
{
    /// <summary>Writes <paramref name="obj"/> to <paramref name="w"/>. Streams are not supported here (see remarks).</summary>
    /// <remarks>
    /// <see cref="PStream"/> cannot be written by this method because it only knows where the stream data
    /// lives in the SOURCE file. New streams are written by <see cref="IncrementalWriter"/>, which has the data.
    /// </remarks>
    public static void Write(PObj obj, PdfByteWriter w)
    {
        switch (obj)
        {
            case PNull: w.Write("null"); break;
            case PBool b: w.Write(b.Value ? "true" : "false"); break;
            case PNum n: w.Write(FormatNum(n.Value)); break;
            case PName nm: w.Write("/" + EscapeName(nm.Value)); break;
            // Strings are written in hexadecimal form. That is lossless for ANY byte sequence, including the
            // binary document /ID in the trailer, which must be carried over byte-for-byte.
            case PStr s: WriteHexString(w, s.Bytes); break;
            case PRef r: w.Write($"{r.Num} {r.Gen} R"); break;
            case PArr a:
                w.Write("[");
                for (int i = 0; i < a.Items.Count; i++)
                {
                    if (i > 0) w.Write(" ");
                    Write(a.Items[i], w);
                }
                w.Write("]");
                break;
            case PDict d:
                w.Write("<<");
                foreach (var kv in d.Map)
                {
                    w.Write("/" + EscapeName(kv.Key) + " ");
                    Write(kv.Value, w);
                    w.Write(" ");
                }
                w.Write(">>");
                break;
            case PStream:
                throw new InvalidOperationException(
                    "A PStream must be written through IncrementalWriter (the raw stream data is required).");
        }
    }

    /// <summary>
    /// Formats a number for PDF: invariant culture (always '.' as decimal separator), no exponent notation,
    /// at most six decimals, no trailing zeros. Examples: 14.04 -> "14.04", 1 -> "1", 0.5 -> "0.5".
    /// </summary>
    public static string FormatNum(double v)
    {
        return v.ToString("0.######", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Escapes a name for writing. Every byte that is not a "regular" printable ASCII character (and the
    /// delimiters and '#' itself) is written as #xx.
    /// </summary>
    private static string EscapeName(string value)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in value)
        {
            byte b = (byte)c;
            bool regular = b > 0x20 && b < 0x7F &&
                b != '(' && b != ')' && b != '<' && b != '>' && b != '[' && b != ']' &&
                b != '{' && b != '}' && b != '/' && b != '%' && b != '#';
            if (regular) sb.Append(c);
            else sb.Append('#').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> as a literal string <c>(...)</c>.
    /// Parentheses and backslashes are escaped with a backslash. CR and LF are written as <c>\r</c> and
    /// <c>\n</c>, because a raw CR in a content stream would be normalized to LF by a reader and so change the
    /// string.
    /// </summary>
    public static void WriteLiteralString(PdfByteWriter w, byte[] bytes)
    {
        var outBytes = new List<byte>(bytes.Length + 8);
        outBytes.Add((byte)'(');
        foreach (var b in bytes)
        {
            if (b == '(' || b == ')' || b == '\\') { outBytes.Add((byte)'\\'); outBytes.Add(b); }
            else if (b == 13) { outBytes.Add((byte)'\\'); outBytes.Add((byte)'r'); }
            else if (b == 10) { outBytes.Add((byte)'\\'); outBytes.Add((byte)'n'); }
            else outBytes.Add(b);
        }
        outBytes.Add((byte)')');
        w.WriteBytes(outBytes.ToArray());
    }

    /// <summary>Writes <paramref name="bytes"/> as a hexadecimal string <c>&lt;4A6F...&gt;</c>.</summary>
    public static void WriteHexString(PdfByteWriter w, byte[] bytes)
    {
        var sb = new System.Text.StringBuilder(bytes.Length * 2 + 2);
        sb.Append('<');
        foreach (var b in bytes) sb.Append(b.ToString("X2"));
        sb.Append('>');
        w.Write(sb.ToString());
    }
}
