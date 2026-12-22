using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Issue 1016: the rows on screen are in the order the header arrow shows, belong to the mode and
/// metric the boxes show, carry the chart's wait highlight, and come with a time range on screen.
/// The grid's fetchers are swapped for answers the test holds, so no server is asked anything.
/// </summary>
public class QueryStoreGridSortAndFetchTests
{
    private const string NotAConnectionString = "this is not a connection string";
    private static readonly DateTime Hour = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    // ---- a grouped fetch keeps the column sort ----------------------------------------------

    [Fact]
    public void AGroupedFetchKeepsTheColumnSortTheArrowShows()
    {
        HeadlessUi.Run(() => With(NewGrid(), grid =>
        {
            SetField(grid, "_groupByMode", QueryStoreGroupBy.QueryHash);
            grid.GroupedFetcher = (_, _, _) => Task.FromResult(TwoGroups());
            Fetch(grid);
            // The metric order: the group with the most CPU first.
            Assert.Equal(new[] { "0xAA", "0xBB" }, Visible(grid).Select(r => r.GroupLabel));

            ClickHeader(grid, "AvgDurSort");
            Assert.Equal(new[] { "0xBB", "0xAA" }, Visible(grid).Select(r => r.GroupLabel));

            Fetch(grid);
            Assert.Equal(new[] { "0xBB", "0xAA" }, Visible(grid).Select(r => r.GroupLabel));

            // The second click goes to ascending.
            ClickHeader(grid, "AvgDurSort");
            Assert.Equal(new[] { "0xAA", "0xBB" }, Visible(grid).Select(r => r.GroupLabel));
        }));
    }

    // ---- the waits arrive after the rows were sorted ----------------------------------------

    [Fact]
    public void ASortOnTheWaitColumnIsAppliedAgainWhenTheWaitsArrive()
    {
        HeadlessUi.Run(() => With(NewGrid(waits: true), grid =>
        {
            var waits = new TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>();
            grid.PlanWaitsFetcher = (_, _, _) => waits.Task;
            grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1), Plan(2), Plan(3) });
            ClickHeader(grid, "WaitGrandTotalSort");
            Fetch(grid);
            Assert.Equal(new long[] { 1, 2, 3 }, Visible(grid).Select(r => r.PlanId));

            var results = Results(grid);
            results.SelectedItem = Visible(grid)[2];
            var status = Status(grid);

            waits.SetResult(new() { Wait(1, "CPU", 0.1), Wait(2, "CPU", 0.9), Wait(3, "CPU", 0.5) });
            Pump();

            Assert.Equal(new long[] { 2, 3, 1 }, Visible(grid).Select(r => r.PlanId));
            Assert.Equal(3, ((QueryStoreRow)results.SelectedItem!).PlanId);
            Assert.Equal(status, Status(grid));
        }));
    }

    [Fact]
    public void GroupsAreSortedByTheirWaitsWhenTheyArriveAndStayExpanded()
    {
        HeadlessUi.Run(() => With(NewGrid(waits: true), grid =>
        {
            SetField(grid, "_groupByMode", QueryStoreGroupBy.QueryHash);
            var waits = new TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>();
            grid.PlanWaitsFetcher = async (ids, durations, _) =>
            {
                var all = await waits.Task;
                foreach (var id in ids) durations![id] = 1000;
                return all.Where(w => ids.Contains(w.PlanId)).ToList();
            };
            grid.GroupedFetcher = (_, _, _) => Task.FromResult(TwoGroups());
            ClickHeader(grid, "WaitGrandTotalSort");
            Fetch(grid);
            var first = Visible(grid)[0];
            Invoke(grid, "ToggleRowExpansion", first);
            Results(grid).SelectedItem = first;

            waits.SetResult(new() { Wait(1, "CPU", 0.1), Wait(2, "CPU", 0.9) });
            Pump();

            Assert.True(first.IsExpanded);
            Assert.Equal(new[] { "0xBB", "0xAA" }, Visible(grid).Where(r => r.IndentLevel == 0).Select(r => r.GroupLabel));
            // The expanded group's child is still under it.
            Assert.Same(first.Children[0], Visible(grid)[Visible(grid).IndexOf(first) + 1]);
            Assert.Same(first, Results(grid).SelectedItem);
        }));
    }

    [Fact]
    public void ARowsGridAtItsTopStaysThereWhenTheSelectedRowMovesFarDown()
    {
        HeadlessUi.Run(() => With(NewGrid(waits: true), grid =>
        {
            var waits = new TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>();
            grid.PlanWaitsFetcher = (_, _, _) => waits.Task;
            grid.TopPlansFetcher = (_, _) =>
                Task.FromResult(Enumerable.Range(1, 200).Select(i => Plan(i)).ToList());
            var window = new Window { Width = 1200, Height = 800, Content = grid };
            window.Show();
            try
            {
                ClickHeader(grid, "WaitGrandTotalSort");
                Fetch(grid);
                Settle(window);
                var selected = Visible(grid)[0];
                Results(grid).SelectedItem = selected;

                waits.SetResult(Enumerable.Range(1, 200).Select(i => Wait(i, "CPU", i)).ToList());
                Settle(window);

                // The order turned around, and took the selected row from the top to the bottom.
                Assert.Equal(200, Visible(grid)[0].PlanId);
                Assert.Equal(199, Visible(grid).IndexOf(selected));
                Assert.Same(selected, Results(grid).SelectedItem);
                Assert.Equal(0, FirstInView(grid));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }));
    }

    [Fact]
    public void TheRowScrolledToStaysWhereItWasWhenTheWaitsReorderTheRows()
    {
        HeadlessUi.Run(() => With(NewGrid(waits: true), grid =>
        {
            var waits = new TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>();
            grid.PlanWaitsFetcher = (_, _, _) => waits.Task;
            grid.TopPlansFetcher = (_, _) =>
                Task.FromResult(Enumerable.Range(1, 200).Select(i => Plan(i)).ToList());
            var window = new Window { Width = 1200, Height = 800, Content = grid };
            window.Show();
            try
            {
                ClickHeader(grid, "WaitGrandTotalSort");
                Fetch(grid);
                Settle(window);

                var results = Results(grid);
                results.ScrollIntoView(Visible(grid)[^1], null);
                Settle(window);
                results.ScrollIntoView(Visible(grid)[100], null);
                Settle(window);
                // Sideways too, to a column part of the way along.
                results.ScrollIntoView(Visible(grid)[100], results.Columns.Single(c => c.SortMemberPath == "TotalWritesSort"));
                Settle(window);
                var top = FirstInView(grid);
                Assert.True(top > 50, $"the grid is at row {top}, not scrolled down");
                var sideways = results.GetVisualDescendants().OfType<ScrollBar>()
                    .Single(b => b.Name == "PART_HorizontalScrollbar");
                var across = sideways.Value;
                Assert.True(across > 0, "the grid is not scrolled across");
                results.SelectedItem = Visible(grid)[top];
                results.Focus();
                Settle(window);
                Assert.True(results.IsKeyboardFocusWithin);

                // Longer waits for later plans: the order turns around.
                waits.SetResult(Enumerable.Range(1, 200).Select(i => Wait(i, "CPU", i)).ToList());
                Settle(window);

                Assert.Equal(200, Visible(grid)[0].PlanId);
                Assert.Equal(top, FirstInView(grid));
                Assert.Equal(across, sideways.Value);
                // The keyboard stays in the grid.
                Assert.True(results.IsKeyboardFocusWithin);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }));
    }

    [Theory]
    [InlineData(QueryStoreGroupBy.None)]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    public void TheWaitsOfAReplacedFetchLeaveTheNewRowsAsTheyWere(QueryStoreGroupBy mode)
    {
        HeadlessUi.Run(() => With(NewGrid(waits: true), grid =>
        {
            SetField(grid, "_groupByMode", mode);
            var reads = HoldWaits(grid);
            var fetches = 0;
            // The second fetch finds other rows, with some of the first one's plans among them.
            grid.TopPlansFetcher = (_, _) => Task.FromResult(++fetches == 1
                ? new List<QueryStorePlan> { Plan(1), Plan(2), Plan(3) }
                : new List<QueryStorePlan> { Plan(2), Plan(3), Plan(4) });
            grid.GroupedFetcher = (_, _, _) =>
                Task.FromResult(++fetches == 1 ? TwoGroups() : TwoGroups("0xCC", "0xDD"));
            ClickHeader(grid, "WaitGrandTotalSort");
            Fetch(grid);
            Fetch(grid);
            Assert.Equal(2, reads.Count);

            reads[1].SetResult(new() { Wait(1, "CPU", 0.1), Wait(2, "CPU", 0.2), Wait(3, "CPU", 0.5), Wait(4, "CPU", 0.9) });
            Pump();
            var order = Visible(grid).ToList();
            if (mode == QueryStoreGroupBy.None)
                Assert.Equal(new long[] { 4, 3, 2 }, order.Select(r => r.PlanId));
            else
                Assert.Equal(new[] { "0xDD", "0xCC" }, order.Select(r => r.GroupLabel));
            var totals = AllRows(grid).Select(r => r.WaitProfile?.GrandTotalRatio).ToList();
            Results(grid).SelectedItem = order[1];
            var status = Status(grid);

            // The first fetch's waits land last, and would put the rows the other way round.
            reads[0].SetResult(new() { Wait(1, "CPU", 0.8), Wait(2, "CPU", 0.9), Wait(3, "CPU", 0.1) });
            Pump();

            Assert.Equal(order, Visible(grid));
            Assert.Equal(totals, AllRows(grid).Select(r => r.WaitProfile?.GrandTotalRatio));
            Assert.Same(order[1], Results(grid).SelectedItem);
            Assert.Equal(status, Status(grid));
        }));
    }

    // ---- the waits land while the grid's tab is hidden --------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WaitsThatLandWhileTheGridsTabIsHiddenOnlyReorderIt(bool timeDisplayChanges)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            TimeDisplayHelper.Current = TimeDisplayMode.Server;
            try
            {
                With(NewGrid(waits: true, offsetMinutes: 600), grid =>
                {
                    var waits = new TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>();
                    grid.PlanWaitsFetcher = (_, _, _) => waits.Task;
                    // Plans 1 to 10 pass the filter below in Server time and in UTC, the rest in Server time only.
                    grid.TopPlansFetcher = (_, _) => Task.FromResult(Enumerable.Range(1, 200)
                        .Select(i => Plan(i, i <= 10 ? Hour.AddHours(12) : Hour)).ToList());
                    var tabs = new TabControl
                    {
                        Items =
                        {
                            new TabItem { Header = "grid", Content = grid },
                            new TabItem { Header = "other", Content = new TextBlock() },
                        },
                    };
                    var window = new Window { Width = 1200, Height = 800, Content = tabs };
                    window.Show();
                    try
                    {
                        ClickHeader(grid, "WaitGrandTotalSort");
                        Fetch(grid);
                        ApplyColumnFilter(grid, "LastExecuted", FilterOperator.GreaterThanOrEqual, "2026-12-01 09:00");
                        Settle(window);
                        Assert.Equal(200, Visible(grid).Count);
                        Results(grid).ScrollIntoView(Visible(grid)[^1], null);
                        Settle(window);
                        Results(grid).ScrollIntoView(Visible(grid)[100], null);
                        Settle(window);
                        var top = FirstInView(grid);
                        Assert.True(top > 50, $"the grid is at row {top}, not scrolled down");

                        tabs.SelectedIndex = 1;
                        Settle(window);
                        Assert.Null(TopLevel.GetTopLevel(grid));
                        if (timeDisplayChanges)
                            TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                        var status = Status(grid);
                        waits.SetResult(Enumerable.Range(1, 200).Select(i => Wait(i, "CPU", i)).ToList());
                        Settle(window);

                        // No error from the wait read in the strip.
                        Assert.Equal(status, Status(grid));

                        tabs.SelectedIndex = 0;
                        Settle(window);
                        Assert.Equal(timeDisplayChanges ? 10 : 200, Visible(grid).Count);
                        Assert.Equal(timeDisplayChanges ? 10 : 200, Visible(grid)[0].PlanId);
                        if (!timeDisplayChanges)
                            Assert.Equal(top, FirstInView(grid));
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.UIThread.RunJobs();
                    }
                });
            }
            finally
            {
                TimeDisplayHelper.Current = before;
            }
        });
    }

    // ---- the category sort across fetches ---------------------------------------------------

    [Fact]
    public void AColumnFilterAfterADoubleClickKeepsTheCategorysOrder()
    {
        HeadlessUi.Run(() => With(NewGrid(waits: true), grid =>
        {
            grid.PlanWaitsFetcher = (_, _, _) => Task.FromResult(new List<(long PlanId, WaitCategoryTotal Wait)>
            {
                Wait(1, "Lock", 0.1), Wait(2, "Lock", 0.5), Wait(3, "Lock", 0.3),
            });
            grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1), Plan(2), Plan(3) });
            Fetch(grid);
            Invoke(grid, "OnWaitCategoryDoubleClicked", null, "Lock");
            Assert.Equal(new long[] { 2, 3, 1 }, Visible(grid).Select(r => r.PlanId));

            ApplyColumnFilter(grid, "PlanId", FilterOperator.NotEquals, "3");

            Assert.Equal(new long[] { 2, 1 }, Visible(grid).Select(r => r.PlanId));
        }));
    }

    [Theory]
    [InlineData("F5")]
    [InlineData("range fetch")]
    [InlineData("slicer")]
    public void ARefreshOfTheSameViewKeepsTheCategorySort(string how)
    {
        HeadlessUi.Run(() => With(NewGrid(waits: true), grid =>
        {
            SortByLockWaits(grid);
            var old = Visible(grid)[0];

            switch (how)
            {
                case "F5": grid.Refresh(); break;
                case "range fetch": Fetch(grid); break;
                case "slicer":
                    Invoke(grid, "OnTimeRangeChanged", null, new TimeRangeChangedEventArgs(Hour, Hour.AddHours(2)));
                    break;
            }
            Pump();

            Assert.NotSame(old, Visible(grid)[0]);
            Assert.Equal(new long[] { 2, 1 }, Visible(grid).Select(r => r.PlanId));
        }));
    }

    [Theory]
    [InlineData("group by")]
    [InlineData("order by")]
    [InlineData("database")]
    public void AnotherViewDropsTheCategorySort(string how)
    {
        HeadlessUi.Run(() => With(NewGrid(waits: true), grid =>
        {
            SortByLockWaits(grid);

            switch (how)
            {
                case "group by": SelectByTag(grid, "GroupByBox", "query-hash"); break;
                case "order by": SelectByTag(grid, "OrderByBox", "reads"); break;
                case "database":
                    Invoke(grid, "SwitchToDatabase", "B", NotAConnectionString, true);
                    grid.Refresh();
                    break;
            }
            Pump();

            // The order the fetch gives them, though plan 2 (group 0xBB) has the longer Lock waits.
            var rows = Visible(grid);
            Assert.All(rows, r => Assert.NotNull(r.WaitProfile));
            if (how == "group by")
                Assert.Equal(new[] { "0xAA", "0xBB" }, rows.Select(r => r.GroupLabel));
            else
                Assert.Equal(new long[] { 1, 2 }, rows.Select(r => r.PlanId));
        }));
    }

    /// <summary>Two rows with a slicer above them, double-clicked into the order of their Lock waits: 2, 1.</summary>
    private static void SortByLockWaits(QueryStoreGridControl grid)
    {
        grid.TimeSliceFetcher = (_, _) => Task.FromResult(Slices());
        grid.PlanWaitsFetcher = (ids, durations, _) =>
        {
            if (durations != null)
                foreach (var id in ids) durations[id] = 1000;
            return Task.FromResult(new List<(long PlanId, WaitCategoryTotal Wait)>
            {
                Wait(1, "Lock", 0.1), Wait(2, "Lock", 0.5),
            });
        };
        grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1), Plan(2) });
        grid.GroupedFetcher = (_, _, _) => Task.FromResult(TwoGroups());
        grid.Refresh();
        Pump();
        Invoke(grid, "OnWaitCategoryDoubleClicked", null, "Lock");
        Assert.Equal(new long[] { 2, 1 }, Visible(grid).Select(r => r.PlanId));
    }

    // ---- a wait category outside a row's top three ------------------------------------------

    [Fact]
    public void ADoubleClickedCategoryRanksRowsByItEvenWhenItIsNotInTheirTopThree()
    {
        HeadlessUi.Run(() => With(NewGrid(waits: true), grid =>
        {
            grid.PlanWaitsFetcher = (_, _, _) => Task.FromResult(new List<(long PlanId, WaitCategoryTotal Wait)>
            {
                Wait(1, "Network IO", 0.1),
                Wait(2, "CPU", 9), Wait(2, "Lock", 8), Wait(2, "Latch", 7), Wait(2, "Network IO", 2.9),
            });
            grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1), Plan(2) });
            Fetch(grid);

            Invoke(grid, "OnWaitCategoryDoubleClicked", null, "Network IO");

            Assert.Equal(new long[] { 2, 1 }, Visible(grid).Select(r => r.PlanId));
            // The bar still names three and folds the rest into "Others".
            Assert.Equal(new[] { "CPU", "Lock", "Latch", "Others" },
                Visible(grid)[0].WaitProfile!.Segments.Select(s => s.Category));
        }));
    }

    [Fact]
    public void ACategoryDoubleClickedBeforeTheWaitsArriveSortsThemWhenTheyDo()
    {
        HeadlessUi.Run(() => With(NewGrid(waits: true), grid =>
        {
            var waits = new TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>();
            grid.PlanWaitsFetcher = (_, _, _) => waits.Task;
            grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1), Plan(2) });
            Fetch(grid);

            Invoke(grid, "OnWaitCategoryDoubleClicked", null, "Lock");
            waits.SetResult(new() { Wait(1, "Lock", 0.1), Wait(2, "Lock", 0.5) });
            Pump();

            Assert.Equal(new long[] { 2, 1 }, Visible(grid).Select(r => r.PlanId));
        }));
    }

    // ---- the rows belong to the mode and metric the boxes show ------------------------------

    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash, "none")]
    [InlineData(QueryStoreGroupBy.None, "query-hash")]
    public void AGroupByChangeWithARefusedSearchValueLeavesNoRowsOfTheOldMode(QueryStoreGroupBy from, string to)
    {
        HeadlessUi.Run(() => With(NewGrid(), grid =>
        {
            SelectByTag(grid, "GroupByBox", from == QueryStoreGroupBy.None ? "none" : "query-hash");
            SetField(grid, "_groupByMode", from);
            grid.GroupedFetcher = (_, _, _) => Task.FromResult(TwoGroups());
            grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1) });
            Fetch(grid);
            Assert.NotEmpty(Visible(grid));

            SelectByTag(grid, "SearchTypeBox", "query-id");
            grid.FindControl<TextBox>("SearchValueBox")!.Text = "abc";
            SelectByTag(grid, "GroupByBox", to);
            Pump();

            Assert.Empty(Visible(grid));
            Assert.Empty(AllRows(grid));
            Assert.False(grid.FindControl<Button>("LoadButton")!.IsEnabled);
            Assert.Equal(Status(grid), GridMessage(grid));
            ClickHeader(grid, "ExecsSort");
            Assert.Empty(Visible(grid));
        }));
    }

    [Fact]
    public void AFetchOfTheOldModeThatLandsAfterARefusedGroupByChangeAddsNothing()
    {
        HeadlessUi.Run(() => With(NewGrid(), grid =>
        {
            SetField(grid, "_groupByMode", QueryStoreGroupBy.QueryHash);
            var groups = new TaskCompletionSource<QueryStoreGroupedResult>();
            grid.GroupedFetcher = (_, _, _) => groups.Task;
            Fetch(grid);

            SelectByTag(grid, "SearchTypeBox", "query-id");
            grid.FindControl<TextBox>("SearchValueBox")!.Text = "abc";
            SelectByTag(grid, "GroupByBox", "none");
            groups.SetResult(TwoGroups());
            Pump();

            Assert.Empty(AllRows(grid));
            Assert.True(grid.FindControl<Button>("FetchButton")!.IsEnabled);
            Assert.False(grid.FindControl<Control>("GridLoadingOverlay")!.IsVisible);
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnOrderByChangeThatReadsNoSlicesLeavesNoRowsOfTheOldMetric(bool fails)
    {
        HeadlessUi.Run(() => With(NewGrid(), grid =>
        {
            grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1) });
            Fetch(grid);
            Assert.Single(Visible(grid));
            grid.TimeSliceFetcher = (_, _) => fails
                ? Task.FromException<List<QueryStoreTimeSlice>>(new InvalidOperationException("Timeout expired."))
                : Task.FromResult(new List<QueryStoreTimeSlice>());

            SelectByTag(grid, "OrderByBox", "reads");
            Pump();

            Assert.Empty(Visible(grid));
            Assert.Empty(AllRows(grid));
            Assert.False(grid.FindControl<Button>("LoadButton")!.IsEnabled);
            Assert.Equal(fails ? "Timeout expired." : "No time-slicer data available.", Status(grid));
            // A failed read is the strip's to report, as for any fetch.
            Assert.Equal(fails ? null : "No time-slicer data available.", GridMessage(grid));
        }));
    }

    [Fact]
    public void AFetchThatReadsNoSlicesSaysSoInTheGrid()
    {
        HeadlessUi.Run(() => With(NewGrid(), grid =>
        {
            grid.TimeSliceFetcher = (_, _) => Task.FromResult(new List<QueryStoreTimeSlice>());

            grid.Refresh();
            Pump();

            Assert.Equal("No time-slicer data available.", GridMessage(grid));
        }));
    }

    // ---- the highlight ----------------------------------------------------------------------

    [Theory]
    [InlineData(QueryStoreGroupBy.None)]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    public void TheRowsOfAFetchTakeTheHighlightTheChartKeeps(QueryStoreGroupBy mode)
    {
        HeadlessUi.Run(() => With(NewGrid(), grid =>
        {
            SetField(grid, "_groupByMode", mode);
            grid.GroupedFetcher = (_, _, _) => Task.FromResult(TwoGroups());
            grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1) });
            Invoke(grid, "OnWaitCategoryClicked", null, "Lock");

            Fetch(grid);

            Assert.NotEmpty(AllRows(grid));
            Assert.All(AllRows(grid), r => Assert.Equal("Lock", r.WaitHighlightCategory));
        }));
    }

    // ---- a fetch after a database switch ----------------------------------------------------

    [Theory]
    [InlineData("apply filters")]
    [InlineData("clear filters")]
    [InlineData("chip")]
    [InlineData("clear search")]
    [InlineData("search server")]
    public void AFetchThatFollowsADatabaseSwitchLoadsTheSlicerWithItsRows(string how)
    {
        HeadlessUi.Run(() => With(NewGrid(), grid =>
        {
            grid.TimeSliceFetcher = (_, _) => Task.FromResult(Slices());
            grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1) });
            Invoke(grid, "Fetch_Click", null, new RoutedEventArgs());
            Pump();
            var slicer = grid.FindControl<TimeRangeSlicerControl>("TimeRangeSlicer")!;
            Invoke(grid, "SwitchToDatabase", "B", NotAConnectionString, false);
            Assert.Null(slicer.SelectionStart);
            // A "Search by" entry nobody has sent stays in its box, as these leave it.
            var click = new RoutedEventArgs();

            switch (how)
            {
                case "apply filters": Invoke(grid, "ApplyServerFilters_Click", null, click); break;
                case "clear filters": Invoke(grid, "ClearServerFilters_Click", null, click); break;
                case "chip":
                    Invoke(grid, "ChipRemove_Click", new Button { Tag = ServerFilterKind.QueryHash }, click);
                    break;
                case "clear search": Invoke(grid, "ClearSearch_Click", null, click); break;
                case "search server":
                    Invoke(grid, "OnSearchServerRequested", null, new FilterAppliedEventArgs
                    {
                        FilterState = new ColumnFilterState
                        {
                            ColumnName = "QueryId", Operator = FilterOperator.Equals, Value = "5",
                        },
                    });
                    break;
            }
            Pump();

            Assert.NotNull(slicer.SelectionStart);
            Assert.Single(Visible(grid));
        }));
    }

    // ---- plumbing ---------------------------------------------------------------------------

    private static QueryStoreGridControl NewGrid(bool waits = false, int offsetMinutes = 0)
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset { Minutes = offsetMinutes },
            initialDatabase: "A",
            databases: new List<string> { "A", "B" },
            supportsWaitStats: waits);

        SetField(grid, "_connectionString", NotAConnectionString);
        SetField(grid, "_groupByMode", QueryStoreGroupBy.None);
        // The constructor posts the first fetch: run it before the test's own steps.
        Pump();

        if (waits)
        {
            SetField(grid, "_slicerStartUtc", Hour);
            SetField(grid, "_slicerEndUtc", Hour.AddHours(1));
            // The chart's own waits stay out: these tests are about the rows'.
            grid.GlobalWaitsFetcher = (_, _) => new TaskCompletionSource<List<WaitCategoryTotal>>().Task;
        }
        return grid;
    }

    private static void With(QueryStoreGridControl grid, Action<QueryStoreGridControl> test)
    {
        try { test(grid); }
        finally { grid.CancelFetch(); }
    }

    private static void Fetch(QueryStoreGridControl grid)
    {
        _ = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
        Pump();
    }

    private static QueryStorePlan Plan(long id) => Plan(id, Hour);

    private static QueryStorePlan Plan(long id, DateTime lastExecutedUtc) => new()
    {
        QueryId = id,
        PlanId = id,
        QueryText = "select 1;",
        CountExecutions = 1,
        LastExecutedUtc = lastExecutedUtc,
    };

    private static List<QueryStoreTimeSlice> Slices() => Enumerable.Range(0, 48)
        .Select(i => new QueryStoreTimeSlice { IntervalStartUtc = Hour.AddHours(i) }).ToList();

    /// <summary>The grid's waits, held: each read gets its own source, in the order the reads were made.</summary>
    private static List<TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>> HoldWaits(
        QueryStoreGridControl grid)
    {
        var reads = new List<TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>>();
        grid.PlanWaitsFetcher = async (ids, durations, _) =>
        {
            var read = new TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>();
            reads.Add(read);
            var all = await read.Task;
            if (durations != null)
                foreach (var id in ids) durations[id] = 1000;
            return all.Where(w => ids.Contains(w.PlanId)).ToList();
        };
        return reads;
    }

    private static void ApplyColumnFilter(QueryStoreGridControl grid, string column, FilterOperator op, string value) =>
        Invoke(grid, "OnFilterApplied", null, new FilterAppliedEventArgs
        {
            FilterState = new ColumnFilterState { ColumnName = column, Operator = op, Value = value },
        });

    /// <summary>What the grid area says in place of rows, or null when it says nothing.</summary>
    private static string? GridMessage(QueryStoreGridControl grid) =>
        grid.FindControl<Control>("GridEmptyMessage")!.IsVisible
            ? grid.FindControl<TextBlock>("GridEmptyMessageText")!.Text
            : null;

    private static (long PlanId, WaitCategoryTotal Wait) Wait(long planId, string category, double ratio) =>
        (planId, new WaitCategoryTotal { WaitCategoryDesc = category, WaitRatio = ratio });

    /// <summary>0xAA (plan 1) has the more CPU, 0xBB (plan 2) the longer duration.</summary>
    private static QueryStoreGroupedResult TwoGroups(string first = "0xAA", string second = "0xBB")
    {
        static QueryStoreGroupedPlanRow Row(string hash, long id, long cpu, long duration) => new()
        {
            QueryHash = hash,
            QueryPlanHash = "0x02",
            QueryId = id,
            PlanId = id,
            CountExecutions = 1,
            TotalCpuTimeUs = cpu,
            TotalDurationUs = duration,
            QueryText = "select 1;",
        };

        var result = new QueryStoreGroupedResult();
        foreach (var (hash, id, cpu, duration) in new[] { (first, 1L, 100L, 10L), (second, 2L, 50L, 500L) })
        {
            result.GroupRows.Add(Row(hash, 0, cpu, duration));
            result.IntermediateRows.Add(Row(hash, 0, cpu, duration));
            result.LeafRows.Add(Row(hash, id, cpu, duration));
        }
        return result;
    }

    private static void ClickHeader(QueryStoreGridControl grid, string sortTag) =>
        Invoke(grid, "ResultsGrid_Sorting", null,
            new DataGridColumnEventArgs(Results(grid).Columns.Single(c => c.SortMemberPath == sortTag)));

    private static void SelectByTag(QueryStoreGridControl grid, string box, string tag)
    {
        var combo = grid.FindControl<ComboBox>(box)!;
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().Single(i => (string?)i.Tag == tag);
    }

    private static int FirstInView(QueryStoreGridControl grid) =>
        Visible(grid).IndexOf((QueryStoreRow)Results(grid).GetVisualDescendants().OfType<DataGridRow>()
            .Where(r => r.IsVisible && r.Bounds.Bottom > 1)
            .MinBy(r => r.Bounds.Y)!.DataContext!);

    private static void Settle(Window window)
    {
        Pump();
        window.UpdateLayout();
        Pump();
    }

    private static DataGrid Results(QueryStoreGridControl grid) => grid.FindControl<DataGrid>("ResultsGrid")!;

    private static string? Status(QueryStoreGridControl grid) => grid.FindControl<TextBlock>("StatusText")!.Text;

    private static IList<QueryStoreRow> AllRows(QueryStoreGridControl grid) =>
        (IList<QueryStoreRow>)GetField(grid, "_rows")!;

    private static IList<QueryStoreRow> Visible(QueryStoreGridControl grid) =>
        (IList<QueryStoreRow>)GetField(grid, "_filteredRows")!;

    private static void Pump()
    {
        for (var i = 0; i < 20; i++)
            Dispatcher.UIThread.RunJobs();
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

    /// <summary>Windows-auth credentials so the grid's connection-string build asks for nothing.</summary>
    private sealed class NoCredentials : ICredentialService
    {
        public bool CredentialExists(string serverId) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool SaveCredential(string serverId, string username, string password) => true;
        public bool DeleteCredential(string serverId) => true;
        public bool UpdateCredential(string serverId, string username, string password) => true;
    }
}
