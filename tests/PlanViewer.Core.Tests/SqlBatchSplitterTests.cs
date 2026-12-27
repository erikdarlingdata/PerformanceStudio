using Avalonia.Controls;
using System.Linq;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The server does not know GO. Every capture path (the app's Execute, estimated plan, selection,
/// Execute from Cursor, Execute Current Batch, and the CLI's analyze --server) cuts the text at
/// GO lines through one splitter before anything is sent.
/// </summary>
public class SqlBatchSplitterTests
{
    private static string[] Texts(string script) =>
        SqlBatchSplitter.Split(script).Select(b => b.Text).ToArray();

    [Fact]
    public void ASimpleGoSeparatesTwoBatches()
    {
        Assert.Equal(new[] { "SELECT 1;", "SELECT 2;" }, Texts("SELECT 1;\nGO\nSELECT 2;"));
    }

    [Theory]
    [InlineData("go")]
    [InlineData("Go")]
    [InlineData("  GO  ")]
    [InlineData("\tgO\t")]
    public void GoIsCaseInsensitiveAndTakesSurroundingWhitespace(string goLine)
    {
        Assert.Equal(new[] { "SELECT 1", "SELECT 2" }, Texts($"SELECT 1\n{goLine}\nSELECT 2"));
    }

    [Fact]
    public void AGoCountRepeatsTheBatchBeforeIt()
    {
        var batches = SqlBatchSplitter.Split("INSERT t VALUES (1)\nGO 5\nSELECT 1");

        Assert.Equal(2, batches.Count);
        Assert.Equal(5, batches[0].Repeat);
        Assert.Equal(1, batches[1].Repeat);
    }

    [Fact]
    public void GoWithZeroRunsNothing()
    {
        Assert.Equal(new[] { "SELECT 2" }, Texts("SELECT 1\nGO 0\nSELECT 2"));
    }

    [Theory]
    [InlineData("GO -- done")]
    [InlineData("GO 3 -- three times")]
    [InlineData("GO--done")]
    public void ATrailingLineCommentDoesNotStopAGoLine(string goLine)
    {
        var batches = SqlBatchSplitter.Split($"SELECT 1\n{goLine}\nSELECT 2");

        Assert.Equal(new[] { "SELECT 1", "SELECT 2" }, batches.Select(b => b.Text));
    }

    [Theory]
    [InlineData("GOTO label")]
    [InlineData("GO SELECT 1")]
    [InlineData("GO 5 SELECT 1")]
    [InlineData("SELECT 1 GO")]
    [InlineData("GO;")]
    public void AGoThatSharesItsLineWithOtherTextIsNotASeparator(string line)
    {
        var script = $"SELECT 0\n{line}\nSELECT 2";

        Assert.Single(SqlBatchSplitter.Split(script));
    }

    [Fact]
    public void AGoLineInsideABlockCommentIsText()
    {
        var script = "SELECT 1 /* a note\nGO\nmore note */\nGO\nSELECT 2";

        var batches = Texts(script);

        Assert.Equal(2, batches.Length);
        Assert.Contains("more note", batches[0]);
        Assert.Equal("SELECT 2", batches[1]);
    }

    [Fact]
    public void BlockCommentsNest()
    {
        var script = "/* outer /* inner */\nGO\n still comment */\nSELECT 1";

        Assert.Single(SqlBatchSplitter.Split(script));
    }

    [Fact]
    public void AGoLineInsideAStringLiteralIsText()
    {
        var script = "SELECT 'one\nGO\ntwo'\nGO\nSELECT 2";

        var batches = Texts(script);

        Assert.Equal(2, batches.Length);
        Assert.Equal("SELECT 'one\nGO\ntwo'", batches[0]);
    }

    [Fact]
    public void ADoubledQuoteDoesNotEndTheString()
    {
        var script = "SELECT 'it''s\nGO\nstill a string'\nGO\nSELECT 2";

        Assert.Equal(2, Texts(script).Length);
    }

    [Fact]
    public void AGoLineInsideAQuotedOrBracketedIdentifierIsText()
    {
        Assert.Single(SqlBatchSplitter.Split("SELECT 1 AS [a\nGO\nb]"));
        Assert.Single(SqlBatchSplitter.Split("SELECT 1 AS \"a\nGO\nb\""));
    }

    [Fact]
    public void AQuoteInsideALineCommentDoesNotOpenAString()
    {
        var script = "SELECT 1 -- it's here\nGO\nSELECT 2";

        Assert.Equal(new[] { "SELECT 1 -- it's here", "SELECT 2" }, Texts(script));
    }

    [Fact]
    public void ALineCommentThatLooksLikeBlockCommentOpenDoesNotOpenOne()
    {
        var script = "SELECT 1 -- /*\nGO\nSELECT 2";

        Assert.Equal(2, Texts(script).Length);
    }

    [Fact]
    public void AScriptThatEndsWithGoAndNoNewlineHasNoTrailingBatch()
    {
        Assert.Equal(new[] { "SELECT 1" }, Texts("SELECT 1\nGO"));
    }

    [Fact]
    public void AScriptWithNoTrailingNewlineKeepsItsLastBatch()
    {
        Assert.Equal(new[] { "SELECT 1", "SELECT 2" }, Texts("SELECT 1\nGO\nSELECT 2"));
    }

    [Fact]
    public void CrLfLineEndingsSplitTheSameAsLf()
    {
        var batches = SqlBatchSplitter.Split("SELECT 1\r\nGO\r\nSELECT 2\r\nGO 2\r\nSELECT 3\r\n");

        Assert.Equal(new[] { "SELECT 1", "SELECT 2", "SELECT 3" }, batches.Select(b => b.Text));
        Assert.Equal(new[] { 1, 2, 1 }, batches.Select(b => b.Repeat));
        Assert.Equal(new[] { 1, 3, 5 }, batches.Select(b => b.StartLine));
    }

    [Fact]
    public void EmptyBatchesAreSkipped()
    {
        Assert.Equal(new[] { "SELECT 1", "SELECT 2" },
            Texts("GO\n\nGO\nSELECT 1\nGO\n   \nGO\nGO\nSELECT 2\nGO\n"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n  ")]
    [InlineData("GO")]
    [InlineData("GO\nGO 3\n")]
    public void TextWithNothingToRunHasNoBatches(string script)
    {
        Assert.Empty(SqlBatchSplitter.Split(script));
    }

    [Fact]
    public void ATextWithoutGoIsOneBatchUnchanged()
    {
        var script = "SELECT 1;\nSELECT 2;";

        Assert.Equal(new[] { script }, Texts(script));
    }

    [Fact]
    public void ABatchReportsItsFirstLineForAFailureMessage()
    {
        var batches = SqlBatchSplitter.Split("SELECT 1\nGO\n\n   \n  SELECT * FROM missing_table\nWHERE 1 = 1");

        Assert.Equal("SELECT * FROM missing_table", batches[1].FirstLine);
        Assert.Equal(5, batches[1].StartLine);

        var ex = new BatchExecutionException(2, 2, batches[1], new System.InvalidOperationException("Invalid object name"));
        Assert.Contains("Batch 2 of 2", ex.Message);
        Assert.Contains("SELECT * FROM missing_table", ex.Message);
        Assert.Contains("Invalid object name", ex.Message);
    }

    /// <summary>
    /// The capture executors are the one place every path goes through: the app's Execute and
    /// estimated plan, a selection, Execute from Cursor, Run Repro, and the CLI. What they
    /// would send is pinned here without a server.
    /// </summary>
    [Fact]
    public void TheActualPlanExecutorSendsNoGoAndKeepsSessionStateInOrder()
    {
        var scripts = ActualPlanExecutor.BuildBatchScripts(
            "SELECT 1\nGO\nUSE other\nGO 2\nSELECT 3",
            databaseName: "mydb", planXml: null, isolationLevel: null, isAzureSqlDb: false,
            out var sessionSettings);

        Assert.Equal(3, scripts.Count);
        Assert.Equal(new[] { 1, 2, 1 }, scripts.Select(s => s.Batch.Repeat));

        /* The database is set once, before the first batch, not inside it. */
        Assert.Contains("USE [mydb];", sessionSettings);
        Assert.Equal("SELECT 1", scripts[0].Script);

        /* Later batches run as written: no header, so a USE in the script is not undone. */
        Assert.Equal("USE other", scripts[1].Script);
        Assert.Equal("SELECT 3", scripts[2].Script);

        Assert.DoesNotContain(scripts, s => s.Script.Split('\n').Any(l => l.Trim().Equals("GO", System.StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void TheActualPlanExecutorHasNothingToRunForAScriptOfOnlyGo()
    {
        Assert.Empty(ActualPlanExecutor.BuildBatchScripts(
            "GO\nGO", "mydb", null, null, false, out _));
    }

    /// <summary>A doubled closing character is part of the name or string, for all three kinds (#1056).</summary>
    [Theory]
    [InlineData("SELECT 1 AS [Manager]]'s total];")]
    [InlineData("SELECT 1 AS [a]]];")]
    [InlineData("SELECT 1 AS [a]]--b];")]
    [InlineData("SELECT 1 AS \"a\"\"'b\";")]
    [InlineData("SELECT 'a''[b';")]
    [InlineData("SELECT '''';")]
    public void AnEscapedClosingCharacterDoesNotHideTheGoAfterIt(string first)
    {
        Assert.Equal(new[] { first, "SELECT 2;" },
            SqlBatchSplitter.Split(first + "\nGO\nSELECT 2;").Select(b => b.Text));
    }

    [Fact]
    public void AGoLineInsideANameWithAnEscapedBracketIsText()
    {
        Assert.Single(SqlBatchSplitter.Split("SELECT 1 AS [a]]\nGO\nb];"));
    }

    [Fact]
    public void ExecuteCurrentBatchUsesTheSplitter()
    {
        HeadlessUi.Run(() =>
        {
            var text = "SELECT 1\nGO 3\n/* x\nGO\n*/ SELECT 2\nGO\nSELECT 3";

            Assert.Equal("SELECT 1\nGO 3", QuerySessionControl.CurrentBatchAt(text, 2));
            Assert.Equal("SELECT 1\nGO 3", QuerySessionControl.CurrentBatchAt(text, text.IndexOf("GO 3") + 1));
            Assert.Equal("/* x\nGO\n*/ SELECT 2", QuerySessionControl.CurrentBatchAt(text, text.IndexOf("x\n") + 1));
            Assert.Equal("/* x\nGO\n*/ SELECT 2", QuerySessionControl.CurrentBatchAt(text, text.IndexOf("SELECT 2")));
            Assert.Equal("SELECT 3", QuerySessionControl.CurrentBatchAt(text, text.Length));
            Assert.Null(QuerySessionControl.CurrentBatchAt("GO", 0));
        });
    }

    /// <summary>
    /// #829: the offset just past a GO line is also the first offset of the next batch. A caret
    /// there is in the next batch, so "Execute current batch" must not run the one above.
    /// </summary>
    [Theory]
    [InlineData("\n", "GO")]
    [InlineData("\r\n", "GO")]
    [InlineData("\n", "GO 5")]
    [InlineData("\r\n", "GO 5")]
    public void ACaretBelongsToOneBatchOnly(string nl, string go)
    {
        HeadlessUi.Run(() =>
        {
            var text = string.Join(nl, "DELETE dbo.T", go, "SELECT 1");
            var goLine = text.IndexOf(go, System.StringComparison.Ordinal);
            var select = text.IndexOf("SELECT 1", System.StringComparison.Ordinal);
            /* A repeat count goes with its batch. */
            string Batch(string body, string blank = "") => go == "GO" ? body : body + nl + blank + go;

            Assert.Equal("SELECT 1", QuerySessionControl.CurrentBatchAt(text, select));
            Assert.Equal("SELECT 1", QuerySessionControl.CurrentBatchAt(text, text.Length));

            Assert.Equal(Batch("DELETE dbo.T"), QuerySessionControl.CurrentBatchAt(text, 0));
            Assert.Equal(Batch("DELETE dbo.T"), QuerySessionControl.CurrentBatchAt(text, goLine));
            Assert.Equal(Batch("DELETE dbo.T"), QuerySessionControl.CurrentBatchAt(text, goLine + go.Length));

            /* An empty line above GO is still the batch above; one below GO is the next. */
            var spaced = string.Join(nl, "DELETE dbo.T", "", go, "", "SELECT 1");
            var above = "DELETE dbo.T".Length + nl.Length;
            var below = spaced.IndexOf(go, System.StringComparison.Ordinal) + go.Length + nl.Length;

            Assert.Equal(Batch("DELETE dbo.T", nl), QuerySessionControl.CurrentBatchAt(spaced, above));
            Assert.Equal("SELECT 1", QuerySessionControl.CurrentBatchAt(spaced, below));
            Assert.Equal("SELECT 1", QuerySessionControl.CurrentBatchAt(spaced, below + nl.Length));

            /* A GO on the last line: the end of the text is on that line. */
            var closed = string.Join(nl, "SELECT 1", go, "SELECT 2", go);
            Assert.Equal(Batch("SELECT 2"), QuerySessionControl.CurrentBatchAt(closed, closed.Length));
            Assert.Null(QuerySessionControl.CurrentBatchAt(closed + nl, closed.Length + nl.Length));
        });
    }

    /// <summary>
    /// #829: where the caret's own stretch has nothing to run, no neighbour runs in its place.
    /// </summary>
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ACaretWithNothingToRunDoesNotRunANeighbour(string nl)
    {
        HeadlessUi.Run(() =>
        {
            var skipped = string.Join(nl, "SELECT 1", "GO", "SELECT 2", "GO 0", "DELETE dbo.T");
            Assert.Null(QuerySessionControl.CurrentBatchAt(skipped, skipped.IndexOf("SELECT 2", System.StringComparison.Ordinal)));
            Assert.Null(QuerySessionControl.CurrentBatchAt(skipped, skipped.IndexOf("GO 0", System.StringComparison.Ordinal)));
            Assert.Equal("DELETE dbo.T", QuerySessionControl.CurrentBatchAt(skipped, skipped.Length));

            var doubled = string.Join(nl, "SELECT 1", "GO", "GO", "DELETE dbo.T");
            var secondGo = doubled.LastIndexOf("GO", System.StringComparison.Ordinal);
            Assert.Equal("SELECT 1", QuerySessionControl.CurrentBatchAt(doubled, secondGo - nl.Length));
            Assert.Null(QuerySessionControl.CurrentBatchAt(doubled, secondGo));
            Assert.Equal("DELETE dbo.T", QuerySessionControl.CurrentBatchAt(doubled, secondGo + 2 + nl.Length));

            var last = string.Join(nl, "DELETE dbo.T", "GO", "SELECT 2", "GO 0", "");
            Assert.Null(QuerySessionControl.CurrentBatchAt(last, last.Length));

            Assert.Null(QuerySessionControl.CurrentBatchAt(nl, 0));
        });
    }

    /// <summary>
    /// Format runs on a background task, then replaces the whole document. Text typed in the
    /// meantime must not be overwritten by the formatted copy of what was there before.
    /// </summary>
    [Fact]
    public void FormatDoesNotOverwriteTextTypedWhileItRan()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            window.NewQuery_Click(window, new Avalonia.Interactivity.RoutedEventArgs());
            var session = window.FindControl<TabControl>("MainTabControl")!.Items
                .OfType<TabItem>()
                .Select(tab => tab.Content)
                .OfType<QuerySessionControl>()
                .Last();

            session.QueryEditor.Text = "select 1";
            var snapshot = session.QueryEditor.Text;

            session.QueryEditor.Text = "select 1 -- typed while formatting";
            Assert.False(session.ApplyFormattedText(snapshot, "SELECT 1;"));
            Assert.Equal("select 1 -- typed while formatting", session.QueryEditor.Text);
            Assert.Contains("skipped", session.FindControl<TextBlock>("StatusText")!.Text);

            Assert.True(session.ApplyFormattedText(session.QueryEditor.Text, "SELECT 1; -- typed while formatting"));
            Assert.Equal("SELECT 1; -- typed while formatting", session.QueryEditor.Text);
            Assert.Equal("Formatted", session.FindControl<TextBlock>("StatusText")!.Text);
        });
    }
}
