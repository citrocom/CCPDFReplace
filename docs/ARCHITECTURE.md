# CCPDFReplace – Architecture

This document explains how CCPDFReplace works inside: the parts of the PDF format that matter, the processing pipeline, the maths behind the text positions, and how the result file is written. It is written for people who want to understand, review or extend the code. For usage, see the [README](../README.md).

## Contents

1. [Design goals](#1-design-goals)
2. [PDF background](#2-pdf-background)
3. [Pipeline](#3-pipeline)
4. [Source files](#4-source-files)
5. [Finding the text: the content-stream interpreter](#5-finding-the-text-the-content-stream-interpreter)
6. [Replacing the text: the overlay](#6-replacing-the-text-the-overlay)
7. [Writing the file: the incremental update](#7-writing-the-file-the-incremental-update)
8. [Error handling and exit codes](#8-error-handling-and-exit-codes)
9. [Limitations and how to remove them](#9-limitations-and-how-to-remove-them)
10. [Verification](#10-verification)

## 1. Design goals

| Goal | Consequence |
| --- | --- |
| **No third-party code.** The tool must build with the .NET SDK alone and ship as one EXE. | The PDF reader, the content-stream interpreter and the writer are written from scratch. The only library function used for PDF data is `System.IO.Compression.ZLibStream` (FlateDecode). |
| **Never damage the original.** | Changes are appended as a PDF incremental update. The original bytes stay identical, and everything the tool does not understand (images, embedded files, metadata, forms, ...) is preserved automatically. |
| **Same place, same size.** | The replacement is positioned through the original text's own coordinate system, so rotation, scaling and skew are reproduced without any special case. |
| **A look-alike font is enough.** | The replacement uses one of the 14 standard PDF fonts, so no font program has to be read, embedded or subset. |

## 2. PDF background

A short summary of the PDF concepts the code relies on (ISO 32000-1).

**File structure.** A PDF is a collection of numbered *objects* (`12 0 obj ... endobj`: object number, generation number). Objects can be numbers, names (`/Font`), strings, arrays, dictionaries (`<< /Key value >>`), references to other objects (`12 0 R`) and *streams* (a dictionary followed by binary data). At the end of the file, the *cross-reference table* (`xref`) lists the byte offset of every object, and the *trailer* names the root of the document (`/Root`). The last line before `%%EOF` is `startxref`, which holds the offset of the xref table. A reader therefore reads the file from the end.

**Page tree.** `/Root` points to the catalog, which points to a `/Pages` node. Its `/Kids` are further `/Pages` nodes or `/Page` objects (the leaves). A page has `/Resources` (fonts, images, ...) and `/Contents`, which is one stream or an array of streams.

**Content streams.** What a page draws is a program in a small postfix language: operands first, then the operator.

```
BT                          begin text object
/F1 14 Tf                   select font resource F1, size 14
1 0 0 1 68 700 Tm           set the text matrix: translate to (68, 700)
[(I) 3.6 (nvoice:)] TJ       show text; the number is a kerning adjustment
ET                          end text object
```

Page content is almost always compressed with `FlateDecode` (zlib/deflate).

**Fonts.** A simple font dictionary has `/BaseFont` (its name), `/FirstChar` and a `/Widths` array: the advance width of each character code, in thousandths of the font size. The `/FontDescriptor` adds `/Ascent`, `/Descent` and `/MissingWidth`. This is all the interpreter needs to measure text, because it never has to look at the actual glyph shapes.

**Incremental updates.** A PDF can be changed by appending: new and replacement objects, then a new xref section that lists only those objects, then a trailer that points back to the old xref section with `/Prev`. For each object number, the newest definition wins. The old bytes stay as they are.

## 3. Pipeline

```mermaid
flowchart TD
    A[Program.Main<br/>validate arguments] --> B[PdfDocument.Load<br/>xref chain, trailer]
    B --> C[PdfDocument.GetPages<br/>walk the page tree]
    C --> D[for each page:<br/>decode content streams]
    D --> E[ContentStreamEditor.ScanPage<br/>track text state, find matches]
    E --> F{any match?}
    F -- no --> X2[exit 2]
    F -- yes --> G[select occurrence<br/>0 = all, N = N-th]
    G -- N too high --> X3[exit 3]
    G --> H[OverlayBuilder.ApplyAndSave<br/>overlay stream, font, page objects]
    H --> I[IncrementalWriter.Write<br/>original + new objects + xref + trailer]
    I --> J[exit 0]
```

`Program.Main` is the only place that knows about the command line, files and exit codes. Everything under `Pdf/` works on byte arrays and objects and has no console output.

## 4. Source files

| File | Responsibility |
| --- | --- |
| `Program.cs` | Command line, validation, the pipeline above, messages, exit codes. |
| `Pdf/Lexer.cs` | Splits bytes into tokens (numbers, names, strings, keywords, `[`, `<<`, ...). Used for the file structure and for content streams. |
| `Pdf/Objects.cs` | The object model (`PNum`, `PName`, `PStr`, `PArr`, `PDict`, `PRef`, `PStream`, `PNull`), the parser that builds objects from tokens (`ObjParser`) and the serializer (`ObjWriter`, `PdfByteWriter`). |
| `Pdf/Document.cs` | `PdfDocument`: reads the xref chain, resolves references, decodes streams, walks the page tree. Includes the fallback scan for damaged files (`Repaired`). |
| `Pdf/StandardFonts.cs` | Built-in glyph widths of the 14 standard fonts, used when a font has no `/Widths` table. |
| `Pdf/Matrix.cs` | The 2D affine matrix (`a b c d e f`) and its multiplication. |
| `Pdf/Encodings.cs` | WinAnsi (Windows-1252) conversion for text decoding and for the replacement text. |
| `Pdf/ContentStream.cs` | `ContentStreamEditor`: the content-stream interpreter and the text search. Defines `TextMatch`. |
| `Pdf/OverlayBuilder.cs` | Creates the overlay stream, the replacement font object and the changed page, resource and font objects. |
| `Pdf/IncrementalWriter.cs` | Writes the original bytes plus the appended update. |

## 5. Finding the text: the content-stream interpreter

### 5.1 What is tracked

The interpreter reads the tokens of a page's content in order. It collects operands until the operator arrives, then updates its state, just like a PDF viewer would:

| State | Operators | Saved by `q`/`Q`? |
| --- | --- | --- |
| Current transformation matrix `CTM` | `cm` | yes |
| Font resource name and size | `Tf` | yes |
| Character spacing `Tc`, word spacing `Tw`, horizontal scaling `Tz`, leading `TL`, rise `Ts` | `Tc`, `Tw`, `Tz`, `TL`, `Ts` | yes |
| Text matrix `Tm` and text line matrix `Tlm` | `BT`, `Tm`, `Td`, `TD`, `T*`, and the text-showing operators | no (reset at `BT`) |

Text-showing operators are `Tj`, `TJ`, `'` and `"`. Inline images (`BI ... ID <binary> EI`) are skipped, because their binary data would confuse the tokenizer. All other operators (drawing paths, colours, ...) are ignored; their operands are discarded.

### 5.2 Measuring a text run

One `Tj` or `TJ` operator shows one *text run*. For every character code in it, the interpreter looks up the width `w0` in the font's `/Widths` table (`/MissingWidth` outside the table). If the font has no `/Widths` table at all, which the specification allows only for the 14 standard fonts, the built-in Adobe core font metrics in `Pdf/StandardFonts.cs` are used (alternative names such as `Arial,Bold` are mapped to the standard font, as PDF viewers do); for any other font the match is flagged and the program refuses to replace it. The interpreter then computes the advance as the PDF specification defines it (ISO 32000-1, 9.4.4):

```
tx = (w0 / 1000 × fontSize + Tc + Tw) × Th          Tw only applies to the space character (code 32)
```

`Th` is the horizontal scaling `Tz / 100`. In a `TJ` array, a number between two strings is a kerning adjustment in thousandths of the font size. It is **subtracted**:

```
x += −(adjustment / 1000) × fontSize × Th
```

For every character, the interpreter keeps two numbers: where it **starts** (`advStart`) and its own advance (`charW`). They are kept apart on purpose. A kerning adjustment can sit between two characters, so the end of a match must be the end of the *last glyph*, `advStart[last] + charW[last]`, and not the start of the character that follows.

### 5.3 Searching

The bytes of all strings in the run are decoded to characters (WinAnsi) and joined to one string. The search text is looked for with an ordinal (case-sensitive) comparison. Each hit becomes a `TextMatch`. This is also why a match has to lie **inside one operator**: the search never joins text across two `Tj`/`TJ` operators.

After the run, the text matrix is advanced by the total width, so the next operator starts at the right place.

### 5.4 The "run coordinate system"

The key idea of the tool: positions are **not** computed in page coordinates. That would require applying the page's matrices to every number, which is error-prone with rotation or scaling. Instead, a match remembers

- `RunMatrix = Tm × CTM` at the start of the run, which maps text space to the page, and
- `LocalStartX` and `MatchWidth`, measured in text space along the baseline of the run.

In the coordinate system defined by `RunMatrix`, the run starts at the origin, the x axis runs along the baseline, and one unit is one unit of text space. The overlay simply enters this system with a `cm` operator and draws the box and the new text there. Whatever the page does – rotation, mirroring, scaling – is reproduced, because the overlay is drawn through the same matrix.

```
      page coordinates                       run coordinate system (after RunMatrix cm)

      y                                      y'
      │      ╱  rotated text                 │
      │    ╱    ┌──────────┐                 │   ┌──────────┐ ← ascent
      │  ╱      │ Invoice: │                 │   │ Invoice: │
      │╱        └──────────┘                 └───┴──────────┴──────── x' (baseline)
      └──────────────────── x                    0   LocalStartX   +MatchWidth
```

### 5.5 What is not measured

- **Composite fonts (`/Subtype /Type0`)** use multi-byte codes and a different width mechanism. They are not searched. To keep the text that follows roughly in place, the position is advanced by half an em per byte (an estimate).
- A font resource that the page does not define stops position tracking for that operator.
- **Text rise (`Ts`)** is stored but not applied to the position of the match.

## 6. Replacing the text: the overlay

### 6.1 The technique

The original text is **not** removed from the content stream. A new content stream is added to the page, *after* all existing streams, so it is drawn on top. For every match it:

1. paints a white rectangle over the original text, then
2. draws the replacement text at the same position, in the same font size.

```
q                                   save the graphics state
a b c d e f cm                      enter the run coordinate system  (RunMatrix)
1 1 1 rg                            fill colour: white
x y w h re f                        the rectangle
0 g                                 fill colour: black
BT
  /CCX1 14.04 Tf                    replacement font, same size as the original
  LocalStartX 0 Td                  to the start of the match, on the baseline
  (Delivery note:) Tj
ET
Q                                   restore the graphics state
```

The rectangle runs from the font's descent to its ascent (taken from the `/FontDescriptor`; `-207` and `718` per thousand if missing). It is extended by a margin of 4 % of the font size on every side, which hides the anti-aliased edges of the original glyphs. Horizontally it covers `LocalStartX − margin` to `LocalStartX + MatchWidth + margin`.

### 6.2 Font substitution

The replacement font comes from the 14 standard PDF fonts (Times, Helvetica, Courier; each regular, bold, italic and bold italic). Every conforming PDF viewer provides them, so nothing is embedded. The font is chosen from keywords in the original font's `/BaseFont` name:

| Name contains | Result |
| --- | --- |
| `Courier`, `Mono`, `Consolas` | Courier family |
| `Times`, `Serif`, `Georgia`, `Garamond`, `Minion` | Times family |
| anything else | Helvetica family |
| `Bold` | bold variant |
| `Italic`, `Oblique` | italic (oblique) variant |

A subset prefix such as `ABCDEF+` does not matter, because only substrings are tested. If the original is `Times-Bold`, the replacement is exactly `Times-Bold`, which is why the result usually looks almost the same.

The replacement text is encoded as WinAnsi. The new font object is `/Type1`, `/Encoding /WinAnsiEncoding`. Characters outside Windows-1252 are rejected before any work is done.

### 6.3 The object graph

For the page to see the new stream and font, objects have to be changed or added. What exactly is rewritten depends on how the original page is built, because a page may hold its `/Resources`, its `/Font` dictionary and its `/Contents` either **directly** (inline in the page object) or **indirectly** (as a reference to another object):

| In the original | What is written to the update |
| --- | --- |
| `/Contents` is a reference to an **array** | that array object, with the overlay appended |
| `/Contents` is a direct array | the page object, with a longer array |
| `/Contents` is a single stream | the page object, with a two-element array `[old new]` |
| `/Resources` is a reference | a changed copy of the resources object (only if it must change) |
| `/Resources` is direct | the page object, with the changed resources embedded |
| `/Font` is a reference | a changed copy of the font dictionary object |
| `/Font` is direct | embedded in the changed resources |

The original objects are never modified in memory; copies are changed.

Two further details:

- **Shared objects.** Several pages often point to the *same* indirect resources or font dictionary. Without care, the page that is processed last would overwrite the changes of the others. The builder therefore keeps one changed copy per object number (`fontCloneByObjNum`, `resCloneByObjNum`) and writes each of them once, at the end.
- **Resource names.** The new fonts are registered as `CCX1`, `CCX2`, ... (the first names not yet used in that dictionary). One font object is created per distinct style (bold, italic, serif, mono), and equal fonts are reused across pages.

## 7. Writing the file: the incremental update

`IncrementalWriter.Write` produces:

```
[ original file, byte for byte, ends with %%EOF ]
12 0 obj ... endobj                 new and replacement objects
43 0 obj ... endobj                 (an object with an existing number replaces the old one)
xref
12 1
0000578276 00000 n
43 1
0000578591 00000 n
trailer
<< /Size 44 /Root 22 0 R /Info 21 0 R /ID [<...><...>] /Prev 577277 >>
startxref
578875
%%EOF
```

- Each object gets its **own xref subsection** (`N 1`). This is slightly longer than grouping consecutive numbers, but trivially correct.
- The new **trailer** is a copy of the old one with `/Size` raised above the highest object number and `/Prev` pointing to the original xref section. A `/Prev` or `/XRefStm` from the original trailer is removed first.
- **Strings in the trailer** (the `/ID` pair) are written as *hex strings*. The `/ID` can contain bytes such as CR or LF, which could be changed by a literal-string round trip. Hex is exact, so the `/ID` stays byte-identical.
- The overlay stream is stored **uncompressed** (`/Length` only): it is tiny, and easy to inspect with any text editor.
- The file is opened for writing only after all input has been read, so the output may have the same path as the input.

## 8. Error handling and exit codes

| Code | Meaning | Output file? |
| --- | --- | --- |
| 0 | Success | written |
| 1 | Invalid arguments, file not found or unreadable, damaged or unsupported PDF structure, no pages, character not encodable | no |
| 2 | The original text was not found | no |
| 3 | The requested occurrence is higher than the number of matches | no |
| 4 | The output file could not be written | possibly incomplete |

Errors go to standard error, normal results to standard output. A page whose content cannot be decoded is skipped with a *warning*; this does not by itself change the exit code.

Reading the file structure is deliberately tolerant. If the xref chain cannot be followed (wrong offsets, truncated table), `PdfDocument` falls back to scanning the whole file for `N G obj` markers and takes the dictionary after the last `trailer` keyword. A wrong `/Length` of a stream is corrected by searching for `endstream`.

## 9. Limitations and how to remove them

| Limitation | Where | How it could be removed |
| --- | --- | --- |
| **Overlay, not redaction.** The original glyphs stay under the white box; search and copy still find them. | `OverlayBuilder` | Rewrite the content stream: cut the matched characters out of the `Tj`/`TJ` operands (and re-space the rest). The `TextMatch` would need to carry the operator's position in the stream. |
| **No xref streams / object streams** (PDF 1.5+ compressed structures). Such files are usually rejected with exit code 1 (no trailer found, or no pages). | `PdfDocument.Load` | Parse `/Type /XRef` streams (with `/W` and `/Index`, plus PNG predictors) and `/Type /ObjStm`. For writing, a classic xref section remains valid in an incremental update only when the original uses classic tables, so a hybrid `/XRefStm` or a new xref *stream* would have to be written. |
| **Composite (Type0/CID) fonts** are not searched. | `ShowText` | Decode the `/Encoding` CMap, `/ToUnicode` and `/W` array of the descendant font. |
| **Match inside one `Tj`/`TJ` operator.** | `ShowText` | Collect the characters of consecutive text-showing operators on one line into a single logical run. |
| **Form XObjects (`Do`)** are not searched. | `ScanPage` | Recurse into `/Subtype /Form` XObjects with their own `/Matrix` and `/Resources`. |
| **Resources are read from the page only**, not inherited from the page tree. | `Program.ResolveFontsDict` | Walk `/Parent` while `/Resources` is missing. |
| **WinAnsi only**; `/Differences` and other encodings are ignored. | `Encodings` | Apply `/Differences` and the other base encodings; map glyph names to Unicode. |
| **Only FlateDecode.** | `GetStreamBytes` | Add LZW, ASCII85, ASCIIHex, RunLength and filter chains. |
| **No encryption.** | `PdfDocument` | Implement the standard security handler (RC4 / AES). |
| **Longer replacement overlaps the text after it** in the same line. | `OverlayBuilder` | Cover and redraw the rest of the line, shifted by the width difference. |
| **White box on coloured backgrounds.** | `OverlayBuilder` | Sample or parse the background; or implement true removal (first row). |
| **The overlay assumes the default CTM at the end of the page content.** Unbalanced `q`/`Q` in the original could shift it. | `OverlayBuilder` | Wrap the original content in `q ... Q` (needs two small streams before and after). Not done in 1.0.0, to keep the behaviour of the tested version. |
| **`Tr` (render mode), `Ts` and `Tz` are not applied to the replacement text.** | `OverlayBuilder` | Emit the matching operators in the overlay. |
| **Non-standard fonts without a `/Widths` table are refused** (exit code 1), because their text width cannot be measured. | `ShowText`, `Program` | Read the widths from the embedded font program (`hmtx` of TrueType, CFF charstrings). |
| **Digital signatures become invalid.** | inherent | Cannot be avoided; any change breaks a signature. |
| **Not PDF/A.** The standard fonts are not embedded. | inherent to this approach | Embed a substitute font (needs a font parser). |

## 10. Verification

**Automated tests** (`tests/`, run with `dotnet test`, see [tests/README.md](../tests/README.md)). They generate PDF files with invented data, start the real program as a separate process, and check the result with a second, independent PDF reader (PdfPig). Expected positions are calculated by hand from the specification, not taken from the program. The tests cover the text positioning operators, kerning and spacing, rotation and scaling, every page layout (inline or indirect resources, fonts and contents; shared objects; several revisions), the font choice, the occurrence selection, every error and exit code, and the limitations in section 9. Two issues that the tests found in 1.0.0 (standard fonts without a `/Widths` table, and the `/Prev` entry for files with a damaged `startxref`) were fixed in 1.0.1; their tests now run normally.

**Manual checks of 1.0.0** with a real-life PDF 1.4 invoice:

- The output of every test case was compared **byte for byte** with the output of the first, tested implementation (the code was translated to English and commented without changing behaviour).
- `qpdf --check` reports no errors for the results; the original file is an exact prefix of every result.
- Rendering of original and result with PDFium: only the area of the replaced heading differs.
- The Windows EXE was run under Wine and produced the same bytes as the Linux build.
- Version 1.0.1 produces byte-identical results for this invoice; its changes only take effect for fonts without a `/Widths` table and for damaged files.

Ideas for further tests: unit tests for the lexer and the matrix maths, and a test that renders the result with a PDF renderer and compares the pixels outside the replaced area.
