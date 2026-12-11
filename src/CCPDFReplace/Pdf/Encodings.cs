// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

namespace CCPDFReplace.Pdf;

/// <summary>
/// WinAnsiEncoding (ISO 32000-1, Annex D), which is practically identical to Windows-1252.
///
/// Why this matters: the text in a PDF content stream consists of single-byte CHARACTER CODES, not of
/// Unicode text. What a code means depends on the encoding of the font in use. For the common simple fonts
/// (Type1 / TrueType) produced by Windows software, that encoding is WinAnsiEncoding.
///
/// The table is used in both directions:
///   * decoding: character codes found in the content stream -> characters, so that the search text can be
///     found in a run of text, and
///   * encoding: the replacement text -> character codes for the new text that is drawn on the page.
///
/// Limitation (see README): ONLY WinAnsiEncoding is supported. Other /Encoding values (MacRomanEncoding,
/// /Differences arrays, built-in font encodings) are also interpreted as WinAnsi. For West-European
/// documents created on Windows that is the normal case.
/// </summary>
public static class Encodings
{
    private static readonly char[] WinAnsiTable;
    private static readonly Dictionary<char, byte> ReverseTable;

    // A static constructor (instead of field initializers) guarantees the initialization order:
    // the forward table must exist before the reverse table is derived from it.
    static Encodings()
    {
        WinAnsiTable = BuildTable();
        ReverseTable = BuildReverse();
    }

    /// <summary>Converts one character code (0-255) from a content stream to a character.</summary>
    public static char WinAnsiDecode(byte code) => WinAnsiTable[code];

    /// <summary>True if <paramref name="c"/> exists in WinAnsiEncoding and can be written to a PDF string.</summary>
    public static bool CanEncodeWinAnsi(char c) => ReverseTable.ContainsKey(c);

    /// <summary>
    /// Converts <paramref name="s"/> to WinAnsi character codes.
    /// </summary>
    /// <exception cref="InvalidOperationException">A character has no WinAnsi code. Callers are expected to
    /// check with <see cref="CanEncodeWinAnsi"/> first and report a friendly message.</exception>
    public static byte[] WinAnsiEncode(string s)
    {
        var b = new byte[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            if (!ReverseTable.TryGetValue(s[i], out byte v))
                throw new InvalidOperationException($"The character '{s[i]}' cannot be encoded in WinAnsiEncoding.");
            b[i] = v;
        }
        return b;
    }

    /// <summary>
    /// Builds the 256-entry table code -> character.
    ///   0x00-0x7F : ASCII (identical to Unicode)
    ///   0x80-0x9F : the special Windows-1252 block (Euro sign, typographic quotes, dashes, ...), listed explicitly
    ///   0xA0-0xFF : Latin-1 (identical to Unicode): umlauts, sharp s, accented letters, ...
    /// The few codes in the 0x80-0x9F block that are undefined in Windows-1252 (0x81, 0x8D, 0x8F, 0x90, 0x9D)
    /// are mapped to themselves; this is harmless.
    /// </summary>
    private static char[] BuildTable()
    {
        var t = new char[256];
        for (int i = 0; i < 256; i++) t[i] = (char)i; // start with the identity mapping (covers ASCII)

        var special = new (int code, char ch)[]
        {
            (0x80, '€'), (0x82, '‚'), (0x83, 'ƒ'), (0x84, '„'), (0x85, '…'),
            (0x86, '†'), (0x87, '‡'), (0x88, 'ˆ'), (0x89, '‰'), (0x8A, 'Š'),
            (0x8B, '‹'), (0x8C, 'Œ'), (0x8E, 'Ž'),
            (0x91, '‘'), (0x92, '’'), (0x93, '“'), (0x94, '”'), (0x95, '•'),
            (0x96, '–'), (0x97, '—'), (0x98, '˜'), (0x99, '™'), (0x9A, 'š'),
            (0x9B, '›'), (0x9C, 'œ'), (0x9E, 'ž'), (0x9F, 'Ÿ'),
        };
        foreach (var (code, ch) in special) t[code] = ch;

        // 0xA0-0xFF equals Latin-1 (code = Unicode code point). Restated explicitly for clarity.
        for (int i = 0xA0; i <= 0xFF; i++) t[i] = (char)i;

        return t;
    }

    /// <summary>Derives the reverse table (character -> code) from the forward table. First code wins.</summary>
    private static Dictionary<char, byte> BuildReverse()
    {
        var d = new Dictionary<char, byte>();
        for (int i = 0; i < 256; i++)
        {
            char c = WinAnsiTable[i];
            if (!d.ContainsKey(c)) d[c] = (byte)i;
        }
        return d;
    }
}
