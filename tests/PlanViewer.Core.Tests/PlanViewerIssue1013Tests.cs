using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1013: the Parameters card (a cut runtime value, OPTIMIZE FOR (@p UNKNOWN), assignment targets), the wait colours,
/// a pan that misses its release, the minimap's branch areas and text cut through an emoji.
/// </summary>
public class PlanViewerIssue1013Tests
{
    private const string Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    // ---- the Parameters card: a runtime value that differs from the compiled one -----------

    [Fact]
    public void ADifferingRuntimeValue_CanBeReadInTheTooltip()
    {
        const string runtime = "N'a runtime value that is far too long for its column'";
        var parameters = Parameter("@p", "nvarchar(100)", compiled: "N'x'", runtime: runtime);

        WithViewer(Plan("SELECT c FROM t WHERE c = @p", parameters), (viewer, _) =>
        {
            var grid = Card(viewer).Children.OfType<Grid>().Single();
            var cell = grid.Children.OfType<TextBlock>().Single(t => t.Text == runtime);
            var tip = Assert.IsType<string>(ToolTip.GetTip(cell));

            Assert.Contains(runtime, tip);
            Assert.Contains("possible parameter sniffing", tip);
        });
    }

    // ---- the Parameters card: OPTIMIZE FOR (@p UNKNOWN) ------------------------------------

    /* The parameter lists are the ones SQL Server 2022 writes: a variable given UNKNOWN has no compiled value, and one
       beside it that is sniffed or given a value has one. */
    [Fact]
    public void OptimizeForUnknownOnTheOnlyParameter_IsGivenAsTheReason()
    {
        var notes = Notes(
            "SELECT c FROM t WHERE c = @p OPTION (OPTIMIZE FOR (@p UNKNOWN))",
            Parameter("@p", "int", compiled: null, runtime: "(3)"));

        Assert.Contains(notes, n => n.StartsWith("OPTIMIZE FOR UNKNOWN on @p:"));
        Assert.DoesNotContain(notes, n => n.StartsWith("Parameter values not captured"));
    }

    [Theory]
    [InlineData("OPTIMIZE FOR (@p UNKNOWN)")]
    [InlineData("OPTIMIZE FOR (@p UNKNOWN, @q = 4)")]
    public void OptimizeForUnknownOnOneOfTwo_NamesThatOne(string hint)
    {
        var notes = Notes(
            $"SELECT c FROM t WHERE c = @p AND d = @q OPTION ({hint})",
            Parameter("@q", "int", compiled: "(4)", runtime: "(1)") + Parameter("@p", "int", compiled: null, runtime: "(3)"));

        var note = Assert.Single(notes, n => n.StartsWith("OPTIMIZE FOR UNKNOWN"));
        Assert.StartsWith("OPTIMIZE FOR UNKNOWN on @p:", note);
        Assert.DoesNotContain("@q", note);
    }

    [Fact]
    public void AParameterTheHintDoesNotName_StillSaysItsValueWasNotCaptured()
    {
        var notes = Notes(
            "SELECT c FROM t WHERE c = @p AND d = @q OPTION (OPTIMIZE FOR (@p UNKNOWN))",
            Parameter("@p", "int", compiled: null, runtime: "(3)") + Parameter("@q", "int", compiled: null, runtime: "(1)"));

        Assert.Contains(notes, n => n.StartsWith("OPTIMIZE FOR UNKNOWN on @p:"));
        Assert.Contains(notes, n => n.StartsWith("Parameter values not captured"));
    }

    [Theory]
    [InlineData("SELECT 1 OPTION (OPTIMIZE FOR (@p UNKNOWN, @q = 'UNKNOWN', @r UNKNOWN))", "@p,@r")]
    [InlineData("SELECT 1 OPTION (RECOMPILE, OPTIMIZE /* (@z UNKNOWN) */ FOR\n(@p\tunknown))", "@p")]
    [InlineData("SELECT 'OPTIMIZE FOR (@p UNKNOWN)' -- OPTIMIZE FOR (@p UNKNOWN)", "")]
    [InlineData("SELECT 1 OPTION (OPTIMIZE FOR UNKNOWN)", "")]
    public void TheNamesAnOptimizeForListGivesUnknown(string text, string expected) =>
        Assert.Equal(expected, string.Join(",", ParameterSubstitution.OptimizeForUnknownNames(text)));

    // ---- the Parameters card: assignment targets -------------------------------------------

    [Theory]
    [InlineData("SELECT @n = COUNT(*) FROM t", "")]
    [InlineData("SELECT TOP (1) @a = x, @b = y FROM t WHERE z = @p", "@p")]
    [InlineData("SELECT @n = @n + 1", "@n")]
    [InlineData("SELECT @n += COUNT(*) FROM t", "@n")]
    [InlineData("SET @x += 1", "@x")]
    [InlineData("SET @n = (SELECT COUNT(*) FROM t WHERE c = @p)", "@p")]
    [InlineData("SET @x.modify('delete /a')", "@x")]
    [InlineData("UPDATE t SET @v = c = c + 1", "")]
    [InlineData("UPDATE t SET @v += 1", "@v")]
    [InlineData("DECLARE @n int = (SELECT COUNT(*) FROM t WHERE c = @p)", "@p")]
    [InlineData("FETCH NEXT FROM cur INTO @a, @b", "")]
    [InlineData("(@p int)SELECT @n = COUNT(*) FROM t WHERE c = @p", "@p")]
    [InlineData("SELECT c FROM t WHERE a = @a AND b = @b", "@a,@b")]
    public void OnlyTheNamesAStatementReads_AreLeft(string text, string expected) =>
        Assert.Equal(
            expected,
            string.Join(",", ParameterSubstitution.FindVariableNames(ExternalVariables.BlankAssignmentTargets(text))));

    [Fact]
    public void AnAssignmentSelect_IsNotSaidToHaveALocalVariable()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Load(Plan("SELECT @n = COUNT(*) FROM t", ""));

            Assert.DoesNotContain(Card(viewer).Children.OfType<TextBlock>(), t => t.Text!.Contains("@n"));
            Assert.True(viewer.FindControl<Control>("ParametersEmpty")!.IsVisible);
            window.Close();
        });
    }

    /// <summary>The repro script has to declare a variable that the query only writes, so its list keeps it.</summary>
    [Fact]
    public void TheReproScriptStillListsAVariableTheQueryOnlyWrites() =>
        Assert.Equal(
            new[] { "@n", "@p" },
            ExternalVariables.Find("SELECT @n = COUNT(*) FROM t WHERE c = @p"));

    // ---- wait categories -------------------------------------------------------------------

    [Theory]
    [InlineData("MISCELLANEOUS", "Unknown")]
    [InlineData("SOS_SCHEDULER_YIELD", "CPU")]
    [InlineData("THREADPOOL", "Worker Thread")]
    [InlineData("LCK_M_SCH_S", "Lock")]
    [InlineData("LATCH_EX", "Latch")]
    [InlineData("PAGELATCH_UP", "Buffer Latch")]
    [InlineData("PAGEIOLATCH_SH", "Buffer IO")]
    [InlineData("RESOURCE_SEMAPHORE_QUERY_COMPILE", "Compilation")]
    [InlineData("SQLCLR_QUANTUM_PUNISHMENT", "SQL CLR")]
    [InlineData("DBMIRROR_SEND", "Mirroring")]
    [InlineData("TRAN_MARKLATCH_EX", "Transaction")]
    [InlineData("SLEEP_TASK", "Idle")]
    [InlineData("PREEMPTIVE_OS_AUTHENTICATIONOPS", "Preemptive")]
    [InlineData("BROKER_TASK_STOP", "Service Broker")]
    [InlineData("WRITELOG", "Tran Log IO")]
    [InlineData("ASYNC_NETWORK_IO", "Network IO")]
    [InlineData("CXPACKET", "Parallelism")]
    [InlineData("HTBUILD", "Parallelism")]
    [InlineData("MEMORY_ALLOCATION_EXT", "Memory")]
    [InlineData("BROKER_RECEIVE_WAITFOR", "User Wait")]
    [InlineData("SQLTRACE_LOCK", "Tracing")]
    [InlineData("FT_MASTER_MERGE", "Full Text Search")]
    [InlineData("IO_COMPLETION", "Other Disk IO")]
    [InlineData("HADR_SYNC_COMMIT", "Replication")]
    [InlineData("HADR_THROTTLE_LOG_RATE_GOVERNOR", "Log Rate Governor")]
    public void AWaitTypeHasItsQueryStoreCategory(string waitType, string category)
    {
        Assert.Equal(category, QueryStoreWaitCategory.Of(waitType));
        HeadlessUi.Run(() => Assert.NotNull(ThemeBrush(QueryStoreWaitCategory.BrushKey(category))));
    }

    [Fact]
    public void TheWaitStatsCard_DrawsAndNamesEachWaitByItsCategory_LongestFirst()
    {
        var waits = Wait("CXPACKET", 40) + Wait("WRITELOG", 30) + Wait("IO_COMPLETION", 20) + Wait("CXCONSUMER", 10);

        WithViewer(Plan("SELECT 1", "", waits), (viewer, _) =>
        {
            var grid = viewer.FindControl<StackPanel>("WaitStatsContent")!.Children.OfType<Grid>().Single();
            var names = grid.Children.OfType<TextBlock>().Where(t => Grid.GetColumn(t) == 0)
                .OrderBy(t => Grid.GetRow(t)).ToList();

            Assert.Equal(new[] { "CXPACKET", "WRITELOG", "IO_COMPLETION", "CXCONSUMER" }, names.Select(n => n.Text));
            var categories = new[] { "Parallelism", "Tran Log IO", "Other Disk IO", "Parallelism" };
            for (var i = 0; i < names.Count; i++)
            {
                Assert.Equal($"{names[i].Text}: {categories[i]} wait", ToolTip.GetTip(names[i]));
                Assert.Equal(ThemeBrush($"WaitCategory.{categories[i]}").Color, ((ISolidColorBrush)names[i].Foreground!).Color);
            }
        });
    }

    [Fact]
    public void TheAdviceWindow_DrawsAWaitInItsCategoryColour()
    {
        var parsed = ShowPlanParser.Parse(Plan("SELECT 1", "", Wait("CXPACKET", 40) + Wait("WRITELOG", 30)));
        PlanAnalyzer.Analyze(parsed);
        var result = ResultMapper.Map(parsed, "plan.sqlplan");

        HeadlessUi.Run(() =>
        {
            var panel = AdviceContentBuilder.Build("", result);
            var window = new Window { Content = panel, Width = 1000, Height = 700 };
            window.Show();
            window.UpdateLayout();
            var runs = panel.GetLogicalDescendants().OfType<SelectableTextBlock>()
                .SelectMany(t => t.Inlines?.OfType<Run>() ?? []).ToList();

            foreach (var (wait, category) in new[] { ("CXPACKET", "Parallelism"), ("WRITELOG", "Tran Log IO") })
            {
                var run = Assert.Single(runs, r => r.Text == wait);
                Assert.Equal(ThemeBrush($"WaitCategory.{category}").Color, ((ISolidColorBrush)run.Foreground!).Color);
            }
            window.Close();
        });
    }

    // ---- the pan ---------------------------------------------------------------------------

    [Theory]
    [InlineData(MouseButton.Left, RawInputModifiers.LeftMouseButton)]
    [InlineData(MouseButton.Middle, RawInputModifiers.MiddleMouseButton)]
    public void APanWhoseReleaseIsMissed_EndsAtTheNextMove(MouseButton button, RawInputModifiers held)
    {
        WithPan(button, (viewer, window, canvas, at, _) =>
        {
            window.MouseMove(at + new Point(5, 5), held);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewer.IsPanning, "a move with the button down is the pan itself");

            // The button came up where no release was heard, outside the window say.
            window.MouseMove(at + new Point(10, 10), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.False(viewer.IsPanning);
            Assert.Same(Cursor.Default, canvas.Cursor);
        });
    }

    [Fact]
    public void APanThatLosesPointerCapture_Ends()
    {
        WithPan(MouseButton.Left, (viewer, _, canvas, _, pointer) =>
        {
            pointer.Capture(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(viewer.IsPanning);
            Assert.Same(Cursor.Default, canvas.Cursor);
        });
    }

    private static void WithPan(MouseButton button, Action<PlanViewerControl, Window, ScrollViewer, Point, IPointer> body) =>
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Load(Plan("SELECT 1", ""));
            IPointer? pointer = null;
            window.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
                RoutingStrategies.Tunnel, handledEventsToo: true);
            var canvas = viewer.FindControl<ScrollViewer>("PlanScrollViewer")!;
            window.CaptureRenderedFrame();

            // Clear of the nodes at the top left, and of the minimap toggle and the scroll bars at the far edges.
            var at = canvas.TranslatePoint(new Point(canvas.Bounds.Width * 0.75, canvas.Bounds.Height * 0.75), window)!.Value;
            window.MouseDown(at, button);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewer.IsPanning);

            body(viewer, window, canvas, at, pointer!);
            window.Close();
        });

    // ---- the minimap -----------------------------------------------------------------------

    [Fact]
    public void AMinimapBranchAreaEndsAtItsLowestOperator()
    {
        HeadlessUi.Run(() =>
        {
            var xml = File.ReadAllText(System.IO.Path.Combine("Plans", "key_lookup_plan.sqlplan"))
                .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
            var (viewer, window) = Load(xml);
            typeof(PlanViewerControl)
                .GetMethod("OpenMinimapPanel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(viewer, null);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var canvas = viewer.FindControl<Canvas>("MinimapCanvas")!;
            var areas = canvas.Children.OfType<Rectangle>().ToList();
            // A node's box has a half pixel border, which tells it from the box that shows the view.
            var nodes = canvas.Children.OfType<Border>().Where(b => b.BorderThickness == new Thickness(0.5)).ToList();
            Assert.NotEmpty(areas);
            Assert.NotEmpty(nodes);

            // The area reaches 2 px past its operators on each side.
            var lowestNode = nodes.Max(n => Canvas.GetTop(n) + n.Height);
            Assert.Equal(lowestNode + 2, areas.Max(a => Canvas.GetTop(a) + a.Height), 1);
            window.Close();
        });
    }

    // ---- text cut through an emoji ---------------------------------------------------------

    private const string Emoji = "\U0001F600";

    [Fact]
    public void TheStatementList_DoesNotCutAnEmojiInHalf()
    {
        // The pair sits across positions 119 and 120.
        var head = "SELECT '" + new string('a', 111);
        var text = head + Emoji + "';";

        WithViewer(Plan(text, ""), (viewer, _) =>
        {
            var row = ((IEnumerable<StatementRow>)viewer.FindControl<DataGrid>("StatementsGrid")!.ItemsSource!).Single();

            Assert.Equal(head + "...", row.QueryText);
        });
    }

    [Fact]
    public void OtherCutText_DoesNotCutAnEmojiInHalf()
    {
        var head = new string('a', 79);
        var text = head + Emoji + "tail";

        Assert.Equal(head, TextCut.Head(text, 80));
        Assert.Equal(head + Emoji, TextCut.Head(text, 81));
        Assert.Equal(text, TextCut.Head(text, 200));
        Assert.Equal(head + "... (truncated)", McpHelpers.Truncate(text, 80));
        Assert.Equal(head + "...", Assert.Single(SqlBatchSplitter.Split(text)).FirstLine);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static SolidColorBrush ThemeBrush(string key)
    {
        Assert.True(Application.Current!.TryGetResource(key, null, out var value), $"the theme has no {key}");
        return Assert.IsType<SolidColorBrush>(value);
    }

    private static StackPanel Card(PlanViewerControl viewer) => viewer.FindControl<StackPanel>("ParametersContent")!;

    private static List<string> Notes(string statement, string parameters)
    {
        var notes = new List<string>();
        WithViewer(Plan(statement, parameters), (viewer, _) =>
            notes.AddRange(Card(viewer).Children.OfType<TextBlock>().Select(t => t.Text ?? "")));
        return notes;
    }

    private static void WithViewer(string xml, Action<PlanViewerControl, Window> body) =>
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Load(xml);
            body(viewer, window);
            window.Close();
        });

    private static (PlanViewerControl, Window) Load(string xml)
    {
        var viewer = new PlanViewerControl();
        Assert.True(viewer.LoadPlan(xml, "plan.sqlplan"), viewer.LastLoadError);
        var window = new Window { Content = viewer, Width = 1600, Height = 1000 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return (viewer, window);
    }

    private static string Parameter(string name, string type, string? compiled, string runtime) =>
        $"<ColumnReference Column=\"{name}\" ParameterDataType=\"{type}\""
        + (compiled == null ? "" : $" ParameterCompiledValue=\"{compiled}\"")
        + $" ParameterRuntimeValue=\"{runtime}\"/>";

    private static string Wait(string type, int ms) => $"<Wait WaitType=\"{type}\" WaitTimeMs=\"{ms}\" WaitCount=\"1\"/>";

    private static string Plan(string statement, string parameters, string waits = "")
    {
        var text = System.Security.SecurityElement.Escape(statement).Replace("\n", "&#10;");
        return $"<ShowPlanXML xmlns=\"{Ns}\" Version=\"1.564\" Build=\"16.0.4000.1\"><BatchSequence><Batch><Statements>"
            + $"<StmtSimple StatementText=\"{text}\" StatementId=\"1\" StatementCompId=\"1\" StatementType=\"SELECT\" StatementSubTreeCost=\"0.0032\" StatementEstRows=\"1\">"
            + "<QueryPlan CachedPlanSize=\"16\" CompileTime=\"1\" CompileCPU=\"1\" CompileMemory=\"100\">"
            + (waits.Length == 0 ? "" : $"<WaitStats>{waits}</WaitStats>")
            + "<RelOp NodeId=\"0\" PhysicalOp=\"Constant Scan\" LogicalOp=\"Constant Scan\" EstimateRows=\"1\" EstimateIO=\"0\" EstimateCPU=\"0.0001\" AvgRowSize=\"9\" EstimatedTotalSubtreeCost=\"0.0032\" Parallel=\"0\" EstimateRebinds=\"0\" EstimateRewinds=\"0\" EstimatedExecutionMode=\"Row\"><OutputList/><ConstantScan/></RelOp>"
            + (parameters.Length == 0 ? "" : $"<ParameterList>{parameters}</ParameterList>")
            + "</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";
    }
}
