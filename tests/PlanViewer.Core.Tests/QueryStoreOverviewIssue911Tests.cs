using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The Query Store Overview (#911): hours with no data stay on the time axis, the legend says how
/// its databases were picked, the wait chart names the hour and keeps its day labels apart, the
/// history length setting is followed, and no scrollbar covers text.
/// </summary>
public class QueryStoreOverviewIssue911Tests
{
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // ---- the time range bar: the missing buckets -------------------------------------------

    [Fact]
    public void TheBarDrawsTheHoursThatHaveNoData()
    {
        WithSlicer(Buckets(0, 1, 7, 8), slicer =>
        {
            var tips = Tips(slicer);

            Assert.Equal(9, tips.Count);
            Assert.Contains("Total CPU (ms): 100", tips[1]);
            for (var hour = 2; hour <= 6; hour++)
            {
                Assert.Contains("Total CPU (ms): 0", tips[hour]);
                Assert.Contains($"2026-01-01 {hour:00}:00", tips[hour]);
            }
            Assert.Contains("Total CPU (ms): 100", tips[7]);
        });
    }

    [Fact]
    public void ADailyIntervalGetsOneEmptyDayAndNoEmptyHours()
    {
        WithSlicer(Buckets(0, 24, 72, 96), slicer =>
        {
            var tips = Tips(slicer);

            Assert.Equal(5, tips.Count);
            Assert.Contains("Total CPU (ms): 0", tips[2]);
            Assert.Contains("2026-01-03 00:00", tips[2]);
        });
    }

    /// <summary>One nightly job: the buckets are a day apart, the interval is an hour.</summary>
    [Fact]
    public void AOnceADaySeriesOnAnHourlyIntervalKeepsItsQuietHours()
    {
        WithSlicer(BucketsOf(60, 0, 24, 48), slicer =>
        {
            var tips = Tips(slicer);

            Assert.Equal(49, tips.Count);
            Assert.Contains("Total CPU (ms): 0", tips[23]);
            Assert.Contains("2026-01-01 23:00 \u2013 2026-01-02 00:00 (UTC)", tips[23]);
            Assert.Contains("Total CPU (ms): 100", tips[24]);
        });
    }

    [Fact]
    public void HoursThreeAndFourApartOnAnHourlyIntervalAreFilled()
    {
        WithSlicer(BucketsOf(60, 0, 3, 7), slicer =>
        {
            var tips = Tips(slicer);

            Assert.Equal(8, tips.Count);
            Assert.Contains("2026-01-01 01:00 \u2013 02:00 (UTC)", tips[1]);
            Assert.Contains("Total CPU (ms): 100", tips[3]);
            Assert.Contains("Total CPU (ms): 100", tips[7]);
        });
    }

    /// <summary>The tooltip of a daily bucket covers the day, empty or not.</summary>
    [Fact]
    public void ADailyIntervalIsDrawnAndNamedByTheDay()
    {
        WithSlicer(BucketsOf(1440, 0, 72), slicer =>
        {
            var tips = Tips(slicer);

            Assert.Equal(4, tips.Count);
            Assert.Contains("2026-01-01 00:00 \u2013 2026-01-02 00:00 (UTC)", tips[0]);
            Assert.Contains("2026-01-02 00:00 \u2013 2026-01-03 00:00 (UTC)", tips[1]);
        });
    }

    [Fact]
    public void TheWaitChartNamesADailyBucketByTheDay()
    {
        WithOverview(Daily("alpha", 0, 24), [Wait("alpha", 0), Wait("alpha", 24)], overview =>
        {
            var tip = (string)ToolTip.GetTip(Bars(overview)[0])!;

            Assert.EndsWith("\n2026-01-01 00:00 \u2013 2026-01-02 00:00 (UTC)", tip);
        });
    }

    /// <summary>
    /// A change to an hourly interval cut the open day short at 15:00, and no hour has data yet. Both
    /// charts end the day there, unless another database's day is whole.
    /// </summary>
    [Theory]
    [InlineData(false, "2026-01-02 00:00 \u2013 15:00 (UTC)")]
    [InlineData(true, "2026-01-02 00:00 \u2013 2026-01-03 00:00 (UTC)")]
    public void ADayCutShortEndsWhereItsIntervalDoesOnBothCharts(bool anotherDatabaseIsWhole, string range)
    {
        List<DatabaseTimeSlice> slices =
        [
            .. Daily("alpha", 0),
            new() { DatabaseName = "alpha", IntervalStartUtc = Epoch.AddHours(24), BucketMinutes = 900, TotalCpu = 100 },
        ];
        if (anotherDatabaseIsWhole)
            slices.AddRange(Daily("bravo", 0, 24));

        WithOverview(slices, [Wait("alpha", 0), Wait("alpha", 24)], overview =>
        {
            Assert.EndsWith("\n" + range, Tips(overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!)[^1]);
            Assert.EndsWith("\n" + range, (string)ToolTip.GetTip(Bars(overview)[^1])!);
        });
    }

    /// <summary>One database daily, one hourly: the chart is hourly, and the wait chart steps like the bar.</summary>
    [Fact]
    public void TheShortestIntervalAmongTheDatabasesSetsTheStepOfBothCharts()
    {
        List<DatabaseTimeSlice> slices =
        [
            .. Daily("alpha", 0, 24),
            new() { DatabaseName = "bravo", IntervalStartUtc = Epoch, BucketMinutes = 60, TotalCpu = 100 },
        ];

        WithOverview(slices, [Wait("alpha", 0), Wait("alpha", 24)], overview =>
        {
            var canvas = overview.FindControl<Canvas>("WaitStatsCanvas")!;

            // Both of alpha's days in hours: its second day is on the axis to its end (#1012).
            Assert.Equal(48, Tips(overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!).Count);
            Assert.Equal(canvas.Bounds.Width * 24 / 48, Canvas.GetLeft(Bars(overview)[1]), 3);
        });
    }

    [Fact]
    public void TheAverageOfTheWaitChartIsNamedWithASpaceAfterItsColon()
    {
        List<DatabaseTimeSlice> slices = [.. Daily("alpha", 0, 24)];

        WithOverview(slices, [Wait("alpha", 0), Wait("alpha", 24)], overview =>
        {
            var label = Assert.Single(overview.FindControl<Canvas>("WaitStatsCanvas")!.Children.OfType<Border>());
            Assert.StartsWith("avg: ", ((TextBlock)label.Child!).Text);
        });
    }

    /// <summary>A database that went from an hourly interval to a daily one: a bucket a day from the change on (#920).</summary>
    [Fact]
    public void AChangedIntervalDrawsEachStretchWithItsOwnStep()
    {
        List<DatabaseTimeSlice> slices =
        [
            new() { DatabaseName = "alpha", IntervalStartUtc = Epoch.AddHours(22), BucketMinutes = 60, TotalCpu = 100 },
            new() { DatabaseName = "alpha", IntervalStartUtc = Epoch.AddHours(23), BucketMinutes = 60, TotalCpu = 100 },
            .. Daily("alpha", 24, 48, 72),
        ];

        WithOverview(slices, [Wait("alpha", 23), Wait("alpha", 48)], overview =>
        {
            var tips = Tips(overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!);
            Assert.Equal(5, tips.Count);
            Assert.EndsWith("\n2026-01-02 00:00 \u2013 2026-01-03 00:00 (UTC)", tips[2]);

            // The wait chart has 23:00 of the first day, then one column a day.
            var canvas = overview.FindControl<Canvas>("WaitStatsCanvas")!;
            Assert.Equal(canvas.Bounds.Width * 2 / 4, Canvas.GetLeft(Bars(overview)[1]), 3);
        });
    }

    /// <summary>The wait chart shows the quiet hours at both edges of the selection, and none outside it.</summary>
    [Fact]
    public void TheWaitChartCoversTheSelectedHoursOfTheBar()
    {
        // The default range is the last 24 of these 48 hours.
        WithOverview(Range(0, 48), [Wait("alpha", 30), Wait("alpha", 31)], overview =>
        {
            var canvas = overview.FindControl<Canvas>("WaitStatsCanvas")!;
            var bars = Bars(overview);

            Assert.Equal(canvas.Bounds.Width * 6 / 24, Canvas.GetLeft(bars[0]), 3);
            Assert.Equal(canvas.Bounds.Width * 7 / 24, Canvas.GetLeft(bars[1]), 3);
        });
    }

    [Fact]
    public void APresetCountsTheHoursThatHaveNoData()
    {
        WithSlicer(Buckets(0, 1, 7, 8), slicer =>
        {
            slicer.FindControl<Button>("QF_3")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Equal(Epoch.AddHours(6), slicer.SelectionStart);
            Assert.Equal(Epoch.AddHours(9), slicer.SelectionEnd);
        });
    }

    [Fact]
    public void AKeptSelectionInTheQuietHoursStaysWhereItWas()
    {
        HeadlessUi.Run(() =>
        {
            var slicer = new TimeRangeSlicerControl();
            slicer.LoadData(Buckets(0, 1, 7, 8), "cpu", Epoch.AddHours(3), Epoch.AddHours(5));

            Assert.Equal(Epoch.AddHours(3), slicer.SelectionStart);
            Assert.Equal(Epoch.AddHours(5), slicer.SelectionEnd);
        });
    }

    // ---- the wait chart ---------------------------------------------------------------------

    [Fact]
    public void TheWaitChartDrawsTheHoursThatHaveNoData()
    {
        WithOverview(Range(0, 7), [Wait("alpha", 0), Wait("alpha", 6)], overview =>
        {
            var canvas = overview.FindControl<Canvas>("WaitStatsCanvas")!;
            var bars = Bars(overview);

            Assert.Equal(2, bars.Count);
            Assert.Equal(0, Canvas.GetLeft(bars[0]), 3);
            Assert.Equal(canvas.Bounds.Width * 6 / 7, Canvas.GetLeft(bars[1]), 3);
        });
    }

    /// <summary>Hours with data alone would put the two bars side by side: the bar's buckets show the interval is an hour.</summary>
    [Fact]
    public void TheWaitChartTakesItsStepFromTheBarsBucketsToo()
    {
        WithOverview([0, 1, 6], [Wait("alpha", 0), Wait("alpha", 6)], overview =>
        {
            var canvas = overview.FindControl<Canvas>("WaitStatsCanvas")!;

            Assert.Equal(canvas.Bounds.Width * 6 / 7, Canvas.GetLeft(Bars(overview)[1]), 3);
        });
    }

    [Theory]
    [InlineData(TimeDisplayMode.Utc, " (UTC)")]
    [InlineData(TimeDisplayMode.Server, " (Server)")]
    public void TheWaitChartTooltipGivesTheHour(TimeDisplayMode mode, string zone)
    {
        WithOverview(Range(0, 3), [Wait("alpha", 2), Wait("other", 2)], overview =>
        {
            var start = mode == TimeDisplayMode.Utc ? "2026-01-01 02:00 – 03:00" : "2025-12-31 21:00 – 22:00";
            var tips = Bars(overview).Select(r => (string)ToolTip.GetTip(r)!).ToList();

            Assert.Equal(2, tips.Count);
            Assert.All(tips, t => Assert.EndsWith($"\n{start}{zone}", t));
            Assert.StartsWith("alpha: ", tips[0]);
        }, mode, serverOffsetMinutes: -300);
    }

    [Fact]
    public void TheWaitChartDayLabelsAreApartWholeAndAtTheirLines()
    {
        WithOverview(Range(0, 720), Range(0, 720).Select(h => Wait("alpha", h)).ToList(), overview =>
        {
            var canvas = overview.FindControl<Canvas>("WaitStatsCanvas")!;
            var labels = canvas.Children.OfType<TextBlock>().Where(t => t.FontSize == 8).ToList();
            var lines = canvas.Children.OfType<Line>()
                .Where(l => l.StartPoint.X == l.EndPoint.X).Select(l => l.StartPoint.X).ToList();

            Assert.True(labels.Count > 2, $"only {labels.Count} day labels");
            Assert.All(labels, l => Assert.True(l.Bounds.Left >= 0 && l.Bounds.Right <= canvas.Bounds.Width,
                $"'{l.Text}' at {l.Bounds} is cut by a chart {canvas.Bounds.Width} wide"));
            // Right of its own line or left out: moved left it would name the day at another line.
            Assert.All(labels, l => Assert.Contains(lines, x => Math.Abs(x + 2 - Canvas.GetLeft(l)) < 0.01));
            for (var i = 1; i < labels.Count; i++)
                Assert.True(labels[i].Bounds.Left > labels[i - 1].Bounds.Right,
                    $"'{labels[i - 1].Text}' and '{labels[i].Text}' touch");
        });
    }

    // ---- the legend ---------------------------------------------------------------------------

    [Fact]
    public void TheLegendSaysHowItsDatabasesWerePicked()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview(topN: 3);
            var legend = overview.FindControl<WrapPanel>("DatabaseLegend")!;

            overview.ApplyMetrics(Metrics("alpha", "bravo", "charlie", "delta"));
            Assert.Contains("Top 3 databases by total CPU", LegendTexts(legend));

            overview.ApplyMetrics(Metrics("alpha", "bravo", "charlie"));
            Assert.Equal(["alpha", "bravo", "charlie"], LegendTexts(legend));
        });
    }

    // ---- the history length setting ---------------------------------------------------------

    [Fact]
    public void TheOverviewFollowsTheDefaultHistoryLength()
    {
        HeadlessUi.Run(() =>
        {
            var settings = AppSettingsService.Load();
            var before = settings.QueryStoreSlicerDays;
            try
            {
                settings.QueryStoreSlicerDays = 3;

                var overview = NewOverview(topN: 3);

                Assert.Equal(3, overview.HistoryDays);
            }
            finally
            {
                settings.QueryStoreSlicerDays = before;
            }
        });
    }

    // ---- the scrollbars -----------------------------------------------------------------------

    [Fact]
    public void NoScrollbarCoversTheHealthList()
    {
        InAShortWindow(overview =>
        {
            overview.ApplyStates(Enumerable.Range(0, 30)
                .Select(i => new DatabaseQueryStoreState { DatabaseName = $"database{i:00}", State = QueryStoreState.ReadWrite })
                .ToList());
        }, (overview, _) =>
        {
            var list = overview.FindControl<StackPanel>("StatesList")!;
            AssertClearOfTheScrollbar(list, list.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.Classes.Contains("stateValue")).ToList());
        });
    }

    [Fact]
    public void NoScrollbarCoversTheCardValues()
    {
        InAShortWindow(overview =>
        {
            overview.ApplyMetrics(Metrics(Enumerable.Range(0, 25).Select(i => $"database{i:00}").ToArray()));
        }, (overview, _) =>
        {
            var grid = overview.FindControl<Grid>("MetricsGrid")!;
            AssertClearOfTheScrollbar(grid, grid.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.Classes.Contains("barValue")).ToList());
        });
    }

    private static void AssertClearOfTheScrollbar(Control content, List<TextBlock> values)
    {
        var scroller = content.FindAncestorOfType<ScrollViewer>()!;
        var bar = scroller.GetVisualDescendants().OfType<ScrollBar>()
            .Single(b => b.Orientation == Orientation.Vertical && b.FindAncestorOfType<ScrollViewer>() == scroller);

        Assert.True(scroller.Extent.Height > scroller.Viewport.Height, "nothing to scroll, so the test says nothing");
        Assert.True(bar.IsVisible && bar.Bounds.Width > 0, "no scrollbar is shown");
        Assert.NotEmpty(values);

        var left = bar.TranslatePoint(default, scroller)!.Value.X;
        var right = values.Max(v => v.TranslatePoint(new Point(v.Bounds.Width, 0), scroller)!.Value.X);
        Assert.True(right <= left + 0.5, $"text ends at {right}, the scrollbar starts at {left}");
    }

    // ---- plumbing ------------------------------------------------------------------------------

    /// <summary>Buckets that carry no bucket minutes, so the step is guessed from them.</summary>
    private static List<QueryStoreTimeSlice> Buckets(params int[] hours) => BucketsOf(null, hours);

    private static List<QueryStoreTimeSlice> BucketsOf(int? minutes, params int[] hours) => hours.Select(h => new QueryStoreTimeSlice
    {
        IntervalStartUtc = Epoch.AddHours(h),
        BucketMinutes = minutes,
        TotalCpu = 100,
        TotalExecutions = 10,
    }).ToList();

    private static List<DatabaseTimeSlice> Daily(string database, params int[] hours) => hours.Select(h => new DatabaseTimeSlice
        { DatabaseName = database, IntervalStartUtc = Epoch.AddHours(h), BucketMinutes = 1440, TotalCpu = 100 }).ToList();

    private static int[] Range(int from, int count) => Enumerable.Range(from, count).ToArray();

    private static DatabaseWaitAmountTimeSlice Wait(string database, int hour) =>
        new() { DatabaseName = database, IntervalStartUtc = Epoch.AddHours(hour), WaitAmountHours = 1 };

    private static List<DatabaseMetrics> Metrics(params string[] names) => names
        .Select((n, i) => new DatabaseMetrics
        {
            DatabaseName = n,
            TotalCpu = 1000 - i,
            TotalDuration = 1000,
            TotalExecutions = 10,
            TotalReads = 123_456,
            TotalWrites = 123_456,
            TotalPhysicalReads = 123_456,
            TotalMemory = 1000,
        }).ToList();

    private static List<string> Tips(TimeRangeSlicerControl slicer) =>
        slicer.FindControl<Canvas>("SlicerCanvas")!.Children.OfType<Rectangle>()
            .Select(r => ToolTip.GetTip(r) as TextBlock)
            .Where(t => t != null)
            .Select(t => t!.Text!)
            .ToList();

    private static List<Rectangle> Bars(QueryStoreOverviewControl overview) =>
        overview.FindControl<Canvas>("WaitStatsCanvas")!.Children.OfType<Rectangle>().ToList();

    private static List<string?> LegendTexts(WrapPanel legend) =>
        legend.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();

    private static QueryStoreOverviewControl NewOverview(int? topN = null, int serverOffsetMinutes = 0) =>
        new(new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(), new ServerUtcOffset { Minutes = serverOffsetMinutes, ClockAhead = Epoch.AddDays(200) - DateTime.UtcNow },
            topN: topN);

    private static void Settle(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void WithSlicer(List<QueryStoreTimeSlice> data, Action<TimeRangeSlicerControl> body)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var slicer = new TimeRangeSlicerControl();
            var window = new Window { Content = slicer, Width = 816, Height = 300 };
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                window.Show();
                Settle(window);
                slicer.LoadData(data, "cpu");
                Settle(window);
                body(slicer);
            }
            finally
            {
                window.Close();
                TimeDisplayHelper.Current = before;
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    /// <summary>An Overview that has loaded: one database's buckets and its waits, with a second database outside the top one.</summary>
    private static void WithOverview(int[] sliceHours, List<DatabaseWaitAmountTimeSlice> waits,
        Action<QueryStoreOverviewControl> body, TimeDisplayMode mode = TimeDisplayMode.Utc, int serverOffsetMinutes = 0) =>
        WithOverview(sliceHours.Select(h => new DatabaseTimeSlice
                { DatabaseName = "alpha", IntervalStartUtc = Epoch.AddHours(h), TotalCpu = 100 }).ToList(),
            waits, body, mode, serverOffsetMinutes);

    private static void WithOverview(List<DatabaseTimeSlice> slices, List<DatabaseWaitAmountTimeSlice> waits,
        Action<QueryStoreOverviewControl> body, TimeDisplayMode mode = TimeDisplayMode.Utc, int serverOffsetMinutes = 0)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var window = new Window { Width = 1400, Height = 900 };
            try
            {
                TimeDisplayHelper.Current = mode;
                var overview = NewOverview(topN: 2, serverOffsetMinutes);
                window.Content = overview;
                window.Show();
                Settle(window);

                overview.FetchStates = _ => Task.FromResult(new List<DatabaseQueryStoreState>
                    { new() { DatabaseName = "alpha", State = QueryStoreState.ReadWrite } });
                overview.FetchTimeSlices = (_, _) =>
                    Task.FromResult((slices, new List<(string Database, string Error)>()));
                overview.FetchMetrics = (_, _, _, _) =>
                    Task.FromResult((Metrics("alpha", "other"), new List<(string Database, string Error)>()));
                overview.FetchWaits = (_, _, _, _) =>
                    Task.FromResult((waits, new List<(string Database, string Error)>()));

                var load = overview.LoadAsync();
                for (var i = 0; i < 200 && !load.IsCompleted; i++)
                    Dispatcher.UIThread.RunJobs();
                Assert.True(load.IsCompleted, "the dispatcher ran out of work first");
                Settle(window);

                body(overview);
            }
            finally
            {
                window.Close();
                TimeDisplayHelper.Current = before;
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private static void InAShortWindow(Action<QueryStoreOverviewControl> fill,
        Action<QueryStoreOverviewControl, Window> body)
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview(topN: 20);
            var window = new Window { Content = overview, Width = 1280, Height = 450 };
            try
            {
                window.Show();
                Settle(window);
                fill(overview);
                Settle(window);
                body(overview, window);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
