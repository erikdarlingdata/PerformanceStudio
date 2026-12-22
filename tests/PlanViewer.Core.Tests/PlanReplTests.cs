using PlanViewer.Cli.ReplSurface;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using Repl.Testing;

namespace PlanViewer.Core.Tests;

public sealed class PlanReplTests
{
    [Fact]
    public async Task InteractiveSession_OpenNavigatesAndReusesTypedHandlers()
    {
        var catalog = new InMemoryPlanCatalog();
        await using var host = ReplTestHost.Create(() => PlanReplApp.Create(catalog));
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var session = await host.OpenSessionAsync(cancellationToken: cancellationToken);
        var path = Path.GetFullPath(Path.Combine("Plans", "top_above_scan_plan.sqlplan"));

        var command = $"plan open \"{path}\" --no-logo";
        var opened = await session.RunCommandAsync(command, cancellationToken);
        var id = Assert.Single(catalog.GetAllSessions()).SessionId;
        var summary = await session.RunCommandAsync($"plan {id} summary --json --no-logo", cancellationToken);
        var warnings = await session.RunCommandAsync($"plan {id} warnings --json --no-logo", cancellationToken);
        var operators = await session.RunCommandAsync($"plan {id} operators --top 1 --json --no-logo", cancellationToken);
        var indexes = await session.RunCommandAsync($"plan {id} missing-indexes --json --no-logo", cancellationToken);

        Assert.Equal(0, opened.ExitCode);
        Assert.True(summary.ExitCode == 0, $"Summary failed: {summary.OutputText}");
        Assert.True(warnings.ExitCode == 0, $"Warnings failed: {warnings.OutputText}");
        Assert.True(operators.ExitCode == 0, $"Operators failed: {operators.OutputText}");
        Assert.True(indexes.ExitCode == 0, $"Indexes failed: {indexes.OutputText}");
        Assert.Equal(1, summary.GetResult<PlanSummaryResult>().TotalStatements);
        Assert.NotEmpty(warnings.GetResult<PlanWarningsResult>().Warnings);
        Assert.Single(operators.GetResult<ExpensiveOperatorsResult>().Operators);
        Assert.Single(indexes.GetResult<MissingIndexesResult>().Indexes);
    }

    [Theory]
    [InlineData("plan open", "Usage: plan open <file.sqlplan>")]
    [InlineData("open", "Usage: open <file.sqlplan>")]
    [InlineData("plan bogus", "Usage: plan list, plan open <file.sqlplan>")]
    public async Task MissingPathOrUnknownSubcommand_ShowsTheUsage(string command, string usage)
    {
        await using var host = ReplTestHost.Create(PlanReplApp.Create);
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var session = await host.OpenSessionAsync(cancellationToken: cancellationToken);

        var execution = await session.RunCommandAsync($"{command} --no-logo", cancellationToken);

        Assert.NotEqual(0, execution.ExitCode);
        Assert.Contains(usage, execution.OutputText, StringComparison.Ordinal);
        Assert.DoesNotContain("Scope validation", execution.OutputText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WarningsTable_CutsTextOnlyOnAConsole(bool outputRedirected)
    {
        var catalog = new InMemoryPlanCatalog();
        await using var host = ReplTestHost.Create(() => PlanReplApp.Create(catalog, outputRedirected));
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var session = await host.OpenSessionAsync(cancellationToken: cancellationToken);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        await session.RunCommandAsync($"plan open \"{path}\" --no-logo", cancellationToken);
        var id = Assert.Single(catalog.GetAllSessions()).SessionId;
        var json = await session.RunCommandAsync($"plan {id} warnings --json --no-logo", cancellationToken);
        var message = json.GetResult<PlanWarningsResult>().Warnings.MaxBy(w => w.Message.Length)!.Message;
        Assert.True(message.Length > 120);

        var table = await session.RunCommandAsync($"plan {id} warnings --no-logo", cancellationToken);

        if (outputRedirected)
            Assert.Contains(message, table.OutputText, StringComparison.Ordinal);
        else
            Assert.DoesNotContain(message, table.OutputText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneShotList_UsesJsonStructuredOutput()
    {
        await using var host = ReplTestHost.Create(PlanReplApp.Create);
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var session = await host.OpenSessionAsync(cancellationToken: cancellationToken);

        var execution = await session.RunCommandAsync("plan list --json --no-logo", cancellationToken);

        Assert.Equal(0, execution.ExitCode);
        Assert.Contains("[]", execution.OutputText);
    }

    [Fact]
    public async Task InteractiveSession_CloseEvictsTheLoadedPlan()
    {
        var catalog = new InMemoryPlanCatalog();
        await using var host = ReplTestHost.Create(() => PlanReplApp.Create(catalog));
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var session = await host.OpenSessionAsync(cancellationToken: cancellationToken);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));

        var opened = await session.RunCommandAsync(
            $"plan open \"{path}\" --no-logo",
            cancellationToken);
        var id = Assert.Single(catalog.GetAllSessions()).SessionId;
        var closed = await session.RunCommandAsync($"plan {id} close --no-logo", cancellationToken);

        Assert.Equal(0, opened.ExitCode);
        Assert.Equal(0, closed.ExitCode);
        Assert.Empty(catalog.GetAllSessions());
    }

    [Fact]
    public async Task Open_APlanOverTheWholeBudgetByItself_AnswersPlanTooLarge()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"repl-too-large-{Guid.NewGuid():N}.sqlplan");
        try
        {
            await File.WriteAllTextAsync(path, PlanResourceBudgetTests.PlanXmlOverTheWholeBudget(), cancellationToken);
            await using var host = ReplTestHost.Create(PlanReplApp.Create);
            await using var session = await host.OpenSessionAsync(cancellationToken: cancellationToken);

            var execution = await session.RunCommandAsync($"plan open \"{path}\" --json --no-logo", cancellationToken);

            Assert.NotEqual(0, execution.ExitCode);
            Assert.Contains("plan_too_large", execution.OutputText, StringComparison.Ordinal);
            Assert.DoesNotContain("session_limit", execution.OutputText, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Open_WhenOtherPlansFillTheBudget_AnswersSessionLimit()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var catalog = new InMemoryPlanCatalog();
        using var others = PlanResourceBudget.ForCatalog(catalog)
            .ReserveRetainedEstimate(PlanResourceBudget.DefaultMaxEstimatedRetainedBytes);
        await using var host = ReplTestHost.Create(() => PlanReplApp.Create(catalog));
        await using var session = await host.OpenSessionAsync(cancellationToken: cancellationToken);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));

        var execution = await session.RunCommandAsync($"plan open \"{path}\" --json --no-logo", cancellationToken);

        Assert.NotEqual(0, execution.ExitCode);
        Assert.Contains("session_limit", execution.OutputText, StringComparison.Ordinal);
        Assert.DoesNotContain("plan_too_large", execution.OutputText, StringComparison.Ordinal);
    }
}
