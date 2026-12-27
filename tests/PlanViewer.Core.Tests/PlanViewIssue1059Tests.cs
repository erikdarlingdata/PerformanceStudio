using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using PlanViewer.Web;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;

namespace PlanViewer.Core.Tests;

/// <summary>The plan graph, the properties panel and the parser points of #1059.</summary>
public class PlanViewIssue1059Tests
{
    private const string Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    // ---- operators that never ran ------------------------------------------------------------

    [Fact]
    public void AnOperatorThatNeverRanIsNoRowMiss()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("param-sniffing-posttypeid2.sqlplan");
        var seek = PlanTestHelper.FindNode(PlanTestHelper.FirstStatement(plan).RootNode!, 14)!;

        Assert.True(RowEstimateHelper.DidNotRun(seek));
        Assert.Equal(1.0, RowEstimateHelper.GetRowAccuracyRatio(seek));
        Assert.Contains(PlanRowAccuracy.DidNotRunText, PlanViewFormat.BuildTooltip(seek));

        // Ran and gave nothing: still a miss. An estimated plan has no counters, so nothing is known.
        seek.ActualExecutions = 1;
        Assert.False(RowEstimateHelper.DidNotRun(seek));
        Assert.Equal(0.0, RowEstimateHelper.GetRowAccuracyRatio(seek));
        Assert.False(RowEstimateHelper.DidNotRun(new PlanNode { EstimateRows = 1 }));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void TheGraphShowsAnOperatorThatNeverRanInTheNormalColor(int innerExecutions, bool neverRan)
    {
        var xml = LoopPlan(innerExecutions);
        WithViewer(xml, (viewer, _) =>
        {
            var canvas = viewer.FindControl<Canvas>("PlanCanvas")!;
            var texts = canvas.GetLogicalDescendants().OfType<TextBlock>().ToList();
            var matching = texts.First(t => t.Text == "1 of 1 (100%)");
            var inner = Assert.Single(texts, t => t.Text == (neverRan ? PlanRowAccuracy.DidNotRunText : "0 of 1 (0%)"));
            Assert.Equal(neverRan, ColorOf(matching.Foreground) == ColorOf(inner.Foreground));

            // Drawn in tree order: the statement to the loop, the loop to its outer input, the loop to its inner one.
            var edges = canvas.Children.OfType<AvaloniaPath>().Where(p => ToolTip.GetTip(p) is Border).ToList();
            Assert.Equal(3, edges.Count);
            Assert.Equal(neverRan, ColorOf(edges[1].Stroke) == ColorOf(edges[2].Stroke));
            Assert.Equal(neverRan, ((Border)ToolTip.GetTip(edges[2])!).GetLogicalDescendants().OfType<TextBlock>()
                .Any(t => t.Text == PlanRowAccuracy.DidNotRunText));
        });

        var html = HtmlExporter.Export(ResultMapper.Map(ShowPlanParser.Parse(xml), "plan.sqlplan"), "");
        Assert.Equal(neverRan, html.Contains(PlanRowAccuracy.DidNotRunText));
        Assert.Equal(!neverRan, html.Contains("0 of 1 rows"));
    }

    // ---- seeks of several ranges -------------------------------------------------------------

    [Fact]
    public void ASeekOfSeveralRangesKeepsEachOnItsOwnLine()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("slow-multi-seek.sqlplan");
        var seek = PlanTestHelper.FindNode(PlanTestHelper.FirstStatement(plan).RootNode!, 6)!;

        var lines = seek.SeekPredicates!.Split('\n');
        Assert.Equal(3, lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            Assert.StartsWith($"Range {i + 1}: ", lines[i]);
            Assert.Contains("PostId = ", lines[i]);
            Assert.Contains("VoteTypeId = ", lines[i]);
        }
        Assert.Equal(3, lines.Select(l => l[(l.IndexOf(':') + 1)..]).Distinct().Count());
    }

    [Fact]
    public void TheKeySetsOfOneRangeStayTogether()
    {
        Assert.Equal("t.a = (1), t.b = (2)", SeekText($"<SeekPredicateNew>{Keys("a", 1)}{Keys("b", 2)}</SeekPredicateNew>"));
        Assert.Equal("Range 1: t.a = (1)\nRange 2: t.a = (2)", SeekText(
            $"<SeekPredicatePart><SeekPredicateNew>{Keys("a", 1)}</SeekPredicateNew><SeekPredicateNew>{Keys("a", 2)}</SeekPredicateNew></SeekPredicatePart>"));
        Assert.Equal("Range 1: t.a = (1)\nRange 2: t.a = (2)", SeekText(
            $"<SeekPredicate>{Prefix("a", 1)}</SeekPredicate><SeekPredicate>{Prefix("a", 2)}</SeekPredicate>"));
    }

    // ---- cursor operations -------------------------------------------------------------------

    [Theory]
    [InlineData("", 10)]
    [InlineData(" StatementEstRows=\"0\"", 0)]
    [InlineData(" StatementEstRows=\"7\"", 7)]
    public void ACursorOperationWithoutARowEstimateTakesItsOperators(string attribute, double expected)
    {
        var plan = ShowPlanParser.Parse(
            $"<ShowPlanXML xmlns=\"{Ns}\" Version=\"1.564\" Build=\"16.0.4135.4\"><BatchSequence><Batch><Statements>"
            + $"<StmtCursor StatementText=\"DECLARE cur CURSOR FOR SELECT 1\" StatementId=\"1\"{attribute}>"
            + "<CursorPlan CursorName=\"cur\"><Operation OperationType=\"FetchQuery\"><QueryPlan>"
            + "<RelOp NodeId=\"0\" PhysicalOp=\"Clustered Index Scan\" LogicalOp=\"Clustered Index Scan\" EstimateRows=\"10\" EstimatedTotalSubtreeCost=\"0.005\"/>"
            + "</QueryPlan></Operation></CursorPlan></StmtCursor></Statements></Batch></BatchSequence></ShowPlanXML>");

        var statement = Assert.Single(PlanStatements.EnumerateAll(plan));
        Assert.Equal(expected, statement.StatementEstRows);
        Assert.Equal(expected, statement.RootNode!.EstimateRows);
        Assert.Equal(expected, Assert.Single(ResultMapper.Map(plan, "plan.sqlplan").Statements).EstimatedRows);
    }

    // ---- OPTIMIZE FOR with a value -----------------------------------------------------------

    [Theory]
    [InlineData("SELECT 1 OPTION (OPTIMIZE FOR (@p = 4, @q UNKNOWN, @r = N'a, @z = 1)'))", "@p,@r")]
    [InlineData("SELECT 1 OPTION (RECOMPILE, OPTIMIZE /* (@z = 1) */ FOR\n(@p\t=\t-4))", "@p")]
    [InlineData("SELECT 'OPTIMIZE FOR (@p = 4)' -- OPTIMIZE FOR (@p = 4)", "")]
    [InlineData("SELECT 1 OPTION (OPTIMIZE FOR UNKNOWN)", "")]
    [InlineData("SELECT 1 FROM t WHERE a = @p", "")]
    [InlineData("SELECT 1 OPTION (OPTIMIZE FOR (@p = 4, @q = 12", "")]
    public void TheNamesAnOptimizeForListGivesAValue(string text, string expected) =>
        Assert.Equal(expected, string.Join(",", ParameterSubstitution.OptimizeForValueNames(text)));

    [Theory]
    [InlineData("OPTION (OPTIMIZE FOR (@P = 4))", false)]
    [InlineData("OPTION (OPTIMIZE FOR (@q = 4))", true)]
    [InlineData("OPTION (OPTIMIZE FOR (@p = 4", true)]
    public void AValueTheQueryAskedForIsNotSniffing(string hint, bool sniffing)
    {
        var xml = Plan($"SELECT c FROM t WHERE c = @p {hint}",
            Op(0, "Constant Scan", 1, null, "<ConstantScan/>")
            + "<ParameterList><ColumnReference Column=\"@p\" ParameterDataType=\"int\" ParameterCompiledValue=\"(4)\" ParameterRuntimeValue=\"(1)\"/></ParameterList>");

        Assert.Equal(sniffing, ResultMapper.Map(ShowPlanParser.Parse(xml), "p").Statements.Single().Parameters.Single().SniffingIssue);
        WithViewer(xml, (viewer, _) =>
        {
            var cells = viewer.FindControl<StackPanel>("ParametersContent")!.GetLogicalDescendants().OfType<TextBlock>().ToList();
            var compiled = cells.Single(c => c.Text == "(4)");
            var runtime = cells.Single(c => c.Text == "(1)");
            Assert.Equal(sniffing, ColorOf(compiled.Foreground) != ColorOf(runtime.Foreground));

            var tip = Assert.IsType<string>(ToolTip.GetTip(runtime));
            Assert.Equal(sniffing, tip.Contains("sniffing"));
            Assert.Equal(!sniffing, tip.Contains("OPTIMIZE FOR"));
        });
    }

    // ---- statistics names --------------------------------------------------------------------

    [Fact]
    public void SameNamedStatisticsAreToldApartAndFound()
    {
        WithViewer(StatisticsPlan(("d", "current"), ("d", "archive")), (viewer, window) =>
        {
            viewer.NavigateToNode(Root(viewer).NodeId);
            Settle(window);
            Assert.Contains("current.Orders.IX_Orders", OnScreen(viewer));
            Assert.Contains("archive.Orders.IX_Orders", OnScreen(viewer));

            viewer.GetLogicalDescendants().OfType<TextBox>().First(c => c.Name == "PropertiesFilterBox").Text = "archive";
            Settle(window);
            Assert.Contains("archive.Orders.IX_Orders", OnScreen(viewer));
            Assert.DoesNotContain("current.Orders.IX_Orders", OnScreen(viewer));
        });
    }

    [Fact]
    public void StatisticsOfTwoDatabasesNameTheDatabase()
    {
        var stats = ShowPlanParser.Parse(StatisticsPlan(("d1", "dbo"), ("d2", "dbo"))).Batches[0].Statements[0].StatsUsage;

        Assert.Equal(["d1.dbo.Orders.IX_Orders", "d2.dbo.Orders.IX_Orders"], stats.Select(s => s.DisplayName(stats)));
    }

    // ---- the label column --------------------------------------------------------------------

    [Fact]
    public void AWideLabelColumnLeavesTheValuesRoomInANarrowPanel()
    {
        WithViewer(LoopPlan(1), (viewer, window) =>
        {
            viewer.NavigateToNode(0);
            Settle(window);
            var panelColumn = viewer.FindControl<Border>("PropertiesPanel")!.FindLogicalAncestorOfType<Grid>()!.ColumnDefinitions[4];
            List<Grid> Sections() => viewer.FindControl<StackPanel>("PropertiesContent")!.GetLogicalDescendants()
                .OfType<GridSplitter>().Select(s => (Grid)s.Parent!).ToList();
            void AssertWidths(Func<double, bool> label)
            {
                Assert.NotEmpty(Sections());
                Assert.All(Sections(), s =>
                {
                    Assert.True(label(s.ColumnDefinitions[0].ActualWidth), $"label {s.ColumnDefinitions[0].ActualWidth}");
                    Assert.True(s.ColumnDefinitions[2].ActualWidth >= 90, $"value {s.ColumnDefinitions[2].ActualWidth}");
                    Assert.True(s.ColumnDefinitions.Sum(c => c.ActualWidth) <= s.Bounds.Width + 0.5, $"{s.ColumnDefinitions.Sum(c => c.ActualWidth)} in {s.Bounds.Width}, panel {viewer.FindControl<StackPanel>("PropertiesContent")!.Bounds.Width}");
                });
            }

            // Every viewer shares the panel's width, so it goes back for the tests that follow.
            var usualWidth = panelColumn.Width;
            try
            {
                panelColumn.Width = new GridLength(600);
                Settle(window);
                // What the drag handle does.
                Sections()[0].ColumnDefinitions[0].Width = new GridLength(350);
                Settle(window);
                AssertWidths(w => w == 350);

                panelColumn.Width = new GridLength(280);
                Settle(window);
                AssertWidths(w => w is > 100 and < 200);

                // Sections built while it is narrow fit too.
                viewer.NavigateToNode(1);
                Settle(window);
                AssertWidths(w => w is > 100 and < 200);

                panelColumn.Width = new GridLength(600);
                Settle(window);
                AssertWidths(w => w == 350);
            }
            finally
            {
                panelColumn.Width = usualWidth;
            }
        });
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static PlanNode Root(PlanViewerControl viewer) => PlanStatements.EnumerateAll(viewer.CurrentPlan!).First().RootNode!;

    private static List<string> OnScreen(PlanViewerControl viewer) =>
        viewer.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();

    private static void WithViewer(string xml, Action<PlanViewerControl, Window> body) =>
        HeadlessUi.Run(() =>
        {
            var viewer = new PlanViewerControl();
            Assert.True(viewer.LoadPlan(xml, "plan.sqlplan"), viewer.LastLoadError);
            var window = new Window { Content = viewer, Width = 1600, Height = 1000 };
            window.Show();
            try
            {
                Settle(window);
                body(viewer, window);
            }
            finally
            {
                window.Close();
            }
        });

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static string? SeekText(string predicates) =>
        ShowPlanParser.Parse(Plan("SELECT 1", Op(0, "Index Seek", 1, null, $"<IndexScan><SeekPredicates>{predicates}</SeekPredicates></IndexScan>")))
            .Batches[0].Statements[0].RootNode!.Children[0].SeekPredicates;

    private static string Prefix(string column, int value) =>
        $"<Prefix ScanType=\"EQ\"><RangeColumns><ColumnReference Table=\"[t]\" Column=\"{column}\"/></RangeColumns>"
        + $"<RangeExpressions><ScalarOperator ScalarString=\"({value})\"/></RangeExpressions></Prefix>";

    private static string Keys(string column, int value) => $"<SeekKeys>{Prefix(column, value)}</SeekKeys>";

    /// <summary>A loop join whose outer input meets its estimate and whose inner one gives no rows.</summary>
    private static string LoopPlan(int innerExecutions) =>
        Plan("SELECT 1", Op(0, "Nested Loops", 1, 1, "<NestedLoops Optimized=\"0\">"
            + Op(1, "Constant Scan", 1, 1, "<ConstantScan/>")
            + Op(2, "Constant Scan", 0, innerExecutions, "<ConstantScan/>") + "</NestedLoops>"));

    private static string StatisticsPlan(params (string Database, string Schema)[] tables) =>
        Plan("SELECT 1", "<OptimizerStatsUsage>" + string.Concat(tables.Select(t =>
                $"<StatisticsInfo Database=\"[{t.Database}]\" Schema=\"[{t.Schema}]\" Table=\"[Orders]\" Statistics=\"[IX_Orders]\" ModificationCount=\"0\" SamplingPercent=\"100\"/>"))
            + "</OptimizerStatsUsage>" + Op(0, "Constant Scan", 1, null, "<ConstantScan/>"));

    private static string Op(int id, string name, int rows, int? executions, string body) =>
        $"<RelOp NodeId=\"{id}\" PhysicalOp=\"{name}\" LogicalOp=\"{name}\" EstimateRows=\"1\" EstimateIO=\"0\" EstimateCPU=\"0.0001\" AvgRowSize=\"9\" EstimatedTotalSubtreeCost=\"0.0032\" Parallel=\"0\" EstimateRebinds=\"0\" EstimateRewinds=\"0\" EstimatedExecutionMode=\"Row\"><OutputList/>"
        + (executions == null ? "" : $"<RunTimeInformation><RunTimeCountersPerThread Thread=\"0\" ActualRows=\"{rows}\" ActualExecutions=\"{executions}\" ActualElapsedms=\"0\" ActualCPUms=\"0\"/></RunTimeInformation>")
        + body + "</RelOp>";

    private static string Plan(string statement, string queryPlan) =>
        $"<ShowPlanXML xmlns=\"{Ns}\" Version=\"1.564\" Build=\"16.0.4000.1\"><BatchSequence><Batch><Statements>"
        + $"<StmtSimple StatementText=\"{System.Security.SecurityElement.Escape(statement)}\" StatementId=\"1\" StatementCompId=\"1\" StatementType=\"SELECT\" StatementSubTreeCost=\"0.0032\" StatementEstRows=\"1\">"
        + $"<QueryPlan CachedPlanSize=\"16\" CompileTime=\"1\" CompileCPU=\"1\" CompileMemory=\"100\">{queryPlan}</QueryPlan>"
        + "</StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";
}
