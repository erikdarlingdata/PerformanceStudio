using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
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
        WithViewer(xml, (viewer, window) =>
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

            viewer.NavigateToNode(2);
            Settle(window);
            Assert.Equal(neverRan, viewer.FindControl<StackPanel>("PropertiesContent")!.GetLogicalDescendants()
                .OfType<TextBlock>().Any(t => t.Text == PlanRowAccuracy.DidNotRunText));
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

    [Fact]
    public void TheComparisonsOfASeekAreKeptAsData()
    {
        var seek = Seek($"<SeekPredicateNew>{Keys("a", 1)}<SeekKeys><IsNotNull><ColumnReference Table=\"[t]\" Column=\"b\"/></IsNotNull></SeekKeys></SeekPredicateNew>"
            + "<SeekPredicateNew><SeekKeys/></SeekPredicateNew>"
            + $"<SeekPredicateNew>{Keys("a", 2)}</SeekPredicateNew>");

        Assert.Equal([new(1, "t.a", "=", "(1)"), new(1, "t.b", "IS NOT NULL", null), new(2, "t.a", "=", "(2)")], seek.SeekComparisons);
        Assert.Equal("Range 1: t.a = (1), t.b IS NOT NULL\nRange 2: t.a = (2)", seek.SeekPredicates);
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

    /// <summary>OPTION comes last, so the plan's copy of a long query has lost it.</summary>
    [Theory]
    [InlineData("OPTION (OPTIMIZE FOR (@p = 4))", "{0}", false, false)]
    [InlineData("", "{0}", true, false)]
    [InlineData("OPTION (OPTIMIZE FOR (@p = 4))", null, true, true)]
    [InlineData("OPTION (OPTIMIZE FOR (@p = 4))", "EXECUTE sys.sp_executesql N'{0}', N'@p int', @p = 1;", true, true)]
    [InlineData("OPTION (OPTIMIZE FOR (@p = 4))", "DECLARE @p int = 1;\n{0}\nSELECT 1", false, false)]
    [InlineData("OPTION (OPTIMIZE FOR (@p = 4))", "{0};\n{0}", true, true)]
    [InlineData("OPTION (OPTIMIZE FOR (@p = 4))", "/* {0} */ EXECUTE dbo.p", true, true)]
    [InlineData("", "SELECT 1 OPTION (OPTIMIZE FOR (@p = 4));\n{0}", true, false)]
    [InlineData("", "{0};\nSELECT 1 OPTION (OPTIMIZE FOR (@p = 4))", true, false)]
    [InlineData("", "{0}\nSELECT 1 OPTION (OPTIMIZE FOR (@p = 4))", true, true)]
    public void TheHintOfALongQueryIsReadFromTheFullText(string hint, string? captured, bool sniffing, bool doubt)
    {
        var query = $"SELECT c FROM t WHERE c = @p AND d IN ({string.Join(", ", Enumerable.Range(1000, 900))}) {hint}";
        var xml = ParameterPlan(query[..4000]);
        var text = captured?.Replace("{0}", query);

        var result = ResultMapper.Map(ShowPlanParser.Parse(xml), "p", capturedQueryText: text);
        var parameter = result.Statements.Single().Parameters.Single();
        Assert.Equal(sniffing, parameter.SniffingIssue);
        Assert.Equal(doubt, parameter.SniffingDoubt != null);
        Assert.Equal(sniffing && !doubt, TextFormatter.Format(result).Contains("[SNIFFING]"));
        Assert.Equal(doubt, TextFormatter.Format(result).Contains("[POSSIBLE SNIFFING]"));
        var tip = RuntimeTip(xml, text);
        Assert.Equal(sniffing, tip.Contains("sniffing"));
        if (doubt)
        {
            Assert.Contains(parameter.SniffingDoubt!, tip);
            Assert.Contains(parameter.SniffingDoubt!, TextFormatter.Format(result));
        }
    }

    /// <summary>A long statement can have a second statement word of its own before its hint.</summary>
    [Theory]
    [InlineData("WITH x AS (SELECT c FROM t WHERE c IN ({0})) SELECT c FROM x")]
    [InlineData("WITH x AS (SELECT c FROM t WHERE c IN ({0})) INSERT t (c) SELECT c FROM x")]
    [InlineData("INSERT t (c /* {0} */) SELECT c FROM t")]
    [InlineData("SELECT c FROM t WHERE c IN ({0}) UNION ALL SELECT c FROM t")]
    [InlineData("SELECT c FROM t WHERE c IN ({0}) EXCEPT SELECT t.c FROM t INNER MERGE JOIN u ON u.c = t.c")]
    [InlineData("MERGE t USING (SELECT c FROM u WHERE c IN ({0})) AS s ON s.c = t.c WHEN MATCHED THEN UPDATE SET c = 1 WHEN NOT MATCHED THEN INSERT (c) VALUES (1)")]
    public void AStatementOfSeveralPartsIsReadToItsOwnHint(string shape)
    {
        var query = shape.Replace("{0}", string.Join(", ", Enumerable.Range(1000, 900))) + " OPTION (OPTIMIZE FOR (@p = 4))";
        var statement = new PlanStatement { StatementText = query[..4000] };

        Assert.Equal((query, true), ParameterSubstitution.HintText(statement, $"SELECT 1;\n{query}\nSELECT 2 OPTION (OPTIMIZE FOR (@q = 1))"));
    }

    [Fact]
    public void AnUnknownHintOfALongQueryIsReadFromTheFullText()
    {
        var query = $"SELECT c FROM t WHERE c = @p AND d IN ({string.Join(", ", Enumerable.Range(1000, 900))}) OPTION (OPTIMIZE FOR (@p UNKNOWN))";
        var xml = ParameterPlan(query[..4000]).Replace(" ParameterCompiledValue=\"(4)\"", "");

        Assert.True(ResultMapper.Map(ShowPlanParser.Parse(xml), "p", capturedQueryText: query).Statements.Single().Parameters.Single().OptimizeForUnknown);
        WithViewer(xml, (viewer, _) => Assert.Contains(viewer.FindControl<StackPanel>("ParametersContent")!
            .GetLogicalDescendants().OfType<TextBlock>(), c => c.Text == "UNKNOWN"), query);
    }

    [Theory]
    [InlineData(" PlanGuideDB=\"d\" PlanGuideName=\"PG_1\"", "PG_1")]
    [InlineData(" QueryStoreStatementHintId=\"1\" QueryStoreStatementHintText=\"OPTION (OPTIMIZE FOR (@p = 4))\"", "OPTIMIZE FOR (@p = 4)")]
    public void AHintFromOutsideTheTextMayHaveGivenTheValue(string attributes, string named)
    {
        var xml = ParameterPlan("SELECT c FROM t WHERE c = @p", attributes);

        var parameter = ResultMapper.Map(ShowPlanParser.Parse(xml), "p").Statements.Single().Parameters.Single();
        Assert.True(parameter.SniffingIssue);
        Assert.Contains(named, parameter.SniffingDoubt);
        Assert.Contains(named, RuntimeTip(xml, null));
    }

    /// <summary>SQL Server 2022 ran this with @p = 1 under a plan guide that has OPTIMIZE FOR (@p = 4).</summary>
    [Fact]
    public void ARealPlanWithAPlanGuideNamesTheGuide()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("Parser/plan_guide_optimize_for_plan.sqlplan");

        var parameter = ResultMapper.Map(plan, "p").Statements.Single().Parameters.Single();
        Assert.Equal(("(4)", "(1)"), (parameter.CompiledValue, parameter.RuntimeValue));
        Assert.True(parameter.SniffingIssue);
        Assert.Contains("PG_1059", parameter.SniffingDoubt);
    }

    [Fact]
    public void AQueryStoreHintIsNamedOnlyForTheParametersInIt()
    {
        var xml = ParameterPlan("SELECT c FROM t WHERE c = @p AND d = @q",
                " QueryStoreStatementHintId=\"1\" QueryStoreStatementHintText=\"OPTION (OPTIMIZE FOR&#10;(@P = 4))\"")
            .Replace("</ParameterList>", "<ColumnReference Column=\"@q\" ParameterDataType=\"int\" ParameterCompiledValue=\"(7)\" ParameterRuntimeValue=\"(8)\"/></ParameterList>");

        var result = ResultMapper.Map(ShowPlanParser.Parse(xml), "p");
        var parameters = result.Statements.Single().Parameters;
        Assert.All(parameters, p => Assert.True(p.SniffingIssue));
        Assert.Equal(["@p"], parameters.Where(p => p.SniffingDoubt != null).Select(p => p.Name));
        Assert.Contains(TextFormatter.Format(result).Split('\n'), line => line.Contains("OPTIMIZE FOR (@P = 4)"));
        WithViewer(xml, (viewer, _) => Assert.DoesNotContain("OPTIMIZE FOR", Assert.IsType<string>(ToolTip.GetTip(
            viewer.FindControl<StackPanel>("ParametersContent")!.GetLogicalDescendants().OfType<TextBlock>().Single(c => c.Text == "(8)")))));
    }

    [Theory]
    [InlineData("", "", "(4)", null, true, false)]
    [InlineData("", "PG_1", "(4)", null, true, false)]
    [InlineData("OPTION (OPTIMIZE FOR (@p = 4))", "", "(4)", null, false, true)]
    // The run used the value of the hint.
    [InlineData("OPTION (OPTIMIZE FOR (@p = 1))", "", "(1)", null, false, false)]
    // @q is a local variable, with no compiled value.
    [InlineData("OPTION (OPTIMIZE FOR (@p = 1))", "", "(1)", "", false, false)]
    // OPTIMIZE FOR UNKNOWN, in the text and from Query Store.
    [InlineData("OPTION (OPTIMIZE FOR UNKNOWN)", "", null, null, false, false)]
    [InlineData("", "", null, null, false, false)]
    [InlineData("OPTION (OPTIMIZE FOR (@p = 4))", "", "(4)", "(4)", true, false)]
    public void TheNestedLoopsWarningBlamesASniffedValueOnlyWhenOneCanBeSniffed(
        string hint, string guide, string? compiled, string? compiledQ, bool sniffed, bool hinted)
    {
        var statement = new PlanStatement
        {
            StatementText = $"SELECT c FROM t JOIN u ON u.id = t.id WHERE t.c = @p {hint}", PlanGuideName = guide,
            Parameters = { new PlanParameter { Name = "@p", DataType = "int", CompiledValue = compiled, RuntimeValue = "(1)" } }
        };
        if (compiledQ != null)
            statement.Parameters.Add(new PlanParameter { Name = "@q", DataType = "int", CompiledValue = compiledQ, RuntimeValue = "(1)" });

        var message = NestedLoopsMessage(statement);
        Assert.Equal(sniffed, message.Contains("sniff"));
        Assert.Equal(hinted, message.Contains("OPTIMIZE FOR"));
        Assert.Equal(guide != "", message.Contains("PG_1"));
        Assert.Equal(!sniffed && !hinted, message.Contains("hash or merge join"));
    }

    [Fact]
    public void TheNestedLoopsWarningSaysThatTheEndOfALongQueryIsMissing()
    {
        var statement = new PlanStatement
        {
            StatementText = $"SELECT c FROM t WHERE c = @p AND d IN ({string.Join(", ", Enumerable.Range(1000, 900))})"[..4000],
            Parameters = { new PlanParameter { Name = "@p", DataType = "int", CompiledValue = "(4)", RuntimeValue = "(1)" } }
        };

        var doubt = Assert.IsType<string>(ParameterSubstitution.SniffingDoubt(statement, "@p", hasFullText: false));
        Assert.Contains(doubt, NestedLoopsMessage(statement));
    }

    /// <summary>What rule 16 says of <paramref name="statement"/> over a loop join of two million executions.</summary>
    private static string NestedLoopsMessage(PlanStatement statement)
    {
        var inner = new PlanNode
        {
            NodeId = 2, PhysicalOp = "Clustered Index Seek", LogicalOp = "Clustered Index Seek", HasActualStats = true,
            EstimateRows = 1, ActualRows = 2_000_000, ActualExecutions = 2_000_000, ActualLogicalReads = 6_000_000, ActualElapsedMs = 900
        };
        var outer = new PlanNode
        {
            NodeId = 1, PhysicalOp = "Clustered Index Seek", LogicalOp = "Clustered Index Seek", HasActualStats = true,
            EstimateRows = 10, ActualRows = 2_000_000, ActualExecutions = 1, ActualElapsedMs = 50
        };
        var loop = new PlanNode
        {
            NodeId = 0, PhysicalOp = "Nested Loops", LogicalOp = "Inner Join", HasActualStats = true,
            EstimateRows = 10, ActualRows = 2_000_000, ActualExecutions = 1, ActualElapsedMs = 1000, Children = { outer, inner }
        };
        outer.Parent = inner.Parent = loop;
        statement.RootNode = loop;
        statement.QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = 1000 };
        var plan = new ParsedPlan { Batches = [new PlanBatch { Statements = [statement] }] };
        PlanAnalyzer.Analyze(plan);

        return Assert.Single(PlanTestHelper.WarningsOfType(plan, "Nested Loops High Executions")).Message;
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
        Assert.Equal(["d1.dbo.Orders.IX_Orders", "d2.dbo.Orders.IX_Orders"], StatisticNames(("d1", "dbo"), ("d2", "dbo")));
        Assert.Equal(["Sales.dbo.Orders.IX_Orders", "SALES.dbo.Orders.IX_Orders"], StatisticNames(("Sales", "dbo"), ("SALES", "dbo")));
        Assert.Equal(["dbo.Orders.IX_Orders"], StatisticNames(("d1", "dbo")));
    }

    [Fact]
    public void TheDispatcherAndTheStatisticsUsedNameAStatisticTheSameWay()
    {
        var statement = ShowPlanParser.Parse(StatisticsPlan(("d1", "dbo"), ("d2", "dbo"))).Batches[0].Statements[0];
        var used = statement.StatsUsage[0];
        statement.Dispatcher = new DispatcherInfo
        {
            ParameterSensitivePredicates = { new ParameterSensitivePredicateInfo { Statistics = { used } } }
        };
        Assert.Equal("d1.dbo.Orders.IX_Orders", used.DisplayName(statement));

        // The dispatcher alone brings the second database.
        statement.Dispatcher.ParameterSensitivePredicates[0].Statistics.Add(statement.StatsUsage[1]);
        statement.StatsUsage.RemoveAt(1);
        Assert.Equal("d1.dbo.Orders.IX_Orders", used.DisplayName(statement));
    }

    private static List<string> StatisticNames(params (string Database, string Schema)[] tables)
    {
        var statement = ShowPlanParser.Parse(StatisticsPlan(tables)).Batches[0].Statements[0];
        return statement.StatsUsage.Select(s => s.DisplayName(statement)).ToList();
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
                    Assert.True(s.ColumnDefinitions[2].ActualWidth >= 99.5, $"value {s.ColumnDefinitions[2].ActualWidth}");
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

                // The drag handle stops where the value column reaches its minimum.
                var splitter = Sections()[0].Children.OfType<GridSplitter>().First();
                var at = splitter.TranslatePoint(new Point(splitter.Bounds.Width / 2, splitter.Bounds.Height / 2), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseMove(at - new Point(40, 0));
                window.MouseUp(at - new Point(40, 0), MouseButton.Left);
                Settle(window);
                AssertWidths(w => w is > 60 and < 135);
                at -= new Point(40, 0);
                window.MouseDown(at, MouseButton.Left);
                window.MouseMove(at + new Point(90, 0));
                window.MouseUp(at + new Point(90, 0), MouseButton.Left);
                Settle(window);
                AssertWidths(w => w is > 135 and < 200);

                Sections()[0].ColumnDefinitions[0].Width = new GridLength(350);
                Settle(window);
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

    /// <summary>What the Parameters card says over the runtime value of <see cref="ParameterPlan"/>.</summary>
    private static string RuntimeTip(string xml, string? queryText)
    {
        var tip = "";
        WithViewer(xml, (viewer, _) => tip = Assert.IsType<string>(ToolTip.GetTip(viewer.FindControl<StackPanel>("ParametersContent")!
            .GetLogicalDescendants().OfType<TextBlock>().Single(c => c.Text == "(1)"))), queryText);
        return tip;
    }

    private static void WithViewer(string xml, Action<PlanViewerControl, Window> body, string? queryText = null) =>
        HeadlessUi.Run(() =>
        {
            var viewer = new PlanViewerControl();
            Assert.True(viewer.LoadPlan(xml, "plan.sqlplan", queryText), viewer.LastLoadError);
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

    private static string? SeekText(string predicates) => Seek(predicates).SeekPredicates;

    private static PlanNode Seek(string predicates) =>
        ShowPlanParser.Parse(Plan("SELECT 1", Op(0, "Index Seek", 1, null, $"<IndexScan><SeekPredicates>{predicates}</SeekPredicates></IndexScan>")))
            .Batches[0].Statements[0].RootNode!.Children[0];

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

    private static string ParameterPlan(string statement, string statementAttributes = "") =>
        Plan(statement, Op(0, "Constant Scan", 1, null, "<ConstantScan/>")
            + "<ParameterList><ColumnReference Column=\"@p\" ParameterDataType=\"int\" ParameterCompiledValue=\"(4)\" ParameterRuntimeValue=\"(1)\"/></ParameterList>", statementAttributes);

    private static string Plan(string statement, string queryPlan, string statementAttributes = "") =>
        $"<ShowPlanXML xmlns=\"{Ns}\" Version=\"1.564\" Build=\"16.0.4000.1\"><BatchSequence><Batch><Statements>"
        + $"<StmtSimple StatementText=\"{System.Security.SecurityElement.Escape(statement)}\" StatementId=\"1\" StatementCompId=\"1\" StatementType=\"SELECT\" StatementSubTreeCost=\"0.0032\" StatementEstRows=\"1\"{statementAttributes}>"
        + $"<QueryPlan CachedPlanSize=\"16\" CompileTime=\"1\" CompileCPU=\"1\" CompileMemory=\"100\">{queryPlan}</QueryPlan>"
        + "</StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";
}
