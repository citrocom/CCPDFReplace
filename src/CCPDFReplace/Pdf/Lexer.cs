// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using System.Globalization;

namespace CCPDFReplace.Pdf;

/// <summary>The kinds of tokens the <see cref="Lexer"/> can produce.</summary>
public enum TokType
{
    /// <summary>An integer or real number, for example <c>12</c>, <c>-0.5</c>, <c>.25</c>.</summary>
    Number,

    /// <summary>A name object such as <c>/Font</c>. <see cref="Tok.Text"/> holds the name without the slash.</summary>
    Name,

    /// <summary>A literal string such as <c>(Hello)</c>. <see cref="Tok.Bytes"/> holds the decoded bytes.</summary>
    LiteralString,

    /// <summary>A hexadecimal string such as <c>&lt;48656C6C6F&gt;</c>. <see cref="Tok.Bytes"/> holds the decoded bytes.</summary>
    HexString,

    /// <summary><c>[</c></summary>
    ArrayStart,

    /// <summary><c>]</c></summary>
    ArrayEnd,

    /// <summary><c>&lt;&lt;</c></summary>
    DictStart,

    /// <summary><c>&gt;&gt;</c></summary>
    DictEnd,

    /// <summary>
    /// Any other bare word: PDF keywords (<c>obj</c>, <c>endobj</c>, <c>stream</c>, <c>R</c>, <c>true</c>, ...)
    /// and content-stream operators (<c>Tj</c>, <c>cm</c>, <c>BT</c>, ...).
    /// </summary>
    Keyword,

    /// <summary>End of the buffer.</summary>
    Eof
}

/// <summary>One token returned by <see cref="Lexer.Next"/>.</summary>
public struct Tok
{
    /// <summary>The kind of token.</summary>
    public TokType Type;

    /// <summary>The numeric value, valid when <see cref="Type"/> is <see cref="TokType.Number"/>.</summary>
    public double Num;

    /// <summary>The text of a <see cref="TokType.Name"/> or <see cref="TokType.Keyword"/> token.</summary>
    public string Text;

    /// <summary>The decoded bytes of a literal or hexadecimal string.</summary>
    public byte[] Bytes;

    /// <summary>Offset of the first byte of the token in the buffer.</summary>
    public int Start;

    /// <summary>Offset of the first byte after the token in the buffer.</summary>
    public int End;

    /// <summary>
    /// Creates an empty token. An explicit constructor is used so that <see cref="Text"/> and
    /// <see cref="Bytes"/> are never null (the project has nullable reference types enabled).
    /// </summary>
    public Tok()
    {
        Type = TokType.Eof;
        Num = 0;
        Text = "";
        Bytes = Array.Empty<byte>();
        Start = 0;
        End = 0;
    }
}

/// <summary>
/// Splits PDF bytes into tokens.
///
/// PDF uses the same basic syntax in two places, and this one lexer serves both:
///   1. the file structure (objects, dictionaries, the cross-reference table, the trailer), and
///   2. page content streams (the drawing instructions such as <c>BT /F1 12 Tf (Hello) Tj ET</c>).
///
/// The lexer works directly on a byte array and its read position (<see cref="Pos"/>) can be moved freely.
/// Random access is what makes cross-reference based object lookup possible: to read object 23, the
/// parser simply puts the lexer at the byte offset where object 23 starts.
///
/// The lexer does not interpret the tokens; structure is built by <see cref="ObjParser"/> (objects) and
/// <see cref="ContentStreamEditor"/> (content streams).
/// </summary>
public sealed class Lexer
{
    private readonly byte[] _buf;

    /// <summary>The current read position (offset into the buffer). May be set freely to rewind or jump.</summary>
    public int Pos;

    /// <param name="buf">The bytes to tokenize.</param>
    /// <param name="start">Offset at which tokenizing starts.</param>
    public Lexer(byte[] buf, int start = 0)
    {
        _buf = buf;
        Pos = start;
    }

    /// <summary>The underlying byte buffer (used by the parser to locate stream data).</summary>
    public byte[] Buffer => _buf;

    /// <summary>
    /// PDF white-space characters: NUL, TAB, LF, FF, CR and space (ISO 32000-1, 7.2.2).
    /// </summary>
    private static bool IsWhite(byte b) => b == 0 || b == 9 || b == 10 || b == 12 || b == 13 || b == 32;

    /// <summary>
    /// PDF delimiter characters. A regular token (number, name, keyword) ends at white space or at one of these.
    /// </summary>
    private static bool IsDelim(byte b) =>
        b == '(' || b == ')' || b == '<' || b == '>' || b == '[' || b == ']' ||
        b == '{' || b == '}' || b == '/' || b == '%';

    /// <summary>Skips white space and <c>%</c> comments (a comment runs to the end of the line).</summary>
    private void SkipWhiteAndComments()
    {
        while (Pos < _buf.Length)
        {
            byte b = _buf[Pos];
            if (IsWhite(b)) { Pos++; continue; }
            if (b == '%')
            {
                while (Pos < _buf.Length && _buf[Pos] != '\n' && _buf[Pos] != '\r') Pos++;
                continue;
            }
            break;
        }
    }

    /// <summary>
    /// Reads the next token and advances <see cref="Pos"/> past it. At the end of the buffer a token of type
    /// <see cref="TokType.Eof"/> is returned (repeatedly, if called again).
    /// </summary>
    public Tok Next()
    {
        SkipWhiteAndComments();
        if (Pos >= _buf.Length) return new Tok { Type = TokType.Eof, Start = Pos, End = Pos };

        int start = Pos;
        byte b = _buf[Pos];

        // ---- Name: /Xyz ----------------------------------------------------------------------------
        // A name runs up to the next white space or delimiter. "#xx" is an escape for the byte xx in
        // hexadecimal (for example "/A#20B" is the name "A B").
        if (b == '/')
        {
            Pos++;
            var sb = new List<byte>();
            while (Pos < _buf.Length && !IsWhite(_buf[Pos]) && !IsDelim(_buf[Pos]))
            {
                byte c = _buf[Pos];
                if (c == '#' && Pos + 2 < _buf.Length && IsHex(_buf[Pos + 1]) && IsHex(_buf[Pos + 2]))
                {
                    int v = (HexVal(_buf[Pos + 1]) << 4) | HexVal(_buf[Pos + 2]);
                    sb.Add((byte)v);
                    Pos += 3;
                }
                else { sb.Add(c); Pos++; }
            }
            return new Tok { Type = TokType.Name, Text = Latin1(sb.ToArray()), Start = start, End = Pos };
        }

        // ---- Literal string: ( ... ) -------------------------------------------------------------
        // Rules (ISO 32000-1, 7.3.4.2):
        //   * Parentheses may be nested without escaping as long as they are balanced.
        //   * A backslash starts an escape: \n \r \t \b \f \( \) \\ , a backslash followed by an end-of-line
        //     (line continuation: produces no character) or one to three octal digits (\ddd).
        //   * A backslash before any other character is ignored (the character itself is kept).
        if (b == '(')
        {
            Pos++;
            var bytes = new List<byte>();
            int depth = 1;
            while (Pos < _buf.Length && depth > 0)
            {
                byte c = _buf[Pos];
                if (c == '\\')
                {
                    Pos++;
                    if (Pos >= _buf.Length) break;
                    byte e = _buf[Pos];
                    switch (e)
                    {
                        case (byte)'n': bytes.Add(10); Pos++; break;
                        case (byte)'r': bytes.Add(13); Pos++; break;
                        case (byte)'t': bytes.Add(9); Pos++; break;
                        case (byte)'b': bytes.Add(8); Pos++; break;
                        case (byte)'f': bytes.Add(12); Pos++; break;
                        case (byte)'(': bytes.Add((byte)'('); Pos++; break;
                        case (byte)')': bytes.Add((byte)')'); Pos++; break;
                        case (byte)'\\': bytes.Add((byte)'\\'); Pos++; break;
                        case (byte)'\r':
                            Pos++;
                            if (Pos < _buf.Length && _buf[Pos] == '\n') Pos++;
                            break; // line continuation (CR or CRLF): no character is produced
                        case (byte)'\n':
                            Pos++; break; // line continuation (LF): no character is produced
                        default:
                            if (e >= '0' && e <= '7')
                            {
                                // Octal escape: up to three digits, for example \344 is the byte 0xE4.
                                int val = 0, n = 0;
                                while (n < 3 && Pos < _buf.Length && _buf[Pos] >= '0' && _buf[Pos] <= '7')
                                {
                                    val = val * 8 + (_buf[Pos] - '0');
                                    Pos++; n++;
                                }
                                bytes.Add((byte)(val & 0xFF));
                            }
                            else { bytes.Add(e); Pos++; }
                            break;
                    }
                }
                else if (c == '(') { depth++; bytes.Add(c); Pos++; }
                else if (c == ')') { depth--; Pos++; if (depth > 0) bytes.Add(c); }
                else { bytes.Add(c); Pos++; }
            }
            return new Tok { Type = TokType.LiteralString, Bytes = bytes.ToArray(), Start = start, End = Pos };
        }

        // ---- Hexadecimal string <...> or dictionary start << -------------------------------------
        if (b == '<')
        {
            if (Pos + 1 < _buf.Length && _buf[Pos + 1] == '<')
            {
                Pos += 2;
                return new Tok { Type = TokType.DictStart, Start = start, End = Pos };
            }
            Pos++;
            var hex = new List<byte>();
            while (Pos < _buf.Length && _buf[Pos] != '>')
            {
                if (IsHex(_buf[Pos])) hex.Add(_buf[Pos]); // white space and junk inside are ignored
                Pos++;
            }
            if (Pos < _buf.Length) Pos++; // consume the closing '>'
            if (hex.Count % 2 == 1) hex.Add((byte)'0'); // an odd number of digits: the last digit is followed by 0
            var outBytes = new byte[hex.Count / 2];
            for (int i = 0; i < outBytes.Length; i++)
                outBytes[i] = (byte)((HexVal(hex[2 * i]) << 4) | HexVal(hex[2 * i + 1]));
            return new Tok { Type = TokType.HexString, Bytes = outBytes, Start = start, End = Pos };
        }

        // ---- Dictionary end >> -------------------------------------------------------------------
        if (b == '>')
        {
            if (Pos + 1 < _buf.Length && _buf[Pos + 1] == '>') { Pos += 2; return new Tok { Type = TokType.DictEnd, Start = start, End = Pos }; }
            Pos++;
            return new Tok { Type = TokType.DictEnd, Start = start, End = Pos }; // a single '>' is tolerated
        }

        // ---- Array delimiters --------------------------------------------------------------------
        if (b == '[') { Pos++; return new Tok { Type = TokType.ArrayStart, Start = start, End = Pos }; }
        if (b == ']') { Pos++; return new Tok { Type = TokType.ArrayEnd, Start = start, End = Pos }; }

        // ---- Number ------------------------------------------------------------------------------
        // Optional sign, digits and at most (by convention) one decimal point. PDF has no exponent notation.
        if (b == '+' || b == '-' || b == '.' || (b >= '0' && b <= '9'))
        {
            int p = Pos;
            bool sawDigitOrDot = false;
            if (_buf[p] == '+' || _buf[p] == '-') p++;
            while (p < _buf.Length && ((_buf[p] >= '0' && _buf[p] <= '9') || _buf[p] == '.'))
            {
                sawDigitOrDot = true;
                p++;
            }
            if (sawDigitOrDot)
            {
                string s = Latin1(_buf, Pos, p - Pos);
                Pos = p;
                // Invariant culture: PDF always uses '.' as the decimal separator, regardless of the OS locale.
                double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double val);
                return new Tok { Type = TokType.Number, Num = val, Start = start, End = Pos };
            }
            // A lone sign without digits ("-") falls through and is read as a keyword.
        }

        // ---- Keyword / operator ------------------------------------------------------------------
        {
            int p = Pos;
            while (p < _buf.Length && !IsWhite(_buf[p]) && !IsDelim(_buf[p])) p++;
            if (p == Pos) p++; // safety net against an endless loop on a stray '{' or '}'
            string s = Latin1(_buf, Pos, p - Pos);
            Pos = p;
            return new Tok { Type = TokType.Keyword, Text = s, Start = start, End = Pos };
        }
    }

    private static bool IsHex(byte b) => (b >= '0' && b <= '9') || (b >= 'a' && b <= 'f') || (b >= 'A' && b <= 'F');

    private static int HexVal(byte b) => b <= '9' ? b - '0' : (b <= 'F' ? b - 'A' + 10 : b - 'a' + 10);

    /// <summary>
    /// Converts bytes to a string one-to-one (byte value = character code, ISO-8859-1). PDF names and keywords
    /// are plain ASCII, so no real text decoding is needed; this keeps every byte value intact.
    /// </summary>
    public static string Latin1(byte[] b) => Latin1(b, 0, b.Length);

    /// <summary>See <see cref="Latin1(byte[])"/>; converts only the range <paramref name="off"/>..<paramref name="off"/>+<paramref name="len"/>.</summary>
    public static string Latin1(byte[] b, int off, int len)
    {
        var chars = new char[len];
        for (int i = 0; i < len; i++) chars[i] = (char)b[off + i];
        return new string(chars);
    }
}
