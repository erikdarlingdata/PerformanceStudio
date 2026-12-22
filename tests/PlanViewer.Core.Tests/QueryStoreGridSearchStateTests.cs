using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1018: the Query Store grid's server search has one state, which the panel's text box, the literal
/// tick box and the chips all show, whichever way the search was made ("Search by", "Search server"
/// on a column, "Apply &amp; Fetch"). Equals on a number column is about the number in the cell. The grid
/// is driven through its private handlers, the way QueryStoreGridControlFindingsTests does it.
/// </summary>
public class QueryStoreGridSearchStateTests
{
    // ---- "Apply & Fetch" after a text search ----------------------------------------------------

    [Fact]
    public void ApplyKeepsATextSearchMadeWithSearchBy()
    {
        WithGrid(grid =>
        {
            SearchBy(grid, "query-text", "Votes");
            Assert.Equal("Votes", Box(grid, "TextSearchBox").Text);

            grid.FindControl<NumericUpDown>("MinExecBox")!.Value = 5;
            Apply(grid);

            Assert.Equal("Votes", ServerFilterOf(grid)?.QueryTextSearch);
            Assert.Contains(Chips(grid), c => c.Kind == ServerFilterKind.QueryTextSearch);
        });
    }

    [Fact]
    public void ApplyKeepsATextSearchMadeWithSearchServer()
    {
        WithGrid(grid =>
        {
            Promote(grid, "QueryText", FilterOperator.Contains, "Votes");
            Assert.Equal("Votes", Box(grid, "TextSearchBox").Text);

            Apply(grid);

            Assert.Equal("Votes", ServerFilterOf(grid)?.QueryTextSearch);
        });
    }

    [Fact]
    public void ClosingTheTextChipEmptiesTheBoxSoApplyDoesNotBringItBack()
    {
        WithGrid(grid =>
        {
            SearchBy(grid, "query-text", "Votes");

            Invoke(grid, "ChipRemove_Click", new Button { Tag = ServerFilterKind.QueryTextSearch }, new RoutedEventArgs());
            Apply(grid);

            Assert.Null(ServerFilterOf(grid)?.QueryTextSearch);
        });
    }

    // ---- the literal tick box -------------------------------------------------------------------

    [Fact]
    public void ASearchByTextSearchReadsTheTickBox()
    {
        WithGrid(grid =>
        {
            Literal(grid).IsChecked = true;

            SearchBy(grid, "query-text", "[dbo].[Users]");

            var filter = ServerFilterOf(grid)!;
            Assert.True(filter.EscapeBrackets);
            Assert.Equal("[dbo].[Users]", filter.QueryTextSearch);
            Assert.Contains("literal", TextChip(grid));
        });
    }

    [Fact]
    public void TickingAfterTheSearchAndPressingFetchReachesTheSearchAndItsChip()
    {
        WithGrid(grid =>
        {
            SearchBy(grid, "query-text", "[dbo].[Users]");
            Assert.False(ServerFilterOf(grid)!.EscapeBrackets);

            Literal(grid).IsChecked = true;
            Fetch(grid);

            Assert.True(ServerFilterOf(grid)!.EscapeBrackets);
            Assert.Contains("literal", TextChip(grid));
        });
    }

    [Fact]
    public void SearchByWithBracketsAndNoTickStaysAPattern()
    {
        WithGrid(grid =>
        {
            SearchBy(grid, "query-text", "Id[0-9]");

            Assert.False(ServerFilterOf(grid)!.EscapeBrackets);
            Assert.False(Literal(grid).IsChecked);
        });
    }

    // ---- "Search server" on Query Text ----------------------------------------------------------

    [Theory]
    [InlineData(FilterOperator.Contains)]
    [InlineData(FilterOperator.Equals)]
    public void SearchServerOnQueryTextSendsBracketsAsText(FilterOperator op)
    {
        WithGrid(grid =>
        {
            Promote(grid, "QueryText", op, "[dbo].[Users]");

            var filter = ServerFilterOf(grid)!;
            Assert.Equal("[dbo].[Users]", filter.QueryTextSearch);
            Assert.True(filter.EscapeBrackets);
            Assert.True(Literal(grid).IsChecked);
            Assert.Equal("[dbo].[Users]", Box(grid, "TextSearchBox").Text);
            // The chip says it is a contains search, which an "Equals" filter turns into.
            Assert.Equal("text contains: [dbo].[Users] (literal [ ] _)", TextChip(grid));

            // The box, the tick and the chip agree, so Apply sends the same search again.
            Apply(grid);
            Assert.Equal("[dbo].[Users]", ServerFilterOf(grid)!.QueryTextSearch);
            Assert.True(ServerFilterOf(grid)!.EscapeBrackets);
        });
    }

    [Fact]
    public void SearchServerOnPlainQueryTextLeavesTheTickAlone()
    {
        WithGrid(grid =>
        {
            Promote(grid, "QueryText", FilterOperator.Contains, "Votes");

            Assert.False(Literal(grid).IsChecked);
            Assert.False(ServerFilterOf(grid)!.EscapeBrackets);
        });
    }

    /// <summary>The literal mode covers the excluded text too, so a wildcard there keeps it off.</summary>
    [Fact]
    public void APlainSearchDoesNotChangeWhatAWildcardExcludeMeans()
    {
        var state = new QueryStoreServerFilterState();
        state.SetQueryTextSearchNot("temp[0-9]");

        state.SetPlainQueryTextSearch("[dbo].[my_table]");

        var filter = state.BuildFilter()!;
        Assert.False(filter.EscapeBrackets);
        Assert.Equal("[[]dbo].[[]my[_]table]", filter.QueryTextSearch);
    }

    // ---- "Search server" and the column's older filter ------------------------------------------

    [Theory]
    [InlineData("QueryId", FilterOperator.Equals, "5", "7")]
    [InlineData("PlanId", FilterOperator.Equals, "5", "7")]
    [InlineData("QueryHash", FilterOperator.Equals, "0x1111111111111111", "0x2222222222222222")]
    [InlineData("PlanHash", FilterOperator.Equals, "0x1111111111111111", "0x2222222222222222")]
    [InlineData("ModuleName", FilterOperator.Contains, "Orders", "Invoice")]
    [InlineData("QueryText", FilterOperator.Contains, "Orders", "Invoice")]
    public void SearchServerDropsTheOlderFilterOnThatColumn(string columnId, FilterOperator op, string applied, string searched)
    {
        WithGrid(grid =>
        {
            Invoke(grid, "EnsureFilterPopup");
            Invoke(grid, "OnFilterApplied", null, new FilterAppliedEventArgs { FilterState = Typed(columnId, op, applied) });
            var active = (Dictionary<string, ColumnFilterState>)GetField(grid, "_activeFilters")!;
            Assert.True(active.ContainsKey(columnId));

            Promote(grid, columnId, op, searched);

            Assert.False(active.ContainsKey(columnId), "the old value still hides what the server returns");
            Assert.Equal("▽", ((TextBlock)FilterButton(grid, columnId).Content!).Text);
        });
    }

    [Fact]
    public void ARefusedSearchServerKeepsTheColumnFilter()
    {
        WithGrid(grid =>
        {
            var active = (Dictionary<string, ColumnFilterState>)GetField(grid, "_activeFilters")!;
            var applied = Typed("ModuleName", FilterOperator.Contains, "Orders");
            active["ModuleName"] = applied;

            Promote(grid, "ModuleName", FilterOperator.StartsWith, "Invoice");

            Assert.Same(applied, active["ModuleName"]);
        });
    }

    // ---- Equals on a number column --------------------------------------------------------------

    [Theory]
    // 12.3456 ms reads "12.3".
    [InlineData("AvgCpu", "12.3")]
    [InlineData("AvgDuration", "12.3")]
    // Totals in ms have no decimals: 1234.5678 ms reads "1,235".
    [InlineData("TotalCpu", "1235")]
    [InlineData("TotalDuration", "1,235")]
    // 1,000 pages are 7.8125 MB and read "7.8".
    [InlineData("TotalMemory", "7.8")]
    [InlineData("AvgMemory", "7.8")]
    // Averages of counts have no decimals.
    [InlineData("AvgReads", "46")]
    [InlineData("Executions", "3")]
    public void EqualsMatchesTheNumberTheCellShows(string columnId, string shown)
    {
        WithGrid(grid =>
        {
            var row = new QueryStoreRow(new QueryStorePlan
            {
                QueryId = 1,
                PlanId = 2,
                CountExecutions = 3,
                AvgCpuTimeUs = 12345.6,
                AvgDurationUs = 12345.6,
                TotalCpuTimeUs = 1_234_568,
                TotalDurationUs = 1_234_568,
                AvgLogicalIoReads = 45.67,
                TotalMemoryGrantPages = 1000,
                AvgMemoryGrantPages = 1000,
            }, new ServerUtcOffset());

            Assert.True(Matches(grid, row, columnId, FilterOperator.Equals, shown), $"Equals {shown}");
            Assert.False(Matches(grid, row, columnId, FilterOperator.NotEquals, shown), $"Not Equals {shown}");
        });
    }

    [Fact]
    public void EqualsStillTellsNumbersApartAndARangeComparesTheValue()
    {
        WithGrid(grid =>
        {
            var row = new QueryStoreRow(new QueryStorePlan { AvgCpuTimeUs = 12345.6 }, new ServerUtcOffset());

            Assert.False(Matches(grid, row, "AvgCpu", FilterOperator.Equals, "12.4"));
            Assert.True(Matches(grid, row, "AvgCpu", FilterOperator.GreaterThan, "12.3"));

            // A value too small for one decimal is shown with more, and is equal to what it shows.
            var tiny = new QueryStoreRow(new QueryStorePlan { AvgCpuTimeUs = 3 }, new ServerUtcOffset());
            Assert.True(Matches(grid, tiny, "AvgCpu", FilterOperator.Equals, "0.003"));
            Assert.False(Matches(grid, tiny, "AvgCpu", FilterOperator.Equals, "0"));
        });
    }

    // ---- helpers --------------------------------------------------------------------------------

    private static void WithGrid(Action<QueryStoreGridControl> test) => HeadlessUi.Run(() =>
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset(),
            initialDatabase: "master",
            databases: new List<string> { "master" });
        SetField(grid, "_connectionString", "this is not a connection string");
        try { test(grid); }
        finally { grid.CancelFetch(); }
    });

    private static ColumnFilterState Typed(string columnId, FilterOperator op, string value) =>
        new() { ColumnName = columnId, Operator = op, Value = value };

    private static void Promote(QueryStoreGridControl grid, string columnId, FilterOperator op, string value) =>
        Invoke(grid, "PromoteColumnFilterToServer", columnId, Typed(columnId, op, value));

    private static void Apply(QueryStoreGridControl grid) =>
        Invoke(grid, "ApplyServerFilters_Click", grid, new RoutedEventArgs());

    /// <summary>What Fetch commits and shows before it reads from the server.</summary>
    private static void Fetch(QueryStoreGridControl grid)
    {
        Assert.True((bool)Invoke(grid, "CommitSearchByCriterion")!);
        Invoke(grid, "RebuildChips");
    }

    private static void SearchBy(QueryStoreGridControl grid, string tag, string value)
    {
        var types = grid.FindControl<ComboBox>("SearchTypeBox")!;
        types.SelectedItem = types.Items.OfType<ComboBoxItem>().Single(i => (string?)i.Tag == tag);
        Box(grid, "SearchValueBox").Text = value;
        Fetch(grid);
    }

    private static TextBox Box(QueryStoreGridControl grid, string name) => grid.FindControl<TextBox>(name)!;

    private static CheckBox Literal(QueryStoreGridControl grid) => grid.FindControl<CheckBox>("EscapeBracketsBox")!;

    private static IEnumerable<ServerFilterChip> Chips(QueryStoreGridControl grid) =>
        grid.FindControl<ItemsControl>("ChipItems")!.ItemsSource!.Cast<ServerFilterChip>();

    private static string TextChip(QueryStoreGridControl grid) =>
        Chips(grid).Single(c => c.Kind == ServerFilterKind.QueryTextSearch).Label;

    private static QueryStoreFilter? ServerFilterOf(QueryStoreGridControl grid) =>
        ((QueryStoreServerFilterState)GetField(grid, "_serverFilterState")!).BuildFilter();

    private static bool Matches(QueryStoreGridControl grid, QueryStoreRow row, string columnId, FilterOperator op, string value)
    {
        var active = (Dictionary<string, ColumnFilterState>)GetField(grid, "_activeFilters")!;
        active.Clear();
        active[columnId] = Typed(columnId, op, value);
        return (bool)Invoke(grid, "RowMatchesAllFilters", row)!;
    }

    private static Button FilterButton(QueryStoreGridControl grid, string columnId) =>
        grid.FindControl<DataGrid>("ResultsGrid")!.Columns
            .Select(c => c.Header as StackPanel)
            .SelectMany(h => h?.Children.OfType<Button>() ?? Enumerable.Empty<Button>())
            .Single(b => (string?)b.Tag == columnId);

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
        public bool SaveCredential(string serverId, string username, string password) => true;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => true;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => true;
    }
}
