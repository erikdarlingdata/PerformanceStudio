using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The Query Store History view: which plan its menu loads, which grid rows light up, which colour
/// each plan gets, and what a replaced or detached load leaves behind.
///
/// <para>A real connection is never made. The control is built with a connection string SqlClient
/// refuses before any socket, so a load fails at once and locally, and the plan lookup the menu
/// runs is replaced through <c>PlanFetcher</c>.</para>
/// </summary>
public class QueryStoreHistoryViewTests
{
    private const string NotAConnectionString = "this is not a connection string";

    // ---- the plan the menu loads --------------------------------------------------------

    [Fact]
    public void EachMenuLoadsTheSelectionOfTheSurfaceItOpenedOn()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var rowA = Row("0xAAAA", 0);
            var rowB = Row("0xBBBB", 1);
            Seed(history, rowA, rowB);

            // The user clicks the grid row of plan A, then clicks the chart point of plan B. The
            // chart fills the index set and leaves the grid's own selected row alone.
            Grid(history).SelectedItem = rowA;
            var indices = (HashSet<int>)GetField(history, "_selectedRowIndices")!;
            indices.Clear();
            indices.Add(1);

            var asked = new List<(string Hash, bool Oldest)>();
            history.PlanFetcher = (hash, oldest) =>
            {
                asked.Add((hash, oldest));
                return Task.FromResult<QueryStorePlan?>(new QueryStorePlan { QueryPlanHash = hash, PlanXml = "<x/>" });
            };
            var loaded = new List<string>();
            history.PlanLoadRequested += (_, e) => loaded.Add(e.Plan.QueryPlanHash);

            // Each menu takes its plan when it opens.
            var chart = history.FindControl<Control>("HistoryChart")!;
            chart.RaiseEvent(new Avalonia.Input.ContextRequestedEventArgs());
            ClickItem(chart.ContextMenu!, 0);
            Grid(history).RaiseEvent(new Avalonia.Input.ContextRequestedEventArgs());
            ClickItem(Grid(history).ContextMenu!, 1);

            Assert.Equal(new[] { "0xBBBB", "0xAAAA" }, loaded);
            Assert.Equal(new[] { ("0xBBBB", true), ("0xAAAA", false) }, asked);
        });
    }

    [Fact]
    public void TheChartMenuWithNothingSelectedOnTheChartLoadsNothing()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var rowA = Row("0xAAAA", 0);
            Seed(history, rowA, Row("0xBBBB", 1));

            // A grid row is selected, and a click on empty chart space then cleared the chart's own
            // selection. The menu used to fall back to the grid row; the chart menu must not.
            Grid(history).SelectedItem = rowA;
            ((HashSet<int>)GetField(history, "_selectedRowIndices")!).Clear();

            Assert.Null(history.GetSelectedPlanHash(fromChart: true));
            Assert.Equal("0xAAAA", history.GetSelectedPlanHash(fromChart: false));
        });
    }

    // ---- grid highlight ---------------------------------------------------------------------

    [Fact]
    public void AChartSelectionHighlightsTheRowsItNamesWhateverOrderTheGridShowsThem()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var rowA = Row("0xAAAA", 0);
            var rowB = Row("0xBBBB", 1);
            var rowC = Row("0xCCCC", 2);
            var window = new Window { Width = 1200, Height = 900, Content = history };
            try
            {
                Seed(history, rowA, rowB, rowC);
                // What a header click does to the order: the grid shows the same rows in another
                // sequence, so a row's position in the grid is not its position in the list.
                Grid(history).ItemsSource = new List<QueryStoreHistoryRow> { rowC, rowB, rowA };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var indices = (HashSet<int>)GetField(history, "_selectedRowIndices")!;
                indices.Clear();
                indices.Add(0); // plan A, the first row of the list
                Invoke(history, "HighlightGridRows");

                var rows = Grid(history).GetVisualDescendants().OfType<DataGridRow>().ToList();
                Assert.Equal(3, rows.Count);
                Assert.All(rows, r =>
                {
                    var highlighted = r.Background is SolidColorBrush b && b.Color.A > 0;
                    Assert.Equal(ReferenceEquals(r.DataContext, rowA), highlighted);
                });
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    /// <summary>
    /// After a click on a grid row, the rows an earlier chart selection painted are not selected any
    /// more and must lose their colour: only the row just clicked shows a highlight.
    /// </summary>
    [Fact]
    public void AGridRowClickRepaintsTheRowsAnEarlierChartSelectionHighlighted()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var rowA = Row("0xAAAA", 0);
            var rowB = Row("0xBBBB", 1);
            var rowC = Row("0xCCCC", 2);
            var window = new Window { Width = 1200, Height = 900, Content = history };
            try
            {
                Seed(history, rowA, rowB, rowC);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                // The chart selects plan A's point; its grid row is painted.
                var indices = (HashSet<int>)GetField(history, "_selectedRowIndices")!;
                indices.Add(0);
                Invoke(history, "HighlightGridRows");
                Assert.Equal(new[] { rowA }, HighlightedRows(history));

                // The user then clicks the grid row of plan C.
                Grid(history).SelectedItem = rowC;
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(new[] { rowC }, HighlightedRows(history));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private static List<QueryStoreHistoryRow> HighlightedRows(QueryStoreHistoryControl history) =>
        Grid(history).GetVisualDescendants().OfType<DataGridRow>()
            .Where(r => r.Background is SolidColorBrush b && b.Color.A > 0)
            .Select(r => (QueryStoreHistoryRow)r.DataContext!)
            .ToList();

    /// <summary>
    /// The chart's selected indices are positions in the series the load replaced. They have to go
    /// with it, or the highlight and the chart menu's plan point at whatever row now sits there.
    /// </summary>
    [Fact]
    public void ANewLoadClearsTheChartSelectionAndTheRowHighlightThatMirrorsIt()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            Seed(history, Row("0xAAAA", 0), Row("0xBBBB", 1));
            var indices = (HashSet<int>)GetField(history, "_selectedRowIndices")!;
            var selectedRows = (HashSet<QueryStoreHistoryRow>)GetField(history, "_selectedRows")!;
            indices.Add(1);
            Invoke(history, "HighlightGridRows");
            Assert.Equal("0xBBBB", history.GetSelectedPlanHash(fromChart: true));
            Assert.Single(selectedRows);

            // A Range or Full reload brings a different series, in which index 1 is another plan.
            SetField(history, "_historyData",
                new List<QueryStoreHistoryRow> { Row("0xCCCC", 0), Row("0xDDDD", 1), Row("0xEEEE", 2) });
            Invoke(history, "ShowLoadedHistory");

            Assert.Empty(indices);
            Assert.Empty(selectedRows);
            Assert.Null(history.GetSelectedPlanHash(fromChart: true));
            Assert.Empty((List<ScottPlot.Plottables.Scatter>)GetField(history, "_highlightMarkers")!);
        });
    }

    // ---- plan colours ------------------------------------------------------------------------

    [Fact]
    public void NoTwoPlansShareAPaletteColourAndTheRestAreGrey()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var rows = new List<QueryStoreHistoryRow>();
            for (var i = 0; i < 12; i++)
                rows.Add(Row($"0x{i:X4}", i, executions: 100 - i));
            Seed(history, rows.ToArray());

            history.BuildColorMap(100);

            var map = (Dictionary<string, ScottPlot.Color>)GetField(history, "_planHashColorMap")!;
            Assert.Equal(QueryStoreHistoryControl.MaxColoredPlans, map.Count);
            Assert.Equal(map.Count, map.Values.Select(c => c.ToHex()).Distinct().Count());

            // The busiest plans keep a colour; the quietest are not in the map and are grey.
            Assert.True(map.ContainsKey("0x0000"));
            Assert.False(map.ContainsKey("0x000B"));
            Assert.Equal(QueryStoreHistoryControl.OthersColor, history.ColorForPlan("0x000B"));
            Assert.DoesNotContain(map.Values, c => c.ToHex() == QueryStoreHistoryControl.OthersColor.ToHex());
        });
    }

    [Fact]
    public void TheSettingCapsHowManyPlansGetAColour()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            Seed(history, Row("0xAAAA", 0, 10), Row("0xBBBB", 1, 20), Row("0xCCCC", 2, 30));

            history.BuildColorMap(2);

            var map = (Dictionary<string, ScottPlot.Color>)GetField(history, "_planHashColorMap")!;
            Assert.Equal(new[] { "0xBBBB", "0xCCCC" }, map.Keys.OrderBy(k => k).ToArray());
        });
    }

    [Fact]
    public void ARecycledGridRowForAPlanWithNoColourLosesTheColourItHad()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var rows = new List<QueryStoreHistoryRow>();
            for (var i = 0; i < 10; i++)
                rows.Add(Row($"0x{i:X4}", i, executions: 100 - i));
            Seed(history, rows.ToArray());
            history.BuildColorMap(100);

            // A row object the grid reused: it last showed a coloured plan, and is now given a
            // plan past the palette.
            var staleBrush = new SolidColorBrush(Color.FromRgb(1, 2, 3));
            var row = new DataGridRow { DataContext = rows[9], Tag = staleBrush };
            Invoke(history, "OnDataGridLoadingRow", Grid(history), new DataGridRowEventArgs(row));

            var brush = Assert.IsType<SolidColorBrush>(row.Tag);
            var grey = QueryStoreHistoryControl.OthersColor;
            Assert.Equal(Color.FromRgb(grey.R, grey.G, grey.B), brush.Color);
        });
    }

    [Fact]
    public void TheLegendNamesThePlansDrawnInGrey()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var rows = new List<QueryStoreHistoryRow>();
            for (var i = 0; i < 10; i++)
                rows.Add(Row($"0x{i:X4}", i, executions: 100 - i));
            Seed(history, rows.ToArray());
            history.BuildColorMap(100);

            Invoke(history, "PopulateLegendPanel");

            var texts = history.FindControl<StackPanel>("LegendItemsPanel")!
                .GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("Others (2)", texts);
            Assert.Equal(QueryStoreHistoryControl.MaxColoredPlans + 1, texts.Count);
        });
    }

    // ---- a load that is replaced, or detached -------------------------------------------

    [Fact]
    public void AReplacedLoadDoesNotWriteCancelledOverTheNewerOnesStatus()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory(NotAConnectionString);
            var status = history.FindControl<TextBlock>("StatusText")!;
            var panel = history.FindControl<Control>("LoadingPanel")!;
            var replaced = false;
            status.PropertyChanged += (_, e) =>
            {
                if (replaced || e.Property != TextBlock.TextProperty || (e.NewValue as string) != "Loading...")
                    return;
                replaced = true;
                // What a second click on Range or Full does: cancel the running load and put a
                // newer one in its place, which owns the strip and the panel from here.
                ((CancellationTokenSource)GetField(history, "_fetchCts")!).Cancel();
                SetField(history, "_fetchCts", new CancellationTokenSource());
                status.Text = "Loading the newer one...";
                panel.IsVisible = true;
            };

            var load = (Task)Invoke(history, "LoadHistoryAsync")!;

            Assert.True(replaced, "the load never announced itself");
            Assert.True(load.IsCompletedSuccessfully);
            Assert.Equal("Loading the newer one...", status.Text);
            Assert.True(panel.IsVisible, "the older load hid the panel the newer one is using");
        });
    }

    [Fact]
    public void ALoadCancelledByTheDetachReloadsWhenTheViewIsAttachedAgain()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory(NotAConnectionString);
            var status = history.FindControl<TextBlock>("StatusText")!;
            var window = new Window { Width = 1200, Height = 900 };
            try
            {
                // Rows are already there, so attaching alone starts nothing. This is what the
                // old "reload when empty" rule saw after a Range/Full switch.
                Seed(history, Row("0xAAAA", 0));
                window.Content = history;
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var loads = 0;
                status.PropertyChanged += (_, e) =>
                {
                    if (e.Property != TextBlock.TextProperty || (e.NewValue as string) != "Loading...")
                        return;
                    loads++;
                    // The user leaves the tab while the first load runs.
                    if (loads == 1)
                        window.Content = null;
                };

                history.FindControl<RadioButton>("RangePeriodButton")!.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, loads);

                window.Content = history;
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(2, loads);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void AttachingAgainAfterAFinishedLoadDoesNotReload()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory(NotAConnectionString);
            var status = history.FindControl<TextBlock>("StatusText")!;
            var window = new Window { Width = 1200, Height = 900 };
            try
            {
                Seed(history, Row("0xAAAA", 0));
                window.Content = history;
                window.Show();
                Dispatcher.UIThread.RunJobs();

                history.FindControl<RadioButton>("RangePeriodButton")!.IsChecked = true;
                Dispatcher.UIThread.RunJobs();

                var loads = 0;
                status.PropertyChanged += (_, e) =>
                {
                    if (e.Property == TextBlock.TextProperty && (e.NewValue as string) == "Loading...")
                        loads++;
                };

                window.Content = null;
                window.Content = history;
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(0, loads);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    // ---- the status strip --------------------------------------------------------------------

    [Fact]
    public void TheStatusStripCountsEachIntervalOnceHoweverManyPlansRanInIt()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var status = history.FindControl<TextBlock>("StatusText")!;

            // There is one row for each plan and interval: three plans in one interval are three rows.
            SetField(history, "_historyData", new List<QueryStoreHistoryRow>
            {
                Row("0xAAAA", 0, 3), Row("0xBBBB", 0, 3), Row("0xCCCC", 0, 3),
            });
            Invoke(history, "ShowLoadedHistory");
            Assert.StartsWith("1 interval, 3 plans, 9 total executions from ", status.Text);

            SetField(history, "_historyData", new List<QueryStoreHistoryRow>
            {
                Row("0xAAAA", 0, 3), Row("0xBBBB", 0, 3), Row("0xAAAA", 1, 3),
            });
            Invoke(history, "ShowLoadedHistory");
            Assert.StartsWith("2 intervals, 2 plans, 9 total executions from ", status.Text);
        });
    }

    // ---- plumbing ----------------------------------------------------------------------------

    private static QueryStoreHistoryControl NewHistory(string connectionString = "") =>
        new(connectionString: connectionString, queryHash: "0xABC", queryText: "select 1;",
            database: "master", serverOffset: new ServerUtcOffset());

    private static DataGrid Grid(QueryStoreHistoryControl history) =>
        history.FindControl<DataGrid>("HistoryDataGrid")!;

    private static QueryStoreHistoryRow Row(string planHash, int minute, long executions = 10) => new()
    {
        QueryPlanHash = planHash,
        IntervalStartUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(minute * 60),
        CountExecutions = executions,
    };

    /// <summary>Gives the control the rows a load would have given it, and the grid the same list.</summary>
    private static void Seed(QueryStoreHistoryControl history, params QueryStoreHistoryRow[] rows)
    {
        var list = new List<QueryStoreHistoryRow>(rows);
        SetField(history, "_historyData", list);
        Grid(history).ItemsSource = list;
    }

    private static void ClickItem(ContextMenu menu, int index) =>
        menu.Items.OfType<MenuItem>().ElementAt(index).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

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
}
