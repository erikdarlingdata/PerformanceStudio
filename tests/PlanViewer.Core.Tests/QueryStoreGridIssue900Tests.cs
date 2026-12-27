using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Helpers;
using PlanViewer.App.Mcp;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #900: the Query Store grid's "Select All" button, sort arrow, column filter popup, empty grid after a
/// database switch, and the message for a database whose Query Store cannot be read.
/// </summary>
public class QueryStoreGridIssue900Tests
{
    /// <summary>The font the desktop app draws with. The layout tests measure with it: the headless
    /// font gives every character the same width.</summary>
    private const string AppFont = "avares://Avalonia.Fonts.Inter/Assets#Inter";

    // ── The button's text ──────────────────────────────────────────────────

    [Fact]
    public void TheButtonFollowsATickByHand()
    {
        WithGrid(grid =>
        {
            Fetch(grid, Plan(1), Plan(2), Plan(3));
            Assert.Equal("Select All", ButtonText(grid));

            ClickSelectToggle(grid);
            Assert.All(Visible(grid), r => Assert.True(r.IsSelected));
            Assert.Equal("Select None", ButtonText(grid));

            var row = Visible(grid).Last();
            row.IsSelected = false;
            Pump();
            Assert.Equal("Select All", ButtonText(grid));

            row.IsSelected = true;
            Pump();
            Assert.Equal("Select None", ButtonText(grid));

            ClickSelectToggle(grid);
            Assert.All(Visible(grid), r => Assert.False(r.IsSelected));
            Assert.Equal("Select All", ButtonText(grid));
        });
    }

    [Fact]
    public void TheButtonFollowsTheRowsInViewUnderAFilter()
    {
        WithGrid(grid =>
        {
            Fetch(grid, Plan(1), Plan(2), Plan(3));

            Filter(grid, "QueryId", FilterOperator.Equals, "2");
            ClickSelectToggle(grid);
            Assert.Equal("Select None", ButtonText(grid));

            // The filter goes, and the third row, never ticked, is back in view.
            Filter(grid, "QueryId", FilterOperator.Equals, "");
            Assert.Equal(3, Visible(grid).Count());
            Assert.Equal("Select All", ButtonText(grid));

            Filter(grid, "QueryId", FilterOperator.Equals, "2");
            Assert.Equal("Select None", ButtonText(grid));

            // No rows in view, and ticks behind the filter: Select None clears those too (#907).
            Filter(grid, "QueryId", FilterOperator.Equals, "99");
            Assert.Empty(Visible(grid));
            Assert.Equal("Select None", ButtonText(grid));
        });
    }

    /// <summary>A fetch ticks its top row. With one row, that is every row in view.</summary>
    [Fact]
    public void TheButtonFollowsTheTickAFetchMakes()
    {
        WithGrid(grid =>
        {
            Fetch(grid, Plan(1));

            Assert.True(Visible(grid).Single().IsSelected);
            Assert.Equal("Select None", ButtonText(grid));

            Fetch(grid, Plan(1), Plan(2));
            Assert.Equal("Select All", ButtonText(grid));
        });
    }

    [Fact]
    public void TheButtonFollowsAGroupsTickAndItsExpansion()
    {
        WithGrid(grid =>
        {
            SetField(grid, "_groupByMode", QueryStoreGroupBy.QueryHash);
            grid.GroupedFetcher = (_, _, _) => Task.FromResult(OneGroup());
            _ = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
            Pump();

            var group = Visible(grid).Single();
            group.IsSelected = true;
            Pump();
            Assert.Equal("Select None", ButtonText(grid));

            // The rows under the group come into view without a tick of their own.
            Invoke(grid, "ToggleRowExpansion", group);
            Pump();
            Assert.Equal("Select All", ButtonText(grid));

            Invoke(grid, "ToggleRowExpansion", group);
            Pump();
            Assert.Equal("Select None", ButtonText(grid));

            group.IsSelected = false;
            Pump();
            Assert.Equal("Select All", ButtonText(grid));
        });
    }

    // ── The sort arrow ─────────────────────────────────────────────────────

    [Fact]
    public void TheSortArrowFitsEverySortableColumnAtItsDefaultWidth()
    {
        WithShownGrid((grid, _) =>
        {
            var table = grid.FindControl<DataGrid>("ResultsGrid")!;
            var lastExecuted = table.Columns.Single(c => c.SortMemberPath == "LastExecutedLocal");
            // The longest of the three labels the column can carry.
            Label(lastExecuted).Text = "Last Executed (Server)";

            var sortable = table.Columns.Where(c => c.SortMemberPath != null).ToList();
            Assert.NotEmpty(sortable);

            var cut = new List<string>();
            foreach (var column in sortable)
            {
                var width = column.ActualWidth;
                foreach (var arrow in new[] { "▼", "▲" })
                {
                    ClickHeader(grid, column);
                    var label = Label(column);
                    Assert.EndsWith(arrow, label.Text);

                    var header = label.FindAncestorOfType<DataGridColumnHeader>()!;
                    var right = label.TranslatePoint(new Point(label.Bounds.Width, 0), header)!.Value.X;
                    // The last unit of the header is the line between columns.
                    if (right > header.Bounds.Width - 1)
                        cut.Add($"{label.Text}: ends at {right:F1}, column is {header.Bounds.Width:F1}");
                    Assert.Equal(width, column.ActualWidth);
                }
                ClickHeader(grid, column); // third click: no sort
            }

            Assert.True(cut.Count == 0, string.Join("; ", cut));
        });
    }

    [Fact]
    public void ASortKeepsTheWidthTheUserSet()
    {
        WithShownGrid((grid, _) =>
        {
            var column = grid.FindControl<DataGrid>("ResultsGrid")!.Columns
                .Single(c => c.SortMemberPath == "ExecsSort");
            column.Width = new DataGridLength(60);
            Pump();

            ClickHeader(grid, column);
            ClickHeader(grid, column);

            Assert.Equal(60, column.ActualWidth);
        });
    }

    // ── The filter popup ───────────────────────────────────────────────────

    [Fact]
    public void TheFilterPopupHoldsItsButtonsInsideItsMargin()
    {
        HeadlessUi.Run(() =>
        {
            var popup = new ColumnFilterPopup();
            popup.Initialize("Executions", "Executions", null, canSearchServer: true);
            var window = new Window { Content = popup, Width = 600, Height = 500, FontFamily = new FontFamily(AppFont) };
            window.Show();
            try
            {
                Pump();
                var buttons = popup.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Content is "Search server" or "Clear" or "Apply Filter")
                    .ToList();
                Assert.Equal(3, buttons.Count);

                // One unit of border and twelve of margin on each side.
                const double inset = 13;
                foreach (var button in buttons)
                {
                    var left = button.TranslatePoint(new Point(0, 0), popup)!.Value.X;
                    var right = left + button.Bounds.Width;
                    Assert.True(left >= inset && right <= popup.Bounds.Width - inset,
                        $"{button.Content}: {left:F1} to {right:F1} in a popup {popup.Bounds.Width:F1} wide");
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ── The empty grid after a database switch ─────────────────────────────

    [Fact]
    public void ADatabaseSwitchSaysToPressFetch()
    {
        WithGrid(grid =>
        {
            Fetch(grid, Plan(1));
            SwitchToB(grid);

            Assert.True(EmptyMessage(grid).IsVisible);
            Assert.Contains("Press Fetch", EmptyText(grid));
            Assert.Contains(" B", EmptyText(grid));
            Assert.Equal("Select All", ButtonText(grid));
        });
    }

    [Fact]
    public void AFetchTakesThePressFetchLineAway()
    {
        WithGrid(grid =>
        {
            SwitchToB(grid);
            Fetch(grid, Plan(1));
            Assert.False(EmptyMessage(grid).IsVisible);

            SwitchTo(grid, "C");
            Fetch(grid);
            Assert.True(EmptyMessage(grid).IsVisible);
            Assert.DoesNotContain("Press Fetch", EmptyText(grid));

            SwitchTo(grid, "A");
            grid.TimeSliceFetcher = (_, _) => Task.FromResult(new List<QueryStoreTimeSlice>());
            Invoke(grid, "Fetch_Click", null, new RoutedEventArgs());
            Pump();
            Assert.True(EmptyMessage(grid).IsVisible);
            Assert.Equal("No time-slicer data available.", EmptyText(grid));
        });
    }

    /// <summary>A metric change fetches too, and says when there is nothing to show.</summary>
    [Fact]
    public void AMetricChangeTakesThePressFetchLineAway()
    {
        WithGrid(grid =>
        {
            SwitchToB(grid);
            grid.TimeSliceFetcher = (_, _) => Task.FromResult(new List<QueryStoreTimeSlice>());

            var orderBy = grid.FindControl<ComboBox>("OrderByBox")!;
            orderBy.SelectedIndex = orderBy.SelectedIndex == 0 ? 1 : 0;
            Pump();

            Assert.Equal("No time-slicer data available.", grid.FindControl<TextBlock>("StatusText")!.Text);
            Assert.True(EmptyMessage(grid).IsVisible);
            Assert.Equal("No time-slicer data available.", EmptyText(grid));
        });
    }

    [Fact]
    public void ASortWhileTheSlicerLoadsBringsNoEarlierGroupsBack()
    {
        WithGrid(grid =>
        {
            SetField(grid, "_groupByMode", QueryStoreGroupBy.QueryHash);
            grid.GroupedFetcher = (_, _, _) => Task.FromResult(OneGroup());
            _ = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
            Pump();
            Assert.Single(Visible(grid));

            grid.TimeSliceFetcher = (_, _) => new TaskCompletionSource<List<QueryStoreTimeSlice>>().Task;
            Invoke(grid, "Fetch_Click", null, new RoutedEventArgs());
            Pump();
            var executions = grid.FindControl<DataGrid>("ResultsGrid")!.Columns
                .Single(c => c.SortMemberPath == "ExecsSort");
            ClickHeader(grid, executions);

            Assert.Empty(Visible(grid));
        });
    }

    // ── A database whose Query Store cannot be read ────────────────────────

    [Theory]
    [InlineData(null, false, "Query Store not enabled on B")]
    [InlineData(null, true, "B is a read-only replica with no Query Store data")]
    [InlineData("OFF", false, "Query Store not enabled on B (OFF)")]
    public void ARefusedPickNamesAStateOnlyWhenThereIsOne(string? state, bool replica, string expected)
    {
        WithGrid(grid =>
        {
            grid.QueryStoreCheck = (_, _) => Task.FromResult((false, state, replica));
            grid.FindControl<ComboBox>("QsDatabaseBox")!.SelectedItem = "B";
            Pump();

            Assert.Equal(expected, grid.FindControl<TextBlock>("StatusText")!.Text);
        });
    }

    [Theory]
    [InlineData("db1", null, false, "Query Store not enabled on db1")]
    [InlineData("db1", "OFF", false, "Query Store not enabled on db1 (OFF)")]
    [InlineData("db1", "OFF", true, "db1 is a read-only replica with no Query Store data (OFF)")]
    [InlineData(null, null, false, "Query Store not enabled")]
    [InlineData(null, null, true, "Read-only replica with no Query Store data")]
    public void TheSessionsRefusalNamesAStateOnlyWhenThereIsOne(
        string? database, string? state, bool replica, string expected)
    {
        Assert.Equal(expected, QueryStoreRefusalText.For(database, state, replica));
    }

    [Theory]
    [InlineData(null, false, "Query Store is not enabled on [db1].")]
    [InlineData("OFF", false, "Query Store is not enabled on [db1]. State: OFF.")]
    [InlineData(null, true,
        "[db1] is a read-only replica with no Query Store data to read. Enable Query Store on the primary replica.")]
    [InlineData("OFF", true,
        "[db1] is a read-only replica with no Query Store data to read (state: OFF). Enable Query Store on the primary replica.")]
    public void TheMcpAnswerNamesAStateOnlyWhenThereIsOne(string? state, bool replica, string expected)
    {
        Assert.Equal(expected, McpQueryStoreTools.NotEnabledMessage("db1", state, replica));
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private static void WithGrid(Action<QueryStoreGridControl> body)
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                body(grid);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    /// <summary>The grid laid out in a window wide enough for every column's header.</summary>
    private static void WithShownGrid(Action<QueryStoreGridControl, Window> body)
    {
        WithGrid(grid =>
        {
            var window = new Window { Content = grid, Width = 4500, Height = 900, FontFamily = new FontFamily(AppFont) };
            window.Show();
            try
            {
                Pump();
                body(grid, window);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static QueryStoreGridControl NewGrid()
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset(),
            initialDatabase: "A",
            databases: new List<string> { "A", "B", "C" },
            supportsWaitStats: true);

        SetField(grid, "_connectionString", "this is not a connection string");
        SetField(grid, "_groupByMode", QueryStoreGroupBy.None);
        grid.WaitCaptureCheck = (_, _) => Task.FromResult(false);
        // The constructor posts the first fetch. Run it now, before a test's own steps.
        Pump();
        // The grid supports wait stats, so the Wait Profile column is there to measure. Off here, so
        // that nothing reads them.
        SetField(grid, "_waitStatsEnabled", false);
        return grid;
    }

    private static void Fetch(QueryStoreGridControl grid, params QueryStorePlan[] plans)
    {
        grid.TopPlansFetcher = (_, _) => Task.FromResult(plans.ToList());
        _ = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
        Pump();
    }

    private static void SwitchToB(QueryStoreGridControl grid) => SwitchTo(grid, "B");

    private static void SwitchTo(QueryStoreGridControl grid, string database)
    {
        grid.QueryStoreCheck = (_, _) => Task.FromResult((true, (string?)"READ_WRITE", false));
        grid.FindControl<ComboBox>("QsDatabaseBox")!.SelectedItem = database;
        Pump();
        Assert.Equal(database, grid.Database);
        // The switch built a new connection string. Nothing here dials anything.
        SetField(grid, "_connectionString", "this is not a connection string");
    }

    private static void Filter(QueryStoreGridControl grid, string column, FilterOperator op, string value)
    {
        Invoke(grid, "OnFilterApplied", null, new FilterAppliedEventArgs
        {
            FilterState = new ColumnFilterState { ColumnName = column, Operator = op, Value = value },
        });
        Pump();
    }

    private static void ClickSelectToggle(QueryStoreGridControl grid)
    {
        grid.FindControl<Button>("SelectToggleButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static void ClickHeader(QueryStoreGridControl grid, DataGridColumn column)
    {
        Invoke(grid, "ResultsGrid_Sorting", null, new DataGridColumnEventArgs(column));
        Pump();
    }

    private static TextBlock Label(DataGridColumn column) =>
        ((StackPanel)column.Header!).Children.OfType<TextBlock>().Last();

    private static string? ButtonText(QueryStoreGridControl grid) =>
        grid.FindControl<Button>("SelectToggleButton")!.Content as string;

    private static Control EmptyMessage(QueryStoreGridControl grid) =>
        grid.FindControl<Control>("GridEmptyMessage")!;

    private static string EmptyText(QueryStoreGridControl grid) =>
        grid.FindControl<TextBlock>("GridEmptyMessageText")!.Text ?? "";

    private static IEnumerable<QueryStoreRow> Visible(QueryStoreGridControl grid) =>
        (IEnumerable<QueryStoreRow>)grid.GetType()
            .GetField("_filteredRows", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(grid)!;

    private static object? Invoke(object target, string method, params object?[] args) =>
        target.GetType()
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .Invoke(target, args);

    private static void SetField(object target, string name, object? value) =>
        target.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);

    private static void Pump()
    {
        for (var i = 0; i < 20; i++)
            Dispatcher.UIThread.RunJobs();
    }

    private static QueryStorePlan Plan(long id) => new()
    {
        QueryId = id,
        PlanId = id,
        QueryText = "select 1;",
        LastExecutedUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static QueryStoreGroupedResult OneGroup()
    {
        static QueryStoreGroupedPlanRow Row(long id) => new()
        {
            QueryHash = "0x01",
            QueryPlanHash = "0x02",
            QueryId = id,
            PlanId = id,
            CountExecutions = 1,
            QueryText = "select 1;",
        };

        return new QueryStoreGroupedResult
        {
            GroupRows = { Row(0) },
            IntermediateRows = { Row(0) },
            LeafRows = { Row(1) },
        };
    }

    /// <summary>Windows-auth credentials so the grid's connection-string build asks for nothing.</summary>
    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
