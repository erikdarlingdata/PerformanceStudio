using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using ScottPlot.Avalonia;
using SkiaSharp;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Five faults in Query Store History (#905): the average line's label, the chart's right-click
/// menu, View History on a module row, Re-dock after the query tab closed, and the time zone on
/// the status line.
/// </summary>
public class QueryStoreHistoryMenuAndLabelTests
{
    private const string LoadOldest = "Load Oldest Plan for This Hash";
    private const string LoadNewest = "Load Newest Plan for This Hash";

    // ---- the average line's label -------------------------------------------------------

    [Fact]
    public void TheAverageOfASmallValueKeepsItsDecimals()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var a = Row("0xAAAA", 0);
            var b = Row("0xBBBB", 1);
            a.AvgCpuMs = 0.2;
            b.AvgCpuMs = 0.22;
            Seed(history, a, b);

            Invoke(history, "UpdateChart");
            Assert.Equal($"avg: {0.21:N2}", AverageText(history));

            // A legend highlight rewrites the label for the one plan.
            SetField(history, "_highlightedPlanHash", "0xBBBB");
            Invoke(history, "ApplyPlanHighlight");
            Assert.Equal($"avg: {0.22:N2}", AverageText(history));
        });
    }

    [Theory]
    [InlineData(1000, 2000, "1500", "N0")]
    [InlineData(1, 0, "0.5", "N2")]
    public void TheAverageOfACountShowsDecimalsOnlyWhenItHasThem(
        double first, double second, string average, string format)
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var a = Row("0xAAAA", 0);
            var b = Row("0xBBBB", 1);
            a.TotalLogicalReads = first;
            b.TotalLogicalReads = second;
            Seed(history, a, b);

            var selector = history.FindControl<ComboBox>("MetricSelector")!;
            selector.SelectedItem = selector.Items.OfType<ComboBoxItem>()
                .Single(i => (string?)i.Tag == "TotalLogicalReads");
            Invoke(history, "UpdateChart");

            var value = double.Parse(average, System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal("avg: " + value.ToString(format), AverageText(history));
        });
    }

    // ---- values under 0.01 (#910) -------------------------------------------------------

    [Theory]
    [InlineData("AvgCpuMs", 0.0, "0.00")]
    [InlineData("AvgCpuMs", 0.003, "0.003")]
    [InlineData("AvgCpuMs", 0.00004, "0.00004")]
    [InlineData("AvgMemoryMb", 0.0096, "0.01")]
    [InlineData("AvgMemoryMb", 0.01, "0.01")]
    [InlineData("TotalCpuMs", 1234.5, "1,234.50")]
    [InlineData("TotalLogicalReads", 1234.9999999999, "1,235")]
    [InlineData("TotalLogicalReads", 1234.5, "1,234.50")]
    [InlineData("TotalLogicalReads", 0.0005, "0.0005")]
    // Each of the other whole-number metrics: without its rule it would read "1,235.00".
    [InlineData("CountExecutions", 1234.9999999999, "1,235")]
    [InlineData("TotalLogicalWrites", 1234.9999999999, "1,235")]
    [InlineData("TotalPhysicalReads", 1234.9999999999, "1,235")]
    public void OnlyZeroReadsAsZero(string metric, double value, string text)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            Assert.Equal(text, QueryStoreMetricFormat.Format(metric, value));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void EveryMetricOfTheSelectorReadsAlikeInItsCellAndOnTheLabel()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var row = Row("0xAAAA", 0);
            var metrics = typeof(QueryStoreHistoryRow).GetProperties().Where(p => p.PropertyType == typeof(double)).ToList();

            // Each metric its own value, so that a cell which reads another metric's shows it.
            void SetValues(bool whole)
            {
                row.CountExecutions = whole ? 2000 : 7;
                for (var i = 0; i < metrics.Count; i++)
                    metrics[i].SetValue(row, whole ? 1000.0 + i : i < 9 ? (i + 1) / 1000.0 : (i - 8) / 10000.0);
            }

            SetValues(whole: false);
            Seed(history, row);
            var window = Show(history);
            try
            {
                var grid = history.FindControl<DataGrid>("HistoryDataGrid")!;
                var selector = history.FindControl<ComboBox>("MetricSelector")!;
                foreach (var whole in new[] { false, true })
                {
                    // A cell reads its row again only when the grid is given the rows anew.
                    SetValues(whole);
                    grid.ItemsSource = null;
                    grid.ItemsSource = new[] { row };
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();

                    foreach (var item in selector.Items.OfType<ComboBoxItem>().ToList())
                    {
                        var metric = (string)item.Tag!;
                        selector.SelectedItem = item;
                        Invoke(history, "UpdateChart");

                        var column = grid.Columns.Single(c => c.SortMemberPath == metric);
                        var cell = ((TextBlock)column.GetCellContent(row)!).Text;

                        Assert.Equal(AverageText(history), "avg: " + cell);
                    }
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void AMetricColumnSortsByItsNumberNotByItsText()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            var ten = Row("0xAAAA", 0);
            var nine = Row("0xBBBB", 1);
            ten.AvgCpuMs = 10;
            nine.AvgCpuMs = 9;
            Seed(history, ten, nine);
            var window = Show(history);
            try
            {
                var grid = history.FindControl<DataGrid>("HistoryDataGrid")!;
                grid.Columns.Single(c => c.SortMemberPath == "AvgCpuMs").Sort(ListSortDirection.Ascending);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                var shown = grid.GetVisualDescendants().OfType<DataGridRow>()
                    .Where(r => r.IsVisible)
                    .OrderBy(r => r.Bounds.Y)
                    .Select(r => r.DataContext);
                Assert.Equal(new object[] { nine, ten }, shown);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ---- the chart's menu ---------------------------------------------------------------

    [Fact]
    public void ARightClickOnTheChartOpensOneMenuWithTheLoadItemsAndTheChartsOwn()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            Seed(history, Row("0xAAAA", 0), Row("0xBBBB", 1));
            var window = Show(history);
            try
            {
                var chart = history.FindControl<AvaPlot>("HistoryChart")!;
                RightClick(window, chart);

                var menu = chart.ContextMenu!;
                Assert.True(menu.IsOpen, "the right-click did not open the chart's menu");
                var items = menu.Items.OfType<MenuItem>().ToList();
                Assert.Equal(
                    new[] { LoadOldest, LoadNewest, "Save Image", "Copy to Clipboard", "Autoscale" },
                    items.Select(i => (string)i.Header!).ToArray());

                // Nothing is selected on the chart, so only the plan items are off.
                Assert.Equal(new[] { false, false, true, true, true },
                    items.Select(i => i.IsEnabled).ToArray());

                // The chart's own item still works from here.
                Invoke(history, "UpdateChart");
                chart.Plot.Axes.SetLimits(-100, -99, -100, -99);
                items[4].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.NotEqual(-99, chart.Plot.Axes.GetLimits().Top);
                menu.Close();
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void ARightClickOnTheChartKeepsTheSelectionAndLoadsItsPlan()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            Seed(history, Row("0xAAAA", 0), Row("0xBBBB", 1));
            var window = Show(history);
            try
            {
                var indices = (HashSet<int>)GetField(history, "_selectedRowIndices")!;
                indices.Add(1);
                var asked = new List<string>();
                history.PlanFetcher = (hash, _) =>
                {
                    asked.Add(hash);
                    return Task.FromResult<QueryStorePlan?>(null);
                };

                var chart = history.FindControl<AvaPlot>("HistoryChart")!;
                RightClick(window, chart);

                var menu = chart.ContextMenu!;
                Assert.True(menu.IsOpen, "the right-click did not open the chart's menu");
                Assert.Equal(new[] { 1 }, indices.ToArray());
                var newest = menu.Items.OfType<MenuItem>().ElementAt(1);
                Assert.True(newest.IsEnabled);
                newest.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(new[] { "0xBBBB" }, asked);
                menu.Close();
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void ARightDragOnTheChartZoomsAndOpensNoMenu()
    {
        HeadlessUi.Run(() =>
        {
            var history = NewHistory();
            Seed(history, Row("0xAAAA", 0), Row("0xBBBB", 1));
            var window = Show(history);
            try
            {
                Invoke(history, "UpdateChart");
                var chart = history.FindControl<AvaPlot>("HistoryChart")!;
                DrawOnce(chart);
                var before = chart.Plot.Axes.GetLimits();
                var from = chart.TranslatePoint(
                    new Point(chart.Bounds.Width / 2, chart.Bounds.Height / 2), window)!.Value;
                var to = from + new Point(60, -30);

                window.MouseDown(from, MouseButton.Right);
                window.MouseMove(to, RawInputModifiers.RightMouseButton);
                window.MouseUp(to, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();

                Assert.False(chart.ContextMenu!.IsOpen);
                var after = chart.Plot.Axes.GetLimits();
                Assert.NotEqual(before.Right - before.Left, after.Right - after.Left);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    // ---- View History on a row with no query hash ---------------------------------------

    [Fact]
    public void ViewHistoryIsOffOnAModuleRow()
    {
        HeadlessUi.Run(() =>
        {
            var grid = new QueryStoreGridControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(),
                new ServerUtcOffset(),
                initialDatabase: "master",
                databases: new List<string> { "master" });
            var leaf = new QueryStoreRow(
                new QueryStorePlan { QueryId = 1, PlanId = 1, QueryHash = "0xAA", ModuleName = "dbo.p" },
                new ServerUtcOffset());
            var module = new QueryStoreRow(new QueryStorePlan { ModuleName = "dbo.p" }, 0,
                new List<QueryStoreRow> { leaf }, new ServerUtcOffset());
            var rows = (ObservableCollection<QueryStoreRow>)GetField(grid, "_filteredRows")!;
            rows.Add(module);
            rows.Add(leaf);
            var results = (DataGrid)GetField(grid, "ResultsGrid")!;
            results.ItemsSource = rows;
            var viewHistory = (MenuItem)GetField(grid, "ViewHistoryItem")!;

            results.SelectedItem = module;
            Invoke(grid, "ContextMenu_Opening", null, new CancelEventArgs());
            Assert.False(viewHistory.IsEnabled);

            results.SelectedItem = leaf;
            Invoke(grid, "ContextMenu_Opening", null, new CancelEventArgs());
            Assert.True(viewHistory.IsEnabled);
        });
    }

    // ---- Re-dock after the query tab is gone --------------------------------------------

    [Fact]
    public void ClosingTheQueryTabTakesRedockAwayAndLeavesTheWindowOpen()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            Window? detached = null;
            try
            {
                var history = SessionHarness.NewHistory();
                Seed(history, Row("0xAAAA", 0));
                detached = PopOut(session, history);
                var redock = Redock(detached);
                Assert.True(redock.IsEffectivelyVisible);

                SessionHarness.CloseFromHeader(TabOf(window, session));
                Dispatcher.UIThread.RunJobs();

                Assert.True(detached.IsVisible, "the History window closed with the query tab");
                Assert.False(redock.IsEffectivelyVisible);
                Assert.Same(history, ((DockPanel)detached.Content!).Children[1]);

                // There is no tab left to open a plan in.
                Assert.False(LoadPlanFetches(history));
                Assert.Empty(SessionHarness.Documents(session));
            }
            finally
            {
                detached?.Close();
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    [Fact]
    public void ADetachedSessionKeepsRedockUntilItsWindowCloses()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            Window? detached = null;
            Window? sessionWindow = null;
            try
            {
                detached = PopOut(session, SessionHarness.NewHistory());
                var redock = Redock(detached);

                // Moving the session to a window of its own does not close it.
                sessionWindow = window.DetachTabToWindow(TabOf(window, session));
                Dispatcher.UIThread.RunJobs();
                Assert.True(redock.IsEffectivelyVisible);

                sessionWindow!.Close();
                Dispatcher.UIThread.RunJobs();
                sessionWindow = null;

                Assert.True(detached.IsVisible);
                Assert.False(redock.IsEffectivelyVisible);
            }
            finally
            {
                sessionWindow?.Close();
                detached?.Close();
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    [Fact]
    public void AClosedHistoryWindowHearsNothingFromItsSession()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            Window? detached = null;
            try
            {
                var history = SessionHarness.NewHistory();
                Seed(history, Row("0xAAAA", 0));
                detached = PopOut(session, history);

                detached.Close();
                Dispatcher.UIThread.RunJobs();
                detached = null;
                session.ReleaseOnClose();

                // The session turns Load Plan off in every History window it still knows.
                Assert.True(LoadPlanFetches(history));
            }
            finally
            {
                detached?.Close();
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    [Fact]
    public void ARedockedHistoryStillLoadsPlans()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            Window? detached = null;
            try
            {
                var history = SessionHarness.NewHistory();
                Seed(history, Row("0xAAAA", 0));
                detached = PopOut(session, history);

                Redock(detached).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.False(detached.IsVisible);
                detached = null;
                Assert.Same(history, SessionHarness.Documents(session).Last().Content);
                Assert.True(LoadPlanFetches(history));

                session.ReleaseOnClose();
                Assert.True(LoadPlanFetches(history));
            }
            finally
            {
                detached?.Close();
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    // ---- the status line's times --------------------------------------------------------

    [Theory]
    [InlineData(TimeDisplayMode.Local, "")]
    [InlineData(TimeDisplayMode.Utc, " (UTC)")]
    [InlineData(TimeDisplayMode.Server, " (Server)")]
    public void TheStatusLineNamesTheZoneOfItsTimes(TimeDisplayMode mode, string zone)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                TimeDisplayHelper.Current = mode;
                var history = NewHistory();
                Seed(history, Row("0xAAAA", 0), Row("0xBBBB", 1));

                Invoke(history, "ShowLoadedHistory");

                var last = TimeDisplayHelper.ConvertForDisplay(
                    new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc), new ServerUtcOffset());
                Assert.EndsWith($"to {last:MM/dd HH:mm}{zone}",
                    history.FindControl<TextBlock>("StatusText")!.Text);
            }
            finally
            {
                TimeDisplayHelper.Current = before;
            }
        });
    }

    // ---- plumbing -----------------------------------------------------------------------

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }

    private static QueryStoreHistoryControl NewHistory() =>
        new(connectionString: "", queryHash: "0xABC", queryText: "select 1;",
            database: "master", serverOffset: new ServerUtcOffset());

    private static QueryStoreHistoryRow Row(string planHash, int hour) => new()
    {
        QueryPlanHash = planHash,
        IntervalStartUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(hour),
        CountExecutions = 10,
    };

    private static void Seed(QueryStoreHistoryControl history, params QueryStoreHistoryRow[] rows)
    {
        var list = new List<QueryStoreHistoryRow>(rows);
        SetField(history, "_historyData", list);
        history.FindControl<DataGrid>("HistoryDataGrid")!.ItemsSource = list;
    }

    private static string AverageText(QueryStoreHistoryControl history) =>
        ((ScottPlot.Plottables.HorizontalLine)GetField(history, "_avgLine")!).Text;

    private static Window Show(Control content)
    {
        var window = new Window { Width = 1200, Height = 900, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static void RightClick(Window window, AvaPlot chart)
    {
        DrawOnce(chart);
        var at = chart.TranslatePoint(new Point(chart.Bounds.Width / 2, chart.Bounds.Height / 2), window)!.Value;
        window.MouseDown(at, MouseButton.Right);
        window.MouseUp(at, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// The headless window draws no frames, and the library answers no click on a plot it has not
    /// drawn, so this draws it as the screen's render pass does.
    /// </summary>
    private static void DrawOnce(AvaPlot chart)
    {
        var width = (int)chart.Bounds.Width;
        var height = (int)chart.Bounds.Height;
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        chart.Multiplot.Render(surface.Canvas, new ScottPlot.PixelRect(0, width, height, 0));
    }

    private static Window PopOut(QuerySessionControl session, QueryStoreHistoryControl history)
    {
        session.AddHistorySubTab("History", history);
        var detached = session.DetachHistorySubTabToWindow(SessionHarness.Documents(session).Last());
        Dispatcher.UIThread.RunJobs();
        return detached!;
    }

    /// <summary>Clicks Load Oldest Plan on the grid's first row. True when it asks for a plan.</summary>
    private static bool LoadPlanFetches(QueryStoreHistoryControl history)
    {
        var asked = false;
        history.PlanFetcher = (_, _) =>
        {
            asked = true;
            return Task.FromResult<QueryStorePlan?>(null);
        };
        var grid = history.FindControl<DataGrid>("HistoryDataGrid")!;
        grid.SelectedIndex = 0;
        // The menu takes its plan when it opens.
        var menu = grid.ContextMenu!;
        grid.RaiseEvent(new ContextRequestedEventArgs());
        menu.Items.OfType<MenuItem>().First().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
        return asked;
    }

    private static Button Redock(Window detached) =>
        ((DockPanel)detached.Content!).Children.OfType<StackPanel>().First()
            .Children.OfType<Button>().Single();

    private static TabItem TabOf(MainWindow window, QuerySessionControl session) =>
        window.MainTabControl.Items.OfType<TabItem>().Single(t => t.Content == session);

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
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .GetValue(target);
}
