// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

namespace CCPDFReplace.Pdf;

/// <summary>
/// The part of the PDF graphics state that this tool tracks. It is what the operators <c>q</c> (save) and
/// <c>Q</c> (restore) push and pop. The text matrices <c>Tm</c> and <c>Tlm</c> are deliberately NOT part of it:
/// they are not saved by <c>q</c>/<c>Q</c> (they live between <c>BT</c> and <c>ET</c>).
/// </summary>
public struct GState
{
    /// <summary>Current transformation matrix: user space -> page. Changed by the <c>cm</c> operator.</summary>
    public Matrix CTM;

    /// <summary>Resource name of the current font (the name used in <c>/F1 12 Tf</c>, without the slash).</summary>
    public string FontName;

    /// <summary>Current font size (<c>Tf</c>), in text space units.</summary>
    public double FontSize;

    /// <summary>Character spacing (<c>Tc</c>): extra space added after EVERY character.</summary>
    public double Tc;

    /// <summary>Word spacing (<c>Tw</c>): extra space added after every space character (code 32).</summary>
    public double Tw;

    /// <summary>Horizontal scaling (<c>Tz</c>) in percent. 100 = normal width.</summary>
    public double Tz;

    /// <summary>Leading (<c>TL</c>): the line distance used by <c>T*</c>, <c>'</c> and <c>"</c>.</summary>
    public double TL;

    /// <summary>Text rise (<c>Ts</c>). Stored, but not used for the position of matches (see README).</summary>
    public double Ts;

    /// <summary>The initial state at the start of a page: identity CTM, 100 % horizontal scaling, no spacing.</summary>
    public static GState Default() => new GState
    {
        CTM = Matrix.Identity, FontName = "", FontSize = 0,
        Tc = 0, Tw = 0, Tz = 100, TL = 0, Ts = 0
    };
}

/// <summary>
/// One occurrence of the search text, found inside a single text-showing operator (<c>Tj</c>, <c>TJ</c>,
/// <c>'</c> or <c>"</c>), together with everything needed to paint over it and to draw the replacement.
///
/// <para><b>The "run coordinate system".</b> Instead of computing absolute page coordinates (which would need
/// the page's own transformations, rotation and so on), the position is kept relative to the START of the
/// text run, in the coordinate system defined by <see cref="RunMatrix"/>. In this system the text run starts
/// at the origin (0,0), the x axis runs along the text baseline and one unit is one unit of text space. The
/// overlay builder simply re-enters this system with <c>cm</c> and draws there. Position, rotation, skew and
/// scale of the original text are therefore reproduced automatically.</para>
/// </summary>
public sealed class TextMatch
{
    /// <summary>Object number of the page that contains the match.</summary>
    public int PageObjNum;

    /// <summary>
    /// <c>Tm * CTM</c> at the start of the text run: maps the run coordinate system to the page.
    /// Written to the overlay as a <c>cm</c> operator.
    /// </summary>
    public Matrix RunMatrix;

    /// <summary>X offset of the first matched character, measured from the start of the text run.</summary>
    public double LocalStartX;

    /// <summary>Width of the matched text (from the start of its first glyph to the end of its last glyph).</summary>
    public double MatchWidth;

    /// <summary>The font size of the original text. The replacement is drawn in the same size.</summary>
    public double Tfs;

    /// <summary>Font ascent and descent as fractions of the font size (from the FontDescriptor, /1000; fallbacks if missing).</summary>
    public double AscentFrac, DescentFrac;

    /// <summary>
    /// Style hints derived from the name of the original font; used to pick the substitute standard font.
    /// </summary>
    public bool Bold, ItalicFlag, SerifFlag, MonoFlag;

    /// <summary>
    /// True if the font has no <c>/Widths</c> table and is not one of the 14 standard fonts, so the width of the
    /// text cannot be measured. Such a match is not replaced (the program stops with an error), because the
    /// covering box would have the wrong size and the old text would stay visible.
    /// </summary>
    public bool WidthsUnknown;

    /// <summary>The /BaseFont name of the original font (for messages).</summary>
    public string FontName = "";
}

/// <summary>
/// Interprets a page's content stream just far enough to know WHERE text is drawn, and searches that text.
///
/// <para>A content stream is a sequence of postfix instructions: operands first, then the operator, for
/// example <c>/F1 12 Tf</c> (set font F1, size 12) or <c>[(R)3.6(e)-0.7(c)] TJ</c> (show text with kerning).
/// The scanner keeps the same state a PDF viewer keeps (graphics state stack, text matrices, font, spacing)
/// and measures every shown character with the font's own width table. That gives, for each text run, the
/// exact start position and the exact horizontal position of every single character, which is what is needed
/// to find a substring and to know how wide it is.</para>
///
/// <para><b>Scope of version 1:</b> the search text has to lie completely inside ONE text-showing operator;
/// only simple (non-composite) fonts in WinAnsi encoding are decoded; text inside form XObjects (<c>Do</c>)
/// is not searched. See the README for the full list.</para>
/// </summary>
public sealed class ContentStreamEditor
{
    private readonly PdfDocument _doc;

    /// <summary>All matches found, in the order in which they are drawn.</summary>
    public readonly List<TextMatch> Matches = new();

    private string _searchText = "";

    public ContentStreamEditor(PdfDocument doc) { _doc = doc; }

    /// <summary>
    /// Scans one page and appends the matches to <see cref="Matches"/>.
    /// </summary>
    /// <param name="pageObjNum">Object number of the page (stored in every match).</param>
    /// <param name="content">The decoded content: all content streams of the page, concatenated.</param>
    /// <param name="fontsDict">The page's <c>/Resources /Font</c> dictionary (font resource name -> font).</param>
    /// <param name="searchText">The text to find (case-sensitive, exact).</param>
    public void ScanPage(int pageObjNum, byte[] content, PDict fontsDict, string searchText)
    {
        _searchText = searchText;
        var lex = new Lexer(content);
        var operands = new List<PObj>(); // operands collected since the last operator

        var ctmStack = new List<GState>(); // the stack that q pushes to and Q pops from
        var gs = GState.Default();

        // Text matrix (Tm) and text line matrix (Tlm). Both start as identity at every BT.
        // Tm is the position of the next glyph; Tlm is the start of the current line (Td/T* move relative to it).
        Matrix tm = Matrix.Identity, tlm = Matrix.Identity;

        while (true)
        {
            var tok = lex.Next();
            if (tok.Type == TokType.Eof) break;

            // Operands are collected until the operator that consumes them arrives.
            if (tok.Type is TokType.Number or TokType.Name or TokType.LiteralString
                or TokType.HexString or TokType.ArrayStart or TokType.DictStart)
            {
                operands.Add(ObjParser.ParseValue(lex, tok));
                continue;
            }

            if (tok.Type != TokType.Keyword) { operands.Clear(); continue; }

            string op = tok.Text;
            switch (op)
            {
                // ---------------- graphics state ----------------
                case "q":
                    ctmStack.Add(gs); // push (structs are copied, so the saved state is independent)
                    break;
                case "Q":
                    if (ctmStack.Count > 0) { gs = ctmStack[^1]; ctmStack.RemoveAt(ctmStack.Count - 1); }
                    break;
                case "cm":
                    // "a b c d e f cm": the NEW matrix is applied first, then the existing CTM.
                    if (operands.Count >= 6)
                    {
                        var m = MatrixFrom(operands);
                        gs.CTM = Matrix.Multiply(m, gs.CTM);
                    }
                    break;

                // ---------------- text object and text state ----------------
                case "BT":
                    // Begin text object: both text matrices are reset.
                    tm = Matrix.Identity; tlm = Matrix.Identity;
                    break;
                case "Tf":
                    // "/F1 12 Tf": select font resource F1 at size 12.
                    if (operands.Count >= 2 && operands[^2] is PName fname && operands[^1] is PNum fsize)
                    { gs.FontName = fname.Value; gs.FontSize = fsize.Value; }
                    break;
                case "Tc": if (operands.Count >= 1 && operands[^1] is PNum tc) gs.Tc = tc.Value; break;
                case "Tw": if (operands.Count >= 1 && operands[^1] is PNum tw) gs.Tw = tw.Value; break;
                case "Tz": if (operands.Count >= 1 && operands[^1] is PNum thz) gs.Tz = thz.Value; break;
                case "TL": if (operands.Count >= 1 && operands[^1] is PNum tl) gs.TL = tl.Value; break;
                case "Ts": if (operands.Count >= 1 && operands[^1] is PNum ts) gs.Ts = ts.Value; break;

                // ---------------- text positioning ----------------
                case "Td":
                    // "tx ty Td": start a new line, offset (tx, ty) from the start of the current line.
                    if (operands.Count >= 2 && operands[^2] is PNum tdx && operands[^1] is PNum tdy)
                    {
                        tlm = Matrix.Multiply(new Matrix { A = 1, B = 0, C = 0, D = 1, E = tdx.Value, F = tdy.Value }, tlm);
                        tm = tlm;
                    }
                    break;
                case "TD":
                    // Like Td, but also sets the leading to -ty.
                    if (operands.Count >= 2 && operands[^2] is PNum tDx && operands[^1] is PNum tDy)
                    {
                        gs.TL = -tDy.Value;
                        tlm = Matrix.Multiply(new Matrix { A = 1, B = 0, C = 0, D = 1, E = tDx.Value, F = tDy.Value }, tlm);
                        tm = tlm;
                    }
                    break;
                case "T*":
                    // Move to the start of the next line: Td with (0, -leading).
                    tlm = Matrix.Multiply(new Matrix { A = 1, B = 0, C = 0, D = 1, E = 0, F = -gs.TL }, tlm);
                    tm = tlm;
                    break;
                case "Tm":
                    // "a b c d e f Tm": set the text matrix (and the text line matrix) directly.
                    if (operands.Count >= 6)
                    {
                        tm = MatrixFrom(operands);
                        tlm = tm;
                    }
                    break;

                // ---------------- text showing ----------------
                case "Tj":
                    // "(text) Tj": show one string.
                    if (operands.Count >= 1 && operands[^1] is PStr s1)
                        ShowText(pageObjNum, fontsDict, ref tm, ref gs, new List<PObj> { s1 });
                    break;
                case "'":
                    // "(text) '": T* followed by Tj.
                    tlm = Matrix.Multiply(new Matrix { A = 1, B = 0, C = 0, D = 1, E = 0, F = -gs.TL }, tlm);
                    tm = tlm;
                    if (operands.Count >= 1 && operands[^1] is PStr s2)
                        ShowText(pageObjNum, fontsDict, ref tm, ref gs, new List<PObj> { s2 });
                    break;
                case "\"":
                    // "aw ac (text) \"": set word and character spacing, then T* and Tj.
                    if (operands.Count >= 3 && operands[^3] is PNum aw && operands[^2] is PNum ac && operands[^1] is PStr s3)
                    {
                        gs.Tw = aw.Value; gs.Tc = ac.Value;
                        tlm = Matrix.Multiply(new Matrix { A = 1, B = 0, C = 0, D = 1, E = 0, F = -gs.TL }, tlm);
                        tm = tlm;
                        ShowText(pageObjNum, fontsDict, ref tm, ref gs, new List<PObj> { s3 });
                    }
                    break;
                case "TJ":
                    // "[(R) 3.6 (e) -0.7 (c)] TJ": an array of strings and kerning adjustments.
                    if (operands.Count >= 1 && operands[^1] is PArr arr)
                        ShowText(pageObjNum, fontsDict, ref tm, ref gs, arr.Items);
                    break;

                // ---------------- inline images ----------------
                case "ID":
                {
                    // An inline image is "BI <dictionary> ID <raw binary data> EI". The binary data is not
                    // valid PDF token syntax and would confuse the lexer, so it is skipped by searching for the
                    // terminating "EI" (surrounded by white space).
                    int p = lex.Pos;
                    if (p < content.Length && IsWhiteByte(content[p])) p++;
                    int scan = p;
                    while (scan < content.Length - 1)
                    {
                        if (content[scan] == 'E' && content[scan + 1] == 'I' &&
                            (scan == 0 || IsWhiteByte(content[scan - 1])) &&
                            (scan + 2 >= content.Length || IsWhiteByte(content[scan + 2])))
                            break;
                        scan++;
                    }
                    lex.Pos = Math.Min(scan + 2, content.Length);
                    break;
                }
            }
            operands.Clear(); // every operator consumes (or ignores) the operands collected before it
        }
    }

    private static bool IsWhiteByte(byte b) => b == 0 || b == 9 || b == 10 || b == 12 || b == 13 || b == 32;

    /// <summary>Builds a matrix from the LAST six operands (a b c d e f).</summary>
    private static Matrix MatrixFrom(List<PObj> operands)
    {
        int baseIdx = operands.Count - 6;
        double V(int i) => operands[baseIdx + i] is PNum n ? n.Value : 0;
        return new Matrix { A = V(0), B = V(1), C = V(2), D = V(3), E = V(4), F = V(5) };
    }

    /// <summary>
    /// Processes one text-showing operator: measures every character, searches the decoded text for the
    /// search string, records matches, and advances the text matrix past the shown text.
    /// </summary>
    /// <param name="items">The strings and kerning numbers to show (a single string for Tj, ', ").</param>
    private void ShowText(int pageObjNum, PDict fontsDict, ref Matrix tm, ref GState gs, List<PObj> items)
    {
        var fontEntry = fontsDict.Get(gs.FontName);
        if (fontEntry == null || _doc.Resolve(fontEntry) is not PDict fontDict)
            return; // unknown font resource: the position cannot be tracked

        var subtype = (fontDict.Get("Subtype") as PName)?.Value;
        if (subtype == "Type0")
        {
            // Composite (CID) fonts use multi-byte codes and a different width mechanism. Not supported in
            // version 1, see README. A rough advance of half an em per byte is applied so that the text that
            // follows is not shifted completely.
            int roughBytes = items.OfType<PStr>().Sum(s => s.Bytes.Length);
            double roughAdv = roughBytes * 0.5 * gs.FontSize * (gs.Tz / 100.0);
            tm = Matrix.Multiply(new Matrix { A = 1, B = 0, C = 0, D = 1, E = roughAdv, F = 0 }, tm);
            return;
        }

        // ---- font metrics from the font dictionary ----
        // /Widths is an array with one width per character code, starting at code /FirstChar, in
        // thousandths of the font size. /MissingWidth (in the FontDescriptor) applies to codes outside the table.
        int firstChar = (fontDict.Get("FirstChar") as PNum) is PNum fc ? (int)fc.Value : 0;
        var widthsArr = _doc.Resolve(fontDict.Get("Widths") ?? PNull.Instance) as PArr;
        var fdObj = _doc.Resolve(fontDict.Get("FontDescriptor") ?? PNull.Instance) as PDict;
        double missingWidth = (fdObj?.Get("MissingWidth") as PNum)?.Value ?? 0;
        double ascentFrac = ((fdObj?.Get("Ascent") as PNum)?.Value ?? 718) / 1000.0;
        double descentFrac = ((fdObj?.Get("Descent") as PNum)?.Value ?? -207) / 1000.0;

        // ---- style hints from the font name (for example "ABCDEF+Times-Bold") ----
        string baseFont = (fontDict.Get("BaseFont") as PName)?.Value ?? "";

        // Without a /Widths table the widths come from the built-in tables of the 14 standard fonts, which a
        // producer may leave out (see StandardFonts). For any other font without /Widths the width of the text
        // is unknown: such matches are flagged, and the program refuses to replace them instead of drawing a
        // covering box of the wrong size.
        string? standardName = widthsArr == null ? StandardFonts.Resolve(baseFont) : null;
        bool widthsUnknown = widthsArr == null && standardName == null;
        bool bold = baseFont.Contains("Bold", StringComparison.OrdinalIgnoreCase);
        bool italic = baseFont.Contains("Italic", StringComparison.OrdinalIgnoreCase)
                   || baseFont.Contains("Oblique", StringComparison.OrdinalIgnoreCase);
        bool serif = baseFont.Contains("Times", StringComparison.OrdinalIgnoreCase)
                  || baseFont.Contains("Serif", StringComparison.OrdinalIgnoreCase)
                  || baseFont.Contains("Georgia", StringComparison.OrdinalIgnoreCase)
                  || baseFont.Contains("Garamond", StringComparison.OrdinalIgnoreCase)
                  || baseFont.Contains("Minion", StringComparison.OrdinalIgnoreCase);
        bool mono = baseFont.Contains("Courier", StringComparison.OrdinalIgnoreCase)
                 || baseFont.Contains("Mono", StringComparison.OrdinalIgnoreCase)
                 || baseFont.Contains("Consolas", StringComparison.OrdinalIgnoreCase);

        double th = gs.Tz / 100.0; // horizontal scaling as a factor
        Matrix runMatrix = Matrix.Multiply(tm, gs.CTM); // the run coordinate system (see TextMatch)

        // For every shown character: the decoded character, where it STARTS (x) and its own advance width.
        // Start and advance are kept separately, because a kerning adjustment can sit between two characters.
        // The end of a match must be the end of the last glyph, not the start of the next one.
        var chars = new List<char>();
        var advStart = new List<double>();
        var charW = new List<double>();
        double x = 0;

        foreach (var item in items)
        {
            if (item is PNum adj)
            {
                // Kerning adjustment in a TJ array: a number in thousandths of the font size. A POSITIVE value
                // moves the next glyph LEFT (it is subtracted), a negative one moves it right.
                x += -(adj.Value / 1000.0) * gs.FontSize * th;
            }
            else if (item is PStr str)
            {
                foreach (byte code in str.Bytes)
                {
                    double w0 = missingWidth;
                    if (widthsArr != null)
                    {
                        int idx = code - firstChar;
                        if (idx >= 0 && idx < widthsArr.Items.Count && widthsArr.Items[idx] is PNum wn)
                            w0 = wn.Value;
                    }
                    else if (standardName != null)
                    {
                        w0 = StandardFonts.Width(standardName, code) ?? missingWidth;
                    }

                    // Advance of one glyph (ISO 32000-1, 9.4.4):
                    //     tx = (w0/1000 * fontSize + Tc + Tw) * Th        (Tw only for the space character, code 32)
                    double tw = (code == 32) ? gs.Tw : 0.0;
                    double dx = (w0 / 1000.0 * gs.FontSize + gs.Tc + tw) * th;

                    chars.Add(Encodings.WinAnsiDecode(code));
                    advStart.Add(x);
                    charW.Add(dx);
                    x += dx;
                }
            }
        }
        double runWidth = x;

        // ---- search the decoded text of this run ----
        if (_searchText.Length > 0)
        {
            string runText = new string(chars.ToArray());
            int searchStart = 0;
            while (true)
            {
                int found = runText.IndexOf(_searchText, searchStart, StringComparison.Ordinal);
                if (found < 0) break;
                int lastIdx = found + _searchText.Length - 1;
                double localStart = advStart[found];
                double localEnd = advStart[lastIdx] + charW[lastIdx]; // end of the LAST glyph, not the kerning after it

                Matches.Add(new TextMatch
                {
                    PageObjNum = pageObjNum,
                    RunMatrix = runMatrix,
                    LocalStartX = localStart,
                    MatchWidth = localEnd - localStart,
                    Tfs = gs.FontSize,
                    AscentFrac = ascentFrac,
                    DescentFrac = descentFrac,
                    Bold = bold, ItalicFlag = italic, SerifFlag = serif, MonoFlag = mono,
                    WidthsUnknown = widthsUnknown,
                    FontName = baseFont
                });
                searchStart = found + Math.Max(1, _searchText.Length); // continue after this match
            }
        }

        // After showing text, the text matrix has moved by the total advance (translation along the text x axis).
        tm = Matrix.Multiply(new Matrix { A = 1, B = 0, C = 0, D = 1, E = runWidth, F = 0 }, tm);
    }
}
