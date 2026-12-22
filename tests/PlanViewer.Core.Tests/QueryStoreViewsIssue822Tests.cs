using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #822: the Query Store time slicer, History and Overview. A dragged range covers whole hours, a
/// typed range with no data says so, a range switch that does not finish goes back to the range on
/// screen, only the newest Overview load ends the loading state, and a database that could not be
/// read is named rather than drawn as zero.
///
/// <para>No server is used. The Overview's four fetches are replaced through its seams, and the
/// History is built with a connection string SqlClient refuses before any socket.</para>
/// </summary>
public class QueryStoreViewsIssue822Tests
{
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string NotAConnectionString = "this is not a connection string";

    // ---- the slicer: whole buckets ---------------------------------------------------------

    /// <summary>A box from 10:03 to 11:03 has to cover the 10:00 interval as well as the 11:00 one.</summary>
    [Fact]
    public void ABoxThatStartsInsideAnHourCoversThatHour()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig(Hours(48));
            rig.Drag(10.05 / 48, 11.05 / 48);

            AssertNear(Epoch.AddHours(10), rig.Slicer.SelectionStart);
            AssertNear(Epoch.AddHours(12), rig.Slicer.SelectionEnd);
            AssertNear(Epoch.AddHours(10), rig.Args!.StartUtc);
            AssertNear(Epoch.AddHours(12), rig.Args.EndUtc);
        });
    }

    [Fact]
    public void CtrlWheelStepsByWholeBucketsBothWays()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig(Hours(48)); // the 24h preset: hours 24 to 48

            rig.Wheel(0.75, +1);
            var zoomedIn = (rig.Args!.EndUtc - rig.Args.StartUtc).TotalHours;
            Assert.Equal(20, zoomedIn, 6);
            AssertWholeHour(rig.Args.StartUtc);
            AssertWholeHour(rig.Args.EndUtc);

            rig.Wheel(0.75, -1);
            var zoomedOut = (rig.Args!.EndUtc - rig.Args.StartUtc).TotalHours;
            Assert.Equal(24, zoomedOut, 6);
            AssertWholeHour(rig.Args.StartUtc);
        });
    }

    /// <summary>At one bucket, another notch in has nothing to do and must not stick or refetch.</summary>
    [Fact]
    public void CtrlWheelReachesOneBucketAndStopsThere()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig(Hours(48));
            for (var i = 0; i < 40; i++)
                rig.Wheel(0.75, +1);

            Assert.Equal(1, (rig.Args!.EndUtc - rig.Args.StartUtc).TotalHours, 6);
            AssertNear(Epoch.AddHours(36), rig.Args.StartUtc); // the hour under the pointer
            var fired = rig.Fired;

            rig.Wheel(0.75, +1);
            Assert.Equal(fired, rig.Fired);
        });
    }

    /// <summary>
    /// With a daily interval, a selection ends with the last day it covers. The queries take the
    /// intervals that start before it, so the next day is not read.
    /// </summary>
    [Fact]
    public void ABoxOverDailyBucketsEndsWithItsLastDay()
    {
        HeadlessUi.Run(() =>
        {
            var days = Enumerable.Range(0, 4).Select(d => Bucket(d * 24)).ToList();
            days.ForEach(b => b.BucketMinutes = 1440);
            using var rig = new Rig(days);
            rig.Click("QF_3"); // moves the handles away from where the box starts
            rig.Drag(0.1 / 4, 1.5 / 4);

            AssertNear(Epoch, rig.Slicer.SelectionStart);
            AssertNear(Epoch.AddHours(48), rig.Slicer.SelectionEnd);
        });
    }

    // ---- the slicer: a typed range ---------------------------------------------------------

    [Theory]
    [InlineData(2, 5)]   // inside the gap between 02:00 and 08:00
    [InlineData(22, 23)] // after the last bucket
    public void ATypedRangeWithNoDataSaysSoAndStaysOpen(int fromHour, int toHour)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                using var rig = new Rig(WithAGap());
                var start = rig.Slicer.SelectionStart;
                var end = rig.Slicer.SelectionEnd;

                rig.Click("QF_Custom");
                rig.Type(TimeSpan.FromHours(fromHour), TimeSpan.FromHours(toHour));
                rig.Click("PopupApplyButton");

                Assert.Equal("There is no data in this range.", rig.Slicer.CurrentRangeValidation);
                Assert.True(rig.Slicer.FindControl<Avalonia.Controls.Primitives.Popup>("DateTimePopup")!.IsOpen);
                Assert.Equal(0, rig.Fired);
                Assert.Equal(start, rig.Slicer.SelectionStart);
                Assert.Equal(end, rig.Slicer.SelectionEnd);
            }
            finally
            {
                TimeDisplayHelper.Current = before;
            }
        });
    }

    [Fact]
    public void ATypedRangeInsideAnHourCoversThatHour()
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                using var rig = new Rig(Hours(48));

                rig.Type(new TimeSpan(10, 15, 0), new TimeSpan(10, 45, 0));
                rig.Click("PopupApplyButton");

                AssertNear(Epoch.AddHours(10), rig.Args!.StartUtc);
                AssertNear(Epoch.AddHours(11), rig.Args.EndUtc);
            }
            finally
            {
                TimeDisplayHelper.Current = before;
            }
        });
    }

    // ---- a display mode change (fixed by #826, pinned here) --------------------------------

    [Fact]
    public void TheOverviewSlicerLabelFollowsAModeChange()
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var window = new Window { Width = 1200, Height = 700 };
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                var overview = NewOverview(new ServerUtcOffset { Minutes = -300 });
                window.Content = overview;
                window.Show();
                var slicer = overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!;
                slicer.LoadData(Hours(48), "cpu");
                var label = slicer.FindControl<TextBlock>("RangeLabel")!;
                Assert.StartsWith("2026-01-02 00:00", label.Text);

                TimeDisplayHelper.Current = TimeDisplayMode.Server;

                Assert.StartsWith("2026-01-01 19:00", label.Text);
            }
            finally
            {
                window.Close();
                TimeDisplayHelper.Current = before;
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void AfterAModeChangeABoxInHistorySelectsTheDotsItCovers()
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var window = new Window { Width = 1200, Height = 900 };
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                var history = NewHistory("", new ServerUtcOffset { Minutes = -300 });
                Show(history, Row("0xAAAA", 0), Row("0xBBBB", 10));
                window.Content = history;
                window.Show();

                TimeDisplayHelper.Current = TimeDisplayMode.Server;

                var moved = Epoch.AddHours(10).AddMinutes(-300).ToOADate();
                var scatters = (List<(ScottPlot.Plottables.Scatter Scatter, string Label, string PlanHash)>)
                    GetField(history, "_scatters")!;
                var dot = scatters.Single(s => s.PlanHash == "0xBBBB").Scatter.Data.GetScatterPoints().Single();
                Assert.Equal(moved, dot.X, 6);

                Invoke(history, "HandleBoxSelection",
                    new ScottPlot.Coordinates(moved - 0.01, -1), new ScottPlot.Coordinates(moved + 0.01, 1));
                Assert.Equal("0xBBBB", history.GetSelectedPlanHash(fromChart: true));
            }
            finally
            {
                window.Close();
                TimeDisplayHelper.Current = before;
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    // ---- History: a range switch that does not finish --------------------------------------

    [Fact]
    public void AFailedRangeSwitchGoesBackToTheShownRangeAndCanBeTriedAgain()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory(NotAConnectionString);
            Show(history, Row("0xAAAA", 0)); // full history, the only range without a slicer range
            var loads = CountLoads(history);

            ChooseRange(history, "RangePeriodButton");

            Assert.Equal(1, loads());
            AssertActive(history, "FullHistoryButton", "RangePeriodButton");

            ChooseRange(history, "RangePeriodButton");
            Assert.Equal(2, loads());
        });
    }

    [Fact]
    public void ACancelledRangeSwitchGoesBackToTheShownRange()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory(NotAConnectionString);
            Show(history, Row("0xAAAA", 0));
            var status = history.FindControl<TextBlock>("StatusText")!;
            status.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextBlock.TextProperty && (e.NewValue as string) == "Loading...")
                    Invoke(history, "Cancel_Click", null, new RoutedEventArgs());
            };

            ChooseRange(history, "RangePeriodButton");

            Assert.Equal("Cancelled.", status.Text);
            AssertActive(history, "FullHistoryButton", "RangePeriodButton");
        });
    }

    /// <summary>A detach is not the user giving up: the reload is for the range they asked for.</summary>
    [Fact]
    public void ARangeSwitchCutOffByADetachKeepsTheNewRange()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory(NotAConnectionString);
            var window = new Window { Width = 1200, Height = 900 };
            try
            {
                Show(history, Row("0xAAAA", 0));
                window.Content = history;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var status = history.FindControl<TextBlock>("StatusText")!;
                status.PropertyChanged += (_, e) =>
                {
                    if (e.Property == TextBlock.TextProperty && (e.NewValue as string) == "Loading...")
                        window.Content = null;
                };

                ChooseRange(history, "RangePeriodButton");

                AssertActive(history, "RangePeriodButton", "FullHistoryButton");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    // ---- History: a metric change ----------------------------------------------------------

    [Fact]
    public void AMetricChangeLeavesNoLegendEntryDimmedAndKeepsTheSelectedDots()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory("");
            Show(history, Row("0xAAAA", 0), Row("0xBBBB", 1));
            var legend = history.FindControl<StackPanel>("LegendItemsPanel")!;
            Invoke(history, "OnLegendItemClicked", legend.Children[0], null);
            Assert.Contains(legend.Children, c => c.Opacity < 1);
            ((HashSet<int>)GetField(history, "_selectedRowIndices")!).Add(1);

            var selector = history.FindControl<ComboBox>("MetricSelector")!;
            selector.SelectedIndex = selector.SelectedIndex == 0 ? 1 : 0;

            Assert.All(legend.Children, c => Assert.Equal(1.0, c.Opacity));
            Assert.Single((List<ScottPlot.Plottables.Scatter>)GetField(history, "_highlightMarkers")!);
        });
    }

    // ---- the Overview: only the newest load ends the loading state -------------------------

    [Fact]
    public void ALoadDoesNotFinishWhileARefreshThatReplacedItIsRunning()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            var pending = new List<TaskCompletionSource>();
            Stub(overview, metrics: async (ct) =>
            {
                var gate = new TaskCompletionSource();
                pending.Add(gate);
                await gate.Task.WaitAsync(ct);
                return (Metrics("alpha"), NoErrors());
            });
            var bar = overview.FindControl<ProgressBar>("LoadingBar")!;

            var load = overview.LoadAsync();
            PumpUntil(() => pending.Count == 1);
            Assert.False(load.IsCompleted, "the load ended before its metrics arrived");
            Assert.True(bar.IsIndeterminate);

            // The user picks another range while the metrics are still coming.
            Preset(overview, "QF_3");
            PumpUntil(() => pending.Count == 2);
            Pump();
            Assert.False(load.IsCompleted, "the replaced load ended while the newer refresh ran");
            Assert.True(bar.IsIndeterminate, "the replaced load cleared the newer refresh's bar");

            pending[1].SetResult();
            PumpUntil(() => load.IsCompleted);
            Assert.False(bar.IsIndeterminate);
        });
    }

    /// <summary>
    /// A range picked on the old chart while a reload is still fetching states and time slices is
    /// used by that reload. It used to cancel it, so the new data never arrived.
    /// </summary>
    [Fact]
    public void ARangePickedDuringAReloadIsUsedByTheReload()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            var asked = new List<(DateTime Start, DateTime End)>();
            Stub(overview, asked: asked);
            var first = overview.LoadAsync();
            PumpUntil(() => first.IsCompleted);
            asked.Clear();

            var slices = new TaskCompletionSource();
            overview.FetchTimeSlices = async (_, ct) =>
            {
                await slices.Task.WaitAsync(ct);
                return (Slices(), NoErrors());
            };
            var reload = overview.LoadAsync();
            Pump();
            var token = overview.LoadToken;

            Preset(overview, "QF_3");
            Pump();
            Assert.False(token.IsCancellationRequested, "the range change cancelled the reload");
            Assert.False(reload.IsCompleted);

            slices.SetResult();
            PumpUntil(() => reload.IsCompleted);
            Assert.Equal((Epoch.AddHours(45), Epoch.AddHours(48)), Assert.Single(asked));
        });
    }

    // ---- the Overview: a database that could not be read -----------------------------------

    [Fact]
    public void ADatabaseThatFailsIsReportedAndGetsNoRow()
    {
        var (metrics, metricErrors) = QueryStoreOverviewService.FetchAllMetricsAsync(
            NotAConnectionString, ["alpha", "bravo"], Epoch, Epoch.AddHours(1)).GetAwaiter().GetResult();
        var (slices, sliceErrors) = QueryStoreOverviewService.FetchAllTimeSlicesAsync(
            NotAConnectionString, ["alpha"]).GetAwaiter().GetResult();

        Assert.Empty(metrics);
        Assert.Equal(["alpha", "bravo"], metricErrors.Select(e => e.Database).OrderBy(n => n));
        Assert.Empty(slices);
        Assert.Equal("alpha", Assert.Single(sliceErrors).Database);
    }

    [Fact]
    public void TheOverviewNamesTheDatabasesItCouldNotRead()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            Stub(overview,
                metrics: _ => Task.FromResult((Metrics("alpha"), Errors("bravo"))),
                sliceErrors: Errors("charlie"));

            var load = overview.LoadAsync();
            PumpUntil(() => load.IsCompleted);

            var notice = overview.FindControl<TextBlock>("UnreadNotice")!;
            Assert.True(notice.IsVisible);
            Assert.Contains("Not read, left out of the cards: bravo", notice.Text);
            Assert.Contains("Not read, left out of the time slicer totals: charlie", notice.Text);
            Assert.DoesNotContain(Texts(overview, "DatabaseLegend"), t => t == "bravo");
            Assert.DoesNotContain(Texts(overview, "MetricsGrid"), t => t == "bravo");

            // A later load that reads everything takes the notice away.
            Stub(overview);
            var again = overview.LoadAsync();
            PumpUntil(() => again.IsCompleted);
            Assert.False(notice.IsVisible);
        });
    }

    [Fact]
    public void WhenNoDatabaseCanBeReadTheCardsDoNotSayThereWasNoActivity()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            Stub(overview, metrics: _ => Task.FromResult((new List<DatabaseMetrics>(), Errors("alpha"))));

            var load = overview.LoadAsync();
            PumpUntil(() => load.IsCompleted);

            var texts = Texts(overview, "MetricsGrid");
            Assert.DoesNotContain("No activity in range", texts);
            Assert.Contains("Not read", texts);
        });
    }

    // ---- results that land after their load was replaced -----------------------------------

    /// <summary>A rectangle held while new data of one bucket arrives still selects the whole bucket.</summary>
    [Fact]
    public void ABoxReleasedOnAOneBucketChartSelectsThatBucket()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig(Hours(48));
            rig.Press(0.3); // a press is ignored on one bucket, so the drag starts on 48
            rig.MoveTo(0.6);
            rig.Slicer.LoadData(Hours(1), "cpu");
            rig.Release(0.6);

            AssertNear(Epoch, rig.Slicer.SelectionStart);
            AssertNear(Epoch.AddHours(1), rig.Slicer.SelectionEnd);
            AssertNear(Epoch, rig.Args!.StartUtc);
            AssertNear(Epoch.AddHours(1), rig.Args.EndUtc);
        });
    }

    [Fact]
    public void AHistoryResultThatLandsAfterItsLoadWasReplacedIsNotDrawn()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory("");
            var gates = new List<TaskCompletionSource<List<QueryStoreHistoryRow>>>();
            history.HistoryFetcher = _ => // ignores the token, as a query that already came back does
            {
                var gate = new TaskCompletionSource<List<QueryStoreHistoryRow>>();
                gates.Add(gate);
                return gate.Task;
            };

            var replaced = (Task)Invoke(history, "LoadHistoryAsync")!;
            var newer = (Task)Invoke(history, "LoadHistoryAsync")!;
            gates[1].SetResult([Row("0xBBBB", 1)]);
            PumpUntil(() => newer.IsCompleted);
            gates[0].SetResult([Row("0xAAAA", 0)]);
            PumpUntil(() => replaced.IsCompleted);

            var rows = (List<QueryStoreHistoryRow>)GetField(history, "_historyData")!;
            Assert.Equal("0xBBBB", Assert.Single(rows).QueryPlanHash);
            Assert.Same(rows, history.FindControl<DataGrid>("HistoryDataGrid")!.ItemsSource);
        });
    }

    [Fact]
    public void StatesThatLandAfterTheirLoadWasReplacedAreNotKept()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            Stub(overview);
            var gates = new List<TaskCompletionSource<List<DatabaseQueryStoreState>>>();
            overview.FetchStates = _ =>
            {
                var gate = new TaskCompletionSource<List<DatabaseQueryStoreState>>();
                gates.Add(gate);
                return gate.Task;
            };

            var replaced = overview.LoadAsync();
            PumpUntil(() => gates.Count == 1);
            var newer = overview.LoadAsync();
            PumpUntil(() => gates.Count == 2);
            gates[1].SetResult(States("alpha"));
            PumpUntil(() => newer.IsCompleted);
            gates[0].SetResult(States("zulu"));
            PumpUntil(() => replaced.IsCompleted);

            Assert.Equal(["alpha"], (List<string>)GetField(overview, "_activeDbs")!);
            Assert.Equal("alpha",
                Assert.Single((List<DatabaseQueryStoreState>)GetField(overview, "_states")!).DatabaseName);
        });
    }

    /// <summary>The newer load is still reading its slices when the replaced load's arrive.</summary>
    [Fact]
    public void SlicesThatLandLateAreNotDrawnAndLeaveTheNewerLoadsGuard()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            Stub(overview);
            var first = overview.LoadAsync();
            PumpUntil(() => first.IsCompleted);
            var slicer = overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!;

            var gates = new List<TaskCompletionSource<(List<DatabaseTimeSlice>, List<(string Database, string Error)>)>>();
            overview.FetchTimeSlices = (_, _) =>
            {
                var gate = new TaskCompletionSource<(List<DatabaseTimeSlice>, List<(string Database, string Error)>)>();
                gates.Add(gate);
                return gate.Task;
            };
            var replaced = overview.LoadAsync();
            PumpUntil(() => gates.Count == 1);
            var newer = overview.LoadAsync();
            PumpUntil(() => gates.Count == 2);
            var token = overview.LoadToken;
            var stored = GetField(overview, "_timeSlices");

            gates[0].SetResult((Slices(100), NoErrors()));
            Pump();

            Assert.Same(stored, GetField(overview, "_timeSlices"));
            AssertNear(Epoch.AddHours(48), slicer.SelectionEnd);
            Preset(overview, "QF_3");
            Pump();
            Assert.False(token.IsCancellationRequested, "the range change cancelled the newer load");

            gates[1].SetResult((Slices(), NoErrors()));
            PumpUntil(() => newer.IsCompleted && replaced.IsCompleted);
        });
    }

    /// <summary>
    /// The newer load starts after the replaced load's slice fetch returned, and before the UI
    /// callback that draws the slices has run.
    /// </summary>
    [Fact]
    public void ALoadReplacedBeforeItsSlicerCallbackDrawsNothingAndLeavesTheGuard()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            Stub(overview);
            var first = overview.LoadAsync();
            PumpUntil(() => first.IsCompleted);
            var slicer = overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!;

            var newerSlices = new TaskCompletionSource<(List<DatabaseTimeSlice>, List<(string Database, string Error)>)>();
            Task? newer = null;
            var calls = 0;
            overview.FetchTimeSlices = (_, _) =>
            {
                if (++calls > 1)
                    return newerSlices.Task;
                Dispatcher.UIThread.Post(() => newer = overview.LoadAsync(), DispatcherPriority.Send);
                return Task.FromResult((Slices(100), NoErrors()));
            };
            var replaced = overview.LoadAsync();
            PumpUntil(() => calls == 2);
            var token = overview.LoadToken;

            Preset(overview, "QF_3");
            Pump();
            Assert.False(token.IsCancellationRequested, "the range change cancelled the newer load");
            AssertNear(Epoch.AddHours(48), slicer.SelectionEnd); // 100 if the late slices were drawn

            newerSlices.SetResult((Slices(), NoErrors()));
            PumpUntil(() => newer!.IsCompleted && replaced.IsCompleted);
        });
    }

    [Fact]
    public void AReplacedRefreshPostsNoWaitStatsWarning()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            Stub(overview);
            var first = overview.LoadAsync();
            PumpUntil(() => first.IsCompleted);

            var newerWaits = new TaskCompletionSource<(List<DatabaseWaitAmountTimeSlice>, List<(string Database, string Error)>)>();
            var calls = 0;
            overview.FetchWaits = (_, _, _, _) =>
            {
                if (++calls > 1)
                    return newerWaits.Task;
                // Another range is picked before this refresh's warning callback runs.
                Dispatcher.UIThread.Post(() => Preset(overview, "QF_3"), DispatcherPriority.Send);
                return Task.FromResult((new List<DatabaseWaitAmountTimeSlice>(), Errors("alpha")));
            };
            Preset(overview, "QF_3");
            PumpUntil(() => calls == 2);
            Pump();

            Assert.False(overview.FindControl<TextBlock>("WaitStatsWarning")!.IsVisible);
            newerWaits.SetResult((new List<DatabaseWaitAmountTimeSlice>(), NoErrors()));
            Pump();
        });
    }

    // ---- a cancel callback that throws -----------------------------------------------------

    [Fact]
    public void ACancelCallbackThatThrowsDoesNotLeaveTheReplacedLoadWaiting()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            Stub(overview);
            var calls = 0;
            overview.FetchStates = async ct =>
            {
                if (++calls == 1)
                {
                    ct.Register(() => throw new InvalidOperationException("from a cancel callback"));
                    await new TaskCompletionSource().Task.WaitAsync(ct);
                }
                return States("alpha");
            };

            var replaced = overview.LoadAsync();
            PumpUntil(() => calls == 1);
            var newer = overview.LoadAsync();
            PumpUntil(() => newer.IsCompleted && replaced.IsCompleted);

            Assert.IsType<AggregateException>(newer.Exception!.InnerException);
        });
    }

    [Fact]
    public void ACancelCallbackThatThrowsUnderARangeChangeShowsTheBadgeAndEndsTheLoad()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            Stub(overview);
            var calls = 0;
            Stub(overview, metrics: async ct =>
            {
                if (++calls == 1)
                {
                    ct.Register(() => throw new InvalidOperationException("from a cancel callback"));
                    await new TaskCompletionSource().Task.WaitAsync(ct);
                }
                return (Metrics("alpha"), NoErrors());
            });

            var replaced = overview.LoadAsync();
            PumpUntil(() => calls == 1);
            Preset(overview, "QF_3");
            PumpUntil(() => replaced.IsCompleted);

            Assert.True(overview.FindControl<TextBlock>("RefreshErrorBadge")!.IsVisible);
            Assert.False(overview.FindControl<ProgressBar>("LoadingBar")!.IsIndeterminate);
        });
    }

    // ---- the Overview: what an unread database leaves out ----------------------------------

    [Fact]
    public void TheWaitChartLeavesOutAnUnreadDatabase()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            var window = new Window { Content = overview, Width = 1400, Height = 900 };
            try
            {
                window.Show();
                window.UpdateLayout();
                Stub(overview, metrics: _ => Task.FromResult((Metrics("alpha"), Errors("bravo"))));
                overview.FetchWaits = (_, _, _, _) => Task.FromResult((new List<DatabaseWaitAmountTimeSlice>
                {
                    new() { DatabaseName = "alpha", IntervalStartUtc = Epoch, WaitAmountHours = 1 },
                    new() { DatabaseName = "bravo", IntervalStartUtc = Epoch, WaitAmountHours = 3 },
                    new() { DatabaseName = "bravo", IntervalStartUtc = Epoch.AddHours(1), WaitAmountHours = 3 },
                }, NoErrors()));

                var load = overview.LoadAsync();
                PumpUntil(() => load.IsCompleted);

                var bars = overview.FindControl<Canvas>("WaitStatsCanvas")!.Children
                    .OfType<Avalonia.Controls.Shapes.Rectangle>()
                    .Select(r => ToolTip.GetTip(r) as string)
                    .ToList();
                Assert.StartsWith("alpha:", Assert.Single(bars));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    /// <summary>An idle database that was read has a row of zeros, which is what the service returns.</summary>
    [Fact]
    public void AnIdleDatabaseBesideAnUnreadOneIsNotCalledNotRead()
    {
        HeadlessUi.Run(() =>
        {
            var overview = NewOverview();
            Stub(overview, metrics: _ => Task.FromResult(
                (new List<DatabaseMetrics> { new() { DatabaseName = "alpha" } }, Errors("bravo"))));

            var load = overview.LoadAsync();
            PumpUntil(() => load.IsCompleted);

            var texts = Texts(overview, "MetricsGrid");
            Assert.Contains("No activity in range", texts);
            Assert.DoesNotContain("Not read", texts);
        });
    }

    // ---- plumbing --------------------------------------------------------------------------

    private static List<QueryStoreTimeSlice> Hours(int count) =>
        Enumerable.Range(0, count).Select(i => Bucket(i)).ToList();

    /// <summary>Data at 00:00 and 01:00, then nothing until 08:00.</summary>
    private static List<QueryStoreTimeSlice> WithAGap() =>
        new[] { 0, 1 }.Concat(Enumerable.Range(8, 14)).Select(Bucket).ToList();

    private static QueryStoreTimeSlice Bucket(int hour) => new()
    {
        IntervalStartUtc = Epoch.AddHours(hour),
        TotalCpu = 100,
        TotalExecutions = 10,
    };

    private sealed class Rig : IDisposable
    {
        public readonly TimeRangeSlicerControl Slicer = new();
        private readonly Window _window;
        public int Fired;
        public TimeRangeChangedEventArgs? Args;

        public Rig(List<QueryStoreTimeSlice> data)
        {
            _window = new Window { Content = Slicer, Width = 816, Height = 300 };
            _window.Show();
            Settle();
            Slicer.LoadData(data, "cpu");
            Settle();
            Slicer.RangeChanged += (_, e) =>
            {
                Fired++;
                Args = e;
            };
        }

        private void Settle()
        {
            _window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            _window.UpdateLayout();
        }

        /// <summary>A point at a fraction of the chart's width, below the move bar.</summary>
        private Point At(double fraction)
        {
            var width = Slicer.FindControl<Border>("SlicerBorder")!.Bounds.Width;
            return Slicer.FindControl<Canvas>("SlicerCanvas")!
                .TranslatePoint(new Point(fraction * width, 60), _window)!.Value;
        }

        public void Drag(double from, double to)
        {
            Press(from);
            MoveTo(to);
            Release(to);
        }

        public void Press(double at) => _window.MouseDown(At(at), MouseButton.Left);

        public void MoveTo(double at) => _window.MouseMove(At(at));

        public void Release(double at) => _window.MouseUp(At(at), MouseButton.Left);

        public void Wheel(double at, int delta) =>
            _window.MouseWheel(At(at), new Vector(0, delta), RawInputModifiers.Control);

        public void Type(TimeSpan from, TimeSpan to)
        {
            Slicer.FindControl<CalendarDatePicker>("StartDatePicker")!.SelectedDate = Epoch;
            Slicer.FindControl<TimePicker>("StartTimePicker")!.SelectedTime = from;
            Slicer.FindControl<CalendarDatePicker>("EndDatePicker")!.SelectedDate = Epoch;
            Slicer.FindControl<TimePicker>("EndTimePicker")!.SelectedTime = to;
        }

        public void Click(string buttonName) =>
            Slicer.FindControl<Button>(buttonName)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        public void Dispose() => _window.Close();
    }

    private static void AssertNear(DateTime expected, DateTime? actual)
    {
        Assert.NotNull(actual);
        Assert.True(Math.Abs((expected - actual!.Value).TotalSeconds) < 2,
            $"expected {expected:O}, got {actual:O}");
    }

    private static void AssertWholeHour(DateTime value) =>
        Assert.True(value.Ticks % TimeSpan.TicksPerHour == 0, $"{value:O} is not on a whole hour");

    private static QueryStoreHistoryControl NewHistory(string connectionString, ServerUtcOffset? offset = null) =>
        new(connectionString: connectionString, queryHash: "0xABC", queryText: "select 1;",
            database: "master", serverOffset: offset ?? new ServerUtcOffset());

    private static QueryStoreHistoryRow Row(string planHash, int hour) => new()
    {
        QueryPlanHash = planHash,
        IntervalStartUtc = Epoch.AddHours(hour),
        CountExecutions = 10,
    };

    /// <summary>Puts rows on screen the way a finished load does.</summary>
    private static void Show(QueryStoreHistoryControl history, params QueryStoreHistoryRow[] rows)
    {
        SetField(history, "_historyData", rows.ToList());
        Invoke(history, "ShowLoadedHistory");
    }

    private static Func<int> CountLoads(QueryStoreHistoryControl history)
    {
        var loads = 0;
        history.FindControl<TextBlock>("StatusText")!.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty && (e.NewValue as string) == "Loading...")
                loads++;
        };
        return () => loads;
    }

    private static void AssertActive(QueryStoreHistoryControl history, string active, string inactive)
    {
        Assert.True(history.FindControl<RadioButton>(active)!.IsChecked);
        Assert.False(history.FindControl<RadioButton>(inactive)!.IsChecked);
    }

    /// <summary>What the user choosing a range segment does.</summary>
    private static void ChooseRange(QueryStoreHistoryControl history, string segment)
    {
        history.FindControl<RadioButton>(segment)!.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
    }

    private static QueryStoreOverviewControl NewOverview(ServerUtcOffset? offset = null) =>
        new(new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(), offset ?? new ServerUtcOffset());

    private static List<(string Database, string Error)> NoErrors() => [];

    private static List<(string Database, string Error)> Errors(string database) => [(database, "Timeout expired.")];

    private static List<DatabaseMetrics> Metrics(string database) =>
        [new() { DatabaseName = database, TotalCpu = 100, TotalExecutions = 10 }];

    private static List<DatabaseQueryStoreState> States(string database) =>
        [new() { DatabaseName = database, State = QueryStoreState.ReadWrite }];

    private static List<DatabaseTimeSlice> Slices(int hours = 48) =>
        Enumerable.Range(0, hours)
            .Select(i => new DatabaseTimeSlice { DatabaseName = "alpha", IntervalStartUtc = Epoch.AddHours(i), TotalCpu = 100 })
            .ToList();

    private static void Stub(QueryStoreOverviewControl overview,
        Func<CancellationToken, Task<(List<DatabaseMetrics>, List<(string Database, string Error)>)>>? metrics = null,
        List<(string Database, string Error)>? sliceErrors = null,
        List<(DateTime Start, DateTime End)>? asked = null)
    {
        overview.FetchStates = _ => Task.FromResult(States("alpha"));
        overview.FetchTimeSlices = (_, _) => Task.FromResult((Slices(), sliceErrors ?? NoErrors()));
        overview.FetchMetrics = (_, start, end, ct) =>
        {
            asked?.Add((start, end));
            return metrics != null ? metrics(ct) : Task.FromResult((Metrics("alpha"), NoErrors()));
        };
        overview.FetchWaits = (_, _, _, _) =>
            Task.FromResult((new List<DatabaseWaitAmountTimeSlice>(), NoErrors()));
    }

    private static void Preset(QueryStoreOverviewControl overview, string button) =>
        overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!
            .FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static List<string?> Texts(QueryStoreOverviewControl overview, string panel) =>
        overview.FindControl<Panel>(panel)!.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();

    private static void Pump()
    {
        for (var i = 0; i < 20; i++)
            Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
            Dispatcher.UIThread.RunJobs();
        Assert.True(done(), "the dispatcher ran out of work first");
    }

    private static object? Invoke(object target, string method, params object?[] args) =>
        target.GetType()
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .Invoke(target, args);

    private static void SetField(object target, string name, object? value) =>
        target.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);

    private static object? GetField(object target, string name) =>
        target.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(target);

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
