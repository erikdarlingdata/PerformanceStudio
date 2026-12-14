using PlanViewer.Cli;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A saved plan, or plan XML on stdin, needs no server. A .env file that names a server must not turn
/// that input into a connection: the command reads the plan, and it does not read or name the .env file.
/// The server in these files cannot be reached, so any attempt to use it would show as an error.
/// </summary>
public class EnvOfflinePlanInputTests
{
    private const string EnvNamingAServer = """
        PLANVIEW_SERVER=no-such-server.invalid
        PLANVIEW_DATABASE=SomeDb
        PLANVIEW_LOGIN=sa
        PLANVIEW_PASSWORD=pw-in-file
        """;

    // A server and nothing else: the file route used to stop with "--database is required".
    private const string EnvNamingOnlyAServer = "PLANVIEW_SERVER=no-such-server.invalid";

    private static string PlanPath => Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan");

    [Theory]
    [InlineData(EnvNamingAServer)]
    [InlineData(EnvNamingOnlyAServer)]
    public async Task APlanFile_IsReadOffline_WhateverTheEnvFileNames(string env)
    {
        var directory = Directory.CreateTempSubdirectory("planview-env-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, ".env"), env);

            var run = await CliProcess.RunAsync(
                directory.FullName, TestContext.Current.CancellationToken, "analyze", PlanPath);

            Assert.Equal(0, run.ExitCode);
            Assert.Contains("plan_source", run.StandardOutput);
            Assert.DoesNotContain("Using settings from", run.StandardError);
            Assert.DoesNotContain("--database is required", run.StandardError);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlanXmlOnStdin_IsReadOffline_WhateverTheEnvFileNames(bool withStdinOption)
    {
        var directory = Directory.CreateTempSubdirectory("planview-env-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, ".env"), EnvNamingAServer);
            var xml = File.ReadAllText(PlanPath).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");

            var run = withStdinOption
                ? await CliProcess.RunWithInputAsync(
                    directory.FullName, xml, TestContext.Current.CancellationToken, "analyze", "--stdin")
                : await CliProcess.RunWithInputAsync(
                    directory.FullName, xml, TestContext.Current.CancellationToken, "analyze");

            Assert.Equal(0, run.ExitCode);
            Assert.Contains("plan_source", run.StandardOutput);
            Assert.DoesNotContain("Using settings from", run.StandardError);
            Assert.DoesNotContain("Provide a .sql file", run.StandardError);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AQuery_StillTakesTheServerFromTheEnvFile()
    {
        // The offline rule must not hide the .env file from a command that does connect.
        var directory = Directory.CreateTempSubdirectory("planview-env-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, ".env"), EnvNamingOnlyAServer);

            var run = await CliProcess.RunAsync(
                directory.FullName, TestContext.Current.CancellationToken, "analyze", "--query", "SELECT 1");

            Assert.NotEqual(0, run.ExitCode);
            Assert.Contains("Using settings from", run.StandardError);
            Assert.Contains("--database is required", run.StandardError);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ThePlanInputRule_NamesTheInputsThatNeedNoServer()
    {
        var plan = new FileInfo(PlanPath);
        var missing = new FileInfo(Path.Combine(AppContext.BaseDirectory, "no-such-plan.sqlplan"));
        var aDirectory = new FileInfo(Path.Combine(AppContext.BaseDirectory, "Plans"));

        // A saved plan that exists, --stdin, and piped text with no file and no query.
        Assert.True(ConnectionHelper.PlanInputNeedsNoServer(plan, false, null, false, false));
        Assert.True(ConnectionHelper.PlanInputNeedsNoServer(null, true, null, false, false));
        Assert.True(ConnectionHelper.PlanInputNeedsNoServer(null, false, null, false, true));

        // A query, a missing file, a directory, no input, or a password on stdin: the command may connect.
        Assert.False(ConnectionHelper.PlanInputNeedsNoServer(plan, false, "SELECT 1", false, false));
        Assert.False(ConnectionHelper.PlanInputNeedsNoServer(missing, false, null, false, false));
        Assert.False(ConnectionHelper.PlanInputNeedsNoServer(aDirectory, false, null, false, false));
        Assert.False(ConnectionHelper.PlanInputNeedsNoServer(null, false, null, false, false));
        Assert.False(ConnectionHelper.PlanInputNeedsNoServer(null, false, null, true, true));
    }
}
