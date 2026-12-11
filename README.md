# CCPDFReplace – PDF text replacement tool for Windows

CCPDFReplace is a small command-line program that replaces a piece of text in a PDF file – for example the heading "Invoice:" by "Delivery note:" – at the same position and in a similar font size. It is written in C# for .NET 8 and **contains its own PDF reader and writer**: no PDF library, no Python, no external tools. The result is one self-contained `CCPDFReplace.exe` that runs on Windows 10/11 (x64) without installing anything.

Version 1.0.1 · built with .NET 8 · licensed under GPL-3.0-or-later with an attribution term (see [License](#license))

## Contents

| File | Purpose |
| --- | --- |
| `src/CCPDFReplace/Program.cs` | Command line, argument checks, messages, exit codes |
| `src/CCPDFReplace/Pdf/` | The PDF code: lexer, object model, document/xref reader, content-stream interpreter, overlay builder, incremental writer |
| `src/CCPDFReplace/Properties/PublishProfiles/win-x64.pubxml` | Publish profile for the release EXE |
| `tests/` | Automated tests with generated PDFs (invented data) and six **sample PDFs** to try the EXE on, see [Tests](#tests) |
| `docs/ARCHITECTURE.md` | How it works inside: PDF background, pipeline, coordinate maths, file writing, extension points |
| `CHANGELOG.md` | Version history |
| `CCPDFReplace.sln` | Solution with the program and the tests (for Visual Studio, `dotnet test`) |
| `LICENSE`, `NOTICE` | GPL-3.0 text and the attribution term |

## Quick start

```
CCPDFReplace.exe <input.pdf> <original-text> <replacement-text> [<occurrence>] [<output.pdf>]
```

| Parameter | Meaning |
| --- | --- |
| `input.pdf` | The PDF file. It is never changed. |
| `original-text` | The text to find. Case-sensitive, exact. It has to stand inside one text-drawing operation of the PDF (see [Known limitations](#known-limitations)). |
| `replacement-text` | The new text. Only characters of the Windows-1252 (WinAnsi) character set are possible: Latin letters, German umlauts, `ß`, `€`, and so on. |
| `occurrence` | Optional. `0` = all matches (default), `1` = the first, `2` = the second, and so on. Counted over the **whole document**: all pages in order, and on each page in drawing order. |
| `output.pdf` | Optional. Default: `<input name>_new.pdf` in the folder of the input file. It may be the same path as the input (the input is read completely first). |

Examples:

```
CCPDFReplace.exe invoice.pdf "Invoice:" "Delivery note:" 1
CCPDFReplace.exe invoice.pdf "Invoice" "Quote" 0 quote.pdf
```

### Exit codes

| Code | Meaning | Output file written? |
| --- | --- | --- |
| 0 | Success | yes |
| 1 | Invalid arguments, file not found or unreadable, damaged or unsupported PDF, a character of the replacement text cannot be encoded | no |
| 2 | The original text was not found | no |
| 3 | The requested occurrence is higher than the number of matches | no |
| 4 | The output file could not be written | no (possibly an incomplete file) |

Messages go to standard output (results) and standard error (errors and warnings), encoded as UTF-8.

### Using it from scripts

Because the result is reported by the exit code, the tool is easy to call from a script. In AutoIt, for example:

```autoit
Local $iExit = RunWait('"' & @ScriptDir & '\CCPDFReplace.exe" "C:\Docs\invoice.pdf" "Invoice:" "Delivery note:" 1 "C:\Docs\delivery.pdf"', @ScriptDir, @SW_HIDE)
Switch $iExit
    Case 0
        ; done
    Case 2
        ; heading not found in this PDF
    Case Else
        ; 1 = invalid input or unsupported PDF, 3 = occurrence out of range, 4 = write error
EndSwitch
```

In a batch file, check `%ERRORLEVEL%`; in PowerShell, `$LASTEXITCODE`.

## Requirements

- **To run:** Windows 10 or 11, 64-bit. Nothing else – the .NET runtime is part of the EXE.
- **To build:** the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). The first publish needs internet access to download the Windows runtime pack from nuget.org.

## Build and release

From the repository root:

```
dotnet publish src/CCPDFReplace -c Release -p:PublishProfile=win-x64
```

The result is `artifacts\win-x64\CCPDFReplace.exe`: a single file of about 10 MB (64-bit, self-contained, trimmed, compressed – see the comments in `win-x64.pubxml` for what each setting does).

Without the profile, the same build is:

```
dotnet publish src/CCPDFReplace -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o artifacts/win-x64
```

For a quick development build (needs an installed .NET 8 runtime): `dotnet build src/CCPDFReplace -c Release`, then `dotnet src/CCPDFReplace/bin/Release/net8.0/CCPDFReplace.dll ...`.

**Release checklist**

1. Build the EXE as above.
2. Sign `CCPDFReplace.exe` with your code-signing certificate (for example with `signtool sign /fd SHA256 /tr <timestamp-url> /td SHA256 ...`). An unsigned file may trigger Windows SmartScreen or antivirus warnings, as with any new EXE. Signing must happen **after** publishing: the file must not be changed afterwards.
3. Publish the signed file together with its SHA-256 (`certutil -hashfile CCPDFReplace.exe SHA256`).

## How it works

1. **Read** the file structure: the cross-reference tables (including older revisions through `/Prev`), the trailer, and the page tree. If the tables are damaged, the file is scanned for objects instead.
2. **Find** the text: for every page, the content is decoded (FlateDecode) and interpreted far enough to know where each character is drawn, using the font's own width table and the text and graphics state (position, scaling, spacing, kerning).
3. **Select** the requested occurrence(s).
4. **Replace visually:** a new content stream is added on top of the page. It paints a white rectangle over the original text and draws the replacement at the same position and size, in one of the 14 standard PDF fonts, chosen by the name of the original font (Times, Helvetica or Courier; bold and italic as in the original).
5. **Write** the result as a PDF *incremental update*: the original file is copied byte for byte, and the changes are appended after it. Nothing of the original is rewritten, so images, fonts, metadata and everything else the tool does not understand stay exactly as they were.

The details, including the coordinate maths, are in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Known limitations

Version 1.0.1 is deliberately simple. Please read this list before relying on the tool.

**Important for the result**

- **It is an overlay, not a redaction.** The original characters remain in the file below the white rectangle. Text search and copy/paste in a PDF viewer will still find the *old* text (and possibly the new one as well). Do **not** use the tool to hide confidential information.
- **The replacement text does not move the rest of the line.** If it is longer than the original and more text follows on the same line, the two overlap. Replacing a heading or a whole line (such as `Invoice:` at the end of its line) is fine; replacing `Invoice` by a longer word inside `Invoice number:` is not.
- **The white rectangle is visible on a coloured or patterned background.**
- **Fonts without a width table:** the PDF specification allows a producer to leave out the `/Widths` table for the 14 standard fonts (Helvetica, Times, Courier, Symbol, ZapfDingbats). The tool has the widths of these fonts built in (also under their usual alternative names such as `Arial` or `TimesNewRoman`), so such text, and text that an earlier run of this tool inserted, is measured correctly. If any other font has no width table, the width of the text cannot be known: the tool then stops with exit code 1 instead of drawing a box of the wrong size.
- **The font is a look-alike.** It is one of the 14 standard fonts, so letter shapes can differ slightly from the original. The size is the same.
- **Digital signatures become invalid.** Any change to a signed PDF does this.
- **The output is not PDF/A-conformant,** because the replacement font is not embedded.

**What can be found**

- The search text has to lie inside **one** text-drawing operation (`Tj`/`TJ`) of the PDF. Text that the producing program split into several operations (for example, one per word or per style) is not found. Kerning inside one operation is handled.
- Text inside **form XObjects** (reusable page parts) is not searched.
- **Composite fonts** (`Type0`/CID fonts, typical for text with non-Latin scripts and for some office exporters) are not searched. Only simple fonts with a `/Widths` table are.
- Only **WinAnsi** encoding is decoded; custom `/Differences` tables are ignored. Replacement text is limited to the same set.
- Fonts and resources are read from the page itself, not inherited from parent nodes of the page tree.

**Which files can be read**

- **No PDF 1.5+ compressed structures:** files whose cross-reference data is stored in *xref streams* or *object streams* (many PDFs written by newer software) are not supported and are usually rejected with exit code 1. Classic files such as the PDF 1.4 invoices of many accounting programs work.
- Only the **FlateDecode** stream filter is decoded. Other filters (LZW, ASCII85, ...) are not.
- **Encrypted** PDFs are not supported.
- **Damaged files:** if the cross-reference table is damaged (for example a wrong `startxref` offset), the tool finds the objects by scanning the file. The appended update then contains a complete cross-reference table for all objects and does not refer back to the broken one, so the result is a well-formed file again. The original bytes are still kept unchanged in front of it.

Embedded files (for example the XML of a ZUGFeRD/Factur-X e-invoice) and the document metadata are **not** changed: after replacing a heading, an embedded e-invoice still says what it said before.

The [architecture document](docs/ARCHITECTURE.md#9-limitations-and-how-to-remove-them) says for each limitation how it could be removed.

## Tests

The repository contains automated tests. Run them from the repository root with `dotnet test` (about 15 seconds; .NET 8 SDK required). They create PDF files with **invented data**, run the real program on them, and check the result with a second, independent PDF reader. At the time of writing: 135 tests pass, 1 is skipped on purpose (it writes the sample files).

The tests cover: the position of the replacement for text positioned in many ways (kerning, spacing, scaling, rotation, all positioning operators), every layout of a page (24 combinations, shared objects, several revisions), the font choice, the selection of the occurrence, every error and exit code, special characters, and the documented limits. How they work and what each file checks: [tests/README.md](tests/README.md).

**Sample PDFs:** `tests/TestData` has six small PDFs that you can try the EXE on, for example:

```
CCPDFReplace.exe tests\TestData\sample-01-invoice.pdf "Invoice:" "Delivery note:" 1
```

See [tests/TestData/README.md](tests/TestData/README.md) for all of them.

Version 1.0.0 was also checked by hand with a real-life PDF 1.4 invoice (classic xref table, FlateDecode content, Times-Bold heading) from an accounting program:

| Check | Result |
| --- | --- |
| Replace the heading (occurrence 1), replace all matches, replace the second match | the heading changes; nothing else on the page differs (checked by rendering original and result with PDFium and comparing the pixels) |
| German umlauts, `€`, `\` and parentheses in the replacement | correct |
| A character outside Windows-1252 in the replacement | exit code 1, no file |
| Text not found / occurrence too high | exit code 2 / 3, no file |
| `qpdf --check` on the result | no errors |
| The original file is an exact prefix of the result | yes |
| The EXE run under Wine produces the same bytes as the Linux build | yes, for all cases above |

Version 1.0.1 produces byte-identical results for this invoice. That invoice contains customer data and is therefore not part of this repository.

## Project layout

```
CCPDFReplace/
├── src/CCPDFReplace/
│   ├── CCPDFReplace.csproj
│   ├── Program.cs                      command line, pipeline, exit codes
│   ├── Pdf/
│   │   ├── Lexer.cs                    tokenizer
│   │   ├── Objects.cs                  object model, parser, serializer
│   │   ├── Document.cs                 xref chain, object lookup, stream decoding, page tree
│   │   ├── Matrix.cs                   2D affine matrix
│   │   ├── Encodings.cs                WinAnsi conversion
│   │   ├── ContentStream.cs            content-stream interpreter and text search
│   │   ├── OverlayBuilder.cs           overlay stream, font and page objects
│   │   └── IncrementalWriter.cs        appends the update to the original file
│   └── Properties/PublishProfiles/win-x64.pubxml
├── tests/
│   ├── CCPDFReplace.Tests/             xUnit tests, PDF generator, sample catalog
│   ├── TestData/                       six sample PDFs (invented data)
│   └── README.md
├── docs/ARCHITECTURE.md
├── CCPDFReplace.sln
├── CHANGELOG.md
├── LICENSE
└── NOTICE
```

## License

Copyright (C) 2026 Markus Debus, CITRO Computer.

CCPDFReplace is free software under the **GNU General Public License v3.0 or later** (`LICENSE`), with an additional term according to section 7(b) GPLv3 requiring attribution (`NOTICE`). Anyone who uses or distributes the program or its source code must name "CCPDFReplace – Markus Debus, CITRO Computer". Modified versions may only be distributed under the same license.

The source code contains no third-party code. The self-contained EXE embeds the .NET runtime and base class library (Copyright (c) .NET Foundation and Contributors, MIT License, <https://github.com/dotnet/runtime/blob/main/LICENSE.TXT>).
