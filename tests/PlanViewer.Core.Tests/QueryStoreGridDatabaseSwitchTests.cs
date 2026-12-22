using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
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
    [Theory]
    [InlineData(QueryStoreGroupBy.None)]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    public void AFetchStartedDuringTheCheckAddsNoRowsToTheNewDatabase(QueryStoreGroupBy grouping)
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var checks = HoldChecks(grid);
                var plans = new TaskCompletionSource<List<QueryStorePlan>>();
                grid.TopPlansFetcher = (_, _) => plans.Task;
                var groups = new TaskCompletionSource<QueryStoreGroupedResult>();
                grid.GroupedFetcher = (_, _) => groups.Task;
                SetField(grid, "_groupByMode", grouping);

                Box(grid).SelectedItem = "B";
                var fetch = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
                Answer(checks[0], enabled: true);

                Assert.Equal("B", grid.Database);
                // The switch leaves nothing looking busy for a fetch it called off.
                var idle = grid.FindControl<Button>("FetchButton")!.IsEnabled
                    && !grid.FindControl<Control>("GridLoadingOverlay")!.IsVisible;

                plans.SetResult(new List<QueryStorePlan> { Plan(1) });
                groups.SetResult(OneGroup());
                Pump();

                Assert.True(fetch.IsCompletedSuccessfully);
                Assert.Empty(Rows(grid));
                Assert.Empty(Visible(grid));
                Assert.Empty((IEnumerable<QueryStoreRow>)GetField(grid, "_groupedRootRows")!);
                Assert.True(idle);
                Assert.Equal("", grid.FindControl<TextBlock>("StatusText")!.Text);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    /// <summary>A pick that comes to nothing leaves the shown database's fetch to finish: its rows,
    /// the strip, the overlay and the Fetch button end as if nothing had been picked, and a refused
    /// pick keeps its reason in the strip.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void APickThatComesToNothingLeavesTheRunningFetchItsRows(bool checkFails, bool fetchLandsFirst)
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var checks = HoldChecks(grid);
                var plans = new TaskCompletionSource<List<QueryStorePlan>>();
                grid.TopPlansFetcher = (_, _) => plans.Task;
                var fetch = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
                var button = grid.FindControl<Button>("FetchButton")!;
                var overlay = grid.FindControl<Control>("GridLoadingOverlay")!;
                var status = grid.FindControl<TextBlock>("StatusText")!;

                Box(grid).SelectedItem = "B";
                if (fetchLandsFirst)
                {
                    plans.SetResult(new List<QueryStorePlan> { Plan(1) });
                    Pump();
                }

                if (checkFails)
                {
                    Answer(checks[0], enabled: false);
                }
                else
                {
                    Box(grid).SelectedItem = "A";
                    Pump();
                }

                if (!fetchLandsFirst)
                {
                    Assert.False(button.IsEnabled);
                    Assert.True(overlay.IsVisible);
                    Assert.StartsWith(checkFails ? "Query Store not enabled on B" : "Fetching plans...", status.Text);
                    plans.SetResult(new List<QueryStorePlan> { Plan(1) });
                    Pump();
                }

                Assert.True(fetch.IsCompletedSuccessfully);
                Assert.Equal("A", grid.Database);
                Assert.Equal("A", Box(grid).SelectedItem);
                Assert.Single(Rows(grid));
                Assert.Single(Visible(grid));
                Assert.True(button.IsEnabled);
                Assert.False(overlay.IsVisible);
                if (checkFails)
                {
                    Assert.StartsWith("Query Store not enabled on B", status.Text);
                    if (!fetchLandsFirst)
                        Assert.EndsWith("1 plan", status.Text);
                }
                else
                {
                    Assert.Equal("1 plan", status.Text);
                }
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void ASwitchDropsTheColumnFiltersOnIdsAndKeepsTheRest()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var checks = HoldChecks(grid);
                foreach (var (column, value) in new[] { ("QueryId", "1"), ("PlanId", "1"), ("QueryText", "select") })
                {
                    Invoke(grid, "OnFilterApplied", null, new FilterAppliedEventArgs
                    {
                        FilterState = new ColumnFilterState
                        {
                            ColumnName = column, Operator = FilterOperator.Equals, Value = value,
                        },
                    });
                }

                Box(grid).SelectedItem = "B";
                Answer(checks[0], enabled: true);

                var filters = (Dictionary<string, ColumnFilterState>)GetField(grid, "_activeFilters")!;
                Assert.Equal(new[] { "QueryText" }, filters.Keys.ToArray());
                Assert.Equal("▽", FilterGlyph(grid, "QueryId"));
                Assert.Equal("▽", FilterGlyph(grid, "PlanId"));
                Assert.Equal("▼", FilterGlyph(grid, "QueryText"));
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void ASwitchSaysThatTheWaitCaptureCheckFailed()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid(supportsWaitStats: true);
            try
            {
                var checks = HoldChecks(grid);
                grid.WaitCaptureCheck = (_, _) => Task.FromException<bool>(new InvalidOperationException("no answer"));

                Box(grid).SelectedItem = "B";
                Answer(checks[0], enabled: true);

                Assert.Equal("B", grid.Database);
                AssertWaitStats(grid, shown: false);
                var status = grid.FindControl<TextBlock>("StatusText")!.Text;
                Assert.StartsWith("Wait stats are hidden", status);
                Assert.EndsWith("no answer", status);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    /// <summary>SqlClient reports a cancelled command as a SqlException, so the token says whether a
    /// failure is one.</summary>
    [Fact]
    public void AWaitCaptureCheckThatWasCalledOffSwitchesNothingAndSaysNothing()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid(supportsWaitStats: true);
            try
            {
                var checks = HoldChecks(grid);
                var capture = new TaskCompletionSource<bool>();
                grid.WaitCaptureCheck = (_, _) => capture.Task;
                var before = grid.FindControl<TextBlock>("StatusText")!.Text;

                Box(grid).SelectedItem = "B";
                Answer(checks[0], enabled: true);
                Box(grid).SelectedItem = "A";
                capture.SetException(new InvalidOperationException("Operation cancelled by user."));
                Pump();

                Assert.Equal("A", grid.Database);
                Assert.Equal(before, grid.FindControl<TextBlock>("StatusText")!.Text);
                AssertWaitStats(grid, shown: true);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public async Task AWaitCaptureCheckThatCannotAskThrows()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => QueryStoreService.IsWaitStatsCaptureEnabledAsync(NotAConnectionString, TestContext.Current.CancellationToken));
    }

    /// <summary>Opening the wait panel after a switch fetches under the grid's current token, which
    /// the next switch must be able to cancel.</summary>
    [Fact]
    public void TheTokenInForceAfterASwitchIsCancelledByTheNextOne()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                var checks = HoldChecks(grid);

                Box(grid).SelectedItem = "B";
                Answer(checks[0], enabled: true);
                var token = ((CancellationTokenSource)GetField(grid, "_fetchCts")!).Token;
                Assert.False(token.IsCancellationRequested);
                Box(grid).SelectedItem = "C";
                Answer(checks[1], enabled: true);

                Assert.True(token.IsCancellationRequested);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void AMetricChangeThatFailsLeavesNoOverlayFromTheFetchItReplaced()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                grid.TopPlansFetcher = (_, _) => new TaskCompletionSource<List<QueryStorePlan>>().Task;
                _ = Invoke(grid, "FetchPlansForRangeAsync");

                ChangeMetric(grid);
                Pump();

                Assert.True(grid.FindControl<Button>("FetchButton")!.IsEnabled);
                Assert.False(grid.FindControl<Control>("GridLoadingOverlay")!.IsVisible);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void AMetricChangeThatANewerFetchReplacedLeavesTheButtonToThatFetch()
    {
        HeadlessUi.Run(() =>
        {
            // Takes the connection and never answers, so the metric query stays out until cancelled.
            var silent = new TcpListener(IPAddress.Loopback, 0);
            silent.Start();
            var grid = NewGrid();
            try
            {
                var port = ((IPEndPoint)silent.LocalEndpoint).Port;
                SetField(grid, "_connectionString",
                    $"Server=tcp:127.0.0.1,{port};Integrated Security=true;Encrypt=false;Connect Timeout=5");
                grid.TopPlansFetcher = (_, _) => new TaskCompletionSource<List<QueryStorePlan>>().Task;
                var button = grid.FindControl<Button>("FetchButton")!;

                ChangeMetric(grid);
                Assert.False(button.IsEnabled);
                _ = Invoke(grid, "FetchPlansForRangeAsync");
                for (var i = 0; i < 100 && !button.IsEnabled; i++)
                {
                    Thread.Sleep(10);
                    Pump();
                }

                Assert.False(button.IsEnabled);
            }
            finally
            {
                grid.CancelFetch();
                silent.Stop();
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

    private static void ChangeMetric(QueryStoreGridControl grid)
    {
        var box = grid.FindControl<ComboBox>("OrderByBox")!;
        box.SelectedIndex = box.SelectedIndex == 0 ? 1 : 0;
    }

    private static string? FilterGlyph(QueryStoreGridControl grid, string columnId) =>
        grid.FindControl<DataGrid>("ResultsGrid")!.Columns
            .Select(c => c.Header).OfType<StackPanel>()
            .SelectMany(h => h.Children.OfType<Button>())
            .Where(b => (string?)b.Tag == columnId)
            .Select(b => ((TextBlock)b.Content!).Text)
            .Single();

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
