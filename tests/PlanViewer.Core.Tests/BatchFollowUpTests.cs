using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #853: the follow-ups to Execute current batch, the capture paths and ExternalVariables.
/// </summary>
public class BatchFollowUpTests
{
    [Theory]
    [InlineData("\n", "GO")]
    [InlineData("\r\n", "GO")]
    [InlineData("\r", "GO")]
    [InlineData("\n", "GO 5")]
    [InlineData("\r\n", "GO 5")]
    [InlineData("\r", "GO 5")]
    [InlineData("\n", "GO -- done")]
    [InlineData("\r\n", "GO 2 -- done")]
    [InlineData("\r", "  go  ")]
    public void NothingRunsOnALineAfterTheLastGo(string nl, string go)
    {
        HeadlessUi.Run(() =>
        {
            var closed = "DELETE dbo.T" + nl + go;
            var goLine = closed.IndexOf(go, StringComparison.Ordinal);

            var batch = go.Any(char.IsDigit) ? closed : "DELETE dbo.T"; /* a repeat count goes with it */

            /* On the GO line, its end included when no line break follows. */
            foreach (var offset in new[] { 0, goLine, closed.Length })
                Assert.Equal(batch, QuerySessionControl.CurrentBatchAt(closed, offset));

            foreach (var tail in new[] { nl, nl + nl + nl, nl + "   ", nl + "  " + nl + "\t" + nl })
            {
                var text = closed + tail;

                /* The end of the GO line is still the batch above. */
                Assert.Equal(batch, QuerySessionControl.CurrentBatchAt(text, closed.Length));

                for (var offset = closed.Length + nl.Length; offset <= text.Length; offset++)
                    Assert.Null(QuerySessionControl.CurrentBatchAt(text, offset));
            }
        });
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void TextWithoutGoRunsFromItsEmptyLastLine(string nl)
    {
        HeadlessUi.Run(() =>
        {
            var text = "SELECT 1" + nl + nl + "  ";

            Assert.Equal("SELECT 1", QuerySessionControl.CurrentBatchAt(text, text.Length));
            Assert.Null(QuerySessionControl.CurrentBatchAt("", 0));
        });
    }

    [Theory]
    [InlineData("SELECT 'a\nGO\nb';")]
    [InlineData("SELECT [a\nGO\nb] FROM dbo.T;")]
    [InlineData("SELECT \"a\nGO\nb\";")]
    [InlineData("SELECT 1; /* a\nGO\nb */")]
    [InlineData("SELECT 1; -- GO\nSELECT 2;")]
    public void AGoInsideAStringOrACommentDoesNotCutTheCaretsBatch(string batch)
    {
        HeadlessUi.Run(() =>
        {
            var text = "DELETE dbo.T\nGO\n" + batch + "\nGO\nSELECT 3";
            var start = text.IndexOf(batch, StringComparison.Ordinal);

            for (var offset = start; offset <= start + batch.Length; offset++)
                Assert.Equal(batch, QuerySessionControl.CurrentBatchAt(text, offset));
        });
    }

    /// <summary>
    /// The session has no connection, so a run that starts says so. With nothing to run at the
    /// caret, the menu must say that instead and start nothing.
    /// </summary>
    [Fact]
    public void ExecuteCurrentBatchBelowTheLastGoSaysThereIsNothingToRun()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            window.NewQuery_Click(window, new RoutedEventArgs());
            var session = window.FindControl<TabControl>("MainTabControl")!.Items
                .OfType<TabItem>()
                .Select(tab => tab.Content)
                .OfType<QuerySessionControl>()
                .Last();
            var run = session.QueryEditor.TextArea.ContextMenu!.Items
                .OfType<MenuItem>()
                .Single(item => Equals(item.Header, "Execute Current Batch"));
            var status = session.FindControl<TextBlock>("StatusText")!;

            session.QueryEditor.Text = "DELETE dbo.T\nGO\n";
            session.QueryEditor.CaretOffset = session.QueryEditor.Text.Length;
            run.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal("There is no batch to run at the cursor", status.Text);

            session.QueryEditor.CaretOffset = 0;
            run.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal("Connect to a server first", status.Text);
        });
    }

    [Fact]
    public async Task ACaptureSendsTheSettingsThenStatisticsXmlThenEachBatch()
    {
        var sent = new List<string>();

        await Send("SELECT 1\nGO 2\nSELECT 2", sent, failOn: null);

        Assert.Equal(
            new[]
            {
                "settings: USE [db];",
                "settings: SET STATISTICS XML ON;",
                "plan kept: SELECT 1",
                "plan dropped: SELECT 1",
                "plan kept: SELECT 2",
            },
            sent);
    }

    [Theory]
    [InlineData("USE", "USE [db];")]
    [InlineData("STATISTICS", "SET STATISTICS XML ON;")]
    public async Task ASetupFailureNamesTheStatementAndSendsNoBatch(string failOn, string named)
    {
        var sent = new List<string>();

        var error = await Assert.ThrowsAsync<SessionSetupException>(
            () => Send("SELECT 1\nGO\nSELECT 2", sent, failOn));

        Assert.StartsWith("Session setup failed (", error.Message);
        Assert.Contains(named, error.Message);
        Assert.EndsWith("): the server said no", error.Message);
        Assert.IsType<ServerError>(error.InnerException);
        Assert.DoesNotContain(sent, s => s.StartsWith("plan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ABatchFailureNamesTheBatch()
    {
        var error = await Assert.ThrowsAsync<BatchExecutionException>(
            () => Send("SELECT 1\nGO\nSELECT 2", new List<string>(), failOn: "SELECT 2"));

        Assert.Equal("Batch 2 of 2 failed (line 3: SELECT 2): the server said no", error.Message);
    }

    [Theory]
    [InlineData(1, "USE [gone];")]
    [InlineData(3, "SET ANSI_NULLS ON;")]
    [InlineData(0, "USE [gone]; SET ANSI_NULLS ON;")]
    public void ASetupFailureNamesTheLineTheServerBlames(int line, string statement)
    {
        var error = new SessionSetupException(
            "USE [gone];\r\n\r\nSET ANSI_NULLS ON;\r\n", line, new ServerError());

        Assert.Equal(statement, error.Statement);
        Assert.Equal($"Session setup failed ({statement}): the server said no", error.Message);
    }

    private static Task Send(string script, List<string> sent, string? failOn)
    {
        var batches = ActualPlanExecutor.BuildBatchScripts(script, "db", null, null, false, out var settings);

        /* The settings are USE and SET NOCOUNT ON. Only the first line is compared. */
        Task Record(string kind, string text)
        {
            sent.Add($"{kind}: {text.Split('\n')[0].Trim()}");
            return failOn != null && text.Contains(failOn, StringComparison.Ordinal)
                ? Task.FromException(new ServerError())
                : Task.CompletedTask;
        }

        return ActualPlanExecutor.SendScriptsAsync(
            settings, batches,
            text => Record("settings", text),
            (text, keepPlan) => Record(keepPlan ? "plan kept" : "plan dropped", text),
            TestContext.Current.CancellationToken);
    }

    private sealed class ServerError() : DbException("the server said no");

    [Theory]
    /* Cursor declarations declare no variable of the query. */
    [InlineData("DECLARE c CURSOR FOR SELECT a FROM dbo.T WHERE b = @id;", "@id")]
    [InlineData("DECLARE @c CURSOR; SET @c = CURSOR FOR SELECT @id;", "@id")]
    /* INSERT ... EXEC */
    [InlineData("DECLARE @t TABLE (a int); INSERT @t EXEC dbo.p @id = @x;", "@x")]
    [InlineData("INSERT INTO #t EXECUTE dbo.p @id = 5", "")]
    /* IF ... EXEC */
    [InlineData("IF @flag = 1 EXEC dbo.p @id = 5", "@flag")]
    [InlineData("IF 1 = 1\n    EXEC @rc = dbo.p @id = @x", "@rc,@x")]
    /* OUTPUT arguments */
    [InlineData("DECLARE @total int; EXEC dbo.p @out = @total OUTPUT;", "")]
    [InlineData("EXEC dbo.p @out = @total OUTPUT", "@total")]
    /* Table types */
    [InlineData("DECLARE @t dbo.IdList; INSERT @t (id) VALUES (1); EXEC dbo.p @ids = @t;", "")]
    [InlineData("DECLARE @t AS dbo.IdList, @n int; EXEC dbo.p @ids = @t, @count = @n;", "")]
    [InlineData("EXEC dbo.p @ids = @t", "@t")]
    /* A comma inside an initial value does not start the next declaration. */
    [InlineData("DECLARE @x int = ISNULL(@y, 0); SELECT @x;", "@y")]
    [InlineData("DECLARE @x int = ISNULL(@y, 0), @z int = 2; SELECT @x, @z;", "@y")]
    /* FETCH needs no semicolon in front of it, and its INTO list declares nothing. */
    [InlineData("DECLARE @a int\nFETCH NEXT FROM c INTO @a, @b", "@b")]
    public void OnlyNamesFromOutsideTheBatchAreExternal(string text, string expected)
    {
        Assert.Equal(
            expected.Split(',', StringSplitOptions.RemoveEmptyEntries),
            ExternalVariables.Find(text));
    }
}
