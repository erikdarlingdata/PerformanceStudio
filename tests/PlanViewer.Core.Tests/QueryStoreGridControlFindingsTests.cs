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
            Invoke(grid, "SwitchToDatabase", "other", NotAConnectionString);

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
