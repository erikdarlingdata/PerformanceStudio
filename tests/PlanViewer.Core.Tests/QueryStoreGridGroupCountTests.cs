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
/// #947: a grouped fetch sends the top 5 children of a group, and the top and bottom plan under each.
/// An open group that left some out says how many it has.
/// </summary>
public class QueryStoreGridGroupCountTests
{
    private const string AppFont = "avares://Avalonia.Fonts.Inter/Assets#Inter";

    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void AnOpenGroupSaysHowManyChildrenItHas(QueryStoreGroupBy mode)
    {
        WithShownGrid(mode, Group(mode, children: 23, plans: 10), (grid, window) =>
        {
            var root = Assert.Single(Visible(grid));
            Assert.Empty(Notes(grid));

            Toggle(grid, window, root);
            Assert.Equal(new[] { "5 of 23 shown" }, Notes(grid).Select(t => t.Text));
            AssertWhole(Assert.Single(Notes(grid)));

            // The child with two leaves of its ten plans says so too.
            var child = root.Children.Single(c => c.Children.Count == 2);
            Toggle(grid, window, child);
            Assert.Equal(new[] { "2 of 10 shown", "5 of 23 shown" }, Notes(grid).Select(t => t.Text).Order());
            foreach (var note in Notes(grid))
                AssertWhole(note);

            Toggle(grid, window, root);
            Assert.Empty(Notes(grid));
        });
    }

    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void AGroupThatShowsEveryChildSaysNothing(QueryStoreGroupBy mode)
    {
        WithShownGrid(mode, Group(mode, children: 5, plans: 2), (grid, window) =>
        {
            var root = Assert.Single(Visible(grid));
            Toggle(grid, window, root);
            Toggle(grid, window, root.Children.Single(c => c.Children.Count == 2));

            Assert.Empty(Notes(grid));
        });
    }

    /// <summary>
    /// The group's hash or module has a column of its own, and so have a plan's ids, so the expander
    /// column shows the chevron, the count and the star of the top plan.
    /// </summary>
    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void TheExpanderColumnRepeatsNoValueOfItsRow(QueryStoreGroupBy mode)
    {
        var grouped = Group(mode, children: 23, plans: 10);
        grouped.LeafRows[0].IsTopRepresentative = true;

        WithShownGrid(mode, grouped, (grid, window) =>
        {
            var root = Assert.Single(Visible(grid));
            Toggle(grid, window, root);
            Toggle(grid, window, root.Children.Single(c => c.Children.Count == 2));

            var said = grid.GetVisualDescendants().OfType<Button>()
                .Where(b => AutomationProperties.GetName(b) == "Expand or collapse group")
                .Select(b => (DockPanel)b.Parent!)
                .SelectMany(cell => cell.Children.OfType<TextBlock>())
                .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
                .Select(t => t.Text!)
                .Order(StringComparer.Ordinal);
            Assert.Equal(new[] { "2 of 10 shown", "5 of 23 shown", "\u2605" }, said);

            var inColumns = grid.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible)
                .Select(t => t.Text);
            Assert.Contains(mode == QueryStoreGroupBy.QueryHash ? "0xAAAAAAAAAAAAAAAA" : "dbo.busy", inColumns);
        });
    }

    /// <summary>
    /// The same statement in two procedures has one query hash and one plan hash. Each child row
    /// lists the plans of its own procedure.
    /// </summary>
    [Fact]
    public void TwoModulesWithOnePlanHashEachListTheirOwnPlans()
    {
        QueryStoreGroupedPlanRow Row(string module, long id) => new()
        {
            ModuleName = module,
            QueryHash = "0xAAAAAAAAAAAAAAAA",
            QueryPlanHash = "0xBBBBBBBBBBBBBBBB",
            QueryId = id,
            PlanId = id,
            CountExecutions = 1,
            QueryText = "select 1;",
            GroupChildCount = 2,
            PlanCount = 1,
        };
        var grouped = new QueryStoreGroupedResult();
        grouped.GroupRows.Add(Row("", 0));
        grouped.IntermediateRows.AddRange([Row("dbo.one", 0), Row("dbo.two", 0)]);
        grouped.LeafRows.AddRange([Row("dbo.one", 1), Row("dbo.two", 2)]);

        WithShownGrid(QueryStoreGroupBy.QueryHash, grouped, (grid, _) =>
        {
            var children = Assert.Single(Visible(grid)).Children;
            Assert.Equal(2, children.Count);
            foreach (var child in children)
                Assert.Equal(child.ModuleName, Assert.Single(child.Children).ModuleName);
        });
    }

    /// <summary>Five children of a group that has <paramref name="children"/>, the first with two leaves
    /// of its <paramref name="plans"/> plans.</summary>
    private static QueryStoreGroupedResult Group(QueryStoreGroupBy mode, int children, int plans)
    {
        var byHash = mode == QueryStoreGroupBy.QueryHash;
        QueryStoreGroupedPlanRow Row(int child) => new()
        {
            ModuleName = byHash ? "" : "dbo.busy",
            QueryHash = byHash ? "0xAAAAAAAAAAAAAAAA" : $"0x000000000000000{child}",
            QueryPlanHash = byHash ? $"0x000000000000000{child}" : "",
            CountExecutions = 1,
            QueryText = "select 1;",
            GroupChildCount = children,
            PlanCount = child == 1 ? plans : 1,
        };

        var result = new QueryStoreGroupedResult();
        result.GroupRows.Add(Row(1));
        for (var i = 1; i <= 5; i++)
            result.IntermediateRows.Add(Row(i));
        for (var plan = 1; plan <= 2; plan++)
        {
            var leaf = Row(1);
            leaf.QueryId = plan;
            leaf.PlanId = plan;
            result.LeafRows.Add(leaf);
        }
        return result;
    }

    private static List<TextBlock> Notes(QueryStoreGridControl grid) =>
        grid.FindControl<DataGrid>("ResultsGrid")!.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.Text?.EndsWith(" shown", StringComparison.Ordinal) == true)
            .ToList();

    /// <summary>Not cut, and inside its cell.</summary>
    private static void AssertWhole(TextBlock note)
    {
        var cell = note.FindAncestorOfType<DataGridCell>()!;
        var left = note.TranslatePoint(default, cell)!.Value.X;
        Assert.True(left >= 0 && left + note.Bounds.Width <= cell.Bounds.Width + 0.5,
            $"'{note.Text}' is at {left}, {note.Bounds.Width} wide, in a cell {cell.Bounds.Width} wide");
        Assert.True(note.Bounds.Width + 0.5 >= note.TextLayout.WidthIncludingTrailingWhitespace, $"'{note.Text}' is cut");
    }

    private static void Toggle(QueryStoreGridControl grid, Window window, QueryStoreRow row)
    {
        Invoke(grid, "ToggleRowExpansion", row);
        Settle(window);
    }

    private static void WithShownGrid(QueryStoreGroupBy mode, QueryStoreGroupedResult grouped,
        Action<QueryStoreGridControl, Window> body)
    {
        HeadlessUi.Run(() =>
        {
            var grid = new QueryStoreGridControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(),
                new ServerUtcOffset(),
                initialDatabase: "A",
                databases: new List<string> { "A" });
            SetField(grid, "_connectionString", "this is not a connection string");
            SetField(grid, "_groupByMode", mode);
            grid.TimeSliceFetcher = (_, _) => Task.FromResult(new List<QueryStoreTimeSlice>());
            // The constructor posts the first fetch. Run it now, before a test's own steps.
            Pump();

            var window = new Window { Content = grid, Width = 1280, Height = 800, FontFamily = new FontFamily(AppFont) };
            window.Show();
            try
            {
                var table = grid.FindControl<DataGrid>("ResultsGrid")!;
                table.Columns[0].IsVisible = true;
                grid.GroupedFetcher = (_, _, _) => Task.FromResult(grouped);
                _ = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
                Settle(window);
                body(grid, window);
            }
            finally
            {
                grid.CancelFetch();
                window.Close();
            }
        });
    }

    private static IEnumerable<QueryStoreRow> Visible(QueryStoreGridControl grid) =>
        (IEnumerable<QueryStoreRow>)typeof(QueryStoreGridControl)
            .GetField("_filteredRows", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(grid)!;

    private static object? Invoke(object target, string method, params object?[] args) =>
        target.GetType()
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(target, args);

    private static void SetField(object target, string name, object? value) =>
        target.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);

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

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
