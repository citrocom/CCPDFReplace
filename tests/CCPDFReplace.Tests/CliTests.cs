// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using System.Text;
using CCPDFReplace.Tests.Support;
using Xunit;

namespace CCPDFReplace.Tests;

/// <summary>
/// Tests of the command line as a user sees it: arguments, messages, exit codes, output file names.
/// </summary>
public class CliTests
{
    private static BuiltDoc Doc() => DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice:) Tj ET");

    [Fact]
    public void WithoutArguments_PrintsTheUsage_AndExitsWith1()
    {
        var cli = Cli.Run();

        Assert.Equal(1, cli.ExitCode);
        Assert.Contains("Usage:", cli.StdOut);
        Assert.Contains("CCPDFReplace.exe <input.pdf> <original-text> <replacement-text> [<occurrence>] [<output.pdf>]", cli.StdOut);
        Assert.Matches(@"CCPDFReplace \d+\.\d+\.\d+ - ", cli.StdOut); // the banner shows a version number
    }

    [Fact]
    public void SuccessfulRun_ReportsTheNumberOfReplacements_AndExitsWith0()
    {
        var r = Tool.Replace(Doc().Bytes, "Invoice:", "Quote:", 1);

        Assert.Equal(0, r.Cli.ExitCode);
        Assert.Contains("Done: replaced 1 of 1 match(es).", r.Cli.StdOut);
        Assert.Contains("Output file:", r.Cli.StdOut);
        Assert.Equal("", r.Cli.StdErr);
    }

    [Fact]
    public void WithoutAnOutputName_TheResultIsWrittenNextToTheInput_AsNameUnderscoreNew()
    {
        using var dir = new TempDir();
        byte[] original = Doc().Bytes;
        string input = dir.Write("my invoice.pdf", original); // a space in the name must work

        var cli = Cli.Run(input, "Invoice:", "Quote:", "1");

        Assert.Equal(0, cli.ExitCode);
        Assert.True(File.Exists(dir.PathOf("my invoice_new.pdf")), "Expected 'my invoice_new.pdf' next to the input.");
        Assert.Equal(original, File.ReadAllBytes(input)); // the input file is never changed
    }

    [Fact]
    public void WithoutAnOccurrence_AllMatchesAreReplaced()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Invoice Invoice) Tj ET");
        using var dir = new TempDir();
        string input = dir.Write("a.pdf", doc.Bytes);

        var cli = Cli.Run(input, "Invoice", "Quote"); // 3 arguments only

        Assert.Equal(0, cli.ExitCode);
        Assert.Contains("replaced 2 of 2", cli.StdOut);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("")]
    public void InvalidOccurrence_IsRejected_WithExitCode1(string occurrence)
    {
        using var dir = new TempDir();
        string input = dir.Write("a.pdf", Doc().Bytes);

        var cli = Cli.Run(input, "Invoice:", "Quote:", occurrence);

        Assert.Equal(1, cli.ExitCode);
        Assert.Contains("occurrence", cli.StdErr);
        Assert.False(File.Exists(dir.PathOf("a_new.pdf")));
    }

    [Fact]
    public void EmptyOriginalText_IsRejected()
    {
        using var dir = new TempDir();
        string input = dir.Write("a.pdf", Doc().Bytes);

        var cli = Cli.Run(input, "", "Quote:");

        Assert.Equal(1, cli.ExitCode);
        Assert.Contains("must not be empty", cli.StdErr);
    }

    [Fact]
    public void MissingInputFile_IsReported_WithExitCode1()
    {
        var cli = Cli.Run(Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid() + ".pdf"), "a", "b");

        Assert.Equal(1, cli.ExitCode);
        Assert.Contains("File not found", cli.StdErr);
    }

    [Theory]
    [InlineData("Счёт")]       // Cyrillic
    [InlineData("日本語")]      // Japanese
    [InlineData("Quote →")] // an arrow: not in Windows-1252
    public void ReplacementWithCharactersOutsideWinAnsi_IsRejectedBeforeAnyWork(string replacement)
    {
        using var dir = new TempDir();
        string input = dir.Write("a.pdf", Doc().Bytes);

        var cli = Cli.Run(input, "Invoice:", replacement, "1", dir.PathOf("out.pdf"));

        Assert.Equal(1, cli.ExitCode);
        Assert.Contains("cannot be encoded", cli.StdErr);
        Assert.False(File.Exists(dir.PathOf("out.pdf")));
    }

    [Theory]
    [InlineData("Gutschrift")]   // not in the file
    [InlineData("invoice:")]     // wrong case: the search is case-sensitive
    [InlineData("Invoice: ")]    // trailing space
    public void TextThatIsNotInTheFile_ExitsWith2_AndWritesNothing(string search)
    {
        var r = Tool.Replace(Doc().Bytes, search, "Quote:", 1);

        Assert.Equal(2, r.Cli.ExitCode);
        Assert.Null(r.Output);
        Assert.Contains("was not found", r.Cli.StdOut);
    }

    [Fact]
    public void OccurrenceHigherThanTheNumberOfMatches_ExitsWith3_AndWritesNothing()
    {
        var r = Tool.Replace(Doc().Bytes, "Invoice:", "Quote:", 5);

        Assert.Equal(3, r.Cli.ExitCode);
        Assert.Null(r.Output);
        Assert.Contains("Occurrence 5 was requested, but only 1 match(es) were found.", r.Cli.StdErr);
    }

    [Fact]
    public void OutputInAFolderThatDoesNotExist_ExitsWith4()
    {
        using var dir = new TempDir();
        string input = dir.Write("a.pdf", Doc().Bytes);

        var cli = Cli.Run(input, "Invoice:", "Quote:", "1", Path.Combine(dir.Path, "no-such-folder", "out.pdf"));

        Assert.Equal(4, cli.ExitCode);
        Assert.Contains("Error while writing the output file", cli.StdErr);
    }

    [Theory]
    [InlineData("")]                                        // an empty file
    [InlineData("This is not a PDF file at all.")]         // text
    [InlineData("%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\n")] // looks like a PDF but has no trailer, pages or xref
    public void FilesThatAreNotUsablePdfs_AreReported_WithExitCode1(string content)
    {
        using var dir = new TempDir();
        string input = dir.Write("bad.pdf", Encoding.Latin1.GetBytes(content));

        var cli = Cli.Run(input, "Invoice:", "Quote:", "1", dir.PathOf("out.pdf"));

        Assert.Equal(1, cli.ExitCode);
        Assert.StartsWith("Error", cli.StdErr);
        Assert.False(File.Exists(dir.PathOf("out.pdf")));
    }

    [Theory]
    [InlineData("Größe für 5 € (a\\b)")]
    [InlineData("Äpfel & Öl – „quoted“")]
    [InlineData("A (nested (parentheses)) B")]
    [InlineData("back\\slash and \\) tricky \\(")]
    [InlineData("100 % \"quoted\" 'single'")]
    public void SpecialCharactersInTheReplacement_AppearExactlyAsGiven(string replacement)
    {
        var r = Tool.Replace(Doc().Bytes, "Invoice:", replacement, 1);

        Assert.Equal(0, r.Cli.ExitCode);
        using var pdf = Verify.Open(r.Output!);
        var letters = Verify.LastLetters(pdf.GetPage(1), replacement);
        Assert.Equal(replacement, string.Concat(letters.Select(l => l.Value)));
    }

    [Fact]
    public void SearchTextWithSpacesAndSpecialCharacters_IsPassedThroughCorrectly()
    {
        var doc = DocFactory.Simple("BT /F1 14 Tf 72 700 Td (Total due (net): 10 EUR) Tj ET");

        var r = Tool.Replace(doc.Bytes, "due (net): 10", "paid", 1);

        Assert.Equal(0, r.Cli.ExitCode);
    }
}
