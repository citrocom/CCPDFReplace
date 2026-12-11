// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

using System.Diagnostics;
using System.Text;

namespace CCPDFReplace.Tests.Support;

/// <summary>The result of one run of the command-line program.</summary>
public sealed record CliResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// Starts the real program (<c>CCPDFReplace.dll</c>, built from the main project) as a separate process, like a
/// user would start the EXE. This tests the whole chain including argument handling and exit codes.
/// </summary>
public static class Cli
{
    private static string ProgramDll => Path.Combine(AppContext.BaseDirectory, "CCPDFReplace.dll");

    public static CliResult Run(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            // "dotnet test" sets DOTNET_HOST_PATH; otherwise rely on "dotnet" being on the PATH.
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(ProgramDll); // ArgumentList takes care of quoting, also for texts with spaces and quotes
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the program.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000)) { p.Kill(true); throw new TimeoutException("The program did not finish within 60 seconds."); }
        return new CliResult(p.ExitCode, stdout.Result, stderr.Result);
    }
}

/// <summary>A temporary folder that is deleted at the end of the test.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ccpdfreplace-tests-" + Guid.NewGuid().ToString("N"));

    public TempDir() { Directory.CreateDirectory(Path); }

    /// <summary>Writes a file into the folder and returns its full path.</summary>
    public string Write(string name, byte[] bytes)
    {
        string full = System.IO.Path.Combine(Path, name);
        File.WriteAllBytes(full, bytes);
        return full;
    }

    public string PathOf(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose() { try { Directory.Delete(Path, true); } catch { /* best effort */ } }
}

/// <summary>The outcome of <see cref="Tool.Replace"/>: the program's result and the output file (null if none was written).</summary>
public sealed record ReplaceResult(CliResult Cli, byte[]? Output);

/// <summary>Convenience wrapper: writes the input PDF to a temporary folder, runs the program, reads the output file.</summary>
public static class Tool
{
    /// <param name="occurrence">0 = all matches, 1 = first, 2 = second, ...</param>
    public static ReplaceResult Replace(byte[] pdf, string search, string replacement, int occurrence = 0)
    {
        using var dir = new TempDir();
        string input = dir.Write("input.pdf", pdf);
        string output = dir.PathOf("output.pdf");
        var cli = Cli.Run(input, search, replacement, occurrence.ToString(), output);
        return new ReplaceResult(cli, File.Exists(output) ? File.ReadAllBytes(output) : null);
    }
}
