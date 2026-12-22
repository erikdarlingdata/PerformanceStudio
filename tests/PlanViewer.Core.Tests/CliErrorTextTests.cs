namespace PlanViewer.Core.Tests;

/// <summary>
/// An exception's message can carry text from a server or a connection, and a terminal reads escape
/// sequences in it as commands. The analyze and query-store commands print such messages to stderr
/// through TerminalText.Safe. These tests run the real command, with a value that puts a control
/// character into the message, and check that stderr has none.
/// </summary>
public class CliErrorTextTests
{
    private const string Escape = "\u001b";

    private static async Task<CliProcess.Outcome> RunInEmptyDirectoryAsync(params string[] args)
    {
        // An empty directory, so no .env or .planview.json file changes the run.
        var directory = Directory.CreateTempSubdirectory("planview-errtext-");
        try
        {
            return await CliProcess.RunAsync(directory.FullName, TestContext.Current.CancellationToken, args);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Ordinal: a culture-aware search treats an escape character as ignorable and finds it in any text.</summary>
    private static void AssertNoEscape(string text) =>
        Assert.False(text.Contains(Escape, StringComparison.Ordinal), "stderr has an escape character");

    [Theory]
    [InlineData("analyze", "plan.sqlplan")]
    [InlineData("query-store", "--server", "s", "--database", "d")]
    public async Task AConfigErrorThatEchoesAControlCharacterIsPrintedWithoutIt(params string[] command)
    {
        var args = command.Concat(new[] { "--config", $"missing{Escape}[2Jconfig.json" }).ToArray();

        var run = await RunInEmptyDirectoryAsync(args);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("Config file not found: missing?[2Jconfig.json", run.StandardError);
        AssertNoEscape(run.StandardError);
    }

    [Theory]
    [InlineData("analyze", "--server", "s", "--database", "d")]
    [InlineData("query-store", "--server", "s", "--database", "d")]
    public async Task AnAuthErrorThatEchoesAControlCharacterIsPrintedWithoutIt(params string[] command)
    {
        var args = command.Concat(new[] { "--auth", $"bad{Escape}[2J" }).ToArray();

        var run = await RunInEmptyDirectoryAsync(args);

        Assert.Equal(1, run.ExitCode);
        AssertNoEscape(run.StandardError);
        Assert.Contains("Unknown auth type: bad?[2J", run.StandardError);
    }

    [Theory]
    [InlineData("--output", "analyze", "plan.sqlplan")]
    [InlineData("--order-by", "query-store", "--server", "s", "--database", "d")]
    public async Task AnOptionValueErrorThatEchoesAControlCharacterIsPrintedWithoutIt(string option, params string[] command)
    {
        var run = await RunInEmptyDirectoryAsync([.. command, option, $"bad{Escape}[2J"]);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"Argument 'bad?[2J' not recognized for {option}", run.StandardError);
        AssertNoEscape(run.StandardError);
    }

    [Fact]
    public async Task AQueryIdListErrorThatEchoesAControlCharacterIsPrintedWithoutIt()
    {
        var run = await RunInEmptyDirectoryAsync(
            "query-store", "--server", "s", "--database", "d", "--include-query-ids", $"1,x{Escape}[2J");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("Invalid id 'x?[2J' in list", run.StandardError);
        AssertNoEscape(run.StandardError);
    }
}
