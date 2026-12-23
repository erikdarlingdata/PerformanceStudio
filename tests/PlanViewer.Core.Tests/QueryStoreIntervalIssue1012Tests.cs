using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Query Store intervals from a minute to a day, on the Overview, the time slicer and History (#1012).
/// Times are hours after the first day's midnight, so 24 is the second day.
/// </summary>
public class QueryStoreIntervalIssue1012Tests
{
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime At(double hour) => Epoch.AddHours(hour);

    private static QueryStoreTimeSlice Bucket(int hour, int? minutes) => new()
    {
        IntervalStartUtc = At(hour),
        BucketMinutes = minutes,
        TotalCpu = 100,
        TotalExecutions = 10,
    };

    // ---- the wait rate ------------------------------------------------------------------------

    /// <summary>The same divisor as the ribbon's: the bucket's length, the open one in full.</summary>
    [Theory]
    [InlineData(1440, 1.0)]
    [InlineData(600, 2.4)]
    [InlineData(60, 24.0)]
    [InlineData(15, 24.0)]
    [InlineData(null, 24.0)]
    public void AWaitRateIsOverTheTimeTheBucketCovers(int? minutes, double ratio)
    {
        var table = new DataTable();
        table.Columns.Add("bucket_hour", typeof(DateTime));
        table.Columns.Add("wait_ratio", typeof(double));
        table.Columns.Add("bucket_minutes", typeof(int));
        table.Rows.Add(Epoch, 24.0, (object?)minutes ?? DBNull.Value);
        using var reader = table.CreateDataReader();
        Assert.True(reader.Read());

        var slice = QueryStoreOverviewService.ReadWaitAmount(reader, "alpha");

        Assert.Equal(ratio, slice.WaitAmountHours, 6);
        Assert.Equal(minutes, slice.BucketMinutes);
        Assert.Equal(Epoch, slice.IntervalStartUtc);
    }

    [Fact]
    public void ADailyDatabaseBesideAnHourlyOneHasItsRateInEveryHourOfItsDay()
    {
        List<DatabaseTimeSlice> slices =
        [
            Slice("alpha", 0, 1440), Slice("alpha", 24, 1440),
            Slice("bravo", 24, 60), Slice("bravo", 25, 60),
        ];

        WithOverview(slices, [Wait("alpha", 24, 1440, 1), Wait("bravo", 25, 60, 2)], overview =>
        {
            var daily = Bars(overview).Where(r => Tip(r).StartsWith("alpha: ")).ToList();

            Assert.Equal(24, daily.Count);
            Assert.All(daily, r => Assert.Equal("alpha: 1.0 s/sec\n2026-01-02 00:00 \u2013 2026-01-03 00:00 (UTC)", Tip(r)));
            Assert.All(daily, r => Assert.Equal(daily[0].Height, r.Height, 6));
            var hourly = Assert.Single(Bars(overview), r => Tip(r).StartsWith("bravo: "));
            Assert.Equal("bravo: 2.0 s/sec\n2026-01-02 01:00 \u2013 02:00 (UTC)", Tip(hourly));
        });
    }

    /// <summary>A range inside a daily database's day is not drawn from the day's start.</summary>
    [Fact]
    public void TheWaitChartStaysInTheRangeInsideADailyDay() =>
        WithOverview([Slice("alpha", 24, 1440), Slice("bravo", 24, 60)], [Wait("alpha", 24, 1440, 1)], overview =>
        {
            Type(overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!, 34, 37);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(3, Bars(overview).Count);
        });

    // ---- the quick ranges ---------------------------------------------------------------------

    /// <summary>Three daily buckets, the last one open. The clock is the server's.</summary>
    [Theory]
    [InlineData(48.5, "QF_24", 24)]
    [InlineData(48.5, "QF_3", 24)]
    [InlineData(48.5, "QF_48", 0)]
    [InlineData(60.5, "QF_24", 24)] // mid-day: the 24 hours reach into yesterday
    [InlineData(71.5, "QF_24", 48)]
    [InlineData(5000, "QF_24", 48)] // old data: counted back from its end
    [InlineData(-100, "QF_24", 48)] // a clock before the last bucket is not used
    public void AQuickRangeCountsBackFromTheCurrentHourNotFromTheOpenDaysEnd(double now, string button, int from) =>
        WithSlicer([Bucket(0, 1440), Bucket(24, 1440), Bucket(48, 1440)], slicer =>
        {
            Click(slicer, button);

            Assert.Equal(At(from), slicer.SelectionStart);
            Assert.Equal(At(72), slicer.SelectionEnd);
        }, now: now);

    [Fact]
    public void TheDefaultRangeHoldsYesterdayJustAfterMidnight() =>
        WithSlicer([Bucket(0, 1440), Bucket(24, 1440), Bucket(48, 1440)], slicer =>
        {
            Assert.Equal(At(24), slicer.SelectionStart);
            Assert.Equal(At(72), slicer.SelectionEnd);
        }, now: 48.5);

    [Fact]
    public void AnOpenHourStillGivesTwentyFourHours() =>
        WithSlicer(Enumerable.Range(0, 48).Select(h => Bucket(h, 60)).ToList(), slicer =>
        {
            Click(slicer, "QF_24");

            Assert.Equal(At(24), slicer.SelectionStart);
            Assert.Equal(At(48), slicer.SelectionEnd);
        }, now: 47.2);

    [Fact]
    public void TheClockIsTheServersNotThisMachines()
    {
        HeadlessUi.Run(() =>
        {
            var slicer = new TimeRangeSlicerControl
            {
                ServerOffset = new ServerUtcOffset { ClockAhead = At(48.5) - DateTime.UtcNow },
            };

            slicer.LoadData([Bucket(0, 1440), Bucket(24, 1440), Bucket(48, 1440)], "cpu");

            Assert.Equal(At(24), slicer.SelectionStart);
        });
    }

    // ---- a daily database beside an hourly one on the time slicer ----------------------------

    /// <summary>Alpha is daily, and its second day is open at 06:30 on the server's clock.</summary>
    [Fact]
    public void ADailyDatabasesTotalsAreSharedOverTheHoursOfAnHourlyAxis() =>
        WithOverview([Slice("alpha", 0, 1440, 2400), Slice("alpha", 24, 1440, 700), Slice("bravo", 24, 60)], [],
            overview =>
            {
                var tips = SlicerTips(overview);

                // The first day's 24 hours, then 00:00 to 07:00 of the second: none to come.
                Assert.Equal(31, tips.Count);
                Assert.All(tips.Where((_, i) => i != 24), t => Assert.StartsWith("Total CPU (ms): 100.00\n", t));
                Assert.StartsWith("Total CPU (ms): 200.00\n2026-01-02 00:00", tips[24]); // bravo's 100 on top
                Assert.All(tips, t => Assert.EndsWith(" (UTC)\nIncludes an even share of a daily interval", t));
            }, now: 30.5);

    /// <summary>The open day of a daily-only chart keeps its whole bar.</summary>
    [Theory]
    [InlineData(60, 1)]
    [InlineData(1440, 24)]
    public void AChartOfOneIntervalLengthIsNotShared(int minutes, int second) =>
        WithOverview([Slice("alpha", 0, minutes), Slice("bravo", second, minutes)], [], overview =>
        {
            var tips = SlicerTips(overview);

            Assert.Equal(2, tips.Count);
            Assert.All(tips, t => Assert.StartsWith("Total CPU (ms): 100.00\n", t));
            Assert.All(tips, t => Assert.EndsWith(" (UTC)", t));
        }, now: second + 6.5);

    /// <summary>Bravo goes hourly at 14:00, so alpha's day has one place of 14 hours and ten of one.</summary>
    [Fact]
    public void ASharedTotalFollowsTheTimeOfEachPlaceAndAddsUp()
    {
        var daily = Slice("alpha", 0, 1440, 240);
        daily.TotalExecutions = 10;
        List<DatabaseTimeSlice> slices = [daily, Slice("bravo", 0, 840), Slice("bravo", 14, 60)];
        var stepAt = QueryStoreTimeline.StepAt(slices.GroupBy(s => s.DatabaseName)
            .Select(db => db.Select(s => (s.IntervalStartUtc, s.BucketMinutes))));

        var spread = QueryStoreTimeline.Spread(slices, stepAt, At(5000));

        var alpha = spread.Where(s => s.DatabaseName == "alpha").ToList();
        Assert.Equal(new[] { 0 }.Concat(Enumerable.Range(14, 10)).Select(h => At(h)), alpha.Select(s => s.IntervalStartUtc));
        Assert.Equal(140, alpha[0].TotalCpu, 6);
        Assert.All(alpha.Skip(1), s => Assert.Equal(10, s.TotalCpu, 6));
        Assert.Equal(10, alpha.Sum(s => s.TotalExecutions));
        Assert.Equal(slices.Skip(1), spread.Where(s => s.DatabaseName == "bravo"));
    }

    // ---- a typed range beside an hourly database ----------------------------------------------

    /// <summary>One database daily for two days, one hourly on the second, quiet from 09:00 to 12:00.</summary>
    [Theory]
    [InlineData(36)] // quiet between two hours with data
    [InlineData(32)] // quiet from there on: the axis still reaches the end of the daily database's day
    public void ARangeInsideADailyDatabasesDayIsNotRefused(int hourlyResumes) =>
        WithMixedOverview(hourlyResumes, slicer =>
        {
            var applied = Type(slicer, 33, 36);

            Assert.Null(slicer.CurrentRangeValidation);
            Assert.Equal((At(33), At(36)), applied);
        });

    [Fact]
    public void ARangeAfterTheCurrentHourIsStillRefused() =>
        WithMixedOverview(32, slicer =>
        {
            Type(slicer, 44, 46);

            Assert.Equal("There is no data in this range.", slicer.CurrentRangeValidation);
        }, now: 40.5);

    private static void WithMixedOverview(int hourlyResumes, Action<TimeRangeSlicerControl> body,
        double now = 5000)
    {
        var hours = Enumerable.Range(24, 9).Concat(hourlyResumes > 32 ? [hourlyResumes] : []);
        WithOverview(
            [Slice("alpha", 0, 1440), Slice("alpha", 24, 1440), .. hours.Select(h => Slice("bravo", h, 60))], [],
            overview => body(overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!), now);
    }

    // ---- a change of interval part way through a day ------------------------------------------

    /// <summary>Hourly, then daily from 15:00, then nothing until the fifth day.</summary>
    [Fact]
    public void TheQuietDaysAfterAChangeToDailyStartAtMidnight() =>
        WithSlicer([Bucket(13, 60), Bucket(15, 540), Bucket(96, 1440)], slicer =>
        {
            var times = slicer.FindControl<Canvas>("SlicerCanvas")!.Children.OfType<Rectangle>()
                .Select(r => ToolTip.GetTip(r) as TextBlock).Where(t => t != null)
                .Select(t => t!.Text!.Split('\n')[1][..16]).ToList();

            Assert.Equal(
                new[] { 13, 14, 15, 24, 48, 72, 96 }.Select(h => At(h).ToString("yyyy-MM-dd HH:mm")), times);
        });

    [Fact]
    public void TheWaitRibbonPutsThemAtMidnightToo()
    {
        HeadlessUi.Run(() =>
        {
            var ribbon = new WaitStatsRibbonControl();
            var window = new Window { Content = ribbon, Width = 700, Height = 300 };
            try
            {
                window.Show();
                Settle(window);
                ribbon.SetData(new[] { (13, 60), (15, 540), (96, 1440) }.Select(b => new WaitCategoryTimeSlice
                {
                    IntervalStartUtc = At(b.Item1), BucketMinutes = b.Item2, WaitCategoryDesc = "CPU", WaitRatio = 1,
                }).ToList());
                Settle(window);

                var canvas = ribbon.FindControl<Canvas>("RibbonCanvas")!;
                var lefts = canvas.Children.OfType<Rectangle>().Select(Canvas.GetLeft).ToList();

                // 13:00, 14:00, 15:00 and then a column a day: seven, with the last at the seventh.
                Assert.Equal(canvas.Bounds.Width * 6 / 7, lefts[^1], 3);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ---- a drag that loses the pointer --------------------------------------------------------

    [Fact]
    public void ADragThatLosesThePointerPutsTheRangeBackAndFetchesNothing()
    {
        HeadlessUi.Run(() =>
        {
            var slicer = new TimeRangeSlicerControl();
            var window = new Window { Content = slicer, Width = 816, Height = 300 };
            try
            {
                window.Show();
                Settle(window);
                slicer.LoadData(Enumerable.Range(0, 48).Select(h => Bucket(h, 60)).ToList(), "cpu");
                Settle(window);
                var canvas = slicer.FindControl<Canvas>("SlicerCanvas")!;
                var width = slicer.FindControl<Border>("SlicerBorder")!.Bounds.Width;
                IPointer? pointer = null;
                canvas.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
                    handledEventsToo: true);
                var fired = 0;
                slicer.RangeChanged += (_, _) => fired++;
                Point Spot(double x) => canvas.TranslatePoint(new Point(x, 60), window)!.Value;
                var label = slicer.FindControl<TextBlock>("RangeLabel")!;
                var (start, end, text) = (slicer.SelectionStart, slicer.SelectionEnd, label.Text);

                window.MouseDown(Spot(width / 2), MouseButton.Left); // the left handle
                window.MouseMove(Spot(width / 4));
                Assert.NotEqual(start, slicer.SelectionStart);
                pointer!.Capture(null);
                window.MouseMove(Spot(width / 8));

                Assert.Equal(start, slicer.SelectionStart);
                Assert.Equal(end, slicer.SelectionEnd);
                Assert.Equal(text, label.Text);
                Assert.Equal(0, fired);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ---- the tooltip --------------------------------------------------------------------------

    [Fact]
    public void ASmallAverageInTheTooltipIsNotZero()
    {
        var bucket = Bucket(0, 60);
        bucket.TotalWrites = 0.04; // over 10 executions

        WithSlicer([bucket, Bucket(1, 60)], slicer =>
        {
            slicer.SetMetric("avg-writes");

            var tips = slicer.FindControl<Canvas>("SlicerCanvas")!.Children.OfType<Rectangle>()
                .Select(r => ToolTip.GetTip(r) as TextBlock).Where(t => t != null).Select(t => t!.Text!).ToList();

            Assert.StartsWith("Avg Writes: 0.004\n", tips[0]);
            Assert.StartsWith("Avg Writes: 0.00\n", tips[1]);
        });
    }

    // ---- Full History -------------------------------------------------------------------------

    [Fact]
    public void FullHistoryAsksForMoreThanTheDefaultHistoryLength()
    {
        HeadlessUi.Run(() =>
        {
            var history = new QueryStoreHistoryControl("", "0x1", "select 1;", "master", new ServerUtcOffset(),
                slicerStartUtc: At(0), slicerEndUtc: At(1), slicerDaysBack: 7)
            {
            };
            var asked = new List<(DateTime Start, DateTime End)>();
            history.RangeFetcher = (from, to, _) =>
            {
                asked.Add((from, to));
                return Task.FromResult(new List<QueryStoreHistoryRow>());
            };
            Assert.Equal((At(0), At(1)), history.HistoryRange());

            history.FindControl<RadioButton>("FullHistoryButton")!.IsChecked = true;
            Dispatcher.UIThread.RunJobs();

            var (start, end) = asked[^1];
            Assert.True(start < DateTime.UtcNow.AddYears(-20), $"starts at {start:O}");
            Assert.True(end > DateTime.UtcNow.AddYears(1), $"ends at {end:O}");
        });
    }

    // ---- no readable database any more --------------------------------------------------------

    [Fact]
    public void TheOverviewIsClearedWhenNoDatabaseCanBeRead()
    {
        WithOverview([Slice("alpha", 0, 60), Slice("alpha", 1, 60)], [Wait("alpha", 1, 60, 1)], overview =>
        {
            var slicer = overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!;
            var cards = overview.FindControl<Grid>("MetricsGrid")!;
            int CardTexts() => Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(cards)
                .OfType<TextBlock>().Count(t => t.Classes.Contains("barValue"));
            Assert.NotEmpty(Bars(overview));
            Assert.True(CardTexts() > 0);

            overview.FetchStates = _ => Task.FromResult(new List<DatabaseQueryStoreState>
                { new() { DatabaseName = "alpha", State = QueryStoreState.Off } });
            Load(overview);

            Assert.Null(slicer.SelectionStart);
            Assert.Empty(slicer.FindControl<Canvas>("SlicerCanvas")!.Children);
            Assert.Equal(0, CardTexts());
            Assert.Empty(Bars(overview));
        });
    }

    /// <summary>Three equal buckets of 0.1 sum to a little over three times 0.1.</summary>
    [Fact]
    public void TheOverviewNamesTheAverageOfEqualBuckets()
    {
        WithOverview([Slice("alpha", 0, 60), Slice("alpha", 1, 60), Slice("alpha", 2, 60)],
            [Wait("alpha", 0, 60, 0.1), Wait("alpha", 1, 60, 0.1), Wait("alpha", 2, 60, 0.1)], overview =>
            {
                Assert.Equal(3, Bars(overview).Count);
                var labels = overview.FindControl<Canvas>("WaitStatsCanvas")!.Children.OfType<Border>()
                    .Select(b => (b.Child as TextBlock)?.Text);
                Assert.Contains(labels, t => t != null && t.StartsWith("avg: ", StringComparison.Ordinal));
            });
    }

    // ---- plumbing ------------------------------------------------------------------------------

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }

    private static void Settle(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    /// <summary>A slicer in a window in UTC mode, with the server's clock at this hour.</summary>
    private static void WithSlicer(List<QueryStoreTimeSlice> data, Action<TimeRangeSlicerControl> body,
        Func<DateTime, TimeSpan>? stepAt = null, double now = 5000)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var culture = CultureInfo.CurrentCulture;
            var slicer = new TimeRangeSlicerControl { ServerUtcNow = () => At(now) };
            var window = new Window { Content = slicer, Width = 1200, Height = 400 };
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                window.Show();
                Settle(window);
                slicer.LoadData(data, "cpu", stepAt: stepAt);
                Settle(window);
                body(slicer);
            }
            finally
            {
                window.Close();
                TimeDisplayHelper.Current = before;
                CultureInfo.CurrentCulture = culture;
            }
        });
    }

    private static void WithSlicer(List<QueryStoreTimeSlice> data, Action<TimeRangeSlicerControl> body, double now) =>
        WithSlicer(data, body, null, now);

    private static (DateTime, DateTime) Type(TimeRangeSlicerControl slicer, int fromHour, int toHour)
    {
        Click(slicer, "QF_Custom");
        slicer.FindControl<CalendarDatePicker>("StartDatePicker")!.SelectedDate = At(fromHour).Date;
        slicer.FindControl<TimePicker>("StartTimePicker")!.SelectedTime = At(fromHour).TimeOfDay;
        slicer.FindControl<CalendarDatePicker>("EndDatePicker")!.SelectedDate = At(toHour).Date;
        slicer.FindControl<TimePicker>("EndTimePicker")!.SelectedTime = At(toHour).TimeOfDay;
        Click(slicer, "PopupApplyButton");
        return (slicer.SelectionStart!.Value, slicer.SelectionEnd!.Value);
    }

    private static void Click(TimeRangeSlicerControl slicer, string buttonName) =>
        slicer.FindControl<Button>(buttonName)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static DatabaseTimeSlice Slice(string database, int hour, int minutes, double cpu = 100) =>
        new() { DatabaseName = database, IntervalStartUtc = At(hour), BucketMinutes = minutes, TotalCpu = cpu };

    private static List<string> SlicerTips(QueryStoreOverviewControl overview) =>
        overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!
            .FindControl<Canvas>("SlicerCanvas")!.Children.OfType<Rectangle>()
            .Select(r => ToolTip.GetTip(r) as TextBlock).Where(t => t != null).Select(t => t!.Text!).ToList();

    private static DatabaseWaitAmountTimeSlice Wait(string database, int hour, int minutes, double ratio) =>
        new() { DatabaseName = database, IntervalStartUtc = At(hour), BucketMinutes = minutes, WaitAmountHours = ratio };

    private static List<Rectangle> Bars(QueryStoreOverviewControl overview) =>
        overview.FindControl<Canvas>("WaitStatsCanvas")!.Children.OfType<Rectangle>().ToList();

    private static string Tip(Control control) => (string)ToolTip.GetTip(control)!;

    private static void Load(QueryStoreOverviewControl overview)
    {
        var load = overview.LoadAsync();
        for (var i = 0; i < 200 && !load.IsCompleted; i++)
            Dispatcher.UIThread.RunJobs();
        Assert.True(load.IsCompleted, "the dispatcher ran out of work first");
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The Overview in UTC mode, with the server's clock at this hour.</summary>
    private static void WithOverview(List<DatabaseTimeSlice> slices, List<DatabaseWaitAmountTimeSlice> waits,
        Action<QueryStoreOverviewControl> body, double now = 5000)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var culture = CultureInfo.CurrentCulture;
            var window = new Window { Width = 1400, Height = 900 };
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                var overview = new QueryStoreOverviewControl(
                    new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                    new NoCredentials(), new ServerUtcOffset { ClockAhead = At(now) - DateTime.UtcNow }, topN: 3);
                window.Content = overview;
                window.Show();
                Settle(window);

                var names = slices.Select(s => s.DatabaseName).Distinct().ToList();
                overview.FetchStates = _ => Task.FromResult(names
                    .Select(n => new DatabaseQueryStoreState { DatabaseName = n, State = QueryStoreState.ReadWrite })
                    .ToList());
                overview.FetchTimeSlices = (_, _) =>
                    Task.FromResult((slices, new List<(string Database, string Error)>()));
                overview.FetchMetrics = (_, _, _, _) => Task.FromResult((
                    names.Select(n => new DatabaseMetrics { DatabaseName = n, TotalCpu = 100, TotalExecutions = 1 }).ToList(),
                    new List<(string Database, string Error)>()));
                overview.FetchWaits = (_, _, _, _) =>
                    Task.FromResult((waits, new List<(string Database, string Error)>()));

                Load(overview);
                Settle(window);
                body(overview);
            }
            finally
            {
                window.Close();
                TimeDisplayHelper.Current = before;
                CultureInfo.CurrentCulture = culture;
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
