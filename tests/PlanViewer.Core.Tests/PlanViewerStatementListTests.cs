using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The statement list of a plan: every row can be scrolled clear of the horizontal bar, that bar is
/// there only when the columns do not fit, and a preview that is cut says so.
/// </summary>
public class PlanViewerStatementListTests
{
    private const string AppFont = "avares://Avalonia.Fonts.Inter/Assets#Inter";
    private const string Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>Rows of different heights, and more of them than the usual window here holds.</summary>
    private static readonly string[] MixedTexts = Enumerable.Range(1, 8)
        .Select(i => string.Join("\n", Enumerable.Repeat($"select {i}", 1 + i % 5)))
        .ToArray();

    [Fact]
    public void TheLastRowScrollsClearOfTheHorizontalBar()
    {
        WithList(MixedTexts, (window, grid, rows) =>
        {
            // Too wide for the panel: the list needs its horizontal bar.
            grid.Columns[^1].MinWidth = 400;
            Settle(window);
            var across = Bar(grid, "PART_HorizontalScrollbar");
            var down = Bar(grid, "PART_VerticalScrollbar");
            Assert.True(across.IsVisible, "no horizontal bar");
            Assert.True(down.IsVisible, "no vertical bar");

            ScrollToEnd(window, grid, rows);

            var last = Row(grid, rows[^1]);
            var rowBottom = last.TranslatePoint(new Point(0, last.Bounds.Height), grid)!.Value.Y;
            var barTop = across.TranslatePoint(default, grid)!.Value.Y;
            Assert.True(rowBottom <= barTop + 0.5, $"the last row ends at {rowBottom}, the bar starts at {barTop}");
        });
    }

    /// <summary>A column can be resized by its header only while the columns fill the grid exactly.</summary>
    [Fact]
    public void ColumnsThatFitGetNoHorizontalBarAndFillTheGrid()
    {
        WithList(MixedTexts, (window, grid, _) =>
        {
            var wrong = new List<string>();
            var scrolled = 0;
            for (var height = 300; height <= 900; height += 15)
            {
                window.Height = height;
                Settle(window);

                if (Bar(grid, "PART_VerticalScrollbar").IsVisible)
                    scrolled++;
                if (Bar(grid, "PART_HorizontalScrollbar").IsVisible)
                    wrong.Add($"a horizontal bar at {height}");
                var columns = grid.Columns.Sum(c => c.ActualWidth);
                if (Math.Abs(grid.Bounds.Width - columns) > 0.5)
                    wrong.Add($"columns of {columns} in {grid.Bounds.Width} at {height}");
            }

            Assert.InRange(scrolled, 1, 40);
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        });
    }

    [Theory]
    [InlineData("a\nb\nc\nd\ne\nf\ng\nh")]                         // short lines only
    [InlineData("select 1\nfrom t\nwhere a = 1\nand b = 2\nand c = 3\nand d\nand e = 5")] // the sixth is short
    [InlineData("a\n\n\n\n\n\n\nb")]                                // the sixth is empty
    [InlineData("column_name_01, column_name_02, column_name_03, column_name_04, column_name_05, column_name_06, column_name_07, column_name_08, column_name_09")] // wraps
    public void APreviewCutByLinesEndsInAnEllipsis(string text)
    {
        WithList([text], (window, grid, rows) =>
        {
            // Narrow, so that the long line wraps past six lines too.
            grid.Columns[1].Width = new DataGridLength(130);
            Settle(window);
            var preview = (TextBlock)grid.Columns[1].GetCellContent(rows[0])!;
            var lines = preview.TextLayout.TextLines;

            Assert.True(lines.Count <= 6, $"the preview has {lines.Count} lines");
            var drawn = string.Concat(lines.Select(l => string.Concat(l.TextRuns.Select(r => r.Text.ToString()))));
            Assert.True(drawn.TrimEnd().EndsWith('\u2026'), $"cut with nothing to show it: {drawn}");
            var tip = (TextBlock)ToolTip.GetTip(preview)!;
            Assert.Equal(text, tip.Text);
        });
    }

    [Theory]
    [InlineData("a\nb\nc\nd\ne\nf")]
    [InlineData("a\nb\nc\nd\ne\nf\n\n")]
    public void APreviewThatFitsHasNoEllipsis(string text)
    {
        WithList([text], (window, grid, rows) =>
        {
            var preview = (TextBlock)grid.Columns[1].GetCellContent(rows[0])!;

            Assert.Equal(6, preview.TextLayout.TextLines.Count);
            Assert.Equal("a\nb\nc\nd\ne\nf", preview.Text);
        });
    }

    private static void WithList(string[] texts, Action<Window, DataGrid, List<StatementRow>> body) =>
        HeadlessUi.Run(() =>
        {
            var viewer = new PlanViewerControl();
            Assert.True(viewer.LoadPlan(Plan(texts), "plan.sqlplan"), viewer.LastLoadError);
            var window = new Window
            {
                Content = viewer, Width = 1280, Height = 440, FontFamily = new FontFamily(AppFont),
            };
            window.Show();
            try
            {
                Settle(window);
                var grid = viewer.FindControl<DataGrid>("StatementsGrid")!;
                body(window, grid, ((IEnumerable<StatementRow>)grid.ItemsSource!).ToList());
            }
            finally
            {
                window.Close();
            }
        });

    private static void ScrollToEnd(Window window, DataGrid grid, List<StatementRow> rows)
    {
        grid.ScrollIntoView(rows[^1], grid.Columns[0]);
        Settle(window);
        var middle = grid.TranslatePoint(new Point(grid.Bounds.Width / 2, grid.Bounds.Height / 2), window)!.Value;
        for (var i = 0; i < 40; i++)
        {
            window.MouseWheel(middle, new Vector(0, -1), RawInputModifiers.None);
            Settle(window);
        }
    }

    private static ScrollBar Bar(DataGrid grid, string name) =>
        grid.GetVisualDescendants().OfType<ScrollBar>().Single(b => b.Name == name);

    private static DataGridRow Row(DataGrid grid, StatementRow item) =>
        grid.GetVisualDescendants().OfType<DataGridRow>()
            .Single(r => r.IsVisible && ReferenceEquals(r.DataContext, item));

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static string Plan(string[] texts) =>
        $"<ShowPlanXML xmlns=\"{Ns}\" Version=\"1.564\" Build=\"16.0.4000.1\"><BatchSequence><Batch><Statements>"
        + string.Concat(texts.Select((text, i) => Statement(i + 1, text)))
        + "</Statements></Batch></BatchSequence></ShowPlanXML>";

    private static string Statement(int id, string text) =>
        $"<StmtSimple StatementText=\"{text.Replace("\n", "&#10;")}\" StatementId=\"{id}\" StatementCompId=\"{id}\" StatementType=\"SELECT\" StatementSubTreeCost=\"0.0032\" StatementEstRows=\"1\">"
        + "<QueryPlan CachedPlanSize=\"16\" CompileTime=\"1\" CompileCPU=\"1\" CompileMemory=\"100\">"
        + "<RelOp NodeId=\"0\" PhysicalOp=\"Constant Scan\" LogicalOp=\"Constant Scan\" EstimateRows=\"1\" EstimateIO=\"0\" EstimateCPU=\"0.0001\" AvgRowSize=\"9\" EstimatedTotalSubtreeCost=\"0.0032\" Parallel=\"0\" EstimateRebinds=\"0\" EstimateRewinds=\"0\" EstimatedExecutionMode=\"Row\"><OutputList/><ConstantScan/></RelOp>"
        + "</QueryPlan></StmtSimple>";
}
