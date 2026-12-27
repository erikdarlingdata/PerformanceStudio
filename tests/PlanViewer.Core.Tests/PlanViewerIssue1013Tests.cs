using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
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
        var statement = "SELECT c FROM t WHERE c = @p OPTION (OPTIMIZE FOR (@p UNKNOWN))";
        var parameters = Parameter("@p", "int", compiled: null, runtime: "(3)");
        var notes = Notes(statement, parameters);

        Assert.Contains(notes, n => n.StartsWith("OPTIMIZE FOR UNKNOWN on @p:"));
        Assert.DoesNotContain(notes, n => n.StartsWith("Parameter values not captured"));
        AssertCompiledCells(statement, parameters, ("@p", "UNKNOWN", "ForegroundBrush"));
    }

    /* A cached plan from SQL Server 2022 has no parameter list at all when every value is UNKNOWN. */
    [Theory]
    [InlineData("OPTIMIZE FOR (@p UNKNOWN)")]
    [InlineData("OPTIMIZE FOR UNKNOWN")]
    public void APlanWithNoParameterList_GivesTheHintAsTheReason(string hint)
    {
        var notes = Notes($"SELECT c FROM t WHERE c = @p OPTION ({hint})", "");

        Assert.StartsWith("OPTIMIZE FOR UNKNOWN on @p:", Assert.Single(notes));
    }

    [Fact]
    public void APlanWithNoParameterList_StillNamesAVariableTheHintDoesNot()
    {
        var notes = Notes("SELECT c FROM t WHERE c = @p AND d = @q OPTION (OPTIMIZE FOR (@p UNKNOWN))", "");

        Assert.Contains(notes, n => n.StartsWith("OPTIMIZE FOR UNKNOWN on @p:"));
        Assert.Contains(notes, n => n.EndsWith("parameters or local variables: @q"));
    }

    /* OPTIMIZE FOR UNKNOWN has no list. An actual plan from SQL Server 2022 then has runtime values only. */
    [Fact]
    public void ThePlainOptimizeForUnknownHint_GivesEveryParameterUnknown()
    {
        const string statement = "SELECT c FROM t WHERE c = @p AND d = @q OPTION (OPTIMIZE FOR UNKNOWN)";
        var parameters = Parameter("@p", "int", compiled: null, runtime: "(3)") + Parameter("@q", "int", compiled: null, runtime: "(1)");
        var notes = Notes(statement, parameters);

        Assert.StartsWith("OPTIMIZE FOR UNKNOWN:", Assert.Single(notes, n => n.Length > 0));
        AssertCompiledCells(statement, parameters, ("@p", "UNKNOWN", "ForegroundBrush"), ("@q", "UNKNOWN", "ForegroundBrush"));
    }

    [Theory]
    [InlineData("OPTIMIZE FOR (@p UNKNOWN)")]
    [InlineData("OPTIMIZE FOR (@p UNKNOWN, @q = 4)")]
    public void OptimizeForUnknownOnOneOfTwo_NamesThatOne(string hint)
    {
        var statement = $"SELECT c FROM t WHERE c = @p AND d = @q OPTION ({hint})";
        var parameters = Parameter("@q", "int", compiled: "(4)", runtime: "(1)") + Parameter("@p", "int", compiled: null, runtime: "(3)");
        var notes = Notes(statement, parameters);
        AssertCompiledCells(statement, parameters, ("@p", "UNKNOWN", "ForegroundBrush"), ("@q", "(4)", "ForegroundBrush"));

        var note = Assert.Single(notes, n => n.StartsWith("OPTIMIZE FOR UNKNOWN"));
        Assert.StartsWith("OPTIMIZE FOR UNKNOWN on @p:", note);
        Assert.DoesNotContain("@q", note);
    }

    [Theory]
    [InlineData("OPTIMIZE FOR (@p UNKNOWN)", "UNKNOWN")]
    [InlineData("OPTIMIZE FOR UNKNOWN", "UNKNOWN")]
    [InlineData("MAXDOP 1", "?")]
    public void TheReportsSayUnknownWhereTheHintGivesIt(string hint, string expected)
    {
        var plan = ShowPlanParser.Parse(Plan(
            $"SELECT c FROM t WHERE c = @p AND d = @q OPTION ({hint})",
            Parameter("@q", "int", compiled: "(4)", runtime: null) + Parameter("@p", "int", compiled: null, runtime: null)));
        var result = ResultMapper.Map(plan, "plan.sqlplan");

        var p = result.Statements.Single().Parameters.Single(x => x.Name == "@p");
        Assert.Equal(expected, p.CompiledText);
        Assert.Contains($"@p int = {expected}", TextFormatter.Format(result));
        Assert.Contains($"<td>{expected}</td>", HtmlExporter.Export(result, ""));

        // A shared plan page reads the result back from its JSON.
        var json = JsonSerializer.Serialize(result, AnalysisJson.Wire);
        Assert.Equal(expected == "UNKNOWN", json.Contains("optimize_for_unknown"));
        Assert.Equal(expected, JsonSerializer.Deserialize<AnalysisResult>(json, AnalysisJson.Wire)!
            .Statements.Single().Parameters.Single(x => x.Name == "@p").CompiledText);
    }

    [Fact]
    public void AParameterTheHintDoesNotName_StillSaysItsValueWasNotCaptured()
    {
        var notes = Notes(
            "SELECT c FROM t WHERE c = @p AND d = @q OPTION (OPTIMIZE FOR (@p UNKNOWN))",
            Parameter("@p", "int", compiled: null, runtime: "(3)") + Parameter("@q", "int", compiled: null, runtime: "(1)"));

        Assert.Contains(notes, n => n.StartsWith("OPTIMIZE FOR UNKNOWN on @p:"));
        Assert.Contains(notes, n => n.Contains("no compiled values") && n.EndsWith("@q"));
    }

    [Fact]
    public void AParameterTheHintDoesNotName_KeepsTheMissingMarkBesideACompiledOne()
    {
        AssertCompiledCells(
            "SELECT c FROM t WHERE c = @p AND d = @q",
            Parameter("@p", "int", compiled: "(4)", runtime: "(3)") + Parameter("@q", "int", compiled: null, runtime: "(1)"),
            ("@p", "(4)", "ForegroundBrush"), ("@q", "?", "ErrorBrush"));
    }

    [Theory]
    [InlineData("SELECT 1 OPTION (OPTIMIZE FOR (@p UNKNOWN, @q = 'UNKNOWN', @r UNKNOWN))", "@p,@r")]
    [InlineData("SELECT 1 OPTION (RECOMPILE, OPTIMIZE /* (@z UNKNOWN) */ FOR\n(@p\tunknown))", "@p")]
    [InlineData("SELECT 'OPTIMIZE FOR (@p UNKNOWN)' -- OPTIMIZE FOR (@p UNKNOWN)", "")]
    [InlineData("SELECT 1 OPTION (OPTIMIZE FOR UNKNOWN)", "")]
    [InlineData("SELECT 1 OPTION (OPTIMIZE FOR (@p UNKNOWN, @q", "@p")]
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
            Assert.False(viewer.FindControl<Control>("ParametersCard")!.IsVisible);
            window.Close();
        });
    }

    /// <summary>The repro script has to declare a variable that the query only writes, so its list keeps it.</summary>
    [Fact]
    public void TheReproScriptStillListsAVariableTheQueryOnlyWrites() =>
        Assert.Equal(
            new[] { "@n", "@p" },
            ExternalVariables.Find("SELECT @n = COUNT(*) FROM t WHERE c = @p"));

    [Fact]
    public void ATextTooLongToParse_KeepsEveryName()
    {
        const string select = "SELECT @n = COUNT(*) FROM t";
        var longest = select.PadRight(ScriptDomStack.MaxParsedLengthOnUiThread);

        Assert.DoesNotContain("@n", ExternalVariables.BlankAssignmentTargets(longest));
        Assert.Contains("@n", ExternalVariables.BlankAssignmentTargets(longest + " "));
    }

    [Fact]
    public void ATextTheParserThrowsOn_KeepsEveryName()
    {
        const string text = "SELECT @n = COUNT(*) FROM t";

        Assert.Equal(text, ExternalVariables.BlankAssignmentTargets(text, _ => throw new InvalidOperationException("parser")));
    }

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
        WithPan(button, (viewer, window, canvas, at, pointer) =>
        {
            window.MouseMove(at + new Point(5, 5), held);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewer.IsPanning, "a move with the button down is the pan itself");

            // The button came up where no release was heard, outside the window say.
            window.MouseMove(at + new Point(10, 10), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.False(viewer.IsPanning);
            Assert.Same(Cursor.Default, canvas.Cursor);
            Assert.Null(pointer.Captured);
        });
    }

    [Fact]
    public void APanIgnoresAnotherPointer()
    {
        WithPan(MouseButton.Left, (viewer, window, canvas, at, pointer) =>
        {
            var other = new Pointer(Pointer.GetNextFreeId(), PointerType.Pen, isPrimary: false);
            var none = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other);

            canvas.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, canvas, other, window, at, 0, none,
                KeyModifiers.None));
            canvas.RaiseEvent(new PointerReleasedEventArgs(canvas, other, window, at, 0, none, KeyModifiers.None,
                MouseButton.Left));
            other.Capture(canvas);
            other.Capture(null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(viewer.IsPanning);
            Assert.Same(canvas, pointer.Captured);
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

    [Fact]
    public void AMinimapBranchAreaCoversBoxesAtTheirSmallestHeight()
    {
        HeadlessUi.Run(() =>
        {
            // Enough operators, one under another, to scale each below the 4 px its box never goes under.
            var (viewer, window) = Load(TallPlan(400));
            typeof(PlanViewerControl)
                .GetMethod("OpenMinimapPanel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(viewer, null);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var canvas = viewer.FindControl<Canvas>("MinimapCanvas")!;
            var areas = canvas.Children.OfType<Rectangle>().ToList();
            var nodes = canvas.Children.OfType<Border>().Where(b => b.BorderThickness == new Thickness(0.5)).ToList();
            Assert.NotEmpty(areas);
            Assert.Contains(nodes, n => n.Height == 4);

            Assert.True(nodes.Max(n => Canvas.GetTop(n) + n.Height) <= areas.Max(a => Canvas.GetTop(a) + a.Height));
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
        Assert.Equal("", TextCut.Head(text, 0));
        Assert.Equal("ab", TextCut.Head("ab\uD83Dc", 3));
        Assert.Equal(head + "... (truncated)", McpHelpers.Truncate(text, 80));
        Assert.Equal(head + "...", Assert.Single(SqlBatchSplitter.Split(text)).FirstLine);
    }

    [Fact]
    public void TheAdviceWindowsStatementLine_DoesNotCutAnEmojiInHalf()
    {
        // The pair sits across positions 119 and 120.
        var head = "SELECT '" + new string('a', 111);
        var parsed = ShowPlanParser.Parse(Plan(head + Emoji + "';", ""));
        PlanAnalyzer.Analyze(parsed);
        var result = ResultMapper.Map(parsed, "plan.sqlplan");

        HeadlessUi.Run(() =>
        {
            var panel = AdviceContentBuilder.Build("", result);
            var window = new Window { Content = panel, Width = 1000, Height = 700 };
            window.Show();
            window.UpdateLayout();

            Assert.Contains(panel.GetLogicalDescendants().OfType<SelectableTextBlock>(), t => t.Text == head + "\u2026");
            window.Close();
        });
    }

    [Fact]
    public async Task ThePlanToolsStatementText_DoesNotCutAnEmojiInHalf()
    {
        // The pair sits across positions 99 and 100.
        var head = "SELECT '" + new string('a', 91);
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid():N}.sqlplan");
        File.WriteAllText(path, Plan(head + Emoji + "';", ""));
        try
        {
            var operations = new PlanOperations(new InMemoryPlanCatalog());
            var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

            var ranked = operations.GetExpensiveOperators(opened.SessionId);

            Assert.Equal(head + "... (truncated)", Assert.Single(ranked.Operators).Statement);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static SolidColorBrush ThemeBrush(string key)
    {
        Assert.True(Application.Current!.TryGetResource(key, null, out var value), $"the theme has no {key}");
        return Assert.IsType<SolidColorBrush>(value);
    }

    private static StackPanel Card(PlanViewerControl viewer) => viewer.FindControl<StackPanel>("ParametersContent")!;

    /// <summary>The Compiled cell of each named parameter: its text, and the theme brush it is drawn in.</summary>
    private static void AssertCompiledCells(string statement, string parameters,
        params (string Name, string Text, string Brush)[] expected) =>
        WithViewer(Plan(statement, parameters), (viewer, _) =>
        {
            var cells = Card(viewer).Children.OfType<Grid>().Single().Children.OfType<TextBlock>().ToList();
            TextBlock At(int row, int column) => cells.Single(c => Grid.GetRow(c) == row && Grid.GetColumn(c) == column);
            var compiled = Grid.GetColumn(cells.Single(c => Grid.GetRow(c) == 0 && c.Text == "Compiled"));

            foreach (var (name, text, brush) in expected)
            {
                var row = Grid.GetRow(cells.Single(c => Grid.GetColumn(c) == 0 && c.Text == name));
                var cell = At(row, compiled);
                Assert.Equal(text, cell.Text);
                Assert.True(viewer.TryFindResource(brush, out var value), $"no {brush}");
                Assert.Equal(((ISolidColorBrush)value!).Color, ((ISolidColorBrush)cell.Foreground!).Color);
            }
        });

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

    private static string Parameter(string name, string type, string? compiled, string? runtime) =>
        $"<ColumnReference Column=\"{name}\" ParameterDataType=\"{type}\""
        + (compiled == null ? "" : $" ParameterCompiledValue=\"{compiled}\"")
        + (runtime == null ? "" : $" ParameterRuntimeValue=\"{runtime}\"") + "/>";

    private static string Wait(string type, int ms) => $"<Wait WaitType=\"{type}\" WaitTimeMs=\"{ms}\" WaitCount=\"1\"/>";

    /// <summary>A Concatenation over <paramref name="rows"/> constant scans, which lays out one under another.</summary>
    private static string TallPlan(int rows)
    {
        const string costs = "EstimateRows=\"1\" EstimateIO=\"0\" EstimateCPU=\"0.0001\" AvgRowSize=\"9\" EstimatedTotalSubtreeCost=\"0.0032\" Parallel=\"0\" EstimateRebinds=\"0\" EstimateRewinds=\"0\" EstimatedExecutionMode=\"Row\"";
        var scans = string.Concat(Enumerable.Range(1, rows).Select(i =>
            $"<RelOp NodeId=\"{i}\" PhysicalOp=\"Constant Scan\" LogicalOp=\"Constant Scan\" {costs}><OutputList/><ConstantScan/></RelOp>"));
        return $"<ShowPlanXML xmlns=\"{Ns}\" Version=\"1.564\" Build=\"16.0.4000.1\"><BatchSequence><Batch><Statements>"
            + "<StmtSimple StatementText=\"SELECT 1\" StatementId=\"1\" StatementCompId=\"1\" StatementType=\"SELECT\" StatementSubTreeCost=\"0.0032\" StatementEstRows=\"1\">"
            + "<QueryPlan CachedPlanSize=\"16\" CompileTime=\"1\" CompileCPU=\"1\" CompileMemory=\"100\">"
            + $"<RelOp NodeId=\"0\" PhysicalOp=\"Concatenation\" LogicalOp=\"Concatenation\" {costs}><OutputList/><Concat>{scans}</Concat></RelOp>"
            + "</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";
    }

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
