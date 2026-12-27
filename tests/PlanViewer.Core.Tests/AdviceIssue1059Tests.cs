using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using AvaloniaEdit;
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

    /// <summary>A wait is the cause only when the waits are a real part of the run, which has DOP times as much thread time.</summary>
    [Theory]
    [InlineData(500, 1000, 1, true)]
    [InlineData(500, 1000, 0, true)]
    [InlineData(500, 1000, 8, false)]
    [InlineData(4000, 1000, 8, true)]
    // The figures of two plans that spent their time on CPU.
    [InlineData(25, 692, 8, false)]
    [InlineData(698, 42369, 1, false)]
    public void AWaitIsTheCauseOnlyWhenTheRunWaitedForLong(long waitMs, long elapsedMs, int dop, bool named)
    {
        var stmt = Waited(("LATCH_EX", waitMs));
        stmt.DegreeOfParallelism = dop;
        stmt.QueryTime = new QueryTimeResult { ElapsedTimeMs = elapsedMs, CpuTimeMs = elapsedMs * Math.Max(1, dop) };

        Assert.Equal(named, CardTexts(stmt).Any(t => t.Contains("LATCH_EX bound (", StringComparison.Ordinal)));
    }

    /// <summary>One thread that waits for the whole run is only 100/DOP percent of it.</summary>
    [Theory]
    [InlineData(1000, 1050, 16, 100, "LATCH_EX")]
    [InlineData(500, 1050, 16, 100, null)]
    // The other threads were busy all the time, so the one that waited is not what the run was for.
    [InlineData(1000, 1050, 16, 15000, "CPU")]
    public void OneThreadThatWaitedForTheWholeRunIsNamedAtAnyDop(long waitMs, long elapsedMs, int dop, long cpuMs, string? cause)
    {
        var stmt = Waited(("LATCH_EX", waitMs));
        stmt.DegreeOfParallelism = dop;
        stmt.QueryTime = new QueryTimeResult { ElapsedTimeMs = elapsedMs, CpuTimeMs = cpuMs };

        Assert.Equal(cause, BoundBy(stmt));
    }

    /// <summary>A query on CPU hardly waits, so CPU is read from the CPU time, and external waits are not CPU.</summary>
    [Theory]
    [InlineData(1000, 800, 0, 1, "CPU")]
    [InlineData(1000, 790, 0, 1, null)]
    [InlineData(1000, 850, 60, 1, null)]
    [InlineData(1000, 1000, 0, 8, null)]
    [InlineData(1000, 6400, 0, 8, "CPU")]
    public void CpuIsNamedFromTheCpuTimeWhenTheWaitsAreShort(long elapsedMs, long cpuMs, long externalMs, int dop, string? cause)
    {
        var stmt = Waited(("LATCH_EX", 5));
        stmt.DegreeOfParallelism = dop;
        stmt.QueryTime = new QueryTimeResult { ElapsedTimeMs = elapsedMs, CpuTimeMs = cpuMs, ExternalWaitMs = externalMs };

        Assert.Equal(cause, BoundBy(stmt));
    }

    /// <summary>The first five are serial. The sixth ran at DOP 8, and so did the last, on one thread at a time.</summary>
    [Theory]
    [InlineData("lazy_spool_plan.sqlplan", "CPU", "41,834")]
    [InlineData("many_to_many_merge_plan.sqlplan", "CPU", "42,125")]
    [InlineData("top_above_scan_plan.sqlplan", "CPU", "5,119")]
    [InlineData("mismatched_data_type_plan.sqlplan", "CPU", "4,678")]
    [InlineData("udf_plan.sqlplan", "CPU", "2,899")]
    [InlineData("slow-multi-seek.sqlplan", "CPU", "151,188")]
    [InlineData("serially-parallel.sqlplan", "parallelism", "17,201")]
    public void APlansHeadlineSaysWhatTheRunSpentItsTimeOn(string file, string cause, string ms)
    {
        var stmt = Assert.Single(ResultMapper.Map(PlanTestHelper.LoadAndAnalyze(file), "file").Statements, s => s.QueryTime != null);

        Assert.Equal(cause, BoundBy(stmt));
        Assert.Contains(CardTexts(stmt), t => t.StartsWith($"{cause} bound ({ms.Replace(",", NumberFormatInfo.CurrentInfo.NumberGroupSeparator)}ms", StringComparison.Ordinal));
    }

    /// <summary>What the headline says the run was bound by, or null when there is no such line.</summary>
    private static string? BoundBy(StatementResult stmt)
    {
        var line = CardTexts(stmt).SingleOrDefault(t => t.Contains(" bound (", StringComparison.Ordinal));
        return line?[..line.IndexOf(" bound (", StringComparison.Ordinal)];
    }

    [Fact]
    public void WithNoRunTimeTheLargestWaitIsNamedButNotAsTheCause()
    {
        var texts = CardTexts(Waited(("LATCH_EX", 80), ("SOS_SCHEDULER_YIELD", 20)));

        // The named wait's own time comes before the total.
        Assert.Contains(texts, t => t.StartsWith("Largest wait: LATCH_EX", StringComparison.Ordinal)
            && t.IndexOf("80ms", StringComparison.Ordinal) is > 0 and var own && own < t.IndexOf("100ms", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains(" bound (", StringComparison.Ordinal));
    }

    private static string Headline(params (string Type, long Ms)[] waits)
    {
        var stmt = Waited(waits);
        stmt.QueryTime = new QueryTimeResult { ElapsedTimeMs = 100, CpuTimeMs = 10 };
        return Assert.Single(CardTexts(stmt), t => t.Contains(" bound ("));
    }

    private static StatementResult Waited(params (string Type, long Ms)[] waits)
    {
        var stmt = new StatementResult { StatementText = "SELECT 1;" };
        stmt.WaitStats.AddRange(waits.Select(w => new WaitStatResult { WaitType = w.Type, WaitTimeMs = w.Ms }));
        return stmt;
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

    /// <summary>The kind is read from the parser's message, so a parsed plan has to be recognized too.</summary>
    [Theory]
    [InlineData("Excessive Grant", false)]
    [InlineData("Grant Increase", true)]
    public void AParsedGrantWarningIsRecognized(string kind, bool listed)
    {
        var plan = ShowPlanParser.Parse(
            "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.564\" Build=\"16.0.4135.4\">" +
            "<BatchSequence><Batch><Statements>" +
            "<StmtSimple StatementText=\"SELECT 1\" StatementId=\"1\" StatementCompId=\"1\" StatementType=\"SELECT\">" +
            "<QueryPlan DegreeOfParallelism=\"1\">" +
            $"<Warnings><MemoryGrantWarning GrantWarningKind=\"{kind}\" RequestedMemory=\"2097152\" GrantedMemory=\"2097152\" MaxUsedMemory=\"1024\" /></Warnings>" +
            "<MemoryGrantInfo RequestedMemory=\"2097152\" GrantedMemory=\"2097152\" MaxUsedMemory=\"1024\" />" +
            "<RelOp NodeId=\"0\" PhysicalOp=\"Clustered Index Scan\" LogicalOp=\"Clustered Index Scan\" EstimateRows=\"10\" EstimatedTotalSubtreeCost=\"0.005\" />" +
            "</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>");
        PlanAnalyzer.Analyze(plan);
        var stmt = Assert.Single(ResultMapper.Map(plan, "file").Statements);

        Assert.Contains(stmt.Warnings, w => w.Type == "Memory Grant");
        Assert.Contains(stmt.WarningsToList(), w => w.Type == Excessive);
        Assert.Equal(listed, stmt.WarningsToList().Any(w => w.Type == "Memory Grant"));
    }

    // ── Parameters ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("(4)", "(2)", false, "= compiled (4), runtime (2)")]
    [InlineData("(4)", "(4)", false, "= (4)")]
    [InlineData("(4)", null, false, "= (4)")]
    [InlineData(null, "(2)", false, "= runtime (2)")]
    [InlineData(null, "(2)", true, "= compiled UNKNOWN, runtime (2)")]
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

    /// <summary>With only a caret nothing can be overwritten, so what is typed meanwhile does not cancel the paste.</summary>
    [Theory]
    [InlineData(false, "a!pastedb")]
    [InlineData(true, "a!b")]
    public void APasteAtACaretGoesWhereTheCaretIsNow(bool selectMeanwhile, string left)
    {
        HeadlessUi.Run(() =>
        {
            var box = new TextBox { Text = "ab", CaretIndex = 1 };
            var clipboard = new TaskCompletionSource<string?>();

            var paste = TextBoxClipboardGuard.PasteAsync(box, _ => clipboard.Task);
            box.SelectedText = "!";
            box.CaretIndex = 2;
            if (selectMeanwhile)
            {
                box.SelectionStart = 0;
                box.SelectionEnd = 2;
            }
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

    // ── Cut and Paste by key in the query editor ──────────────────────────

    [Theory]
    [InlineData(PhysicalKey.X, RawInputModifiers.Control)]
    [InlineData(PhysicalKey.Delete, RawInputModifiers.Shift)]
    public void ACutByKeyWaitsForTheClipboard(PhysicalKey key, RawInputModifiers modifiers)
    {
        // The clipboard fails, then takes the text, then takes it after the user has typed.
        Assert.Equal("first text", CutByKey(key, modifiers, copied: false, typeMeanwhile: false));
        Assert.Equal(" text", CutByKey(key, modifiers, copied: true, typeMeanwhile: false));
        Assert.Equal("!first text", CutByKey(key, modifiers, copied: true, typeMeanwhile: true));
    }

    private static string CutByKey(PhysicalKey key, RawInputModifiers modifiers, bool copied, bool typeMeanwhile)
    {
        var left = "";
        WithEditor("first text", (window, session) =>
        {
            var editor = session.QueryEditor;
            var clipboard = new TaskCompletionSource<bool>();
            string? written = null;
            session.WriteClipboard = (_, text) => { written = text; return clipboard.Task; };
            editor.Select(0, 5);

            window.KeyPressQwerty(key, modifiers);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("first text", editor.Text);
            if (typeMeanwhile)
                editor.Document.Insert(0, "!");
            clipboard.SetResult(copied);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("first", written);
            left = editor.Text;
        });
        return left;
    }

    [Theory]
    [InlineData(PhysicalKey.C, RawInputModifiers.Control)]
    [InlineData(PhysicalKey.Insert, RawInputModifiers.Control)]
    public void ACopyByKeyTakesTheSelectionOrTheWholeLine(PhysicalKey key, RawInputModifiers modifiers)
    {
        WithEditor("a\nb\nc", (window, session) =>
        {
            string? written = null;
            session.WriteClipboard = (_, text) => { written = text; return Task.FromResult(true); };

            session.QueryEditor.Select(0, 1);
            window.KeyPressQwerty(key, modifiers);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("a", written);

            session.QueryEditor.Select(3, 0);
            window.KeyPressQwerty(key, modifiers);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("b" + Environment.NewLine, written);
            Assert.Equal("a\nb\nc", session.QueryEditor.Text);
        });
    }

    [Theory]
    [InlineData(true, "a\nc")]
    [InlineData(false, "a\nb\nc")]
    public void ACutByKeyWithNoSelectionTakesTheWholeLine(bool copied, string left)
    {
        WithEditor("a\nb\nc", (window, session) =>
        {
            string? written = null;
            session.WriteClipboard = (_, text) => { written = text; return Task.FromResult(copied); };
            session.QueryEditor.CaretOffset = 3;

            window.KeyPressQwerty(PhysicalKey.X, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("b" + Environment.NewLine, written);
            Assert.Equal(left, session.QueryEditor.Text);
        });
    }

    [Theory]
    [InlineData(PhysicalKey.V, RawInputModifiers.Control)]
    [InlineData(PhysicalKey.Insert, RawInputModifiers.Shift)]
    public void APasteByKeyReplacesOnlyTheSelectionItWasGivenOn(PhysicalKey key, RawInputModifiers modifiers)
    {
        Assert.Equal("pasted text", PasteByKey(key, modifiers, e => e.Select(0, 5), _ => { }));
        Assert.Equal("first text", PasteByKey(key, modifiers, e => e.Select(0, 5), e => e.Select(6, 4)));
        Assert.Equal("!first text", PasteByKey(key, modifiers, e => e.Select(0, 5), e => e.Document.Insert(0, "!")));
        // With only a caret there is nothing to overwrite, so the paste goes where the caret is now.
        Assert.Equal("!pastedfirst text", PasteByKey(key, modifiers, e => e.CaretOffset = 0, e => e.Document.Insert(0, "!")));
        Assert.Equal("first text", PasteByKey(key, modifiers, e => e.CaretOffset = 0, e => e.Select(0, 5)));
    }

    private static string PasteByKey(
        PhysicalKey key, RawInputModifiers modifiers, Action<TextEditor> before, Action<TextEditor> meanwhile)
    {
        var left = "";
        WithEditor("first text", (window, session) =>
        {
            var clipboard = new TaskCompletionSource<string?>();
            session.ReadClipboard = _ => clipboard.Task;
            before(session.QueryEditor);

            window.KeyPressQwerty(key, modifiers);
            Dispatcher.UIThread.RunJobs();
            meanwhile(session.QueryEditor);
            clipboard.SetResult("pasted");
            Dispatcher.UIThread.RunJobs();

            left = session.QueryEditor.Text;
        });
        return left;
    }

    [Fact]
    public void APasteTakesTheLineBreaksOfTheScript()
    {
        WithEditor("a\nb", (window, session) =>
        {
            session.ReadClipboard = _ => Task.FromResult<string?>("x\r\ny");
            session.QueryEditor.CaretOffset = 0;

            window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("x\nya\nb", session.QueryEditor.Text);
        });
    }

    private static void WithEditor(string text, Action<Window, QuerySessionControl> test)
    {
        HeadlessUi.Run(() =>
        {
            var session = new QuerySessionControl(new InMemoryCredentialService(), new ConnectionStore());
            var window = new Window { Content = session, Width = 1280, Height = 800 };
            window.Show();
            try
            {
                session.QueryEditor.Text = text;
                Dispatcher.UIThread.RunJobs();
                session.QueryEditor.TextArea.Focus();
                test(window, session);
            }
            finally
            {
                window.Close();
            }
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
