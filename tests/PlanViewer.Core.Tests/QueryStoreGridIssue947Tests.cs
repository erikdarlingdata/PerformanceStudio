using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #947: the Query Store grid in a small window, what Copy Row puts on the clipboard and what the
/// search box suggests. #907: what Select None unticks.
/// </summary>
public class QueryStoreGridIssue947Tests
{
    private const string AppFont = "avares://Avalonia.Fonts.Inter/Assets#Inter";

    /// <summary>What a window of the smallest size, 640 x 500, leaves the grid's control.</summary>
    private const double SmallWidth = 620;
    private const double SmallHeight = 380;

    // ── The small window ───────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASmallWindowKeepsRowsAndReachesFetch(bool filtersOpen)
    {
        WithShownGrid(SmallWidth, SmallHeight, (grid, window) =>
        {
            grid.FindControl<Expander>("ServerFilterExpander")!.IsExpanded = filtersOpen;
            Settle(window);

            var results = grid.FindControl<DataGrid>("ResultsGrid")!;
            var resultsBounds = In(results, grid);
            Assert.True(resultsBounds.Height >= 119.5, $"the grid is {resultsBounds.Height} high");
            Assert.True(resultsBounds.Bottom <= SmallHeight + 0.5, $"the grid ends at {resultsBounds.Bottom}");

            var fetch = grid.FindControl<Button>("FetchButton")!;
            fetch.BringIntoView();
            Settle(window);

            var fetchBounds = In(fetch, grid);
            Assert.True(fetchBounds.Top >= 0 && fetchBounds.Bottom <= resultsBounds.Top + 0.5,
                $"Fetch is at {fetchBounds}, the grid starts at {resultsBounds.Top}");
            // A real click where the button is drawn reaches it.
            var clicks = 0;
            fetch.Click += (_, _) => clicks++;
            var centre = fetch.TranslatePoint(new Point(fetch.Bounds.Width / 2, fetch.Bounds.Height / 2), window)!.Value;
            window.MouseMove(centre, RawInputModifiers.None);
            window.MouseDown(centre, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(centre, MouseButton.Left, RawInputModifiers.None);
            Settle(window);
            Assert.True(clicks == 1, $"a click at {centre} did not reach Fetch");
        });
    }

    /// <summary>The time range bar zooms on Ctrl and the wheel only, so the wheel alone scrolls.</summary>
    [Fact]
    public void TheWheelOverTheTimeRangeBarScrollsToTheRowsBelowIt()
    {
        WithShownGrid(SmallWidth, SmallHeight, (grid, window) =>
        {
            var top = grid.FindControl<ScrollViewer>("TopScroller")!;
            var canvas = grid.FindControl<TimeRangeSlicerControl>("TimeRangeSlicer")!
                .FindControl<Canvas>("SlicerCanvas")!;
            var point = canvas.TranslatePoint(new Point(20, 20), window)!.Value;
            Assert.Equal(0, top.Offset.Y);

            window.MouseWheel(point, new Vector(0, -1), RawInputModifiers.None);
            Settle(window);

            Assert.True(top.Offset.Y > 0, "the wheel did nothing");
        });
    }

    [Fact]
    public void ANormalWindowHasNoScrollBarAndEveryRowWhereItWas()
    {
        WithShownGrid(1280, 760, (grid, window) =>
        {
            var top = grid.FindControl<ScrollViewer>("TopScroller")!;
            Assert.True(top.Extent.Height <= top.Viewport.Height + 0.5,
                $"the top part is {top.Extent.Height} high in {top.Viewport.Height}");
            Assert.DoesNotContain(top.GetVisualDescendants().OfType<ScrollBar>(),
                b => b.Orientation == Orientation.Vertical && b.IsEffectivelyVisible
                     && b.TemplatedParent == top);

            var slicerRow = In(grid.FindControl<Grid>("SlicerRow")!, grid);
            var toolbar = In(grid.FindControl<Button>("FetchButton")!.FindAncestorOfType<WrapPanel>()!
                .FindAncestorOfType<Border>()!, grid);
            var filters = In(grid.FindControl<Expander>("ServerFilterExpander")!
                .FindAncestorOfType<Border>()!, grid);
            var results = In((Control)grid.FindControl<DataGrid>("ResultsGrid")!.Parent!, grid);

            Assert.Equal(new Point(0, 0), slicerRow.TopLeft);
            Assert.Equal(1280, slicerRow.Width);
            Assert.Equal(slicerRow.Bottom, toolbar.Top);
            Assert.Equal(1280, toolbar.Width);
            Assert.Equal(toolbar.Bottom, filters.Top);
            Assert.Equal(filters.Bottom, results.Top);
            Assert.Equal(760, results.Bottom);
        });
    }

    // ── Copy Row and Ctrl+C ────────────────────────────────────────────────

    [Fact]
    public void ACopiedRowQuotesWhatWouldSplitItAndHasTheExecutionType()
    {
        HeadlessUi.Run(() =>
        {
            var line = Copy(new QueryStorePlan
            {
                QueryId = 1,
                PlanId = 2,
                ModuleName = "dbo.a\"b",
                QueryText = "select\r\n \"a\"\tfrom t;",
                ExecutionTypeDesc = "Aborted",
            });

            Assert.EndsWith("\t\"select\r\n \"\"a\"\"\tfrom t;\"\tAborted", line);
            Assert.Contains("\t\"dbo.a\"\"b\"\t", line);
        });
    }

    [Theory]
    [InlineData("select 1\nfrom t;", "\"select 1\nfrom t;\"")]
    [InlineData("select 1\rfrom t;", "\"select 1\rfrom t;\"")]
    [InlineData("select\t1;", "\"select\t1;\"")]
    [InlineData("select \"c\";", "\"select \"\"c\"\";\"")]
    [InlineData("select 1, 'a';", "select 1, 'a';")]
    // A spreadsheet would read these as formulas.
    [InlineData("-- a comment", "'-- a comment")]
    [InlineData("@a = 1", "'@a = 1")]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("  +a", "'  +a")]
    [InlineData("-- a\nselect 1;", "\"'-- a\nselect 1;\"")]
    // Control characters and a byte order mark are looked past as white space is (#959).
    [InlineData("\u0001=1", "'\u0001=1")]
    [InlineData("\uFEFF=1", "'\uFEFF=1")]
    [InlineData("\t=1", "\"'\t=1\"")]
    [InlineData("-", "'-")]
    [InlineData("@", "'@")]
    [InlineData("-5 rows", "'-5 rows")]
    // A number stays a number.
    [InlineData("-5", "-5")]
    [InlineData("+5", "+5")]
    [InlineData("-1e5", "-1e5")]
    [InlineData("", "")]
    public void OnlyAValueThatWouldBreakItsCellIsChanged(string text, string copied)
    {
        HeadlessUi.Run(() =>
        {
            var line = Copy(new QueryStorePlan { QueryId = 1, PlanId = 2, QueryText = text, ExecutionTypeDesc = "Regular" });

            Assert.EndsWith("\t" + copied + "\tRegular", line);
            Assert.StartsWith("1\t2\t", line);
        });
    }

    // ── The search box ─────────────────────────────────────────────────────

    [Fact]
    public void EachSearchTypeSuggestsAValueItAccepts()
    {
        WithGrid(grid =>
        {
            var types = grid.FindControl<ComboBox>("SearchTypeBox")!;
            var box = grid.FindControl<TextBox>("SearchValueBox")!;
            Assert.True(string.IsNullOrEmpty(box.PlaceholderText), $"no type, yet it suggests {box.PlaceholderText}");

            var seen = new Dictionary<string, string>();
            foreach (var item in types.Items.OfType<ComboBoxItem>())
            {
                var tag = item.Tag!.ToString()!;
                types.SelectedItem = item;
                Pump();
                if (tag is "" or "execution-type") continue;

                var suggested = box.PlaceholderText ?? "";
                Assert.NotEqual("", suggested);
                Assert.Null(QueryStoreServerFilterState.CheckSearchValue(tag, suggested));
                seen[tag] = suggested;

                var tip = ToolTip.GetTip(box) as string;
                if (tag == "query-text")
                {
                    Assert.Contains("[ ]", suggested);
                    Assert.Contains("%", suggested);
                    Assert.Contains("_", suggested);
                    Assert.Contains("\"Treat [ ] _ as literals\"", tip);
                }
                else
                {
                    Assert.Null(tip);
                }
            }

            Assert.Equal(6, seen.Count);
            Assert.StartsWith("0x", seen["query-hash"]);
            Assert.StartsWith("0x", seen["plan-hash"]);
            Assert.Contains(".", seen["module"]);
        });
    }

    // ── Select None (#907) ─────────────────────────────────────────────────

    [Fact]
    public void SelectNoneUnticksTheRowsAFilterHides()
    {
        WithGrid(grid =>
        {
            Fetch(grid, Plan(1), Plan(2), Plan(3));
            ClickSelectToggle(grid);
            Assert.All(AllRows(grid), r => Assert.True(r.IsSelected));

            Filter(grid, "QueryId", FilterOperator.Equals, "2");
            Assert.Equal("Select None", ButtonText(grid));
            ClickSelectToggle(grid);
            Filter(grid, "QueryId", FilterOperator.Equals, "");

            Assert.Equal(3, Visible(grid).Count());
            Assert.All(AllRows(grid), r => Assert.False(r.IsSelected));
            Assert.Equal("Select All", ButtonText(grid));
        });
    }

    [Fact]
    public void SelectAllStillTicksOnlyTheRowsInView()
    {
        WithGrid(grid =>
        {
            Fetch(grid, Plan(1), Plan(2), Plan(3));
            Filter(grid, "QueryId", FilterOperator.Equals, "2");

            ClickSelectToggle(grid);
            Filter(grid, "QueryId", FilterOperator.Equals, "");

            // The fetch ticked the first row, the click ticked the second.
            Assert.Equal(new[] { true, true, false }, Visible(grid).Select(r => r.IsSelected));
        });
    }

    /// <summary>With no row in view and a tick behind the filter, the button is how to clear it.</summary>
    [Fact]
    public void SelectNoneIsOfferedWhenOnlyHiddenRowsAreTicked()
    {
        WithGrid(grid =>
        {
            Fetch(grid, Plan(1), Plan(2));
            Filter(grid, "QueryId", FilterOperator.Equals, "99");
            Assert.Empty(Visible(grid));
            Assert.Equal("Select None", ButtonText(grid));

            ClickSelectToggle(grid);

            Assert.All(AllRows(grid), r => Assert.False(r.IsSelected));
            Assert.Equal("Select All", ButtonText(grid));
        });
    }

    [Fact]
    public void SelectNoneUnticksTheRowsInCollapsedGroups()
    {
        WithGrid(grid =>
        {
            SetField(grid, "_groupByMode", QueryStoreGroupBy.QueryHash);
            grid.GroupedFetcher = (_, _, _) => Task.FromResult(OneGroup());
            _ = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
            Pump();

            var group = Visible(grid).Single();
            var child = Assert.Single(group.Children);
            var leaf = Assert.Single(child.Children);
            child.IsSelected = true;
            leaf.IsSelected = true;
            group.IsSelected = true;
            Pump();
            Assert.Equal("Select None", ButtonText(grid));

            ClickSelectToggle(grid);

            Assert.All(AllRows(grid), r => Assert.False(r.IsSelected));
            Assert.Equal("Select All", ButtonText(grid));
        });
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    /// <summary>On the UI thread already: a second <c>HeadlessUi.Run</c> inside one never returns.</summary>
    private static string Copy(QueryStorePlan plan) =>
        (string)typeof(QueryStoreGridControl)
            .GetMethod("FormatRowForClipboard", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(NewGrid(), [new QueryStoreRow(plan, new ServerUtcOffset())])!;

    /// <summary>Grouping by module moves Module to the front on screen, and the copy with it (#970).</summary>
    [Fact]
    public void ACopiedRowHasTheColumnsInTheOrderOnScreen()
    {
        WithGrid(grid =>
        {
            var row = new QueryStoreRow(
                new QueryStorePlan { QueryId = 1, PlanId = 2, QueryHash = "0xA", QueryPlanHash = "0xB", ModuleName = "dbo.m" },
                new ServerUtcOffset());
            string[] Cells() => ((string)typeof(QueryStoreGridControl)
                .GetMethod("FormatRowForClipboard", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(grid, [row])!).Split('\t');

            Assert.Equal(["1", "2", "0xA", "0xB", "dbo.m"], Cells()[..5]);

            SetField(grid, "_groupByMode", QueryStoreGroupBy.Module);
            Invoke(grid, "ReorderColumnsForGroupBy");

            var expected = new[] { "QueryId", "PlanId", "QueryHash", "PlanHash", "Module" }
                .Zip(["1", "2", "0xA", "0xB", "dbo.m"])
                .ToDictionary(p => p.First, p => p.Second);
            var columns = grid.FindControl<DataGrid>("ResultsGrid")!.Columns;
            // The copy takes each cell's place as its column's: a new column needs its cell.
            var cells = (string?[])typeof(QueryStoreGridControl)
                .GetMethod("ClipboardCells", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [row])!;
            Assert.Equal(columns.Count, cells.Length);
            var onScreen = new[] { 2, 3, 4, 5, 6 }.OrderBy(i => columns[i].DisplayIndex)
                .Select(i => expected.Values.ElementAt(i - 2)).ToArray();
            Assert.Equal("dbo.m", onScreen[0]);
            Assert.Equal(onScreen, Cells()[..5]);
        });
    }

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

    private static void WithShownGrid(double width, double height, Action<QueryStoreGridControl, Window> body)
    {
        WithGrid(grid =>
        {
            var window = new Window { Content = grid, Width = width, Height = height, FontFamily = new FontFamily(AppFont) };
            window.Show();
            try
            {
                // The panel opens as the settings last left it, which another test may have changed.
                grid.FindControl<Expander>("ServerFilterExpander")!.IsExpanded = false;
                Settle(window);
                body(grid, window);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Pump();
        }
    }

    private static Rect In(Visual visual, Visual parent) =>
        new(visual.TranslatePoint(default, parent)!.Value, visual.Bounds.Size);

    private static QueryStoreGridControl NewGrid()
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset(),
            initialDatabase: "A",
            databases: new List<string> { "A" });

        SetField(grid, "_connectionString", "this is not a connection string");
        SetField(grid, "_groupByMode", QueryStoreGroupBy.None);
        // The constructor posts the first fetch. Run it now, before a test's own steps.
        Pump();
        return grid;
    }

    private static void Fetch(QueryStoreGridControl grid, params QueryStorePlan[] plans)
    {
        grid.TopPlansFetcher = (_, _) => Task.FromResult(plans.ToList());
        _ = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
        Pump();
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

    private static string? ButtonText(QueryStoreGridControl grid) =>
        grid.FindControl<Button>("SelectToggleButton")!.Content as string;

    private static IEnumerable<QueryStoreRow> Visible(QueryStoreGridControl grid) => Rows(grid, "_filteredRows");

    private static IEnumerable<QueryStoreRow> AllRows(QueryStoreGridControl grid) => Rows(grid, "_rows");

    private static IEnumerable<QueryStoreRow> Rows(QueryStoreGridControl grid, string field) =>
        (IEnumerable<QueryStoreRow>)grid.GetType()
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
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

    // ── A module name longer than its column ───────────────────────────────

    [Fact]
    public void ALongModuleNameEndsInAnEllipsisAndItsTooltipHasTheWholeName()
    {
        const string module = "dbo.a_module_name_that_is_far_too_long_for_its_column";

        WithShownGrid(1800, 700, (grid, window) =>
        {
            var named = Plan(1);
            named.ModuleName = module;
            Fetch(grid, named, Plan(2));
            Settle(window);

            var table = grid.FindControl<DataGrid>("ResultsGrid")!;
            var column = table.Columns.Single(c => c.SortMemberPath == "ModuleName");
            var rows = Visible(grid).ToDictionary(r => r.QueryId);

            var cell = (TextBlock)column.GetCellContent(rows[1])!;
            Assert.Equal(module, cell.Text);
            Assert.True(cell.TextLayout.TextLines[0].HasCollapsed, "the name is cut without an ellipsis");
            Assert.Equal(module, ToolTip.GetTip(cell));

            // A row that is in no module has no empty tooltip.
            Assert.Null(ToolTip.GetTip((TextBlock)column.GetCellContent(rows[2])!));
        });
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

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
