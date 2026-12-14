using System.Diagnostics;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A file the command was given that exists but cannot be read (no permission, or another process has
/// it open) gets one line on stderr that names the file, and exit code 1, like a file that is not there.
/// It used to reach the top of the process as an exception with a stack trace. A directory with no
/// .sql files in it is reported as that, and not as a missing file. Output that is redirected is UTF-8.
/// </summary>
public class CliReadErrorTests
{
    private const string Micro = "\u00B5";

    private static string PlanPath => Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan");

    // A login and a password from stdin make a connection string without a credential store and without
    // connecting. The input files are read before the command connects, so these runs never reach a server.
    private static readonly string[] LiveOptions =
        ["--server", "no-such-server.invalid", "--database", "d", "--login", "u", "--password-stdin"];

    private static async Task<CliProcess.Outcome> RunAsync(DirectoryInfo directory, string standardInput, params string[] args) =>
        await CliProcess.RunWithInputAsync(directory.FullName, standardInput, TestContext.Current.CancellationToken, args);

    private static void AssertOneCleanLine(CliProcess.Outcome run, params string[] expectedParts)
    {
        Assert.Equal(1, run.ExitCode);
        Assert.DoesNotContain("Unhandled exception", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("Could not read", run.StandardError, StringComparison.Ordinal);
        foreach (var part in expectedParts)
            Assert.Contains(part, run.StandardError, StringComparison.OrdinalIgnoreCase);
        Assert.Single(run.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>Another process (this one) holds the file open and allows no one else to read it.</summary>
    private static FileStream Lock(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    /// <summary>Takes the right to read from everyone, or skips the test where that cannot be done.</summary>
    private static void DenyRead(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var startInfo = new ProcessStartInfo("icacls")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(path);
            startInfo.ArgumentList.Add("/deny");
            startInfo.ArgumentList.Add("*S-1-1-0:(RD)");
            using var icacls = Process.Start(startInfo)!;
            icacls.StandardOutput.ReadToEnd();
            icacls.WaitForExit();
            Assert.Equal(0, icacls.ExitCode);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
        }

        try
        {
            File.ReadAllBytes(path);
            Assert.Skip("This user can read a file whose permissions deny it.");
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task AnUnreadablePlanFile_IsOneLineNamingTheFile()
    {
        var directory = Directory.CreateTempSubdirectory("planview-read-");
        try
        {
            var plan = Path.Combine(directory.FullName, "denied.sqlplan");
            File.Copy(PlanPath, plan);
            DenyRead(plan);

            var run = await RunAsync(directory, "", "analyze", plan);

            AssertOneCleanLine(run, "denied.sqlplan", "access is denied");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ALockedPlanFile_IsOneLineNamingTheFile()
    {
        var directory = Directory.CreateTempSubdirectory("planview-read-");
        try
        {
            var plan = Path.Combine(directory.FullName, "locked.sqlplan");
            File.Copy(PlanPath, plan);
            using var held = Lock(plan);

            var run = await RunAsync(directory, "", "analyze", plan);

            AssertOneCleanLine(run, "locked.sqlplan", "another process");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ALockedSqlFile_IsOneLineNamingTheFile()
    {
        var directory = Directory.CreateTempSubdirectory("planview-read-");
        try
        {
            var sql = Path.Combine(directory.FullName, "locked.sql");
            File.WriteAllText(sql, "SELECT 1;");
            using var held = Lock(sql);

            var run = await RunAsync(directory, "pw\n", ["analyze", sql, .. LiveOptions]);

            AssertOneCleanLine(run, "locked.sql", "another process");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ALockedSqlFileInADirectory_IsOneLineNamingTheFile()
    {
        var directory = Directory.CreateTempSubdirectory("planview-read-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "a-fine.sql"), "SELECT 1;");
            var locked = Path.Combine(directory.FullName, "b-locked.sql");
            File.WriteAllText(locked, "SELECT 2;");
            using var held = Lock(locked);

            var run = await RunAsync(directory, "pw\n", ["analyze", directory.FullName, .. LiveOptions]);

            AssertOneCleanLine(run, "b-locked.sql", "another process");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ALockedEnvFile_IsOneLineNamingTheFile()
    {
        var directory = Directory.CreateTempSubdirectory("planview-read-");
        try
        {
            var env = Path.Combine(directory.FullName, ".env");
            File.WriteAllText(env, "PLANVIEW_SERVER=no-such-server.invalid");
            using var held = Lock(env);

            var run = await RunAsync(directory, "", "analyze", "--query", "SELECT 1", "--server", "s", "--database", "d");

            AssertOneCleanLine(run, ".env", "another process");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ADirectoryWithNoSqlFiles_IsNotReportedAsAMissingFile()
    {
        var directory = Directory.CreateTempSubdirectory("planview-empty-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "notes.txt"), "not sql");

            var run = await RunAsync(directory, "", "analyze", directory.FullName);

            Assert.Equal(1, run.ExitCode);
            Assert.Contains("No .sql files found in", run.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain("File not found", run.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ADirectoryWithSqlFilesAndNoServer_SaysItNeedsTheServer()
    {
        var directory = Directory.CreateTempSubdirectory("planview-sqldir-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "q.sql"), "SELECT 1;");

            var run = await RunAsync(directory, "", "analyze", directory.FullName);

            Assert.Equal(1, run.ExitCode);
            Assert.Contains("is a directory", run.StandardError, StringComparison.Ordinal);
            Assert.Contains("--server", run.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain("File not found", run.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ADirectoryWithNoSqlFilesAndAServer_StillSaysSo()
    {
        var directory = Directory.CreateTempSubdirectory("planview-empty-");
        try
        {
            var run = await RunAsync(directory, "pw\n", ["analyze", directory.FullName, .. LiveOptions]);

            Assert.Equal(1, run.ExitCode);
            Assert.Contains("No .sql files found in", run.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Standard output and error are read as Latin-1, so each character here is one byte the command
    /// wrote: the micro sign in UTF-8 is the two bytes C2 B5, and in an OEM code page it is the one
    /// byte E6. The console's code page is 437 as it is for a person at a terminal (Windows only: on
    /// Linux and macOS the console is UTF-8 already).
    /// </summary>
    [Fact]
    public async Task RedirectedTextOutput_IsUtf8_WhateverTheConsoleCodePage()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the console code page is a Windows setting");
        var directory = Directory.CreateTempSubdirectory("planview-utf8-");
        try
        {
            var plan = Path.Combine(AppContext.BaseDirectory, "Plans", "memory_grant_wait_plan.sqlplan");

            var run = await CliProcess.RunUnderCodePageAsync(
                437, directory.FullName, TestContext.Current.CancellationToken, "analyze", plan, "--output", "text");

            Assert.Equal(0, run.ExitCode);
            Assert.Contains("\u00C2\u00B5s", run.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("\u00E6s", run.StandardOutput, StringComparison.Ordinal);
            Assert.False(run.StandardOutput.StartsWith("\u00EF\u00BB\u00BF", StringComparison.Ordinal), "no byte order mark");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RedirectedErrorOutput_IsUtf8_WhateverTheConsoleCodePage()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the console code page is a Windows setting");
        var directory = Directory.CreateTempSubdirectory("planview-utf8-");
        try
        {
            var run = await CliProcess.RunUnderCodePageAsync(
                437, directory.FullName, TestContext.Current.CancellationToken, "analyze", $"{Micro}-missing.sqlplan");

            Assert.Equal(1, run.ExitCode);
            Assert.Contains("File not found", run.StandardError, StringComparison.Ordinal);
            Assert.Contains("\u00C2\u00B5-missing.sqlplan", run.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
