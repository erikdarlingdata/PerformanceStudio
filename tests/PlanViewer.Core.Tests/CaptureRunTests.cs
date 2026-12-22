using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The connection an actual plan run opens, what it does with a transaction the script left open,
/// what a failed run still hands back, and what the confirmation says beforehand (#894).
/// </summary>
public class CaptureRunTests
{
    private const string Plan = "<ShowPlanXML />";

    [Theory]
    [InlineData(false, "Sales")]
    [InlineData(true, "master")]
    public void ACaptureRunsOnASessionOfItsOwnWithoutMars(bool azure, string catalog)
    {
        var builder = new SqlConnectionStringBuilder(ActualPlanExecutor.CaptureConnectionString(
            "Server=x;Initial Catalog=master;Integrated Security=true;MultipleActiveResultSets=true",
            "Sales", azure));

        Assert.False(builder.MultipleActiveResultSets);
        Assert.False(builder.Pooling);
        Assert.Equal(catalog, builder.InitialCatalog);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(null, 0)]
    public async Task ARunThatEndsInAnOpenTransactionSaysItWasRolledBack(int? open, int calls)
    {
        var told = 0;

        var plan = await Run("BEGIN TRAN\nGO\nSELECT 1", () => Task.FromResult(open), () => told++);

        Assert.NotNull(plan);
        Assert.Equal(calls, told);
    }

    [Fact]
    public async Task ACountThatCannotBeReadSaysNothing()
    {
        var told = 0;

        await Run("SELECT 1", () => throw new ServerError(), () => told++);

        Assert.Equal(0, told);
    }

    [Theory]
    [InlineData(0, "Changes committed by statements that ran stay.")]
    [InlineData(null, "Changes committed by statements that ran stay.")]
    [InlineData(1, "The script left a transaction open. It was rolled back. Changes committed outside it stay.")]
    public async Task AFailedRunKeepsItsPlansAndSaysWhatRan(int? open, string ending)
    {
        var error = await Assert.ThrowsAsync<CaptureFailedException>(
            () => Run("SELECT 1\nGO\nSELECT 2\nGO\nSELECT 3", () => Task.FromResult(open), failOn: "SELECT 2"));

        Assert.Equal(Plan, error.PlanXml);
        Assert.Equal(
            "Batch 2 of 3 failed (line 3: SELECT 2): the server said no. 1 batch ran before it. " + ending,
            error.Message);
        Assert.IsType<BatchExecutionException>(error.InnerException);
    }

    [Fact]
    public async Task ARepeatedBatchThatFailsSaysHowOftenItRan()
    {
        var error = await Assert.ThrowsAsync<CaptureFailedException>(
            () => Run("SELECT 1\nGO 3", () => Task.FromResult<int?>(0), failOn: "SELECT 1", failAt: 3));

        Assert.Equal(
            "the server said no. This batch ran 2 times before it failed. Changes committed by statements that ran stay.",
            error.Message);
        Assert.Equal(Plan, error.PlanXml);
        Assert.IsType<ServerError>(error.InnerException);
    }

    [Fact]
    public async Task AFailureBeforeAnyPlanCarriesNone()
    {
        var error = await Assert.ThrowsAsync<CaptureFailedException>(
            () => Run("SELECT 1", () => Task.FromResult<int?>(0), failOn: "SELECT 1"));

        Assert.Null(error.PlanXml);
        Assert.Equal("the server said no.", error.Message);
    }

    [Fact]
    public async Task ACancelledRunIsNotReportedAsAFailure()
    {
        using var run = new CancellationTokenSource();

        await Assert.ThrowsAsync<ServerError>(() => Run("SELECT 1", () => Task.FromResult<int?>(1),
            failOn: "SELECT 1", cancel: run));
    }

    [Theory]
    [InlineData("select 1;", false)]
    [InlineData("declare @i int; set @i = 1; set nocount on; select @i;", false)]
    [InlineData("(@p1 int)select a from dbo.t where b = @p1", false)]
    [InlineData("with c as (select 1 as a) select a from c\nGO 3", false)]
    [InlineData("update dbo.t set a = 1;", true)]
    [InlineData("select a into dbo.u from dbo.t;", true)]
    [InlineData("select 1\nGO\ndelete dbo.t;", true)]
    [InlineData("exec dbo.p;", true)]
    [InlineData("select from where", true)]
    public void TheConfirmationSaysChangesStayUnlessTheScriptOnlyReads(string script, bool warns)
    {
        var text = RunWarning.For(script);

        Assert.StartsWith("The rows it returns are not shown.", text);
        Assert.Equal(warns, text.Contains("The statement runs for real and its changes stay."));
        Assert.Contains(text, PlanViewer.App.MainWindow.GetActualPlanConfirmation("a server", script));
    }

    /* The server is the delegates: every batch that runs hands back one plan, and the run of the
       batch holding failOn that is number failAt throws instead. */
    private static Task<string?> Run(string script, System.Func<Task<int?>> open,
        System.Action? rolledBack = null, string? failOn = null, int failAt = 1,
        CancellationTokenSource? cancel = null)
    {
        var batches = ActualPlanExecutor.BuildBatchScripts(script, "db", null, null, false, out var settings);
        var seen = 0;

        return ActualPlanExecutor.CaptureAsync(
            settings, batches,
            _ => Task.CompletedTask,
            (text, plans) =>
            {
                if (failOn != null && text.Contains(failOn, System.StringComparison.Ordinal) && ++seen == failAt)
                {
                    cancel?.Cancel();
                    throw new ServerError();
                }

                if (plans is { Count: 0 }) plans.Add(Plan);
                return Task.CompletedTask;
            },
            open,
            rolledBack,
            cancel?.Token ?? TestContext.Current.CancellationToken);
    }

    private sealed class ServerError() : DbException("the server said no");
}
