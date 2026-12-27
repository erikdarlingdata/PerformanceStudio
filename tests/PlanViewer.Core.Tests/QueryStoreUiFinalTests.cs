using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The Query Store grid: a top group row's own value is bold, the first column is as wide as what it
/// holds, the Module column has room while it groups the grid, and Fetch and Clear stay together.
/// </summary>
public class QueryStoreUiFinalTests
{
    private const string AppFont = "avares://Avalonia.Fonts.Inter/Assets#Inter";

    private const int ExpandColumn = 0;
    private const int ModuleColumn = 6;

    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash, "0xAA")]
    [InlineData(QueryStoreGroupBy.Module, "dbo.proc")]
    public void OnlyATopGroupRowShowsItsOwnValueInBold(QueryStoreGroupBy mode, string value)
    {
        WithGroups(mode, (grid, window) =>
        {
            var cells = Texts(grid).Where(t => t.Text == value)
                .Select(t => (Row: (QueryStoreRow)t.DataContext!, t.FontWeight)).ToList();

            Assert.Contains(cells, c => c.Row.IndentLevel > 0);
            Assert.All(cells, c => Assert.Equal(c.Row.IndentLevel == 0 ? FontWeight.Bold : FontWeight.Normal, c.FontWeight));

            // The other column is not the group's, on the group row or under it.
            var other = mode == QueryStoreGroupBy.QueryHash ? "dbo.proc" : "0xAA";
            Assert.All(Texts(grid).Where(t => t.Text == other), t => Assert.Equal(FontWeight.Normal, t.FontWeight));
        });
    }

    [Fact]
    public void TheFirstColumnHoldsItsLongestContentAndLittleMore()
    {
        WithGroups(QueryStoreGroupBy.QueryHash, (grid, window) =>
        {
            var column = Results(grid).Columns[ExpandColumn].ActualWidth;
            var note = Texts(grid).First(t => t.Text == "5 of 9,999 shown" && ((QueryStoreRow)t.DataContext!).IndentLevel == 1);
            var cell = note.FindAncestorOfType<DataGridCell>()!;
            var chevron = note.GetVisualParent()!.GetVisualChildren().OfType<Button>().Single();

            Assert.True(note.Bounds.Width + 0.5 >= note.TextLayout.WidthIncludingTrailingWhitespace,
                $"the note is cut: {note.Bounds}");
            var left = note.TranslatePoint(default, cell)!.Value.X;
            var chevronEnd = chevron.TranslatePoint(new Point(chevron.Bounds.Width, 0), cell)!.Value.X;
            Assert.True(left >= chevronEnd, $"the note starts at {left}, under the chevron that ends at {chevronEnd}");

            var needed = chevronEnd + note.Margin.Left + note.Bounds.Width;
            Assert.InRange(column - needed, 0, 8);
        });
    }

    [Fact]
    public void TheStarSaysWhatItMeans()
    {
        WithGroups(QueryStoreGroupBy.QueryHash, (grid, window) =>
        {
            var star = Assert.Single(Texts(grid), t => t.Text == "★" && t.IsEffectivelyVisible);

            Assert.Equal("Top plan of its group", ToolTip.GetTip(star));
            Assert.Equal("Top plan of its group", AutomationProperties.GetName(star));
        });
    }

    [Fact]
    public void TheModuleColumnIsWideOnlyWhileItGroupsTheGrid()
    {
        WithGrid(grid =>
        {
            var column = Results(grid).Columns[ModuleColumn];
            var before = column.Width.Value;

            GroupBy(grid, "module");
            Assert.Equal(220, column.Width.Value);

            GroupBy(grid, "query-hash");
            Assert.Equal(before, column.Width.Value);

            GroupBy(grid, "module");
            GroupBy(grid, "none");
            Assert.Equal(before, column.Width.Value);
        });
    }

    [Fact]
    public void AModuleColumnTheUserSizedKeepsItsWidth()
    {
        WithGrid(grid =>
        {
            var column = Results(grid).Columns[ModuleColumn];

            // Sized while grouped by module.
            GroupBy(grid, "module");
            column.Width = new DataGridLength(300);
            GroupBy(grid, "none");
            Assert.Equal(300, column.Width.Value);

            // Sized before.
            column.Width = new DataGridLength(180);
            GroupBy(grid, "module");
            Assert.Equal(180, column.Width.Value);
            GroupBy(grid, "none");
            Assert.Equal(180, column.Width.Value);
        });
    }

    /// <summary>1280 is the window both fit on the first line of; at 1240 only one of them would.</summary>
    [Theory]
    [InlineData(1280, true)]
    [InlineData(1240, false)]
    public void FetchAndClearShareALine(double width, bool firstLine)
    {
        WithGrid(grid => Shown(grid, width, 800, window =>
        {
            var fetch = In(grid.FindControl<Button>("FetchButton")!, grid);
            var clear = In(grid.FindControl<Button>("ClearSearchButton")!, grid);

            Assert.Equal(fetch.Center.Y, clear.Center.Y, 0.5);
            Assert.True(clear.Left >= fetch.Right, $"Clear is at {clear}, Fetch at {fetch}");
            if (firstLine)
            {
                var lastBefore = In(grid.FindControl<ComboBox>("TimeDisplayBox")!, grid);
                Assert.True(clear.Top < lastBefore.Bottom && clear.Bottom > lastBefore.Top,
                    $"Clear is at {clear}, the first line has {lastBefore}");
                Assert.True(clear.Right <= width - 8, $"Clear ends at {clear.Right}");
            }
        }));
    }

    // ── Harness ────────────────────────────────────────────────────────────

    /// <summary>One group, opened down to its five plans: "1 of 9,999 shown", then "5 of 9,999 shown".</summary>
    private static void WithGroups(QueryStoreGroupBy mode, Action<QueryStoreGridControl, Window> body)
    {
        WithGrid(grid =>
        {
            QueryStoreGroupedPlanRow Row(long id) => new()
            {
                QueryHash = "0xAA",
                QueryPlanHash = "0x02",
                ModuleName = "dbo.proc",
                QueryId = id,
                PlanId = id,
                CountExecutions = 1,
                TotalCpuTimeUs = 100,
                QueryText = "select 1;",
                GroupChildCount = 9999,
                PlanCount = 9999,
                IsTopRepresentative = id == 1,
            };
            var result = new QueryStoreGroupedResult();
            result.GroupRows.Add(Row(0));
            result.IntermediateRows.Add(Row(0));
            for (var id = 1; id <= 5; id++)
                result.LeafRows.Add(Row(id));

            GroupBy(grid, mode == QueryStoreGroupBy.Module ? "module" : "query-hash");
            grid.GroupedFetcher = (_, _, _) => Task.FromResult(result);
            _ = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
            Pump();

            Shown(grid, 1280, 800, window =>
            {
                var rows = (IList<QueryStoreRow>)GetField(grid, "_filteredRows")!;
                var root = Assert.Single(rows);
                Invoke(grid, "ToggleRowExpansion", root);
                Invoke(grid, "ToggleRowExpansion", root.Children[0]);
                Settle(window);
                body(grid, window);
            });
        });
    }

    private static void WithGrid(Action<QueryStoreGridControl> body)
    {
        HeadlessUi.Run(() =>
        {
            var grid = new QueryStoreGridControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(),
                new ServerUtcOffset(),
                initialDatabase: "A",
                databases: new List<string> { "A" },
                supportsWaitStats: false);
            SetField(grid, "_connectionString", "this is not a connection string");
            SetField(grid, "_groupByMode", QueryStoreGroupBy.None);
            // The constructor posts the first fetch: run it before the test's own steps.
            Pump();
            try { body(grid); }
            finally { grid.CancelFetch(); }
        });
    }

    private static void Shown(QueryStoreGridControl grid, double width, double height, Action<Window> body)
    {
        var window = new Window { Content = grid, Width = width, Height = height, FontFamily = new FontFamily(AppFont) };
        window.Show();
        try
        {
            grid.FindControl<Expander>("ServerFilterExpander")!.IsExpanded = false;
            Settle(window);
            body(window);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Picks a grouping as the user does, starting from a different one.</summary>
    private static void GroupBy(QueryStoreGridControl grid, string tag)
    {
        var box = grid.FindControl<ComboBox>("GroupByBox")!;
        var item = box.Items.OfType<ComboBoxItem>().Single(i => (string?)i.Tag == tag);
        if (ReferenceEquals(box.SelectedItem, item))
            box.SelectedIndex = -1;
        box.SelectedItem = item;
        Pump();
    }

    private static DataGrid Results(QueryStoreGridControl grid) => grid.FindControl<DataGrid>("ResultsGrid")!;

    private static List<TextBlock> Texts(QueryStoreGridControl grid) =>
        Results(grid).GetVisualDescendants().OfType<DataGridRow>()
            .SelectMany(r => r.GetVisualDescendants().OfType<TextBlock>())
            .Where(t => t.DataContext is QueryStoreRow).ToList();

    private static Rect In(Visual visual, Visual parent) =>
        new(visual.TranslatePoint(default, parent)!.Value, visual.Bounds.Size);

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Pump();
        }
    }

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
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static object? GetField(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

    private sealed class NoCredentials : ICredentialService
    {
        public bool CredentialExists(string serverId) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool SaveCredential(string serverId, string username, string password) => true;
        public bool DeleteCredential(string serverId) => true;
        public bool UpdateCredential(string serverId, string username, string password) => true;
    }
}
