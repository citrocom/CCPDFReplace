// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using CCPDFReplace.Tests.Samples;
using CCPDFReplace.Tests.Support;
using Xunit;

namespace CCPDFReplace.Tests;

/// <summary>A test that only runs when <see cref="SampleCatalog.WriteEnvVar"/> names a target folder; otherwise it is skipped.</summary>
public sealed class GenerateSamplesFactAttribute : FactAttribute
{
    public GenerateSamplesFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(SampleCatalog.WriteEnvVar)))
            Skip = $"Writes the sample PDFs. Only runs when the environment variable {SampleCatalog.WriteEnvVar} names the target folder.";
    }
}

/// <summary>
/// Tests with the sample PDFs that are checked into <c>tests/TestData</c> (the same files anybody can try the EXE on).
/// </summary>
public class SampleTests
{
    public static IEnumerable<object[]> Samples() => SampleCatalog.All.Select(s => new object[] { s.FileName });

    // The checked-in files are copied next to the test assembly by the project file.
    private static string CheckedIn(string name) => Path.Combine(AppContext.BaseDirectory, "TestData", name);

    [Theory]
    [MemberData(nameof(Samples))]
    public void CheckedInSample_IsReplacedAsDescribed(string fileName)
    {
        var spec = SampleCatalog.All.Single(s => s.FileName == fileName);
        byte[] input = File.ReadAllBytes(CheckedIn(fileName));

        var r = Tool.Replace(input, spec.Search, spec.Replacement, spec.Occurrence);

        Assert.Equal(0, r.Cli.ExitCode);
        Assert.Contains($"replaced {spec.ExpectedReplaced} of {spec.ExpectedMatches} match", r.Cli.StdOut);
        Verify.AssertOriginalIsPrefix(input, r.Output!);
        using var pdf = Verify.Open(r.Output!);
        int boxes = 0, newTexts = 0;
        foreach (var page in pdf.GetPages())
        {
            boxes += Verify.WhiteBoxes(page).Count;
            string text = Verify.LetterText(page);
            for (int i = 0; (i = text.IndexOf(spec.Replacement, i, StringComparison.Ordinal)) >= 0; i += spec.Replacement.Length) newTexts++;
        }
        Assert.Equal(spec.ExpectedReplaced, boxes);     // one covering box per replaced match
        Assert.Equal(spec.ExpectedReplaced, newTexts);  // and one new text per box
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void CheckedInSample_StillMatchesWhatTheGeneratorProduces(string fileName)
    {
        // If this fails, the generator code was changed but the files in tests/TestData were not written again
        // (see tests/README.md), or the other way round.
        var spec = SampleCatalog.All.Single(s => s.FileName == fileName);
        using var checkedIn = Verify.Open(File.ReadAllBytes(CheckedIn(fileName)));
        using var fresh = Verify.Open(spec.Create());

        Assert.Equal(fresh.NumberOfPages, checkedIn.NumberOfPages);
        for (int p = 1; p <= fresh.NumberOfPages; p++)
        {
            var a = checkedIn.GetPage(p).Letters.ToList();
            var b = fresh.GetPage(p).Letters.ToList();
            Assert.Equal(string.Concat(b.Select(l => l.Value)), string.Concat(a.Select(l => l.Value)));
            for (int i = 0; i < a.Count; i++)
            {
                Assert.Equal(b[i].StartBaseLine.X, a[i].StartBaseLine.X, 0.01);
                Assert.Equal(b[i].StartBaseLine.Y, a[i].StartBaseLine.Y, 0.01);
            }
        }
    }

    [GenerateSamplesFact]
    public void WriteSamples()
    {
        string folder = Environment.GetEnvironmentVariable(SampleCatalog.WriteEnvVar)!;
        Directory.CreateDirectory(folder);
        foreach (var spec in SampleCatalog.All)
            File.WriteAllBytes(Path.Combine(folder, spec.FileName), spec.Create());
    }
}
