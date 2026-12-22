using Avalonia;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Helpers;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The Query Store History view's table and window: whether its columns are wide enough for what
/// they hold, how much of a small window the table keeps, which zone its time columns name, and
/// what a popped-out window is titled.
///
/// <para>Headless text is one em per character, far wider than the real font, so nothing here
/// measures text. The column test checks each declared width against the character count of its
/// header and of its widest ordinary value; the layout tests check the heights of rows whose
/// content does not depend on text width.</para>
/// </summary>
public class QueryStoreHistoryLayoutTests
{
    // At the table's 11 px font a header character takes about 6.5 px and the header adds roughly
    // 44 px of padding and sort glyph; a cell character takes about 9 px (a hex digit) or 8 px
    // (a digit or a comma) and a cell adds 24 px of padding. Real-font figures, read off the
    // widths the main grid gives its own columns, with room to spare.
    private const double HeaderCharPx = 6.8;
    private const double HeaderChromePx = 44;
    private const double CellChromePx = 24;

    /// <summary>The margin of the control's outer grid: the table ends above it.</summary>
    private const double OuterMargin = 12;

    /// <summary>Header, widest ordinary value in characters, and the pixels one such character takes.</summary>
    private static readonly (string Header, int ValueChars, double CharPx)[] ValueMinimums =
    {
        ("Plan Hash", 18, 9),                // 0x and sixteen hex digits
        ("Interval Start", 16, 8),           // 2026-12-07 14:00
        ("Last Execution", 16, 8),
        ("Executions", 12, 8),               // a long, unformatted
        ("Avg Duration (ms)", 13, 8),        // 1,234,567.89 and a little more
        ("Avg CPU (ms)", 13, 8),
        ("Avg Reads", 13, 8),
        ("Avg Writes", 13, 8),
        ("Avg Phys Reads", 13, 8),
        ("Avg Memory (MB)", 13, 8),
        ("Avg Rows", 13, 8),
        ("Total Duration (ms)", 14, 8),
        ("Total CPU (ms)", 14, 8),
        ("Total Reads", 15, 8),              // 123,456,789,012
        ("Total Writes", 15, 8),
        ("Total Phys Reads", 15, 8),
        ("Total Memory (MB)", 14, 8),
    };

    // ---- the query text --------------------------------------------------------------------

    [Theory]
    [InlineData(0)]   // one long line: the box is at its own height
    [InlineData(12)]  // more lines than the box holds: the box scrolls
    public void TheHorizontalScrollBarStaysBelowTheLastLineOfTheQueryText(int linesAbove)
    {
        HeadlessUi.Run(() =>
        {
            var query = string.Concat(Enumerable.Repeat("select 1;\n", linesAbove)) + "select " + new string('x', 400);

            WithQueryText(query, (window, box, scroller, bar) =>
            {
                Assert.True(bar.IsVisible, "a 400 character line has to need the horizontal scroll bar");
                scroller.Offset = new Vector(0, scroller.Extent.Height);
                window.UpdateLayout();

                var text = box.GetVisualDescendants().OfType<TextPresenter>().Single();
                var textBottom = text.TranslatePoint(new Point(0, text.Bounds.Height), window)!.Value.Y;
                var barTop = bar.TranslatePoint(default, window)!.Value.Y;

                Assert.True(textBottom <= barTop + 0.5,
                    $"the last line ends at {textBottom} and the scroll bar starts at {barTop}");
            });
        });
    }

    [Fact]
    public void AShortQueryKeepsNoRoomForAScrollBarItDoesNotHave()
    {
        HeadlessUi.Run(() =>
        {
            WithQueryText("select 1;", (_, _, scroller, bar) =>
            {
                Assert.False(bar.IsVisible);
                var presenter = scroller.GetVisualDescendants().OfType<ScrollContentPresenter>()
                    .Single(p => ReferenceEquals(p.TemplatedParent, scroller));
                Assert.Equal(scroller.Bounds.Height, presenter.Bounds.Height);
            });
        });
    }

    private static void WithQueryText(string query, Action<Window, TextBox, ScrollViewer, ScrollBar> body)
    {
        var history = new QueryStoreHistoryControl(connectionString: "", queryHash: "0xABC", queryText: query,
            database: "master", serverOffset: new ServerUtcOffset());
        var window = new Window { Width = 1200, Height = 900, Content = history };
        window.Show();
        try
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var box = history.FindControl<TextBox>("QueryTextBox")!;
            var scroller = box.FindAncestorOfType<ScrollViewer>()!;
            var bar = scroller.GetVisualDescendants().OfType<ScrollBar>()
                .Single(b => ReferenceEquals(b.TemplatedParent, scroller) && b.Orientation == Orientation.Horizontal);
            body(window, box, scroller, bar);
        }
        finally
        {
            window.Close();
        }
    }

    // ---- 1. columns ------------------------------------------------------------------------

    [Fact]
    public void EveryColumnIsWideEnoughForItsHeaderAndItsWidestValue()
    {
        HeadlessUi.Run(() =>
        {
            var grid = Grid(NewHistory());
            var narrow = new List<string>();

            foreach (var column in grid.Columns)
            {
                if (column.Header is not string header || header.Length == 0)
                    continue; // the colour strip

                var width = column.Width.Value;
                var needed = header.Length * HeaderCharPx + HeaderChromePx;

                foreach (var (name, chars, charPx) in ValueMinimums)
                {
                    if (header.StartsWith(name, StringComparison.Ordinal))
                        needed = Math.Max(needed, chars * charPx + CellChromePx);
                }

                if (width < needed)
                    narrow.Add($"{header}: {width} < {needed:F0}");
            }

            Assert.Empty(narrow);
        });
    }

    [Fact]
    public void TheColumnsStayResizableAndKeepTheirOrder()
    {
        HeadlessUi.Run(() =>
        {
            var grid = Grid(NewHistory());

            Assert.True(grid.CanUserResizeColumns);
            Assert.Equal(21, grid.Columns.Count);
            Assert.Equal("Plan Hash", grid.Columns[1].Header);
            Assert.Equal("Execution Type", grid.Columns[^1].Header);
        });
    }

    // ---- 2. rows ---------------------------------------------------------------------------

    [Fact]
    public void TheChartAndTheTableAreStarRowsThatEachKeepAFloor()
    {
        HeadlessUi.Run(() =>
        {
            var root = (Grid)NewHistory().Content!;
            var chartRow = root.RowDefinitions[3];
            var tableRow = root.RowDefinitions[4];

            Assert.True(chartRow.Height.IsStar);
            Assert.True(tableRow.Height.IsStar);
            Assert.True(chartRow.MinHeight >= 180);
            // A header and four rows of 32 px and the horizontal scrollbar.
            Assert.True(tableRow.MinHeight >= 4 * 32 + 32);
            // The chart gives up height first: it has the larger share.
            Assert.True(chartRow.Height.Value > tableRow.Height.Value);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShortWindowKeepsTheTableItsFloorWhileTheChartKeepsItsOwn(bool detached)
    {
        HeadlessUi.Run(() =>
        {
            /* A query of many lines, so the text box takes the most height it can (96): one long
               line would not, because the box scrolls sideways and does not wrap. A window short
               enough that the app's own chrome (tab strip, toolbars) leaves the control what a
               1280x800 main window does. */
            var history = NewHistory(queryText: string.Join("\n", Enumerable.Repeat("select 1", 40)));
            var window = Host(history, 1280, 620, detached);
            try
            {
                Settle(window);
                var table = Grid(history).Bounds.Height;
                var chart = history.FindControl<Control>("HistoryChart")!.Bounds.Height;

                Assert.True(table >= 4 * 32 + 32, $"the table got {table}");
                Assert.True(chart >= 170, $"the chart got {chart}");

                /* Both floors are no use if the rows above push the table off the bottom: the
                   table ends inside the control, so its last row and scrollbar can be reached. */
                var tableBottom = Avalonia.VisualExtensions.TranslatePoint(Grid(history), new Avalonia.Point(0, table), history)!.Value.Y;
                Assert.True(tableBottom <= history.Bounds.Height - OuterMargin + 0.5,
                    $"the table ends at {tableBottom} in a control {history.Bounds.Height} high");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void ATallWindowGrowsTheChartAndTheTableBoth()
    {
        HeadlessUi.Run(() =>
        {
            var smallHistory = NewHistory();
            var small = Host(smallHistory, 1280, 800, detached: false);
            double smallTable, smallChart;
            try
            {
                Settle(small);
                smallTable = Grid(smallHistory).Bounds.Height;
                smallChart = smallHistory.FindControl<Control>("HistoryChart")!.Bounds.Height;
            }
            finally
            {
                small.Close();
                Dispatcher.UIThread.RunJobs();
            }

            var tallHistory = NewHistory();
            var tall = Host(tallHistory, 1280, 1400, detached: false);
            try
            {
                Settle(tall);
                Assert.True(Grid(tallHistory).Bounds.Height > smallTable);
                Assert.True(tallHistory.FindControl<Control>("HistoryChart")!.Bounds.Height > smallChart);
            }
            finally
            {
                tall.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    // ---- 3. the zone the times are in --------------------------------------------------------

    [Fact]
    public void TheTimeColumnsNameLocalByDefault()
    {
        HeadlessUi.Run(() =>
        {
            var headers = Grid(NewHistory()).Columns.Select(c => c.Header as string).ToList();

            Assert.Contains("Interval Start (Local)", headers);
            Assert.Contains("Last Execution (Local)", headers);
        });
    }

    [Theory]
    [InlineData(TimeDisplayMode.Local, "Local")]
    [InlineData(TimeDisplayMode.Utc, "UTC")]
    [InlineData(TimeDisplayMode.Server, "Server")]
    public void TheTimeColumnsNameTheZoneTheRowsAreShownIn(TimeDisplayMode mode, string word)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                var history = NewHistory();
                TimeDisplayHelper.Current = mode;

                typeof(QueryStoreHistoryControl)
                    .GetMethod("ApplyTimeZoneHeaders", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(history, null);

                var headers = Grid(history).Columns.Select(c => c.Header as string).ToList();
                Assert.Contains($"Interval Start ({word})", headers);
                Assert.Contains($"Last Execution ({word})", headers);
                if (mode != TimeDisplayMode.Local)
                    Assert.DoesNotContain(headers, h => h is not null && h.Contains("(Local)"));
            }
            finally
            {
                TimeDisplayHelper.Current = before;
            }
        });
    }

    // ---- 4. the pop-out window's title -------------------------------------------------------

    [Fact]
    public void ThePopOutWindowIsTitledWithTheFullHeadingNotTheShortTabLabel()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            Window? detached = null;
            try
            {
                var history = new QueryStoreHistoryControl(
                    connectionString: "", queryHash: "0xB99323CF5267E18D", queryText: "select 1;",
                    database: "StackOverflow2013", serverOffset: new ServerUtcOffset());
                session.AddHistorySubTab("History: 0xB99323…", history);
                var tab = SessionHarness.Documents(session).Last();

                detached = session.DetachHistorySubTabToWindow(tab);

                Assert.NotNull(detached);
                Assert.Equal("Query Store History: 0xB99323CF5267E18D in [StackOverflow2013]", detached!.Title);
                Assert.Equal(history.HeadingText, detached.Title);
                Assert.Equal(history.HeadingText, history.FindControl<TextBlock>("QueryIdentifierText")!.Text);

                // Re-docking brings the short label back: the tab strip is where it is for.
                var redock = ((DockPanel)detached.Content!).Children.OfType<StackPanel>().Single()
                    .Children.OfType<Button>().Single();
                redock.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                detached = null;

                var label = SessionHarness.Documents(session).Last().Header as StackPanel;
                Assert.Equal("History: 0xB99323…", label!.Children.OfType<TextBlock>().First().Text);
            }
            finally
            {
                detached?.Close();
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    // ---- plumbing ----------------------------------------------------------------------------

    private static QueryStoreHistoryControl NewHistory(string queryText = "select 1;") =>
        new(connectionString: "", queryHash: "0xABC", queryText: queryText, database: "master",
            serverOffset: new ServerUtcOffset());

    private static DataGrid Grid(QueryStoreHistoryControl history) =>
        history.FindControl<DataGrid>("HistoryDataGrid")!;

    /// <summary>
    /// A window the control is shown in: bare, the way the stand-alone history window hosts it, or
    /// inside the Re-dock toolbar's dock panel, the way a popped-out tab is.
    /// </summary>
    private static Window Host(QueryStoreHistoryControl history, double width, double height, bool detached)
    {
        if (!detached)
        {
            var bare = new Window { Width = width, Height = height, Content = history };
            bare.Show();
            return bare;
        }

        var window = DetachedWindowHelper.ShowDetached(
            history, "History", icon: null, backgroundBrush: null, onRedock: _ => { });
        window.Width = width;
        window.Height = height;
        return window;
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }
}
