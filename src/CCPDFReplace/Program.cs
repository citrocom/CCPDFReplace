// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using CCPDFReplace.Pdf;

namespace CCPDFReplace;

/// <summary>
/// Command-line entry point of CCPDFReplace.
///
/// <code>
///   CCPDFReplace.exe &lt;input.pdf&gt; &lt;original-text&gt; &lt;replacement-text&gt; [&lt;occurrence&gt;] [&lt;output.pdf&gt;]
/// </code>
///
/// The program is a thin shell around the PDF code in the <c>Pdf</c> folder. It validates the arguments, then
/// runs this pipeline:
/// <list type="number">
///   <item>read the file and parse its structure (<see cref="PdfDocument.Load"/>),</item>
///   <item>for every page: decode the content streams and search the text (<see cref="ContentStreamEditor"/>),</item>
///   <item>pick the requested occurrence(s) (all, or the N-th, counted over the whole document),</item>
///   <item>paint over them and draw the replacement, written as an incremental update (<see cref="OverlayBuilder"/>).</item>
/// </list>
///
/// <para><b>Exit codes</b> (for scripts that call the tool):</para>
/// <list type="table">
///   <item><term>0</term><description>Success: the output file was written.</description></item>
///   <item><term>1</term><description>Invalid arguments, file not found / unreadable, unsupported or damaged PDF structure.</description></item>
///   <item><term>2</term><description>The original text was not found. No file was written.</description></item>
///   <item><term>3</term><description>The requested occurrence number is higher than the number of matches. No file was written.</description></item>
///   <item><term>4</term><description>The output file could not be written.</description></item>
/// </list>
/// </summary>
internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitBadInput = 1;
    private const int ExitNotFound = 2;
    private const int ExitOccurrenceOutOfRange = 3;
    private const int ExitWriteFailed = 4;

    private static int Main(string[] args)
    {
        // Show non-ASCII characters (for example umlauts in file names or in the replacement text) correctly in
        // the console. Purely cosmetic, so a failure is ignored.
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* cosmetic only */ }

        // ------------------------------------------------------------------------------------
        // 1. Arguments
        // ------------------------------------------------------------------------------------
        if (args.Length < 3)
        {
            PrintUsage();
            return ExitBadInput;
        }

        string pdfPath = args[0];
        string searchText = args[1];
        string replaceText = args[2];

        // Optional 4th argument: which match to replace. 0 = all, 1 = first, 2 = second, and so on.
        int occurrence = 0;
        if (args.Length >= 4)
        {
            if (!int.TryParse(args[3], out occurrence) || occurrence < 0)
            {
                Console.Error.WriteLine("Error: The 4th parameter (occurrence) must be a non-negative integer (0 = all).");
                return ExitBadInput;
            }
        }

        // Optional 5th argument: output file. Without it, "<input name>_new.pdf" next to the input is used.
        string? outPath = args.Length >= 5 ? args[4] : null;

        if (string.IsNullOrEmpty(searchText))
        {
            Console.Error.WriteLine("Error: The original text must not be empty.");
            return ExitBadInput;
        }
        if (!File.Exists(pdfPath))
        {
            Console.Error.WriteLine($"Error: File not found: {pdfPath}");
            return ExitBadInput;
        }

        // The replacement is written with WinAnsi character codes, so every character must exist there.
        // This is checked up front, before any work is done.
        foreach (char c in replaceText)
        {
            if (!Encodings.CanEncodeWinAnsi(c))
            {
                Console.Error.WriteLine(
                    $"Error: The character '{c}' in the replacement text cannot be encoded " +
                    "(only the Windows-1252 / WinAnsi character set is supported).");
                return ExitBadInput;
            }
        }

        // ------------------------------------------------------------------------------------
        // 2. Load the file. It is read completely into memory first, so that the output may safely
        //    have the same path as the input.
        // ------------------------------------------------------------------------------------
        byte[] fileBytes;
        try { fileBytes = File.ReadAllBytes(pdfPath); }
        catch (Exception ex) { Console.Error.WriteLine($"Error while reading the file: {ex.Message}"); return ExitBadInput; }

        PdfDocument doc;
        try { doc = PdfDocument.Load(fileBytes); }
        catch (Exception ex) { Console.Error.WriteLine($"Error while parsing the PDF structure: {ex.Message}"); return ExitBadInput; }

        List<(int Num, PDict Page)> pages;
        try { pages = doc.GetPages(); }
        catch (Exception ex) { Console.Error.WriteLine($"Error while reading the page structure: {ex.Message}"); return ExitBadInput; }

        if (pages.Count == 0)
        {
            Console.Error.WriteLine("Error: The PDF file contains no pages.");
            return ExitBadInput;
        }

        // ------------------------------------------------------------------------------------
        // 3. Search every page. Matches are collected in document order (page order, then the order in which the
        //    text is drawn), which is what the occurrence number refers to.
        // ------------------------------------------------------------------------------------
        var allMatches = new List<TextMatch>();
        foreach (var (pageNum, pageDict) in pages)
        {
            byte[] content;
            try { content = GetPageContentBytes(doc, pageDict); }
            catch (Exception ex)
            {
                // A page that cannot be decoded (for example an unsupported stream filter) is skipped, not fatal.
                Console.Error.WriteLine($"Warning: Page object {pageNum}: the content stream could not be read ({ex.Message}). Skipping this page.");
                continue;
            }

            var fontsDict = ResolveFontsDict(doc, pageDict);
            if (fontsDict == null) continue; // a page without fonts has no searchable text

            var editor = new ContentStreamEditor(doc);
            editor.ScanPage(pageNum, content, fontsDict, searchText);
            allMatches.AddRange(editor.Matches);
        }

        if (allMatches.Count == 0)
        {
            Console.WriteLine($"Text \"{searchText}\" was not found in the PDF. No file was written.");
            return ExitNotFound;
        }

        // ------------------------------------------------------------------------------------
        // 4. Select the occurrence(s)
        // ------------------------------------------------------------------------------------
        List<TextMatch> selected;
        if (occurrence == 0)
        {
            selected = allMatches;
        }
        else
        {
            if (occurrence > allMatches.Count)
            {
                Console.Error.WriteLine($"Error: Occurrence {occurrence} was requested, but only {allMatches.Count} match(es) were found.");
                return ExitOccurrenceOutOfRange;
            }
            selected = new List<TextMatch> { allMatches[occurrence - 1] };
        }

        // A match in a font whose character widths are unknown cannot be covered correctly: the box would be
        // too narrow and the old text would stay visible. Better to stop than to report a wrong result as done.
        var unmeasurable = selected.FirstOrDefault(m => m.WidthsUnknown);
        if (unmeasurable != null)
        {
            Console.Error.WriteLine($"Error: The text is set in the font \"{unmeasurable.FontName}\", which has no width table " +
                                    "(/Widths) and is not a standard PDF font. Its width cannot be measured, so the text " +
                                    "cannot be covered reliably. No file was written.");
            return ExitBadInput;
        }

        outPath ??= BuildDefaultOutPath(pdfPath);

        // ------------------------------------------------------------------------------------
        // 5. Write the result
        // ------------------------------------------------------------------------------------
        try
        {
            OverlayBuilder.ApplyAndSave(doc, fileBytes, pages, selected, replaceText, outPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error while writing the output file: {ex.Message}");
            return ExitWriteFailed;
        }

        Console.WriteLine($"Done: replaced {selected.Count} of {allMatches.Count} match(es).");
        Console.WriteLine($"Output file: {outPath}");
        return ExitOk;
    }

    /// <summary>Prints the help text. The version comes from the assembly (set in CCPDFReplace.csproj).</summary>
    private static void PrintUsage()
    {
        var v = typeof(Program).Assembly.GetName().Version;
        string version = v is null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}";

        Console.WriteLine($"CCPDFReplace {version} - replaces text in a PDF file (visual overlay, the original bytes are preserved).");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  CCPDFReplace.exe <input.pdf> <original-text> <replacement-text> [<occurrence>] [<output.pdf>]");
        Console.WriteLine();
        Console.WriteLine("  occurrence    0 = all matches (default), 1 = first, 2 = second, and so on.");
        Console.WriteLine("  output.pdf    optional; default is \"<input name>_new.pdf\" in the same folder as the input.");
        Console.WriteLine();
        Console.WriteLine("Exit codes: 0 = done, 1 = invalid input or unsupported file, 2 = text not found,");
        Console.WriteLine("            3 = occurrence out of range, 4 = output file could not be written.");
        Console.WriteLine();
        Console.WriteLine("Example:");
        Console.WriteLine("  CCPDFReplace.exe invoice.pdf \"Invoice:\" \"Delivery note:\" 1");
        Console.WriteLine();
        Console.WriteLine("CCPDFReplace - Markus Debus, CITRO Computer - GPL-3.0-or-later (see LICENSE and NOTICE)");
    }

    /// <summary>"C:\docs\invoice.pdf" becomes "C:\docs\invoice_new.pdf".</summary>
    private static string BuildDefaultOutPath(string pdfPath)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(pdfPath)) is { Length: > 0 } d ? d : ".";
        string name = Path.GetFileNameWithoutExtension(pdfPath);
        return Path.Combine(dir, name + "_new.pdf");
    }

    /// <summary>
    /// Returns the complete decoded content of a page. <c>/Contents</c> is either one stream or an array of
    /// streams; in the second case the streams are concatenated, separated by a line feed. (They have to be
    /// treated as ONE long stream, because a graphics-state or text operation may continue across stream borders.)
    /// </summary>
    private static byte[] GetPageContentBytes(PdfDocument doc, PDict page)
    {
        var contentsObj = page.Get("Contents") ?? PNull.Instance;
        var resolved = doc.Resolve(contentsObj);
        using var ms = new MemoryStream();

        void AddStream(PObj o)
        {
            if (doc.Resolve(o) is not PStream s) return;
            var bytes = doc.GetStreamBytes(s);
            ms.Write(bytes, 0, bytes.Length);
            ms.WriteByte((byte)'\n');
        }

        if (resolved is PArr arr) foreach (var it in arr.Items) AddStream(it);
        else AddStream(contentsObj);

        return ms.ToArray();
    }

    /// <summary>Returns the page's <c>/Resources /Font</c> dictionary, or null if the page has none.</summary>
    private static PDict? ResolveFontsDict(PdfDocument doc, PDict page)
    {
        if (doc.Resolve(page.Get("Resources") ?? PNull.Instance) is not PDict res) return null;
        return doc.Resolve(res.Get("Font") ?? PNull.Instance) as PDict;
    }
}
