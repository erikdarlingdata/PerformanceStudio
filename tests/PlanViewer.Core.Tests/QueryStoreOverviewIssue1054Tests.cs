using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>The Overview's drill-down range, its average wait rate and its shared counts (#1054).</summary>
public class QueryStoreOverviewIssue1054Tests
{
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime At(double hour) => Epoch.AddHours(hour);

    // ---- the drill-down ------------------------------------------------------------------------

    /// <summary>The old bars stay up while a new range loads, and when it fails: they open their own range.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABarOpensTheRangeItWasDrawnFrom(bool newRangeFails) =>
        WithOverview(Hours("alpha", 48), [], overview =>
        {
            var opened = new List<(DateTime Start, DateTime End)>();
            overview.DrillDownRequested += (_, e) => opened.Add((e.StartUtc, e.EndUtc));
            var pending = new TaskCompletionSource<(List<DatabaseMetrics>, List<(string, string)>)>();
            overview.FetchMetrics = (_, _, _, _) => pending.Task;

            Preset(overview, "QF_3");
            Pump();
            Assert.True(overview.IsLoading);
            DrillDown(overview);

            if (newRangeFails)
                pending.SetException(new InvalidOperationException("no"));
            else
                pending.SetResult((Metrics("alpha"), []));
            for (var i = 0; i < 200 && overview.IsLoading; i++)
                Pump();
            Assert.False(overview.IsLoading);
            DrillDown(overview);

            var old = (At(24), At(48));
            Assert.Equal([old, newRangeFails ? old : (At(45), At(48))], opened);
        });

    // ---- the average wait rate -----------------------------------------------------------------

    /// <summary>A day at 1 s/sec, then an hour at 25: 49 hours of waits in 25 hours.</summary>
    [Fact]
    public void TheAverageWeightsABucketByItsLength() =>
        AssertAverage(1.96, "QF_720", [Slice("alpha", 0, 1440), Slice("alpha", 24, 60)],
            [Wait("alpha", 0, 1440, 1), Wait("alpha", 24, 60, 25)]);

    [Fact]
    public void TheAverageCountsTheQuietHours() =>
        AssertAverage(1, "QF_720", [Slice("alpha", 0, 60), Slice("alpha", 5, 60)],
            [Wait("alpha", 0, 60, 3), Wait("alpha", 5, 60, 3)]);

    /// <summary>One second a second in both hours, the second of them 15 minutes old.</summary>
    [Fact]
    public void ARunningBucketCountsOnlyTheTimeThatHasPassed() =>
        AssertAverage(1, "QF_720", [Slice("alpha", 0, 60), Slice("alpha", 1, 60)],
            [Wait("alpha", 0, 60, 1), Wait("alpha", 1, 60, 0.25)], now: 1.25);

    /// <summary>The last three hours of a day at 2 s/sec, beside an hourly database.</summary>
    [Fact]
    public void ADailyBucketGivesTheSelectedHoursTheirPart() =>
        AssertAverage(2, "QF_3", [Slice("alpha", 0, 1440), .. Hours("bravo", 24)], [Wait("alpha", 0, 1440, 2)]);

    /// <summary>A clock that reads earlier than the start of the last bucket says nothing about it.</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(0.5)]
    public void ASlowClockTakesNothingFromTheAverage(double now) =>
        AssertAverage(2, "QF_720", [Slice("alpha", 0, 60), Slice("alpha", 1, 60)],
            [Wait("alpha", 0, 60, 1), Wait("alpha", 1, 60, 3)], now);

    private static void AssertAverage(double expected, string preset, List<DatabaseTimeSlice> slices,
        List<DatabaseWaitAmountTimeSlice> waits, double now = 5000) =>
        WithOverview(slices, waits, overview =>
        {
            Preset(overview, preset);
            for (var i = 0; i < 200 && overview.IsLoading; i++)
                Pump();

            var text = overview.FindControl<Canvas>("WaitStatsCanvas")!.Children.OfType<Border>()
                .Select(b => ((TextBlock)b.Child!).Text!).Single();
            Assert.EndsWith(" " + WaitRatioFormatter.Format(expected), text);
        }, now);

    // ---- the cards -----------------------------------------------------------------------------

    /// <summary>One hour of a day with 10 executions of 100 ms has 0.42 of them.</summary>
    [Fact]
    public void ASharedCountIsRoundedAndTheAverageIsNot()
    {
        var hour = new DatabaseMetrics { DatabaseName = "alpha", TotalCpu = 1000 / 24.0, TotalExecutions = 10 / 24.0 };
        Assert.Equal(100, hour.AvgCpu, 6);

        var tail = QueryStoreOverviewControl.BuildBarRows([hour, hour], [], metricIndex: 0, showAverages: true);
        Assert.Equal(100, tail.Single().Value, 6);

        static string Whole(double value) =>
            QueryStoreOverviewControl.FormatMetric(value, QueryStoreOverviewControl.MetricUnit.WholeCount);
        Assert.Equal("<1", Whole(10 / 24.0));
        Assert.Equal("3", Whole(2.6));
        Assert.Equal("0", Whole(0));
        Assert.Equal("500K", Whole(500_000.4));
        Assert.Equal("123,457", QueryStoreOverviewControl.FormatMetricExact(
            123_456.7, QueryStoreOverviewControl.MetricUnit.WholeCount));
    }

    [Fact]
    public void TheCardsWriteTotalCountsWhole() =>
        WithOverview(Hours("alpha", 2), [], overview =>
        {
            overview.ApplyMetrics([new()
            {
                DatabaseName = "alpha", TotalCpu = 1, TotalExecutions = 3.4, TotalReads = 6.8,
            }]);
            Assert.Contains("3", CardValues(overview));
            Assert.Contains("7", CardValues(overview));

            overview.FindControl<RadioButton>("AvgModeToggle")!.IsChecked = true;
            Assert.Contains("3", CardValues(overview)); // executions stay a count
            Assert.Contains("2", CardValues(overview));
        });

    // ---- plumbing ------------------------------------------------------------------------------

    private static List<string?> CardValues(QueryStoreOverviewControl overview) =>
        overview.FindControl<Grid>("MetricsGrid")!.GetLogicalDescendants().OfType<TextBlock>()
            .Where(t => t.Classes.Contains("barValue")).Select(t => t.Text).ToList();

    private static DatabaseTimeSlice Slice(string database, int hour, int minutes) =>
        new() { DatabaseName = database, IntervalStartUtc = At(hour), BucketMinutes = minutes, TotalCpu = 100 };

    private static List<DatabaseTimeSlice> Hours(string database, int count) =>
        Enumerable.Range(0, count).Select(h => Slice(database, h, 60)).ToList();

    private static DatabaseWaitAmountTimeSlice Wait(string database, int hour, int minutes, double ratio) =>
        new() { DatabaseName = database, IntervalStartUtc = At(hour), BucketMinutes = minutes, WaitAmountHours = ratio };

    private static List<DatabaseMetrics> Metrics(params string[] names) =>
        names.Select(n => new DatabaseMetrics { DatabaseName = n, TotalCpu = 100, TotalExecutions = 1 }).ToList();

    private static void Preset(QueryStoreOverviewControl overview, string button) =>
        overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!
            .FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void DrillDown(QueryStoreOverviewControl overview)
    {
        var bar = overview.FindControl<Grid>("MetricsGrid")!.GetLogicalDescendants().OfType<Border>()
            .First(b => b.ContextMenu != null);
        bar.ContextMenu!.Items.OfType<MenuItem>().Single().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static void Pump()
    {
        for (var i = 0; i < 20; i++)
            Dispatcher.UIThread.RunJobs();
    }

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }

    /// <summary>A loaded Overview in UTC mode, with the server's clock at this hour.</summary>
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
                    new NoCredentials(), new ServerUtcOffset(), topN: 3)
                {
                    ServerUtcNow = () => At(now), // stands still, however long the load takes
                };
                window.Content = overview;
                window.Show();
                window.UpdateLayout();
                Pump();

                var names = slices.Select(s => s.DatabaseName).Distinct().ToArray();
                overview.FetchStates = _ => Task.FromResult(names
                    .Select(n => new DatabaseQueryStoreState { DatabaseName = n, State = QueryStoreState.ReadWrite })
                    .ToList());
                overview.FetchTimeSlices = (_, _) =>
                    Task.FromResult((slices, new List<(string Database, string Error)>()));
                overview.FetchMetrics = (_, _, _, _) =>
                    Task.FromResult((Metrics(names), new List<(string Database, string Error)>()));
                overview.FetchWaits = (_, _, _, _) =>
                    Task.FromResult((waits, new List<(string Database, string Error)>()));

                var load = overview.LoadAsync();
                for (var i = 0; i < 200 && !load.IsCompleted; i++)
                    Pump();
                Assert.True(load.IsCompleted, "the dispatcher ran out of work first");
                window.UpdateLayout();
                Pump();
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
