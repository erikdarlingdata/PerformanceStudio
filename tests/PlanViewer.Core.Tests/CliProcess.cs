using System.Diagnostics;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Runs the built planview.dll as a child process, so a test sees what a script sees: the exit code
/// Program.cs returns and the text on stderr. Running the command in this process would set the
/// test host's own Environment.ExitCode and write to its console, which has aborted the whole test
/// session before (see CliConnectionResolverTests).
///
/// <para>The CLI project is a ProjectReference of this test project, so building the tests builds
/// planview.dll into its own bin folder, in the same configuration as the tests.</para>
/// </summary>
internal static class CliProcess
{
    public sealed record Outcome(int ExitCode, string StandardOutput, string StandardError);

    public static Task<Outcome> RunAsync(
        string workingDirectory, CancellationToken cancellationToken, params string[] args) =>
        RunWithInputAsync(workingDirectory, "", cancellationToken, args);

    /// <summary>Same as <see cref="RunAsync"/>, with text piped to the command's stdin.</summary>
    public static Task<Outcome> RunWithInputAsync(
        string workingDirectory, string standardInput, CancellationToken cancellationToken, params string[] args) =>
        RunCoreAsync(workingDirectory, standardInput, null, null, cancellationToken, args);

    /// <summary>
    /// Same as <see cref="RunWithInputAsync"/>, but stdout and stderr are decoded as Latin-1, so every
    /// character in them is one byte of what the command wrote. For a test of the encoding itself.
    /// </summary>
    public static Task<Outcome> RunWithInputAsBytesAsync(
        string workingDirectory, string standardInput, CancellationToken cancellationToken, params string[] args) =>
        RunCoreAsync(workingDirectory, standardInput, System.Text.Encoding.Latin1, null, cancellationToken, args);

    /// <summary>
    /// Same as <see cref="RunWithInputAsBytesAsync"/>, on Windows with the console's code page set to
    /// <paramref name="codePage"/> first (chcp, in a cmd.exe that the command inherits its console from),
    /// as a console is when a person runs the command: an OEM code page, 437 in the US. Without it the
    /// child has no console and takes UTF-8, which hides an output that ignores the code page.
    /// </summary>
    public static Task<Outcome> RunUnderCodePageAsync(
        int codePage, string workingDirectory, CancellationToken cancellationToken, params string[] args) =>
        RunCoreAsync(workingDirectory, "", System.Text.Encoding.Latin1, codePage, cancellationToken, args);

    private static async Task<Outcome> RunCoreAsync(
        string workingDirectory, string standardInput, System.Text.Encoding? outputEncoding, int? codePage,
        CancellationToken cancellationToken, string[] args)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release";
        var cliAssembly = Path.Combine(
            FindSolutionRoot(), "src", "PlanViewer.Cli", "bin", configuration, "net10.0", "planview.dll");
        Assert.True(File.Exists(cliAssembly), $"CLI assembly not found: {cliAssembly}");

        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (outputEncoding is not null)
        {
            startInfo.StandardOutputEncoding = outputEncoding;
            startInfo.StandardErrorEncoding = outputEncoding;
        }
        if (codePage is { } page)
        {
            // cmd.exe drops the outer quotes of the /c text, so the quotes inside it stay as they are.
            startInfo.FileName = "cmd.exe";
            startInfo.Arguments =
                $"/d /c \"chcp {page} >nul && dotnet \"{cliAssembly}\" {string.Join(' ', args.Select(a => $"\"{a}\""))}\"";
        }
        else
        {
            startInfo.ArgumentList.Add(cliAssembly);
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        try
        {
            // Write what the command should read, then close stdin so it cannot wait on a pipe it inherited.
            await process.StandardInput.WriteAsync(standardInput);
            process.StandardInput.Close();
            var readOutput = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var readError = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return new Outcome(process.ExitCode, await readOutput, await readError);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    private static string FindSolutionRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "PlanViewer.sln")))
                return current.FullName;
            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the solution root.");
    }
}
