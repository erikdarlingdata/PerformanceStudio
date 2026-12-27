using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The Plan Insights cards show only what has something to say: a hidden card takes no width, the shown ones use the
/// strip, and the panel goes when no card is left. Also the statement list's blank zero counts, the operator label in
/// the warning list, and the dividers of a plan tab's toolbar.
/// </summary>
public class InsightCardsTests
{
    private static readonly string[] CardNames =
        ["ServerContextBorder", "RuntimeSummaryCard", "MissingIndexCard", "ParametersCard", "WaitStatsCard"];

    [Theory]
    [InlineData(1000)]
    [InlineData(1700)]
    public void AnEstimatedPlanWithNothingToSay_ShowsOnlyTheServerContextCard(double width)
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Show(Plan(Bare(1)), width);

            Assert.Equal(["ServerContextBorder"], Shown(viewer));
            Assert.True(Named<Border>(viewer, "InsightsPanel").IsVisible);
            var columns = Named<Grid>(viewer, "InsightsGrid").ColumnDefinitions;
            /* A grid with width to spare hands each column at most one pixel of layout rounding. */
            Assert.All(columns.Skip(1), c => Assert.InRange(c.ActualWidth, 0, 1));
            Assert.All(columns.Skip(1), c => Assert.Equal(0, c.MinWidth));
            Assert.Contains("trailing", Named<Border>(viewer, "ServerContextBorder").Classes);

            var strip = Named<ScrollViewer>(viewer, "InsightsStrip");
            Assert.True(strip.Extent.Width <= strip.Viewport.Width + 0.5,
                $"one card scrolls a {strip.Viewport.Width} px strip: extent {strip.Extent.Width}");
            window.Close();
        });
    }

    /// <summary>No card keeps a coloured left edge.</summary>
    [Fact]
    public void NoCardHasAColouredEdge()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Show(Plan(Rich(1)), 1700);

            Assert.DoesNotContain(Named<Grid>(viewer, "InsightsGrid").GetLogicalDescendants().OfType<Border>(),
                b => b.Classes.Contains("insightAccent"));
            window.Close();
        });
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(1700)]
    public void SwitchingStatements_HidesAndBringsBackTheCards_AndKeepsTheExpander(double width)
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Show(Plan(Rich(1), Bare(2)), width);
            var expander = Named<Expander>(viewer, "InsightsExpander");
            var all = CardNames.ToList();

            Assert.Equal(all, Shown(viewer));

            foreach (var open in new[] { true, false })
            {
                expander.IsExpanded = open;
                Select(viewer, window, 1);
                Assert.Equal(["ServerContextBorder"], Shown(viewer));
                Assert.Equal(open, expander.IsExpanded);

                Select(viewer, window, 0);
                Assert.Equal(all, Shown(viewer));
                Assert.Equal(open, expander.IsExpanded);
            }

            expander.IsExpanded = true;
            Settle(window);
            Assert.All(Named<Grid>(viewer, "InsightsGrid").ColumnDefinitions, c => Assert.True(c.ActualWidth > 0));
            window.Close();
        });
    }

    /// <summary>With one of the three long-text cards shown, the shown cards reach the strip's right edge when their
    /// minimums fit, and the strip scrolls by their minimums only when they do not. Only the last has no divider.</summary>
    [Theory]
    [InlineData(1000, true, false, false)]
    [InlineData(1700, true, false, false)]
    [InlineData(1000, false, true, false)]
    [InlineData(1700, false, true, false)]
    [InlineData(1000, false, false, true)]
    [InlineData(1700, false, false, true)]
    [InlineData(1000, true, true, false)]
    [InlineData(1700, true, true, false)]
    [InlineData(1700, true, true, true)]
    public void TheShownCards_UseTheStripsWidth(double width, bool missingIndex, bool parameters, bool waits)
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Show(Plan(Statement(1, missingIndex, parameters, waits)), width);
            Named<Expander>(viewer, "InsightsExpander").IsExpanded = true;
            Settle(window);

            var strip = Named<ScrollViewer>(viewer, "InsightsStrip");
            var grid = Named<Grid>(viewer, "InsightsGrid");
            var cards = CardNames.Select(n => Named<Border>(viewer, n)).ToList();
            var shown = cards.Where(c => c.IsVisible).ToList();
            Assert.Equal(missingIndex, Named<Border>(viewer, "MissingIndexCard").IsVisible);
            Assert.Equal(parameters, Named<Border>(viewer, "ParametersCard").IsVisible);
            Assert.Equal(waits, Named<Border>(viewer, "WaitStatsCard").IsVisible);

            Assert.Equal([shown[^1]], shown.Where(c => c.Classes.Contains("trailing")));
            foreach (var card in cards.Where(c => !c.IsVisible))
            {
                Assert.Equal(0, grid.ColumnDefinitions[Grid.GetColumn(card)].ActualWidth);
                Assert.Equal(0, grid.ColumnDefinitions[Grid.GetColumn(card)].MinWidth);
            }

            var content = grid.ColumnDefinitions[0].ActualWidth + grid.ColumnDefinitions[1].ActualWidth;
            var minimums = grid.ColumnDefinitions.Skip(2).Sum(c => c.MinWidth);
            var bound = Math.Max(strip.Viewport.Width, content + minimums);
            Assert.Equal(bound, grid.Bounds.Width, 0.5);
            var right = shown[^1].TranslatePoint(new Point(shown[^1].Bounds.Width, 0), grid)!.Value.X;
            Assert.Equal(grid.Bounds.Width, right, 0.5);
            window.Close();
        });
    }

    [Fact]
    public void WithNoCardToShow_ThePanelGoes_AndComesBackForTheNextStatement()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Show(Plan(Rich(1), Bare(2)), 1700);
            var expander = Named<Expander>(viewer, "InsightsExpander");
            expander.IsExpanded = false;
            Select(viewer, window, 1);

            /* The Server Context card always has content or says what to do, so it is hidden here by hand. */
            Named<Border>(viewer, "ServerContextBorder").IsVisible = false;
            Invoke(viewer, "ShowInsightsPanel");
            Assert.False(Named<Border>(viewer, "InsightsPanel").IsVisible);

            Select(viewer, window, 0);
            Assert.True(Named<Border>(viewer, "InsightsPanel").IsVisible);
            Assert.False(expander.IsExpanded);
            window.Close();
        });
    }

    /// <summary>A plan section with no operator gives a statement no tree. The statement list leaves such a statement out,
    /// so this renders it directly.</summary>
    [Fact]
    public void AStatementWithNoOperatorTree_LeavesNothingOfThePreviousStatement()
    {
        HeadlessUi.Run(() =>
        {
            const string noTree = "<StmtSimple StatementId=\"2\" StatementText=\"SET NOCOUNT ON\" StatementType=\"SET ON/OFF\">" +
                "<QueryPlan /></StmtSimple>";
            var (viewer, window) = Show(Plan(Rich(1), noTree), 1700);
            var canvas = Named<Canvas>(viewer, "PlanCanvas");
            Assert.Equal(CardNames.ToList(), Shown(viewer));
            Assert.Single(((IEnumerable)Named<DataGrid>(viewer, "StatementsGrid").ItemsSource!).Cast<StatementRow>());

            var statement = PlanStatements.EnumerateAll(viewer.CurrentPlan!).ElementAt(1);
            Assert.Null(statement.RootNode);
            Invoke(viewer, "RenderStatement", statement);
            Settle(window);

            Assert.Equal(["ServerContextBorder"], Shown(viewer));
            Assert.Empty(canvas.Children);
            Assert.Equal(0, canvas.Width);
            Assert.Equal(0, canvas.Height);
            window.Close();
        });
    }

    [Fact]
    public void AnActualPlanThatLacksFigures_KeepsTheCardsThatSaySo()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Show(Plan(ActualWithNoFigures(1)), 1700);

            Assert.Equal(["ServerContextBorder", "RuntimeSummaryCard", "WaitStatsCard"], Shown(viewer));
            Assert.True(Named<TextBlock>(viewer, "RuntimeSummaryEmpty").IsVisible);
            Assert.Equal("No runtime stats in this plan", Named<TextBlock>(viewer, "RuntimeSummaryEmpty").Text);
            Assert.Equal("No wait stats in this plan", Named<TextBlock>(viewer, "WaitStatsEmpty").Text);
            window.Close();
        });
    }

    [Fact]
    public void AnEstimatedPlanWithSomeRuntimeFigures_KeepsRuntimeSummary()
    {
        HeadlessUi.Run(() =>
        {
            var statement = Bare(1).Replace("<QueryPlan>", "<QueryPlan DegreeOfParallelism=\"4\" CachedPlanSize=\"32\">");
            var (viewer, window) = Show(Plan(statement), 1700);

            Assert.True(Named<Border>(viewer, "RuntimeSummaryCard").IsVisible);
            Assert.False(Named<TextBlock>(viewer, "RuntimeSummaryEmpty").IsVisible);
            window.Close();
        });
    }

    [Fact]
    public void AStatementWithLocalVariablesAndNoParameters_KeepsParameters()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Show(Plan(Wrap(1, "SELECT a FROM dbo.t WHERE a = @x", "", "", "")), 1700);

            Assert.True(Named<Border>(viewer, "ParametersCard").IsVisible);
            window.Close();
        });
    }

    /// <summary>In a card that takes the strip's spare width, each value starts where its header does, and a long value
    /// uses the width.</summary>
    [Fact]
    public void InAWideParametersCard_EachValueStartsUnderItsHeader()
    {
        HeadlessUi.Run(() =>
        {
            var longValue = "(N'" + new string('x', 60) + "')";
            var statement = Statement(1, false, true, false)
                .Replace("ParameterCompiledValue=\"(1)\"", $"ParameterCompiledValue=\"{longValue}\" ParameterRuntimeValue=\"(1)\"");
            var (viewer, window) = Show(Plan(statement), 1700);
            Named<Expander>(viewer, "InsightsExpander").IsExpanded = true;
            Settle(window);

            var grid = Named<StackPanel>(viewer, "ParametersContent").Children.OfType<Grid>().Single();
            var cells = grid.Children.OfType<TextBlock>().ToList();
            var headers = cells.Where(c => Grid.GetRow(c) == 0).ToDictionary(Grid.GetColumn, c => c.Bounds.X);
            Assert.Equal(4, headers.Count);
            Assert.All(cells.Where(c => Grid.GetRow(c) > 0),
                c => Assert.Equal(headers[Grid.GetColumn(c)], c.Bounds.X, 0.5));

            var value = cells.Single(c => c.Text == longValue);
            Assert.True(value.Bounds.Width > 200, $"the long value is {value.Bounds.Width} px wide");
            Assert.Equal(longValue, ToolTip.GetTip(value));
            window.Close();
        });
    }

    [Fact]
    public void TheStatementList_LeavesAZeroCountBlank_AndSortsItAsZero()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Show(Plan(Bare(1), Bare(2)), 1700);

            var quiet = new PlanStatement { StatementText = "SELECT 1" };
            var loud = new PlanStatement { StatementText = "SELECT 2" };
            foreach (var severity in new[] { PlanWarningSeverity.Critical, PlanWarningSeverity.Warning, PlanWarningSeverity.Warning })
                loud.PlanWarnings.Add(new PlanWarning { WarningType = "Test", Message = "test", Severity = severity });
            Invoke(viewer, "PopulateStatementsGrid", new List<StatementWithContainer> { new(quiet, null), new(loud, null) });
            Settle(window);

            var grid = Named<DataGrid>(viewer, "StatementsGrid");
            var rows = ((IEnumerable)grid.ItemsSource!).Cast<StatementRow>().ToList();
            foreach (var (header, expected) in new[] { ("Critical", "1"), ("Warnings", "2") })
            {
                var column = grid.Columns.Single(c => (c.Header as TextBlock)?.Text == header);
                Assert.Equal("", ((TextBlock)column.GetCellContent(rows[0])!).Text ?? "");
                Assert.Equal(expected, ((TextBlock)column.GetCellContent(rows[1])!).Text);
                Assert.True(column.CustomSortComparer!.Compare(rows[0], rows[1]) < 0, $"{header} does not sort 0 first");
                Assert.Equal(0, column.CustomSortComparer.Compare(rows[0], rows[0]));
            }
            window.Close();
        });
    }

    [Theory]
    [InlineData("dbo.t", "Node 5: Index Seek on dbo.t")]
    [InlineData(null, "Node 5: Index Seek")]
    public void AWarningsOperator_IsNamedWithAColon(string? objectName, string expected)
    {
        var node = new PlanNode { NodeId = 5, PhysicalOp = "Index Seek", FullObjectName = objectName };
        var label = typeof(PlanViewerControl).GetMethod("OperatorOriginLabel", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.Equal(expected, label.Invoke(null, [node]));
    }

    /// <summary>A plan tab's toolbar divides its groups with the same hairline as the plan and session toolbars.</summary>
    [Fact]
    public void ThePlanTabsToolbar_DividesItsGroupsWithAHairline()
    {
        HeadlessUi.Run(() =>
        {
            var main = new MainWindow();
            var viewer = new PlanViewerControl();
            Assert.True(viewer.LoadPlan(Plan(Bare(1)), "plan"), viewer.LastLoadError);
            var content = main.CreatePlanTabContent(viewer);
            var window = new Window { Content = content, Width = 1700, Height = 800 };
            window.Show();
            Settle(window);

            /* The toolbar is the tab's content above the viewer, whose own dividers are not counted. */
            var toolbar = ((DockPanel)content).Children.OfType<DockPanel>().Single();
            Assert.DoesNotContain(toolbar.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "|");
            var dividers = toolbar.GetLogicalDescendants().OfType<Border>().Where(b => b.Classes.Contains("separator")).ToList();
            Assert.Equal(2, dividers.Count);
            Assert.All(dividers, d => Assert.Equal(1, d.Bounds.Width));
            Assert.All(dividers, d => Assert.NotNull(d.Background));
            var row = MainWindow.PlanToolbarRow((DockPanel)content)!.Children;
            foreach (var divider in dividers)
            {
                var at = row.IndexOf(divider);
                var left = divider.Bounds.X - row[at - 1].Bounds.Right;
                var right = row[at + 1].Bounds.X - divider.Bounds.Right;
                Assert.Equal(left, right, 0.5);
            }
            window.Close();
        });
    }

    [Fact]
    public void TheMissingIndexCard_HasAWholeTitle_AndNoDashAfterTheTable()
    {
        HeadlessUi.Run(() =>
        {
            // Narrow enough that the card is at its minimum width.
            var viewer = new PlanViewerControl();
            Assert.True(viewer.LoadPlan(Plan(Statement(1, true, true, true)), "plan"), viewer.LastLoadError);
            var window = new Window
            {
                Content = viewer, Width = 700, Height = 900,
                FontFamily = new Avalonia.Media.FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter"),
            };
            window.Show();
            Settle(window);
            Named<Expander>(viewer, "InsightsExpander").IsExpanded = true;
            Settle(window);

            var title = Named<TextBlock>(viewer, "MissingIndexHeader");
            Assert.Equal("Missing Indexes (1)", title.Text);
            Assert.DoesNotContain(title.TextLayout.TextLines, line => line.HasCollapsed);

            var line = Named<StackPanel>(viewer, "MissingIndexContent").GetLogicalDescendants()
                .OfType<TextBlock>().Select(t => t.Text).Take(3).ToList();
            Assert.Equal(["d.dbo.t", "Impact ", "50.0%"], line);

            // The statement at the root of the plan.
            viewer.NavigateToNode(-1);
            var properties = Named<StackPanel>(viewer, "PropertiesContent").GetLogicalDescendants()
                .OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("d.dbo.t", properties);
            window.Close();
        });
    }

    [Fact]
    public void ImpactAndItsNumberStayOnOneLine_WhateverTheTableIsCalled()
    {
        HeadlessUi.Run(() =>
        {
            for (var length = 4; length <= 40; length += 3)
            {
                var viewer = new PlanViewerControl();
                var plan = Plan(Statement(1, true, true, true)).Replace("Table=\"[t]\"", $"Table=\"[{new string('m', length)}]\"");
                Assert.True(viewer.LoadPlan(plan, "plan"), viewer.LastLoadError);
                var window = new Window
                {
                    Content = viewer, Width = 700, Height = 900,
                    FontFamily = new Avalonia.Media.FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter"),
                };
                window.Show();
                Settle(window);
                Named<Expander>(viewer, "InsightsExpander").IsExpanded = true;
                Settle(window);

                var content = Named<StackPanel>(viewer, "MissingIndexContent");
                var texts = content.GetLogicalDescendants().OfType<TextBlock>().ToList();
                double Top(TextBlock t) => t.TranslatePoint(default, content)!.Value.Y;
                Assert.Equal("Impact ", texts[1].Text);
                Assert.True(Top(texts[1]) == Top(texts[2]), $"{length} letters: Impact and its number are on two lines");
                Assert.DoesNotContain(texts[0].TextLayout.TextLines, line => line.HasCollapsed);
                window.Close();
            }
        });
    }

    private static string Bare(int id) => Statement(id, false, false, false);

    private static string Rich(int id) => Statement(id, true, true, true);

    private static string Statement(int id, bool missingIndex, bool parameters, bool waits)
    {
        var indexes = missingIndex
            ? "<MissingIndexes><MissingIndexGroup Impact=\"50\"><MissingIndex Database=\"[d]\" Schema=\"[dbo]\" Table=\"[t]\">" +
              "<ColumnGroup Usage=\"EQUALITY\"><Column Name=\"[a]\" ColumnId=\"1\" /></ColumnGroup></MissingIndex></MissingIndexGroup></MissingIndexes>"
            : "";
        /* Waits belong to an actual plan, which also has times. */
        var waitStats = waits
            ? "<WaitStats><Wait WaitType=\"SOS_SCHEDULER_YIELD\" WaitTimeMs=\"10\" WaitCount=\"1\" /></WaitStats>" +
              "<QueryTimeStats CpuTime=\"10\" ElapsedTime=\"12\" />"
            : "";
        var list = parameters
            ? "<ParameterList><ColumnReference Column=\"@p\" ParameterDataType=\"int\" ParameterCompiledValue=\"(1)\" /></ParameterList>"
            : "";
        return Wrap(id, parameters ? "SELECT a FROM dbo.t WHERE a = @p" : "SELECT 1", indexes + waitStats, "", list);
    }

    private static string ActualWithNoFigures(int id) => Wrap(id, "SELECT 1", "",
        "<RunTimeInformation><RunTimeCountersPerThread Thread=\"0\" ActualRows=\"1\" ActualEndOfScans=\"1\" ActualExecutions=\"1\" /></RunTimeInformation>", "");

    private static string Wrap(int id, string text, string beforeOperator, string runtime, string afterOperator) =>
        $"<StmtSimple StatementId=\"{id}\" StatementText=\"{text}\" StatementType=\"SELECT\"><QueryPlan>{beforeOperator}" +
        "<RelOp NodeId=\"0\" PhysicalOp=\"Constant Scan\" LogicalOp=\"Constant Scan\" EstimateRows=\"1\" AvgRowSize=\"9\" EstimatedTotalSubtreeCost=\"0.000001\">" +
        $"<OutputList />{runtime}<ConstantScan /></RelOp>{afterOperator}</QueryPlan></StmtSimple>";

    private static string Plan(params string[] statements) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" " +
        "Version=\"1.6\" Build=\"16.0.1000.6\"><BatchSequence><Batch><Statements>" + string.Concat(statements) +
        "</Statements></Batch></BatchSequence></ShowPlanXML>";

    private static (PlanViewerControl Viewer, Window Window) Show(string xml, double width)
    {
        var viewer = new PlanViewerControl();
        Assert.True(viewer.LoadPlan(xml, "plan"), viewer.LastLoadError);
        var window = new Window { Content = viewer, Width = width, Height = 900 };
        window.Show();
        Settle(window);
        return (viewer, window);
    }

    private static void Select(PlanViewerControl viewer, Window window, int index)
    {
        var grid = Named<DataGrid>(viewer, "StatementsGrid");
        grid.SelectedItem = ((IEnumerable)grid.ItemsSource!).Cast<StatementRow>().ElementAt(index);
        Settle(window);
    }

    /// <summary>The grid's bound is applied from <c>LayoutUpdated</c>, so it takes effect a pass later.</summary>
    private static void Settle(Window window)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
        window.UpdateLayout();
    }

    private static List<string> Shown(PlanViewerControl viewer) =>
        CardNames.Where(n => Named<Border>(viewer, n).IsVisible).ToList();

    private static void Invoke(PlanViewerControl viewer, string method, params object[] args) =>
        typeof(PlanViewerControl).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(viewer, args);

    private static T Named<T>(Control root, string name) where T : Control
    {
        var match = root.GetLogicalDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);
        Assert.True(match is not null, $"{typeof(T).Name} '{name}' is not in the plan viewer");
        return match!;
    }
}
