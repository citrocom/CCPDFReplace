# Changelog

## 1.0.1 – 2026-12-11

Fixes

- Fonts without a `/Widths` table: the PDF specification allows leaving the table out for the 14 standard fonts. Such text was measured as 0 wide in 1.0.0, so the white box was only a sliver and the old text stayed visible, although the program reported success. This also affected text that an earlier run of the tool had inserted. The widths of the 14 standard fonts (Adobe core font metrics) are now built in, including the usual alternative names such as `Arial` or `TimesNewRoman`. For any other font without a width table the program now stops with exit code 1 instead of drawing a box of the wrong size.
- Damaged input files: if the cross-reference table could not be used (for example a wrong `startxref` offset), the objects were found by scanning the file, but the new trailer pointed back to the broken table with `/Prev`. Strict PDF readers could not open such a result. The appended update now contains a complete cross-reference table and no `/Prev` in that case.
- For normal files the output is byte-identical to 1.0.0.

Tests

- Automated tests (`tests/CCPDFReplace.Tests`, run with `dotnet test`): generated PDF files with invented data, the real program started as a process, results checked with a second independent PDF reader (PdfPig, tests only). Covers positions (kerning, spacing, scaling, rotation, all text positioning operators), all page layouts, shared objects, revisions, the font choice, occurrence selection, every error and exit code, and the documented limitations. The two errors above were found by these tests.
- Six sample PDFs with invented data in `tests/TestData`, to try the EXE on.
- Solution file `CCPDFReplace.sln`.

## 1.0.0 – 2026-12-11

First release.

- Command-line tool `CCPDFReplace.exe <input.pdf> <original-text> <replacement-text> [occurrence] [output.pdf]` that replaces text in a PDF visually: the original text is covered by a white rectangle and the replacement is drawn on top, at the same position and in the same font size.
- Own PDF reader, content-stream interpreter and writer, written from scratch: classic cross-reference tables including the `/Prev` chain (with a brute-force scan as fallback for damaged files), graphics state and text state tracking (`q`/`Q`/`cm`, `Tm`/`Td`/`TD`/`T*`, `Tc`/`Tw`/`Tz`/`TL`), kerning arrays (`TJ`) and glyph widths taken from the font's own `/Widths` table. The only library used is the .NET base class library (`ZLibStream` for FlateDecode).
- The bytes of the original file are never touched. All changes are appended as a PDF incremental update (new objects, new cross-reference section, new trailer with `/Prev`).
- The replacement font is one of the 14 standard PDF fonts (Times, Helvetica, Courier; regular, bold, italic), chosen from the name of the original font, so nothing has to be embedded.
- Selection of the occurrence to replace: `0` = all, `1` = first, `2` = second, and so on, counted over the whole document.
- Self-contained single-file Windows x64 build through a publish profile: `dotnet publish src/CCPDFReplace -c Release -p:PublishProfile=win-x64` (about 10 MB, no .NET installation needed on the target machine).
- Documentation: `README.md` (usage, build, release, limitations) and `docs/ARCHITECTURE.md` (how it works, including the coordinate maths).
- Known limitations are listed in the README, for example: no cross-reference streams or object streams (PDF 1.5+ compressed structures), no composite (Type0/CID) fonts, no text inside form XObjects, overlay instead of true redaction, WinAnsi encoding only.
