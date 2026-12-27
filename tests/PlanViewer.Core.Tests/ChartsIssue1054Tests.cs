using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using ScottPlot.Avalonia;
using SkiaSharp;

namespace PlanViewer.Core.Tests;

/// <summary>The averages of the History chart and the wait ribbon, the ribbon's range, and the plan a History menu loads (#1054).</summary>
public class ChartsIssue1054Tests
{
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // ---- History's average line ---------------------------------------------------------

    [Theory]
    [InlineData("AvgCpuMs", 3000.0 / 1251, 2000.0 / 1001, 4.0)]
    [InlineData("TotalCpuMs", 1000.0, 1000.0, 1000.0)]
    [InlineData("CountExecutions", 417.0, 500.5, 250.0)]
    public void TheAverageOfAnAverageCountsEachRowByItsExecutions(string metric, double all, double planA, double planB)
    {
        HeadlessUi.Run(() =>
        {
            /* All: 1 at 1000 ms, 1000 at 1 ms, and plan B's 250 at 4 ms. */
            var history = NewHistory();
            var rows = new List<QueryStoreHistoryRow>
            {
                Row("0xAAAA", 0, 1, 1000), Row("0xAAAA", 1, 1000, 1), Row("0xBBBB", 2, 250, 4),
            };
            Seed(history, rows);
            var selector = history.FindControl<ComboBox>("MetricSelector")!;
            selector.SelectedItem = selector.Items.OfType<ComboBoxItem>().Single(i => (string?)i.Tag == metric);
            Invoke(history, "UpdateChart");
            Assert.Equal(all, AverageLine(history).Y, 9);

            Highlight(history, "0xBBBB");
            Assert.Equal(planB, AverageLine(history).Y, 9);

            Highlight(history, "0xAAAA");
            Assert.Equal(planA, AverageLine(history).Y, 9);

            Highlight(history, null);
            Assert.Equal(all, AverageLine(history).Y, 9);
        });
    }

    [Fact]
    public void TheAverageOfRowsWithNoExecutionsIsTheirMean() =>
        Assert.Equal(3, QueryStoreHistoryControl.MetricAverage([Row("0xAAAA", 0, 0, 2), Row("0xAAAA", 1, 0, 4)], "AvgCpuMs"));

    // ---- the plan a History menu loads --------------------------------------------------

    [Theory]
    [InlineData(0, "0xAAAA")]
    [InlineData(1, "0xBBBB")]
    public void ARightClickOnADotLoadsThatDotsPlan(int dot, string plan) => OnShownHistory((history, window, asked) =>
    {
        Select(history, 0, 1);
        var chart = history.FindControl<AvaPlot>("HistoryChart")!;
        RightClickAt(window, chart, DotPoint(chart, history, dot));

        AssertLoads(chart.ContextMenu!, plan, asked);
    });

    [Theory]
    [InlineData(new[] { 0, 1 }, null)]
    [InlineData(new[] { 1 }, "0xBBBB")]
    public void ARightClickBesideTheDotsLoadsOnlyASelectionOfOnePlan(int[] selected, string? plan) =>
        OnShownHistory((history, window, asked) =>
        {
            Select(history, selected);
            var chart = history.FindControl<AvaPlot>("HistoryChart")!;
            DrawOnce(chart);
            RightClickAt(window, chart, new Point(chart.Bounds.Width / 2, chart.Bounds.Height / 2));

            AssertLoads(chart.ContextMenu!, plan, asked);
        });

    /// <summary>New rows clear the selection that the open menu took its plan from.</summary>
    [Fact]
    public void AReloadUnderAnOpenMenuLeavesItThePlanItNames() => OnShownHistory((history, window, asked) =>
    {
        Select(history, 1);
        var chart = history.FindControl<AvaPlot>("HistoryChart")!;
        DrawOnce(chart);
        RightClickAt(window, chart, new Point(chart.Bounds.Width / 2, chart.Bounds.Height / 2));
        Invoke(history, "ClearChartSelection");
        Seed(history, [Row("0xCCCC", 0, 10, 5)]);

        AssertLoads(chart.ContextMenu!, "0xBBBB", asked);
    });

    /// <summary>Plan B's dot is nearer in height and plan A's is nearer, and so the one a click takes.</summary>
    [Fact]
    public void TheTooltipNamesTheDotThatAClickTakes() => OnShownHistory((history, window, _) =>
    {
        var b = Row("0xBBBB", 0, 10, 97);
        b.IntervalStartUtc = Epoch.AddMinutes(6);
        Seed(history, [Row("0xAAAA", 0, 10, 100), b, Row("0xCCCC", 10, 10, 0)]);
        Invoke(history, "UpdateChart");
        Dispatcher.UIThread.RunJobs();
        var chart = history.FindControl<AvaPlot>("HistoryChart")!;
        var dotA = DotPoint(chart, history, 0);
        var dotB = DotPoint(chart, history, 1);
        var at = new Point(dotA.X, dotA.Y + 0.7 * (dotB.Y - dotA.Y));
        Assert.InRange(at.Y - dotA.Y, 3, 10);
        Assert.InRange(dotB.X - dotA.X, 8, 14);

        window.MouseMove(chart.TranslatePoint(at, window)!.Value);
        Dispatcher.UIThread.RunJobs();

        Assert.StartsWith("0xAAAA", ((TextBlock)Field(history, "_tooltipText").GetValue(history)!).Text);
    });

    [Theory]
    [InlineData(0, "0xAAAA")]
    [InlineData(1, "0xBBBB")]
    public void ARightClickOnAGridRowOfSeveralLoadsThatRowsPlan(int index, string plan) =>
        OnShownHistory((history, window, asked) =>
        {
            var grid = history.FindControl<DataGrid>("HistoryDataGrid")!;
            grid.SelectAll();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, grid.SelectedItems.Count);
            var row = grid.GetVisualDescendants().OfType<DataGridRow>()
                .Single(r => ((QueryStoreHistoryRow)r.DataContext!).QueryPlanHash == plan);
            Assert.Equal(index, row.Index);
            var at = row.TranslatePoint(new Point(40, row.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, grid.SelectedItems.Count);
            AssertLoads(grid.ContextMenu!, plan, asked);
        });

    // ---- the wait ribbon ----------------------------------------------------------------

    /// <summary>One hour of waits in a selection of a day, through the grid that owns the ribbon.</summary>
    [Theory]
    [InlineData(0, 24, 10, 24, 10)]
    [InlineData(6, 18, 10, 12, 4)]
    public void TheRibbonCoversTheSelectedRange(int from, int to, int busy, int places, int place) =>
        OnGridCharts(60, 24, from, to, Epoch.AddDays(9), [Wait(busy, 60, places)], (ribbon, bar) =>
        {
            var width = ribbon.FindControl<Border>("RibbonBorder")!.Bounds.Width;
            var drawn = Assert.Single(Bars(ribbon));
            Assert.Equal(width * place / places, Canvas.GetLeft(drawn), 1);
            Assert.True(drawn.Width <= width / places, $"a bar of {drawn.Width} in {width}");
            Assert.Equal(AverageText(1), RibbonAverage(ribbon));
            Assert.Equal(1, bar.GrandTotalRatio, 9);
        });

    /// <summary>
    /// A daily store at 06:00 on its second day, one wait second per second all along: over both
    /// days, over the open day alone, and over a part of the first day, whose waits are read whole.
    /// </summary>
    [Theory]
    [InlineData(0, 48)]
    [InlineData(24, 48)]
    [InlineData(6, 12)]
    public void TheBarAndTheRibbonGiveOneRate(int from, int to)
    {
        WaitCategoryTimeSlice[] days = [Wait(0, 1440, 1), Wait(24, 1440, 0.25)];
        OnGridCharts(1440, 2, from, to, Epoch.AddHours(30),
            days.Where(d => d.IntervalStartUtc < Epoch.AddHours(to)
                && d.IntervalStartUtc.AddDays(1) > Epoch.AddHours(from)).ToList(),
            (ribbon, bar) =>
            {
                Assert.Equal(1, bar.GrandTotalRatio, 9);
                Assert.Equal(AverageText(1), RibbonAverage(ribbon));
            });
    }

    /// <summary>
    /// A daily interval that a change to 15 minutes ended at 14:15, then hours from 14:00, with one
    /// wait second per second all along. The waits of the whole day are read for a range from 14:00.
    /// </summary>
    [Fact]
    public void ADayThatEndsInTheRangesFirstHourCountsWithAllItsTime() =>
        OnGridCharts(60, 24, 14, 20, Epoch.AddDays(9),
            [Wait(0, 855, 1), Wait(14, 60, 0.75), .. Enumerable.Range(15, 5).Select(h => Wait(h, 60, 1))],
            (ribbon, bar) =>
            {
                Assert.Equal(1, bar.GrandTotalRatio, 9);
                Assert.Equal(AverageText(1), RibbonAverage(ribbon));
            },
            [Slice(0, 855), .. Enumerable.Range(14, 10).Select(h => Slice(h, 60))]);

    private static QueryStoreTimeSlice Slice(int hour, int minutes) =>
        new() { IntervalStartUtc = Epoch.AddHours(hour), BucketMinutes = minutes, TotalCpu = 1 };

    /// <summary>The open day's bar is a quarter of the average, whose line and label still have room.</summary>
    [Fact]
    public void AnAverageAboveEveryBarIsInsideTheChart() =>
        OnGridCharts(1440, 2, 24, 48, Epoch.AddHours(30), [Wait(24, 1440, 0.25)], (ribbon, _) =>
        {
            var canvas = ribbon.FindControl<Canvas>("RibbonCanvas")!;
            var width = ribbon.FindControl<Border>("RibbonBorder")!.Bounds.Width;
            var line = Assert.Single(canvas.Children.OfType<Line>(), l => l.StartPoint.X == 0 && l.EndPoint.X == width);
            var bar = Assert.Single(Bars(ribbon));
            var bottom = Canvas.GetTop(bar) + bar.Height;
            Assert.True(line.StartPoint.Y >= 0, $"the line is at {line.StartPoint.Y}");
            Assert.Equal((bottom - line.StartPoint.Y) / 4, bar.Height, 6);
        });

    /// <summary>
    /// The grid's two wait charts after a read of a range, from a slicer of equal buckets or of <paramref name="slices"/>. The bar's
    /// read gives the wait time behind the ribbon's slices, as the server does.
    /// </summary>
    private static void OnGridCharts(int bucketMinutes, int bucketCount, int from, int to, DateTime now,
        List<WaitCategoryTimeSlice> waits, Action<WaitStatsRibbonControl, WaitProfile> check,
        List<QueryStoreTimeSlice>? slices = null)
    {
        HeadlessUi.Run(() =>
        {
            var grid = new QueryStoreGridControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(), new ServerUtcOffset(), initialDatabase: "master",
                databases: new List<string> { "master" }, supportsWaitStats: true)
            {
                TimeSliceFetcher = (_, _) => Task.FromResult(slices ?? Enumerable.Range(0, bucketCount).Select(i =>
                    new QueryStoreTimeSlice { IntervalStartUtc = Epoch.AddMinutes(i * bucketMinutes), BucketMinutes = bucketMinutes, TotalCpu = 1 }).ToList()),
                TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan>()),
                GlobalWaitsFetcher = (_, _, _) => Task.FromResult(new List<WaitCategoryTotal>
                {
                    new() { WaitCategoryDesc = "CPU", WaitSeconds = waits.Sum(w => w.WaitRatio * w.BucketMinutes!.Value * 60) },
                }),
                RibbonFetcher = (_, _, _) => Task.FromResult(waits),
                PlanWaitsFetcher = (_, _, _, _) => Task.FromResult(new List<(long PlanId, WaitCategoryTotal Wait)>()),
            };
            var window = new Window { Width = 1400, Height = 800, Content = grid };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                grid.FindControl<TimeRangeSlicerControl>("TimeRangeSlicer")!.ServerUtcNow = () => now;
                _ = (Task)Invoke(grid, "FetchGlobalWaitStatsOnlyAsync",
                    Epoch.AddHours(from), Epoch.AddHours(to), CancellationToken.None)!;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                var charts = grid.FindControl<WaitStatsProfileControl>("WaitStatsProfile")!;
                check(charts.FindControl<WaitStatsRibbonControl>("GlobalRibbon")!,
                    charts.FindControl<WaitProfileBarControl>("GlobalBar")!.Profile!);
            }
            finally
            {
                grid.CancelFetch();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void QuietHoursCountInTheRibbonsAverage() =>
        Assert.Equal(AverageText(1), AverageOf(Wait(0, 60, 3), Wait(5, 60, 3)));

    [Fact]
    public void ADayCountsAsADayInTheRibbonsAverage() =>
        Assert.Equal(AverageText(49.0 / 25), AverageOf(Wait(0, 1440, 1), Wait(24, 60, 25)));

    [Theory]
    [InlineData(30, 30, 30)]
    [InlineData(60, 48, 48)]
    [InlineData(-1, 48, 48)]
    [InlineData(12, 48, 12)] // before the last bucket, which has data: the clock is slow
    public void TheTimeCoveredIsThatOfTheBucketsUpToTheRead(int readAt, int end, int endWithNoBuckets)
    {
        (DateTime, TimeSpan)[] days = [(Epoch, TimeSpan.FromDays(1)), (Epoch.AddDays(1), TimeSpan.FromDays(1))];
        Assert.Equal((Epoch, Epoch.AddHours(end)),
            WaitRate.TimeCovered(days, Epoch.AddHours(6), Epoch.AddHours(40), Epoch.AddHours(readAt)));
        Assert.Equal((Epoch, Epoch.AddHours(endWithNoBuckets)),
            WaitRate.TimeCovered([], Epoch, Epoch.AddHours(48), Epoch.AddHours(readAt)));
    }

    /// <summary>A day of CPU waits has the lowest rate of the four, and the most wait time.</summary>
    [Fact]
    public void TheRibbonNamesTheCategoriesWithTheMostWaitTime() => HeadlessUi.Run(() =>
    {
        var ribbon = new WaitStatsRibbonControl();
        WaitCategoryTimeSlice Hour(string category, double rate)
        {
            var wait = Wait(24, 60, rate);
            wait.WaitCategoryDesc = category;
            return wait;
        }
        ribbon.SetData([Wait(0, 1440, 0.5), Hour("Lock", 1), Hour("Latch", 0.9), Hour("Memory", 0.8)]);
        Assert.Equal(new[] { "CPU", "Lock", "Latch" }, ribbon.TopCategories);
    });

    // ---- plumbing -----------------------------------------------------------------------

    private static WaitCategoryTimeSlice Wait(int hour, int minutes, double rate) => new()
    {
        IntervalStartUtc = Epoch.AddHours(hour),
        BucketMinutes = minutes,
        WaitCategory = 1,
        WaitCategoryDesc = "CPU",
        WaitRatio = rate,
    };

    private static string AverageText(double rate) => $"avg: {WaitRatioFormatter.Format(rate)}";

    private static string? AverageOf(params WaitCategoryTimeSlice[] waits)
    {
        string? text = null;
        HeadlessUi.Run(() =>
        {
            var ribbon = new WaitStatsRibbonControl();
            var window = new Window { Width = 816, Height = 200, Content = ribbon };
            try
            {
                window.Show();
                window.UpdateLayout();
                ribbon.SetData(waits.ToList());
                text = RibbonAverage(ribbon);
            }
            finally
            {
                window.Close();
            }
        });
        return text;
    }

    private static List<Rectangle> Bars(WaitStatsRibbonControl ribbon) =>
        ribbon.FindControl<Canvas>("RibbonCanvas")!.Children.OfType<Rectangle>().ToList();

    private static string? RibbonAverage(WaitStatsRibbonControl ribbon) =>
        (ribbon.FindControl<Canvas>("RibbonCanvas")!.Children.OfType<Border>().Single().Child as TextBlock)?.Text;

    /// <summary>A shown History with one dot of each of two plans, far apart.</summary>
    private static void OnShownHistory(Action<QueryStoreHistoryControl, Window, List<string>> body) =>
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var asked = new List<string>();
            history.PlanFetcher = (hash, _) =>
            {
                asked.Add(hash);
                return Task.FromResult<QueryStorePlan?>(null);
            };
            Seed(history, [Row("0xAAAA", 0, 10, 5), Row("0xBBBB", 10, 10, 5)]);
            var window = new Window { Width = 1200, Height = 900, Content = history };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Seed(history, [Row("0xAAAA", 0, 10, 5), Row("0xBBBB", 10, 10, 5)]);
                Invoke(history, "UpdateChart");
                Dispatcher.UIThread.RunJobs();
                body(history, window, asked);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });

    /// <summary>Clicks Load Newest: it asks for the plan and names it, or is off with no plan.</summary>
    private static void AssertLoads(ContextMenu menu, string? plan, List<string> asked)
    {
        Assert.True(menu.IsOpen, "the right-click did not open the menu");
        var newest = menu.Items.OfType<MenuItem>().ElementAt(1);
        Assert.Equal(plan != null, newest.IsEnabled);
        if (plan != null)
        {
            newest.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(new[] { plan }, asked);
            Assert.Contains(plan, (string)newest.Header!);
        }
        menu.Close();
    }

    private static void Select(QueryStoreHistoryControl history, params int[] indices)
    {
        var selected = (HashSet<int>)Field(history, "_selectedRowIndices").GetValue(history)!;
        selected.Clear();
        selected.UnionWith(indices);
    }

    private static Point DotPoint(AvaPlot chart, QueryStoreHistoryControl history, int index)
    {
        DrawOnce(chart);
        var scatters = (List<(ScottPlot.Plottables.Scatter Scatter, string Label, string PlanHash)>)
            Field(history, "_scatters").GetValue(history)!;
        var pixel = chart.Plot.GetPixel(scatters[index].Scatter.Data.GetScatterPoints().Single());
        return new Point(pixel.X, pixel.Y);
    }

    private static void RightClickAt(Window window, AvaPlot chart, Point point)
    {
        var at = chart.TranslatePoint(point, window)!.Value;
        window.MouseDown(at, MouseButton.Right);
        window.MouseUp(at, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The headless window draws no frames, and the library answers no click on a plot it has not drawn.</summary>
    private static void DrawOnce(AvaPlot chart)
    {
        var width = (int)chart.Bounds.Width;
        var height = (int)chart.Bounds.Height;
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        chart.Multiplot.Render(surface.Canvas, new ScottPlot.PixelRect(0, width, height, 0));
    }

    private static QueryStoreHistoryControl NewHistory() =>
        new(connectionString: "", queryHash: "0xABC", queryText: "select 1;",
            database: "master", serverOffset: new ServerUtcOffset());

    private static QueryStoreHistoryRow Row(string planHash, int hour, long executions, double avgCpu) => new()
    {
        QueryPlanHash = planHash,
        IntervalStartUtc = Epoch.AddHours(hour),
        CountExecutions = executions,
        AvgCpuMs = avgCpu,
        TotalCpuMs = avgCpu * executions,
    };

    private static void Seed(QueryStoreHistoryControl history, List<QueryStoreHistoryRow> rows)
    {
        Field(history, "_historyData").SetValue(history, rows);
        history.FindControl<DataGrid>("HistoryDataGrid")!.ItemsSource = rows;
    }

    private static void Highlight(QueryStoreHistoryControl history, string? plan)
    {
        Field(history, "_highlightedPlanHash").SetValue(history, plan);
        Invoke(history, "ApplyPlanHighlight");
    }

    private static ScottPlot.Plottables.HorizontalLine AverageLine(QueryStoreHistoryControl history) =>
        (ScottPlot.Plottables.HorizontalLine)Field(history, "_avgLine").GetValue(history)!;

    private static FieldInfo Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static object? Invoke(object target, string method, params object?[] args) =>
        target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .Invoke(target, args);

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
