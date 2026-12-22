using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Query Store grid behaviours that the grid's handlers get wrong without a server: what
/// Load Selected opens, what a database switch leaves behind, what a sort does to the ticks, which
/// filter buttons make sense while grouped, and what a server filter is sent as. The grid is driven
/// through its private handlers, the way CancelledFetchDisplayTests does it.
/// </summary>
public class QueryStoreGridControlFindingsTests
{
    private const string NotAConnectionString = "this is not a connection string";

    private static QueryStoreGridControl NewGrid()
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset(),
            initialDatabase: "master",
            databases: new List<string> { "master" });

        SetField(grid, "_connectionString", NotAConnectionString);
        return grid;
    }

    private static QueryStoreRow Leaf(long queryId, long planId) =>
        new(new QueryStorePlan { QueryId = queryId, PlanId = planId, QueryHash = "0xAA" }, new ServerUtcOffset());

    private static QueryStoreRow Parent(params QueryStoreRow[] children) =>
        new(new QueryStorePlan { QueryHash = "0xAA" }, 0, "0xAA", new List<QueryStoreRow>(children), new ServerUtcOffset());

    // ---- Load Selected ------------------------------------------------------------------

    /// <summary>
    /// Select All in grouped mode ticks an expanded parent and its child rows alike; the parent
    /// expands to its leaves and each ticked leaf adds itself, so a leaf used to arrive twice.
    /// </summary>
    [Fact]
    public void LoadSelectedOpensEachPlanOnceWhenAParentAndItsLeafAreBothTicked()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var a = Leaf(1, 100);
            var b = Leaf(1, 101);
            var parent = Parent(a, b);
            SetField(grid, "_groupByMode", QueryStoreGroupBy.QueryHash);
            var rows = (ObservableCollection<QueryStoreRow>)GetField(grid, "_filteredRows")!;
            foreach (var row in new[] { parent, a, b })
            {
                row.IsSelected = true;
                rows.Add(row);
            }

            List<QueryStorePlan>? loaded = null;
            grid.PlansSelected += (_, plans) => loaded = plans;

            Invoke(grid, "LoadSelected_Click", grid, new RoutedEventArgs());

            Assert.NotNull(loaded);
            Assert.Equal(new long[] { 100, 101 }, loaded!.ConvertAll(p => p.PlanId));
        });
    }

    // ---- database switch ----------------------------------------------------------------

    /// <summary>
    /// The grouped root rows are the source a sort or filter rebuilds the visible list from. After a
    /// switch they still held the previous database's groups.
    /// </summary>
    [Fact]
    public void ADatabaseSwitchDropsTheGroupedRowsOfTheOldDatabase()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var roots = (List<QueryStoreRow>)GetField(grid, "_groupedRootRows")!;
            roots.Add(Parent(Leaf(1, 100)));

            // The picker's own Query Store check needs a server; the switch it ends in does not.
            Invoke(grid, "SwitchToDatabase", "other", NotAConnectionString, false);

            Assert.Empty(roots);
        });
    }

    // ---- ticks after a sort ---------------------------------------------------------------

    private static QueryStoreRow FlatRow(long planId, long executions) =>
        new(new QueryStorePlan { QueryId = planId, PlanId = planId, QueryHash = "0xAA", CountExecutions = executions },
            new ServerUtcOffset());

    private static ObservableCollection<QueryStoreRow> FillFlat(QueryStoreGridControl grid, params QueryStoreRow[] rows)
    {
        SetField(grid, "_groupByMode", QueryStoreGroupBy.None);
        var all = (ObservableCollection<QueryStoreRow>)GetField(grid, "_rows")!;
        foreach (var row in rows) all.Add(row);
        return all;
    }

    /// <summary>A sort or a column filter reorders rows; it does not get to change what the user ticked.</summary>
    [Fact]
    public void SortingAndFilteringKeepTheUsersOwnTicks()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var rows = new[] { FlatRow(1, 10), FlatRow(2, 20), FlatRow(3, 30), FlatRow(4, 40) };
            FillFlat(grid, rows);
            rows[1].IsSelected = true;
            rows[2].IsSelected = true;

            SetField(grid, "_sortedColumnTag", "Executions");
            SetField(grid, "_sortAscending", false);
            Invoke(grid, "ApplySortAndFilters");

            Assert.Equal(new[] { false, true, true, false }, Array.ConvertAll(rows, r => r.IsSelected));
        });
    }

    /// <summary>A fetch brings new rows in, and that is when the top row gets its tick.</summary>
    [Fact]
    public void AFetchTicksTheTopRowOnly()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var rows = new[] { FlatRow(1, 10), FlatRow(2, 20), FlatRow(3, 30) };
            FillFlat(grid, rows);
            Invoke(grid, "ApplyFilters");
            Invoke(grid, "ReapplyTopNSelection");

            Assert.Equal(new[] { true, false, false }, Array.ConvertAll(rows, r => r.IsSelected));
        });
    }

    // ---- empty grouped fetch ----------------------------------------------------------------

    [Fact]
    public void AnEmptyModuleFetchReplacesFetchingPlansInTheStrip()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            SetField(grid, "_groupByMode", QueryStoreGroupBy.Module);
            var status = grid.FindControl<TextBlock>("StatusText")!;
            status.Text = "Fetching plans...";

            Invoke(grid, "ShowEmptyGroupedResult");

            Assert.NotEqual("Fetching plans...", status.Text);
            Assert.False(string.IsNullOrWhiteSpace(status.Text));
        });
    }

    // ---- a replaced fetch and the shared busy state -------------------------------------------

    private static Control Overlay(QueryStoreGridControl grid) => grid.FindControl<Control>("GridLoadingOverlay")!;

    private static Button FetchButtonOf(QueryStoreGridControl grid) => grid.FindControl<Button>("FetchButton")!;

    private static Control WaitOverlay(QueryStoreGridControl grid) =>
        grid.FindControl<WaitStatsProfileControl>("WaitStatsProfile")!.FindControl<Control>("WaitLoadingOverlay")!;

    /// <summary>
    /// Makes a newer fetch take over the moment the running one announces itself: cancels its token,
    /// swaps in a new one and shows the busy state a newer fetch would, then lets the older one run
    /// to its end. Returns the newer fetch's source, which stays running.
    /// </summary>
    private static CancellationTokenSource ReplaceWhenStatusSays(QueryStoreGridControl grid, string text)
    {
        var newer = new CancellationTokenSource();
        var done = false;
        grid.FindControl<TextBlock>("StatusText")!.PropertyChanged += (_, e) =>
        {
            if (!done && e.Property == TextBlock.TextProperty && (e.NewValue as string) == text)
            {
                done = true;
                ((CancellationTokenSource)GetField(grid, "_fetchCts")!).Cancel();
                SetField(grid, "_fetchCts", newer);
                Overlay(grid).IsVisible = true;
                FetchButtonOf(grid).IsEnabled = false;
            }
        };
        return newer;
    }

    [Fact]
    public void AReplacedRangeFetchLeavesTheOverlayAndTheFetchButtonToTheNewerOne()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var newer = ReplaceWhenStatusSays(grid, "Fetching plans...");
            try
            {
                var older = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;

                Assert.True(older.IsCompleted);
                Assert.True(Overlay(grid).IsVisible, "the older fetch hid the overlay of the fetch that replaced it");
                Assert.False(FetchButtonOf(grid).IsEnabled, "the older fetch re-enabled Fetch under the newer one");
            }
            finally
            {
                newer.Cancel();
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void AFetchNothingReplacedStillClearsItsOwnBusyState()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var fetch = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;

                Assert.True(fetch.IsCompleted);
                Assert.False(Overlay(grid).IsVisible);
                Assert.True(FetchButtonOf(grid).IsEnabled);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void AReplacedFetchLeavesTheWaitPanelSpinningForTheNewerOne()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var older = new CancellationTokenSource();
            var newer = new CancellationTokenSource();
            SetField(grid, "_fetchCts", older);
            WaitOverlay(grid).IsVisible = true;
            older.Cancel();
            SetField(grid, "_fetchCts", newer);

            var run = (Task)Invoke(grid, "FetchGlobalWaitStatsOnlyAsync",
                DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, older.Token)!;

            Assert.True(run.IsCompleted);
            Assert.True(WaitOverlay(grid).IsVisible, "the older fetch's wait stats cleared the newer one's spinner");
        });
    }

    [Fact]
    public void ACancelNothingFollowedStillClearsTheWaitPanel()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var only = new CancellationTokenSource();
            SetField(grid, "_fetchCts", only);
            WaitOverlay(grid).IsVisible = true;
            only.Cancel();

            var run = (Task)Invoke(grid, "FetchGlobalWaitStatsOnlyAsync",
                DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, only.Token)!;

            Assert.True(run.IsCompleted);
            Assert.False(WaitOverlay(grid).IsVisible, "a cancel with no newer fetch left the spinner on");
        });
    }

    // ---- column filters while grouped ---------------------------------------------------------

    private static Button FilterButton(QueryStoreGridControl grid, string columnId)
    {
        var table = grid.FindControl<DataGrid>("ResultsGrid")!;
        foreach (var col in table.Columns)
            if (col.Header is StackPanel panel)
                foreach (var child in panel.Children)
                    if (child is Button { Tag: string tag } button && tag == columnId)
                        return button;
        throw new InvalidOperationException($"no filter button for {columnId}");
    }

    /// <summary>
    /// A group row has no query id, plan id or plan hash (and no query hash when the groups are
    /// modules). A client filter there compares against the blank and hides every group.
    /// </summary>
    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash, "QueryId", false)]
    [InlineData(QueryStoreGroupBy.QueryHash, "PlanId", false)]
    [InlineData(QueryStoreGroupBy.QueryHash, "PlanHash", false)]
    [InlineData(QueryStoreGroupBy.QueryHash, "QueryHash", true)]
    [InlineData(QueryStoreGroupBy.QueryHash, "ModuleName", true)]
    [InlineData(QueryStoreGroupBy.QueryHash, "AvgCpu", true)]
    [InlineData(QueryStoreGroupBy.Module, "QueryHash", false)]
    [InlineData(QueryStoreGroupBy.Module, "PlanId", false)]
    [InlineData(QueryStoreGroupBy.Module, "ModuleName", true)]
    [InlineData(QueryStoreGroupBy.None, "QueryId", true)]
    [InlineData(QueryStoreGroupBy.None, "PlanHash", true)]
    public void FilterButtonsOnColumnsGroupRowsLackAreOffWhileGrouped(
        QueryStoreGroupBy mode, string columnId, bool enabled)
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            SetField(grid, "_groupByMode", mode);
            Invoke(grid, "UpdateFilterButtonStyles");

            var button = FilterButton(grid, columnId);
            Assert.Equal(enabled, button.IsEnabled);
            if (!enabled)
                Assert.Contains("Search by", Avalonia.Controls.ToolTip.GetTip(button) as string);
        });
    }

    // ---- "Search server" from a column filter -----------------------------------------------

    private static ColumnFilterState Typed(string column, FilterOperator op, string value) =>
        new() { ColumnName = column, Operator = op, Value = value };

    private static QueryStoreFilter? ServerFilterOf(QueryStoreGridControl grid)
    {
        var state = GetField(grid, "_serverFilterState")!;
        return (QueryStoreFilter?)state.GetType().GetMethod("BuildFilter")!.Invoke(state, null);
    }

    private static void Promote(QueryStoreGridControl grid, ColumnFilterState state) =>
        Invoke(grid, "PromoteColumnFilterToServer", state.ColumnName, state);

    /// <summary>The server's module match is exact unless the value holds a %, and a "dbo." default made a contains schema-bound.</summary>
    [Fact]
    public void AModuleContainsSearchSendsThePatternAndNoSchema()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Promote(grid, Typed("ModuleName", FilterOperator.Contains, "Order"));
                Assert.Equal("%Order%", ServerFilterOf(grid)?.ModuleName);
            }
            finally { grid.CancelFetch(); }
        });
    }

    [Fact]
    public void AModuleEqualsSearchStillDefaultsTheSchema()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Promote(grid, Typed("ModuleName", FilterOperator.Equals, "Order"));
                Assert.Equal("dbo.Order", ServerFilterOf(grid)?.ModuleName);
            }
            finally { grid.CancelFetch(); }
        });
    }

    /// <summary>
    /// The server matches with LIKE, no ESCAPE: there an underscore is any one character and an opening
    /// bracket starts a character set. "my_proc" must not find "myXproc".
    /// </summary>
    [Theory]
    [InlineData("my_proc", "%my[_]proc%")]
    [InlineData("a[b", "%a[[]b%")]
    [InlineData("[_]", "%[[][_]]%")]
    [InlineData("my_%", "my[_]%")]
    [InlineData("plain", "%plain%")]
    public void AModuleContainsSearchTakesUnderscoreAndBracketLiterally(string typed, string sent)
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Promote(grid, Typed("ModuleName", FilterOperator.Contains, typed));
                Assert.Equal(sent, ServerFilterOf(grid)?.ModuleName);
            }
            finally { grid.CancelFetch(); }
        });
    }

    [Fact]
    public void AModuleEqualsSearchLeavesUnderscoreAndBracketAlone()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Promote(grid, Typed("ModuleName", FilterOperator.Equals, "dbo.my_proc"));
                Assert.Equal("dbo.my_proc", ServerFilterOf(grid)?.ModuleName);
            }
            finally { grid.CancelFetch(); }
        });
    }

    [Theory]
    [InlineData("QueryHash")]
    [InlineData("PlanHash")]
    public void AHashSearchNeedsTheWholeHashAndSaysSoOtherwise(string column)
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var status = grid.FindControl<TextBlock>("StatusText")!;
                Promote(grid, Typed(column, FilterOperator.Contains, "1A2B"));

                Assert.Null(ServerFilterOf(grid));
                Assert.Contains("0x", status.Text);

                Promote(grid, Typed(column, FilterOperator.Contains, "0x00112233445566"));
                Assert.Null(ServerFilterOf(grid));

                Promote(grid, Typed(column, FilterOperator.Contains, "0x0011223344556677"));
                var filter = ServerFilterOf(grid);
                Assert.Equal("0x0011223344556677", column == "QueryHash" ? filter?.QueryHash : filter?.QueryPlanHash);
            }
            finally { grid.CancelFetch(); }
        });
    }

    // ---- "Avg CPU > 0.5" ------------------------------------------------------------------------

    /// <summary>
    /// The server takes whole numbers only, so "> 0.5" floors to 0 and the criterion is cleared. The
    /// typed filter has to stay on the grid so the fetch's rows are still trimmed by it.
    /// </summary>
    [Fact]
    public void ADecimalThresholdSearchKeepsTheTypedFilterOnTheGrid()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Promote(grid, Typed("AvgCpu", FilterOperator.GreaterThan, "0.5"));

                var active = (Dictionary<string, ColumnFilterState>)GetField(grid, "_activeFilters")!;
                Assert.True(active.ContainsKey("AvgCpu"), "the typed filter was dropped, so nothing was filtered");

                var quick = new QueryStoreRow(new QueryStorePlan { AvgCpuTimeUs = 200 }, new ServerUtcOffset());
                var slow = new QueryStoreRow(new QueryStorePlan { AvgCpuTimeUs = 900 }, new ServerUtcOffset());
                Assert.False((bool)Invoke(grid, "RowMatchesAllFilters", quick)!);
                Assert.True((bool)Invoke(grid, "RowMatchesAllFilters", slow)!);
            }
            finally { grid.CancelFetch(); }
        });
    }

    /// <summary>
    /// Closing the chip of a promoted threshold also drops the grid filter the promotion kept; a filter
    /// the user set by hand on another column stays, and so does one they have put on that column since.
    /// </summary>
    [Fact]
    public void ClosingAPromotedThresholdChipDropsTheColumnFilterItKept()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var active = (Dictionary<string, ColumnFilterState>)GetField(grid, "_activeFilters")!;
                var byHand = Typed("AvgDuration", FilterOperator.GreaterThan, "3");
                active["AvgDuration"] = byHand;

                Promote(grid, Typed("AvgCpu", FilterOperator.GreaterThan, "5"));
                Assert.True(active.ContainsKey("AvgCpu"));
                Assert.Equal("▼", ((TextBlock)FilterButton(grid, "AvgCpu").Content!).Text);

                Invoke(grid, "ChipRemove_Click", new Button { Tag = ServerFilterKind.MinCpuMs }, new RoutedEventArgs());

                Assert.False(active.ContainsKey("AvgCpu"), "the chip is gone but its rows are still hidden");
                Assert.Same(byHand, active["AvgDuration"]);
                Assert.Equal("▽", ((TextBlock)FilterButton(grid, "AvgCpu").Content!).Text);
            }
            finally { grid.CancelFetch(); }
        });
    }

    [Fact]
    public void ClosingAPromotedChipKeepsAColumnFilterTheUserSetOnThatColumnSince()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var active = (Dictionary<string, ColumnFilterState>)GetField(grid, "_activeFilters")!;
                Promote(grid, Typed("Executions", FilterOperator.GreaterThan, "5"));
                var byHand = Typed("Executions", FilterOperator.GreaterThan, "50");
                active["Executions"] = byHand;

                Invoke(grid, "ChipRemove_Click", new Button { Tag = ServerFilterKind.MinExecutions }, new RoutedEventArgs());

                Assert.Same(byHand, active["Executions"]);
            }
            finally { grid.CancelFetch(); }
        });
    }

    // ---- double-click on a wait category ------------------------------------------------------

    private static QueryStoreRow WithWait(QueryStoreRow row, double ratio)
    {
        row.WaitProfile = new WaitProfile
        {
            Segments = { new WaitProfileSegment { Category = "CPU", WaitRatio = ratio } },
        };
        return row;
    }

    /// <summary>
    /// A flat re-sort of the visible list pulled child rows away from their parent. In grouped mode the
    /// roots are sorted and each expanded root takes its children along.
    /// </summary>
    [Fact]
    public void ADoubleClickOnAWaitCategoryKeepsGroupedChildrenUnderTheirParent()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var child1 = WithWait(Leaf(1, 100), 0.7);
            var child2 = WithWait(Leaf(1, 101), 0.6);
            var low = WithWait(Parent(child1, child2), 0.2);
            low.IsExpanded = true;
            var high = WithWait(Parent(Leaf(2, 200)), 0.9);
            var mid = WithWait(Parent(Leaf(3, 300)), 0.5);

            SetField(grid, "_groupByMode", QueryStoreGroupBy.QueryHash);
            var roots = (List<QueryStoreRow>)GetField(grid, "_groupedRootRows")!;
            roots.AddRange(new[] { low, high, mid });
            var shown = (ObservableCollection<QueryStoreRow>)GetField(grid, "_filteredRows")!;
            foreach (var row in new[] { low, child1, child2, high, mid })
                shown.Add(row);

            Invoke(grid, "OnWaitCategoryDoubleClicked", null, "CPU");

            Assert.Equal(new[] { high, mid, low, child1, child2 }, shown.ToArray());
        });
    }

    // ---- helpers ------------------------------------------------------------------------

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
