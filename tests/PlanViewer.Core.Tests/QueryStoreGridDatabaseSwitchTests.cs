using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #821: a database switch is one step. The rows a grid shows belong to the database it names,
/// whatever was still running when the switch landed, and the picker, the wait stats, the wait
/// panel and the slicer change with them. The server's answers are held by the grid's seams and
/// released in the order each test chooses; nothing here dials anything.
/// </summary>
public class QueryStoreGridDatabaseSwitchTests
{
    private const string NotAConnectionString = "this is not a connection string";

    [Fact]
    public void PickingTheShownDatabaseAgainCallsOffTheSwitch()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var checks = HoldChecks(grid);

                Box(grid).SelectedItem = "B";
                Box(grid).SelectedItem = "A";
                Answer(checks[0], enabled: true);

                Assert.Equal("A", grid.Database);
                Assert.Equal("A", Box(grid).SelectedItem);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    /// <summary>
    /// The plans a grid sends out are tagged with its Database, and that decides where a captured
    /// query runs. A fetch of A that lands after the switch to B must not put A's rows under B.
    /// </summary>
    [Fact]
    public void AFetchStartedDuringTheCheckAddsNoRowsToTheNewDatabase()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var checks = HoldChecks(grid);
                var plans = new TaskCompletionSource<List<QueryStorePlan>>();
                grid.TopPlansFetcher = (_, _) => plans.Task;

                Box(grid).SelectedItem = "B";
                var fetch = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
                Answer(checks[0], enabled: true);

                Assert.Equal("B", grid.Database);
                // The switch leaves nothing looking busy for a fetch it called off.
                var idle = grid.FindControl<Button>("FetchButton")!.IsEnabled
                    && !grid.FindControl<Control>("GridLoadingOverlay")!.IsVisible;

                plans.SetResult(new List<QueryStorePlan> { Plan(1) });
                Pump();

                Assert.True(fetch.IsCompletedSuccessfully);
                Assert.Empty(Rows(grid));
                Assert.Empty(Visible(grid));
                Assert.True(idle);
                Assert.Equal("", grid.FindControl<TextBlock>("StatusText")!.Text);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void ACheckThatEndsInACancelItWasNotAskedForPutsThePickerBack()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var checks = HoldChecks(grid);

                Box(grid).SelectedItem = "B";
                checks[0].SetException(new OperationCanceledException("the driver gave up"));
                Pump();

                Assert.Equal("A", grid.Database);
                Assert.Equal("A", Box(grid).SelectedItem);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void ACheckThatSaysNoPutsThePickerBackAndKeepsTheReason()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var checks = HoldChecks(grid);

                Box(grid).SelectedItem = "B";
                Answer(checks[0], enabled: false);

                Assert.Equal("A", grid.Database);
                Assert.Equal("A", Box(grid).SelectedItem);
                Assert.StartsWith("Query Store not enabled on B", grid.FindControl<TextBlock>("StatusText")!.Text);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ASwitchShowsTheNewDatabasesWaitStatsSupport(bool before, bool after)
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid(supportsWaitStats: before);
            try
            {
                var checks = HoldChecks(grid);
                grid.WaitCaptureCheck = (_, _) => Task.FromResult(after);

                Box(grid).SelectedItem = "B";
                Answer(checks[0], enabled: true);

                AssertWaitStats(grid, shown: after);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void ASwitchKeepsAWaitPanelTheUserClosedClosed()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid(supportsWaitStats: true);
            try
            {
                var checks = HoldChecks(grid);
                var capture = false;
                grid.WaitCaptureCheck = (_, _) => Task.FromResult(capture);
                Invoke(grid, "WaitStatsChevron_Click", null, new RoutedEventArgs());

                Box(grid).SelectedItem = "B";
                Answer(checks[0], enabled: true);
                capture = true;
                Box(grid).SelectedItem = "C";
                Answer(checks[1], enabled: true);

                Assert.True(Panel(grid).IsCollapsed);
                Assert.True(grid.FindControl<Button>("WaitStatsChevronButton")!.IsVisible);
                Assert.False(WaitColumn(grid).IsVisible);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void ASwitchEmptiesTheSlicerAndTheWaitPanel()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid(supportsWaitStats: true);
            try
            {
                var checks = HoldChecks(grid);
                var slicer = grid.FindControl<TimeRangeSlicerControl>("TimeRangeSlicer")!;
                var hour = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
                SetField(grid, "_suppressRangeChanged", true);
                slicer.LoadData(Enumerable.Range(0, 48)
                    .Select(i => new QueryStoreTimeSlice { IntervalStartUtc = hour.AddHours(i) }).ToList(), "cpu");
                Panel(grid).SetBarProfile(new WaitProfile());

                Box(grid).SelectedItem = "B";
                Answer(checks[0], enabled: true);

                Assert.Null(slicer.SelectionStart);
                Assert.Null(GetField(Panel(grid), "_currentProfile"));
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    private static void AssertWaitStats(QueryStoreGridControl grid, bool shown)
    {
        Assert.Equal(shown, !Panel(grid).IsCollapsed);
        Assert.Equal(shown, grid.FindControl<Button>("WaitStatsChevronButton")!.IsVisible);
        Assert.Equal(shown, grid.FindControl<GridSplitter>("WaitStatsSplitter")!.IsVisible);
        Assert.Equal(shown, WaitColumn(grid).IsVisible);
        var panelWidth = grid.FindControl<Grid>("SlicerRow")!.ColumnDefinitions[2].Width;
        Assert.Equal(shown, panelWidth.Value > 0);
    }

    private static QueryStoreGridControl NewGrid(bool supportsWaitStats = false)
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset(),
            initialDatabase: "A",
            databases: new List<string> { "A", "B", "C" },
            supportsWaitStats: supportsWaitStats);

        SetField(grid, "_connectionString", NotAConnectionString);
        SetField(grid, "_groupByMode", QueryStoreGroupBy.None);
        grid.WaitCaptureCheck = (_, _) => Task.FromResult(false);
        /* The constructor posts the first fetch. Run it now, or it lands in the middle of a test's
           own steps and writes over what that test is about to read. */
        Pump();
        return grid;
    }

    private static List<TaskCompletionSource<(bool Enabled, string? State, bool ReadOnlyReplica)>> HoldChecks(
        QueryStoreGridControl grid)
    {
        var checks = new List<TaskCompletionSource<(bool, string?, bool)>>();
        grid.QueryStoreCheck = (_, _) =>
        {
            checks.Add(new TaskCompletionSource<(bool, string?, bool)>());
            return checks[^1].Task;
        };
        return checks;
    }

    private static void Answer(
        TaskCompletionSource<(bool Enabled, string? State, bool ReadOnlyReplica)> check, bool enabled)
    {
        check.SetResult((enabled, enabled ? "READ_WRITE" : "OFF", false));
        Pump();
    }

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

    private static ComboBox Box(QueryStoreGridControl grid) => grid.FindControl<ComboBox>("QsDatabaseBox")!;

    private static WaitStatsProfileControl Panel(QueryStoreGridControl grid) =>
        grid.FindControl<WaitStatsProfileControl>("WaitStatsProfile")!;

    private static DataGridColumn WaitColumn(QueryStoreGridControl grid) =>
        grid.FindControl<DataGrid>("ResultsGrid")!.Columns
            .First(c => c.SortMemberPath == "WaitGrandTotalSort");

    private static IEnumerable<QueryStoreRow> Rows(QueryStoreGridControl grid) =>
        (IEnumerable<QueryStoreRow>)GetField(grid, "_rows")!;

    private static IEnumerable<QueryStoreRow> Visible(QueryStoreGridControl grid) =>
        (IEnumerable<QueryStoreRow>)GetField(grid, "_filteredRows")!;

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
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
