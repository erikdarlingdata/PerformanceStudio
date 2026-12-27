using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1059: the wait headline, the memory grant findings and the parameters in Human Advice and the
/// text report, and a Cut or Paste that has to wait for the clipboard.
/// </summary>
public class AdviceIssue1059Tests
{
    // ── Wait headline ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("log I/O + CPU", "WRITELOG", 60, "SOS_SCHEDULER_YIELD", 40)]
    [InlineData("log I/O + CPU", "LOGBUFFER", 60, "SOS_SCHEDULER_YIELD", 40)]
    [InlineData("I/O + log I/O", "PAGEIOLATCH_SH", 60, "WRITELOG", 40)]
    [InlineData("I/O + parallelism", "WRITE_COMPLETION", 60, "CXROWSET_SYNC", 40)]
    [InlineData("ASYNC_NETWORK_IO + lock contention", "ASYNC_NETWORK_IO", 65, "LCK_M_X", 35)]
    [InlineData("LATCH_EX", "LATCH_EX", 80, "SOS_SCHEDULER_YIELD", 20)]
    public void TheHeadlineNamesEveryLargeWait(string expected, string first, int firstMs, string second, int secondMs)
    {
        Assert.StartsWith(expected + " bound", Headline((first, firstMs), (second, secondMs)));
    }

    [Fact]
    public void ReadsAndLogWritesThatAreOnlyLargeTogetherAreIo()
    {
        Assert.StartsWith("CPU + I/O bound",
            Headline(("SOS_SCHEDULER_YIELD", 45), ("PAGEIOLATCH_SH", 20), ("WRITELOG", 20), ("LCK_M_S", 15)));
    }

    private static string Headline(params (string Type, long Ms)[] waits)
    {
        var stmt = new StatementResult { StatementText = "SELECT 1;" };
        stmt.WaitStats.AddRange(waits.Select(w => new WaitStatResult { WaitType = w.Type, WaitTimeMs = w.Ms }));
        return Assert.Single(CardTexts(stmt), t => t.Contains(" bound ("));
    }

    // ── Memory grant findings ─────────────────────────────────────────────

    private const string Excessive = "Excessive Memory Grant";
    private const string Large = "Large Memory Grant";

    /// <summary>The card and the report list SQL Server's warning in the same cases.</summary>
    [Theory]
    // Ours says the same grant and the same use.
    [InlineData("Excessive Grant", false, Excessive, false, false)]
    // Ours says less, or something else.
    [InlineData("Excessive Grant", false, Large, false, true)]
    [InlineData("Grant Increase", false, Excessive, false, true)]
    [InlineData("Used More Than Granted", false, Large, false, true)]
    // A suppressed finding hides nothing, and is not hidden.
    [InlineData("Excessive Grant", false, Excessive, true, true)]
    [InlineData("Excessive Grant", true, Excessive, false, true)]
    [InlineData("Excessive Grant", true, Excessive, true, true)]
    public void SqlServersGrantWarningIsLeftOutOnlyWhenOursSaysTheSame(
        string kind, bool engineSuppressed, string ours, bool oursSuppressed, bool listed)
    {
        var stmt = new StatementResult { StatementText = "SELECT 1;" };
        stmt.Warnings.Add(new WarningResult
        {
            Type = "Memory Grant", Severity = "Warning", Source = nameof(PlanWarningSource.SqlServer),
            Message = kind + ": Granted 2,048 MB, Used 10 MB",
            IsSuppressed = engineSuppressed, SuppressionReason = engineSuppressed ? "engine reason" : null
        });
        stmt.Warnings.Add(new WarningResult
        {
            Type = ours, Severity = "Warning", Rule = 9, Message = "Our finding.",
            IsSuppressed = oursSuppressed, SuppressionReason = oursSuppressed ? "our reason" : null
        });

        var report = TextFormatter.Format(Result(stmt));
        var card = CardTexts(stmt);

        Assert.Equal(listed, report.Contains(kind + ":", StringComparison.Ordinal));
        Assert.Equal(listed, card.Any(t => t.Contains(kind + ":", StringComparison.Ordinal)));
        Assert.Equal(engineSuppressed, report.Contains("[suppressed: engine reason]", StringComparison.Ordinal));
        Assert.Equal(oursSuppressed, report.Contains("[suppressed: our reason]", StringComparison.Ordinal));

        var live = (engineSuppressed || !listed ? 0 : 1) + (oursSuppressed ? 0 : 1);
        if (live == 0)
            Assert.Contains("nothing flagged", card);
        else
            Assert.Contains(live == 1 ? "1 warning" : $"{live} warnings", card);
    }

    // ── Parameters ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("(4)", "(2)", false, "= compiled (4), runtime (2)")]
    [InlineData("(4)", "(4)", false, "= (4)")]
    [InlineData("(4)", null, false, "= (4)")]
    [InlineData(null, "(2)", false, "= (2)")]
    [InlineData(null, "(2)", true, "= (2)")]
    [InlineData(null, null, false, "= ?")]
    [InlineData(null, null, true, "= UNKNOWN")]
    public void TheCardShowsAParametersValuesAsTheReportDoes(string? compiled, string? runtime, bool unknown, string expected)
    {
        var stmt = new StatementResult { StatementText = "SELECT 1;" };
        stmt.Parameters.Add(new ParameterResult
        {
            Name = "@p", DataType = "int", CompiledValue = compiled, RuntimeValue = runtime, OptimizeForUnknown = unknown
        });

        Assert.Contains("@p int " + expected, CardTexts(stmt));
        Assert.Contains("  @p int " + expected + "\n", TextFormatter.Format(Result(stmt)).Replace("\r\n", "\n"));
    }

    // ── Cut and Paste in a text box ───────────────────────────────────────

    [Theory]
    [InlineData(true, "later", " text")]
    [InlineData(false, "later", "first text")]
    [InlineData(true, "select", "first text")]
    [InlineData(true, "type", "first text!")]
    public void ACutDeletesOnlyTheTextItCopied(bool copied, string meanwhile, string left)
    {
        HeadlessUi.Run(() =>
        {
            var box = new TextBox { Text = "first text", SelectionStart = 0, SelectionEnd = 5 };
            var clipboard = new TaskCompletionSource<bool>();
            string? written = null;

            var cut = TextBoxClipboardGuard.CutAsync(box, (_, text) => { written = text; return clipboard.Task; });
            Assert.Equal("first text", box.Text);
            ChangeMeanwhile(box, meanwhile);
            clipboard.SetResult(copied);
            Finish(cut);

            Assert.Equal("first", written);
            Assert.Equal(left, box.Text);
        });
    }

    [Theory]
    [InlineData("later", "pasted text")]
    [InlineData("select", "first text")]
    [InlineData("type", "first text!")]
    public void APasteReplacesOnlyTheSelectionItWasGivenOn(string meanwhile, string left)
    {
        HeadlessUi.Run(() =>
        {
            var box = new TextBox { Text = "first text", SelectionStart = 0, SelectionEnd = 5 };
            var clipboard = new TaskCompletionSource<string?>();

            var paste = TextBoxClipboardGuard.PasteAsync(box, _ => clipboard.Task);
            ChangeMeanwhile(box, meanwhile);
            clipboard.SetResult("pasted");
            Finish(paste);

            Assert.Equal(left, box.Text);
        });
    }

    private static void ChangeMeanwhile(TextBox box, string what)
    {
        if (what == "select")
        {
            box.SelectionStart = 6;
            box.SelectionEnd = 10;
        }
        else if (what == "type")
        {
            box.Text += "!";
        }
    }

    // ── Cut and Paste in the query editor's menu ──────────────────────────

    [Theory]
    [InlineData("Cut", "later", " text")]
    [InlineData("Cut", "select", "first text")]
    [InlineData("Cut", "type", "!first text")]
    [InlineData("Paste", "later", "pasted text")]
    [InlineData("Paste", "select", "first text")]
    [InlineData("Paste", "type", "!first text")]
    public void TheEditorsMenuChangesOnlyTheSelectionItWasGivenOn(string command, string meanwhile, string left)
    {
        HeadlessUi.Run(() =>
        {
            var session = new QuerySessionControl(new InMemoryCredentialService(), new ConnectionStore());
            var editor = session.QueryEditor;
            editor.Text = "first text";
            editor.Select(0, 5);
            var written = new TaskCompletionSource<bool>();
            var read = new TaskCompletionSource<string?>();
            session.WriteClipboard = (_, _) => written.Task;
            session.ReadClipboard = _ => read.Task;

            editor.TextArea.ContextMenu!.Items.OfType<MenuItem>().Single(i => i.Header as string == command)
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if (meanwhile == "select")
                editor.Select(6, 4);
            else if (meanwhile == "type")
                editor.Document.Insert(0, "!");
            written.SetResult(true);
            read.SetResult("pasted");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(left, editor.Text);
        });
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static void Finish(Task task)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.True(task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static AnalysisResult Result(StatementResult stmt)
    {
        var result = new AnalysisResult { Summary = new AnalysisSummary { TotalStatements = 1 } };
        result.Statements.Add(stmt);
        return result;
    }

    private static List<string> CardTexts(StatementResult stmt)
    {
        var texts = new List<string>();
        HeadlessUi.Run(() => texts.AddRange(
            AdviceContentBuilder.BuildCards(Result(stmt), null).GetLogicalDescendants().OfType<SelectableTextBlock>()
                .Select(b => b.Inlines?.Count > 0 ? b.Inlines.Text ?? "" : b.Text ?? "")));
        return texts;
    }
}
