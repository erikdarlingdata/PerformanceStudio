using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Services;
using PlanViewer.Cli.Commands;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The connection an actual plan run opens, what it does with a transaction the script left open,
/// what a failed run still hands back, and what the confirmation says beforehand (#894).
/// </summary>
public class CaptureRunTests
{
    private const string Plan = "<ShowPlanXML><RunTimeInformation /></ShowPlanXML>";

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

    /* Managed Instance can open the database it is asked for, unlike Azure SQL Database, though
       the host names of the two end alike. */
    [Theory]
    [InlineData(8, "made-up.a1b2c3.database.windows.net", "Sales")]
    [InlineData(null, "made-up.a1b2c3.database.windows.net", "Sales")]
    [InlineData(5, "made-up.database.windows.net", "master")]
    public void AManagedInstanceCaptureOpensTheChosenDatabase(int? edition, string host, string catalog)
    {
        var builder = new SqlConnectionStringBuilder(ActualPlanExecutor.CaptureConnectionString(
            "Server=x;Initial Catalog=master;Integrated Security=true",
            "Sales", AzureSql.IsAzureSqlDatabase(edition, host)));

        Assert.Equal(catalog, builder.InitialCatalog);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(null, 0)]
    public async Task ARunThatEndsInAnOpenTransactionSaysTheScriptLeftItOpen(int? open, int calls)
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
    [InlineData(0, "Only changes that were already committed stay.")]
    [InlineData(null, "Only changes that were already committed stay.")]
    [InlineData(1, "The script left a transaction open. Closing the connection rolls it back. Changes committed outside it stay.")]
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
            "the server said no. This batch ran 2 times before it failed. Only changes that were already committed stay.",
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
    /* A rollback does not give a sequence number back. */
    [InlineData("select next value for dbo.s;", true)]
    [InlineData("declare @i int = next /* a */ value\nfor dbo.s; select @i;", true)]
    [InlineData("declare @i int; set @i = next value for dbo.s;", true)]
    [InlineData("select 'next value for' as a from dbo.t; -- next value for", false)]
    /* What these pass on can be anything. */
    [InlineData("select * from openquery(s, 'exec dbo.p');", true)]
    [InlineData("select * from openrowset('MSOLEDBSQL', 'c', 'exec dbo.p') as a;", true)]
    [InlineData("select * from openrowset(bulk 'f', single_clob) as a;", false)]
    public void TheConfirmationSaysChangesStayUnlessTheScriptOnlyReads(string script, bool warns)
    {
        var text = RunWarning.For(script);

        Assert.StartsWith("The rows it returns are not shown.", text);
        Assert.Equal(warns, text.Contains("The statement runs for real and its changes stay."));
        Assert.Contains(text, PlanViewer.App.MainWindow.GetActualPlanConfirmation("a server", script));
    }

    /* A GO count is easy to miss, and it runs a change that many times. */
    [Theory]
    [InlineData("delete dbo.t;\nGO 7", "7 times")]
    [InlineData("select 1;\nGO 7", "7 times")]
    [InlineData("select 1;\nGO\ndelete dbo.t;\nGO 7\nselect 2;\nGO 9", "Batch 2 of 3 runs 7 times")]
    [InlineData("select 1;\nGO\ndelete dbo.t;\nGO 7\nselect 2;\nGO 9", "Batch 3 of 3 runs 9 times")]
    public void TheConfirmationSaysHowOftenARepeatedBatchRuns(string script, string count)
    {
        Assert.Contains(count, RunWarning.For(script));
        Assert.Contains(count, PlanViewer.App.MainWindow.GetActualPlanConfirmation("a server", script));
    }

    [Theory]
    [InlineData("select 1;")]
    [InlineData("select 1;\nGO\nselect 2;\nGO 1")]
    [InlineData("select 1;\nGO\nselect 2;\nGO 0")]
    public void AScriptWithNoRepeatSaysNothingOfOne(string script)
    {
        Assert.DoesNotContain("times", RunWarning.For(script));
    }

    [Fact]
    public void ManyRepeatedBatchesDoNotFillTheScreen()
    {
        var text = RunWarning.For(string.Concat(Enumerable.Repeat("select 1;\nGO 7\n", 500)));

        Assert.Contains("Batch 1 of 500 runs 7 times", text);
        Assert.Contains("490 more", text);
        Assert.DoesNotContain("Batch 11 ", text);
    }

    [Fact]
    public void ATextPastTheLengthThatIsParsedGetsTheCautiousWording()
    {
        var longest = "select 1;".PadRight(ScriptDomStack.MaxParsedLengthOnUiThread);

        Assert.DoesNotContain("runs for real", RunWarning.For(longest));
        Assert.Contains("runs for real", RunWarning.For(longest + " "));
    }

    /* One level past the most nesting that is read, in a text short enough to be read */
    [Fact]
    public void ATextPastTheNestingThatIsParsedGetsTheCautiousWording()
    {
        const int levels = 22_361;
        var text = "select " + new string('(', levels) + "1" + new string(')', levels) + ";";

        Assert.True(text.Length <= ScriptDomStack.MaxParsedLengthOnUiThread);
        Assert.InRange(ScriptDomStack.Nesting(text).Nesting, RunWarning.MaxNesting + 1, RunWarning.MaxNesting + 50_000);
        Assert.Contains("runs for real", RunWarning.For(text));
    }

    /* ScriptDom calls itself for each level, so these need more stack than the UI thread has.
       Without it the test process ends here. */
    [Theory]
    [InlineData("1+", "", "1")]
    [InlineData("(", ")", "1")]
    public void ADeepExpressionIsJudgedWithoutEndingTheApp(string open, string close, string middle)
    {
        var levels = 20_000;
        var text = "select " + string.Concat(Enumerable.Repeat(open, levels)) + middle
            + string.Concat(Enumerable.Repeat(close, levels)) + ";";

        ScriptDomStackTests.OnAnAppThreadsStack(
            () => Assert.DoesNotContain("runs for real", RunWarning.For(text)));
    }

    [Theory]
    [InlineData(false, "Sales")]
    [InlineData(true, "master")]
    public async Task TheRunOpensItsOwnConnectionAndCountsTheOpenTransactionsOnIt(bool azure, string catalog)
    {
        var server = new RecordingConnection();
        var told = 0;

        var plan = await RunOn(server, azure, () => told++);

        Assert.Equal(Plan, plan);
        Assert.Equal(1, told);
        var opened = new SqlConnectionStringBuilder(server.ConnectionString);
        Assert.False(opened.MultipleActiveResultSets);
        Assert.False(opened.Pooling);
        Assert.Equal(catalog, opened.InitialCatalog);
        Assert.Equal(
            new[]
            {
                "SET STATISTICS XML ON;", "BEGIN TRAN", "SET SHOWPLAN_XML OFF;", "SET SHOWPLAN_TEXT OFF;",
                "SET SHOWPLAN_ALL OFF;",
                "SET PARSEONLY OFF; SET NOEXEC OFF; SET FMTONLY OFF; SET STATISTICS XML OFF;",
                "SELECT @@TRANCOUNT;",
            },
            server.Sent.Skip(1));
    }

    /* A run that is cancelled before its connection is open has sent nothing. */
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRunSaysWhenItsConnectionIsOpen(bool refused)
    {
        var server = new RecordingConnection { Refuses = refused };
        var sentWhenConnected = new List<int>();
        var run = RunOn(server, azure: false, () => { }, () => sentWhenConnected.Add(server.Sent.Count));

        if (refused)
            await Assert.ThrowsAsync<ServerError>(() => run);
        else
            await run;

        Assert.Equal(refused ? new int[0] : new[] { 0 }, sentWhenConnected);
    }

    [Theory]
    [InlineData("SET STATISTICS XML OFF;")]
    [InlineData("SET SHOWPLAN_XML OFF;")]
    public async Task ASettingThatFailsDoesNotCostTheCount(string fails)
    {
        var told = 0;

        await RunOn(new RecordingConnection(fails), azure: false, () => told++);

        Assert.Equal(1, told);
    }

    [Theory]
    [InlineData("SELECT 1\nGO\nSELECT 2\nGO\nSELECT 3", "Batch 2 of 3 failed (line 3: SELECT 2): closed. 1 batch ran before it.")]
    [InlineData("SELECT 1\nGO\nSELECT 2", "Batch 2 of 2 failed (line 3: SELECT 2): closed. 1 batch ran before it.")]
    public async Task AConnectionThatClosesUnderTheReaderKeepsThePlans(string script, string start)
    {
        var error = await Assert.ThrowsAsync<CaptureFailedException>(
            () => Run(script, () => throw new InvalidOperationException("closed"), failOn: "SELECT 2",
                failure: new InvalidOperationException("closed")));

        Assert.Equal(Plan, error.PlanXml);
        Assert.Equal(start + " Only changes that were already committed stay.", error.Message);
    }

    [Fact]
    public void TheCliSaysSqlErrorForWhatTheServerSaid()
    {
        var sql = SqlErrors.Create(208, "Invalid object name.");
        var batch = new BatchExecutionException(2, 2, SqlBatchSplitter.Split("SELECT 1")[0], sql);
        Exception[] fromTheServer =
        [
            sql,
            batch,
            new CaptureFailedException("x", null, sql),
            new CaptureFailedException("x", null, batch),
            new SessionSetupException("USE [db];", 1, sql),
        ];
        Exception[] others =
        [
            new InvalidOperationException("closed"),
            new CaptureFailedException("x", null, new InvalidOperationException()),
        ];

        Assert.All(fromTheServer, e => Assert.Equal($"SQL ERROR: {e.Message}", AnalyzeCommand.DescribeFailure(e)));
        Assert.All(others, e => Assert.Equal($"ERROR: {e.Message}", AnalyzeCommand.DescribeFailure(e)));
    }

    private static Task<string?> RunOn(RecordingConnection server, bool azure, Action leftOpen, Action? connected = null) =>
        ActualPlanExecutor.ExecuteOnAsync(
            text =>
            {
                server.ConnectionString = text;
                return server;
            },
            "Server=x;Initial Catalog=master;Integrated Security=true;MultipleActiveResultSets=true",
            "Sales", "BEGIN TRAN", planXml: null, isolationLevel: null, azure, timeoutSeconds: 0,
            TestContext.Current.CancellationToken, leftOpen, connected);

    [Fact]
    public async Task APlanUnderAnotherColumnName_IsNamedInTheReasonForNoPlan()
    {
        var server = new RecordingConnection { PlanColumn = "query_plan" };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ActualPlanExecutor.ExecuteOnAsync(
            _ => server, "Server=x;Integrated Security=true", "Sales", "SELECT 1", planXml: null,
            isolationLevel: null, isAzureSqlDb: false, timeoutSeconds: 0,
            TestContext.Current.CancellationToken, transactionLeftOpen: null));

        /* The fake server answers 1 for the transaction count, which the reason says too. */
        Assert.Equal(
            "No plan captured. A result holding showplan XML was not taken for one: its column is named \"query_plan\", "
            + "and a plan's column is named \"Microsoft SQL Server 2005 XML Showplan\". "
            + ActualPlanExecutor.OpenTransactionRollsBack,
            error.Message);
        /* SqlClient gives "" for a column with no name. */
        Assert.Contains("its column has no name,", ActualPlanExecutor.NotTakenForAPlan("", leftOpen: false));
    }

    /// <summary>
    /// A plan without runtime data says that its statement did not run, so the run is not a success.
    /// The actual plans of the same script are kept (#1056).
    /// </summary>
    [Theory]
    [InlineData("SELECT 1\nGO\nSELECT 2", "SELECT", null)]
    [InlineData("SELECT 1\nGO\nSELECT 2", "SELECT 2", Plan)]
    [InlineData("SELECT 1\nGO\nSELECT 2", "SELECT 1", Plan)]
    public async Task AnEstimatedPlanFromAnActualRun_FailsTheRun(string script, string estimates, string? kept)
    {
        var server = new RecordingConnection { Estimates = estimates };

        var error = await Assert.ThrowsAsync<CaptureFailedException>(() => ActualPlanExecutor.ExecuteOnAsync(
            _ => server, "Server=x;Integrated Security=true", "Sales", script, planXml: null,
            isolationLevel: null, isAzureSqlDb: false, timeoutSeconds: 0,
            TestContext.Current.CancellationToken, transactionLeftOpen: null));

        Assert.Equal(kept, error.PlanXml);
        Assert.Contains("SHOWPLAN_XML", error.Message);
        /* The fake server answers 1 for the transaction count. */
        Assert.EndsWith(ActualPlanExecutor.OpenTransactionRollsBack, error.Message);
    }

    /// <summary>A batch that fails after SHOWPLAN answered another one: that one did not run.</summary>
    [Fact]
    public async Task AFailureUnderShowplanDoesNotCountBatchesAsRun()
    {
        var server = new RecordingConnection("SELECT 2") { Estimates = "SELECT 1" };

        var error = await Assert.ThrowsAsync<CaptureFailedException>(
            () => RunScript(server, "SELECT 1\nGO\nSELECT 2"));

        Assert.Contains("SHOWPLAN_XML", error.Message);
        Assert.Contains(new ServerError().Message, error.Message);
        Assert.DoesNotContain("ran before", error.Message);
        Assert.Null(error.PlanXml);
        Assert.IsType<BatchExecutionException>(error.InnerException);
    }

    [Fact]
    public async Task ARepeatedBatchUnderShowplanCountsAsOneEstimatedPlan()
    {
        var server = new RecordingConnection { Estimates = "SELECT 1" };

        var error = await Assert.ThrowsAsync<CaptureFailedException>(() => RunScript(server, "SELECT 1\nGO 5"));

        Assert.Contains(" 1 estimated plan,", error.Message);
    }

    /* SHOWPLAN_ALL and SHOWPLAN_TEXT answer with rows of text, as SQL Server 2016 and 2022 do. */
    [Theory]
    [InlineData("StmtText,StmtId,NodeId,Parent,PhysicalOp,LogicalOp,Argument,DefinedValues,EstimateRows,EstimateIO,"
        + "EstimateCPU,AvgRowSize,TotalSubtreeCost,OutputList,Warnings,Type,Parallel,EstimateExecutions", true)]
    [InlineData("StmtText", true)]
    [InlineData("name", false)]
    public async Task ABatchAnsweredWithATextPlanFailsTheRun(string columns, bool fails)
    {
        var server = new RecordingConnection { Estimates = "SELECT 2", TextColumns = columns.Split(',') };

        var run = RunScript(server, "SELECT 1\nGO\nSELECT 2");

        if (fails)
            Assert.Equal(Plan, (await Assert.ThrowsAsync<CaptureFailedException>(() => run)).PlanXml);
        else
            Assert.Equal(Plan, await run);
    }

    /* A query that ran has its plan after its rows, whatever its columns are named. */
    [Fact]
    public async Task AQueryWithAColumnNamedStmtTextIsNotATextPlan()
    {
        var data = new DataTable();
        data.Columns.Add("StmtText", typeof(string));
        data.Rows.Add("a");
        var plans = new List<string>();
        var estimated = 0;

        await ActualPlanExecutor.ReadResultSetsAsync(new DataTableReader([data, PlanTable(Plan)]), plans,
            TestContext.Current.CancellationToken, estimatedPlan: () => estimated++);

        Assert.Equal([Plan], plans);
        Assert.Equal(0, estimated);
    }

    [Fact]
    public async Task APlanWithQueryTimesAloneIsAnActualPlan()
    {
        const string plan = "<ShowPlanXML><QueryTimeStats CpuTime=\"0\" ElapsedTime=\"0\" /></ShowPlanXML>";
        var plans = new List<string>();

        await ActualPlanExecutor.ReadResultSetsAsync(new DataTableReader([PlanTable(plan)]), plans,
            TestContext.Current.CancellationToken);

        Assert.Equal([plan], plans);
    }

    [Fact]
    public async Task ACancelBetweenTwoRepeatsStopsTheRun()
    {
        using var cancel = new CancellationTokenSource();
        var server = new RecordingConnection { BatchEnded = cancel.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunScript(server, "SELECT 1\nGO 5", cancel.Token));

        Assert.Single(server.Sent, "SELECT 1");
    }

    private static DataTable PlanTable(string plan)
    {
        var table = new DataTable();
        table.Columns.Add(ActualPlanExecutor.PlanColumnName, typeof(string));
        table.Rows.Add(plan);
        return table;
    }

    private static Task<string?> RunScript(RecordingConnection server, string script, CancellationToken? cancel = null) =>
        ActualPlanExecutor.ExecuteOnAsync(
            _ => server, "Server=x;Integrated Security=true", "Sales", script, planXml: null,
            isolationLevel: null, isAzureSqlDb: false, timeoutSeconds: 0,
            cancel ?? TestContext.Current.CancellationToken, transactionLeftOpen: null);

    /* The server is the delegates: every batch that runs hands back one plan, and the run of the
       batch holding failOn that is number failAt throws instead. */
    private static Task<string?> Run(string script, System.Func<Task<int?>> open,
        System.Action? leftOpen = null, string? failOn = null, int failAt = 1,
        CancellationTokenSource? cancel = null, Exception? failure = null)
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
                    throw failure ?? new ServerError();
                }

                if (plans is { Count: 0 }) plans.Add(Plan);
                return Task.CompletedTask;
            },
            open,
            leftOpen,
            cancel?.Token ?? TestContext.Current.CancellationToken);
    }

    private sealed class ServerError() : DbException("the server said no");

    /* Records what a run sends. A batch answers with one plan, the count with one transaction,
       and the statement that is <paramref name="fails"/> with an error. */
    private sealed class RecordingConnection(string? fails = null) : DbConnection
    {
        public List<string> Sent { get; } = new();
        public string PlanColumn { get; init; } = ActualPlanExecutor.PlanColumnName;
        public bool Refuses { get; init; }
        /* A batch with this text in it answers with an estimated plan, as under SHOWPLAN_XML. */
        public string? Estimates { get; init; }
        /* The columns of that answer, when it is rows of text and not showplan XML. */
        public string[]? TextColumns { get; init; }
        /* Called when a batch's command is done with. */
        public Action? BatchEnded { get; init; }

        [AllowNull]
        public override string ConnectionString { get; set; } = "";
        public override string Database => "db";
        public override string DataSource => "fake";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() { }
        public override void Open()
        {
            if (Refuses) throw new ServerError();
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new Command(this);

        private void Send(string text)
        {
            Sent.Add(text);
            if (fails != null && text.Contains(fails, StringComparison.Ordinal))
                throw new ServerError();
        }

        private sealed class Command(RecordingConnection server) : DbCommand
        {
            [AllowNull]
            public override string CommandText { get; set; } = "";
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection? DbConnection { get; set; } = server;
            protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
            protected override DbTransaction? DbTransaction { get; set; }
            private bool _isBatch;
            public override void Cancel() { }
            public override void Prepare() { }

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (_isBatch) server.BatchEnded?.Invoke();
            }
            protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

            public override int ExecuteNonQuery()
            {
                server.Send(CommandText);
                return -1;
            }

            public override object? ExecuteScalar()
            {
                server.Send(CommandText);
                return 1;
            }

            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            {
                _isBatch = true;
                server.Send(CommandText);
                var estimates = server.Estimates != null
                    && CommandText.Contains(server.Estimates, StringComparison.Ordinal);
                var plans = new DataTable();
                if (estimates && server.TextColumns != null)
                {
                    foreach (var column in server.TextColumns) plans.Columns.Add(column, typeof(string));
                    plans.Rows.Add();
                    return plans.CreateDataReader();
                }
                plans.Columns.Add(server.PlanColumn, typeof(string));
                plans.Rows.Add(estimates ? "<ShowPlanXML />" : Plan);
                return plans.CreateDataReader();
            }
        }
    }
}
