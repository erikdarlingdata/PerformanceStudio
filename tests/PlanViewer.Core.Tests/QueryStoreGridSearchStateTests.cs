using System;
using System.Collections.Generic;
using System.Globalization;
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

    /// <summary>
    /// The column filter matched the grid as plain text, so the server search has no wildcards. The
    /// box and the state keep the value as typed, and the chip says how it is searched.
    /// </summary>
    [Theory]
    [InlineData(FilterOperator.Contains, "[dbo].[Users]", @"%\[dbo\].\[Users\]%")]
    [InlineData(FilterOperator.Contains, "50%", @"%50\%%")]
    [InlineData(FilterOperator.Contains, @"C:\temp\my_file", @"%C:\\temp\\my\_file%")]
    public void SearchServerOnQueryTextSearchesTheValueAsWritten(FilterOperator op, string value, string pattern)
    {
        WithGrid(grid =>
        {
            Promote(grid, "QueryText", op, value);

            Assert.Equal(value, Box(grid, "TextSearchBox").Text);
            Assert.False(Literal(grid).IsChecked);
            Assert.Equal($"text contains: {value} (no wildcards)", TextChip(grid));
            AssertSends(ServerFilterOf(grid)!, pattern);

            // The box is unchanged, so Apply sends the same search again.
            Apply(grid);
            AssertSends(ServerFilterOf(grid)!, pattern);
        });
    }

    [Fact]
    public void TickingTheBoxAfterSearchServerDoesNotEscapeTheValueAgain()
    {
        WithGrid(grid =>
        {
            Promote(grid, "QueryText", FilterOperator.Contains, "[dbo].[my_table]");

            Literal(grid).IsChecked = true;
            Fetch(grid);
            Apply(grid);

            AssertSends(ServerFilterOf(grid)!, @"%\[dbo\].\[my\_table\]%");
            Assert.Equal("text contains: [dbo].[my_table] (no wildcards)", TextChip(grid));
        });
    }

    [Fact]
    public void ANewValueInTheTextBoxIsAPatternAgain()
    {
        WithGrid(grid =>
        {
            Promote(grid, "QueryText", FilterOperator.Contains, "[dbo].[Users]");

            Box(grid, "TextSearchBox").Text = "Id[0-9]";
            Apply(grid);

            Assert.False(ServerFilterOf(grid)!.QueryTextSearchIsPlain);
            Assert.Equal("text contains: Id[0-9]", TextChip(grid));
        });
    }

    /// <summary>A plain search turns no literal mode on, so none is left behind when its chip closes.
    /// A tick the user made by hand stays.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingASearchServerChipLeavesTheTickAsTheUserSetIt(bool tickedByHand)
    {
        WithGrid(grid =>
        {
            Literal(grid).IsChecked = tickedByHand;
            Fetch(grid);
            Promote(grid, "QueryText", FilterOperator.Contains, "[dbo].[Users]");

            Invoke(grid, "ChipRemove_Click", new Button { Tag = ServerFilterKind.QueryTextSearch }, new RoutedEventArgs());
            SearchBy(grid, "query-text", "Id[0-9]");

            var filter = ServerFilterOf(grid)!;
            Assert.Equal(tickedByHand, Literal(grid).IsChecked);
            Assert.Equal(tickedByHand, filter.EscapeBrackets);
            Assert.False(filter.QueryTextSearchIsPlain);
            Assert.Equal(tickedByHand ? "text contains: Id[0-9] (literal [ ] _)" : "text contains: Id[0-9]", TextChip(grid));
        });
    }

    /// <summary>A plain search says nothing about the excluded text, which may use wildcards.</summary>
    [Fact]
    public void APlainSearchDoesNotChangeWhatAWildcardExcludeMeans()
    {
        var state = new QueryStoreServerFilterState();
        state.SetQueryTextSearchNot("temp[0-9]");

        state.SetPlainQueryTextSearch("[dbo].[my_table]");

        var filter = state.BuildFilter()!;
        Assert.False(filter.EscapeBrackets);
        var parameters = QueryStoreService.BuildTopPlansSql(25, "cpu", 24, filter, null, null).Parameters;
        Assert.Equal("%temp[0-9]%", parameters.Single(p => p.ParameterName == "@filterQueryTextNot").Value);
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
            // Grouped by query hash, as the grid starts, the id and hash buttons read "▽" whatever is filtered.
            SetField(grid, "_groupByMode", QueryStoreGroupBy.None);
            Invoke(grid, "EnsureFilterPopup");
            Invoke(grid, "OnFilterApplied", null, new FilterAppliedEventArgs { FilterState = Typed(columnId, op, applied) });
            var active = (Dictionary<string, ColumnFilterState>)GetField(grid, "_activeFilters")!;
            Assert.True(active.ContainsKey(columnId));
            Assert.NotEqual("▽", ((TextBlock)FilterButton(grid, columnId).Content!).Text);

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
    [InlineData("en-US", "AvgCpu", "12.3")]
    [InlineData("en-US", "AvgDuration", "12.3")]
    // Totals in ms have no decimals: 1234.5678 ms reads "1,235".
    [InlineData("en-US", "TotalCpu", "1235")]
    [InlineData("en-US", "TotalDuration", "1,235")]
    // 1,000 pages are 7.8125 MB and read "7.8".
    [InlineData("en-US", "TotalMemory", "7.8")]
    [InlineData("en-US", "AvgMemory", "7.8")]
    // Averages of counts have no decimals.
    [InlineData("en-US", "AvgReads", "46")]
    [InlineData("en-US", "Executions", "3")]
    // A comma decimal: the cell reads "12,3" and "1.235", and so does what is typed.
    [InlineData("de-DE", "AvgCpu", "12,3")]
    [InlineData("de-DE", "TotalDuration", "1.235")]
    [InlineData("de-DE", "AvgMemory", "7,8")]
    public void EqualsMatchesTheNumberTheCellShows(string culture, string columnId, string shown)
    {
        WithGrid(grid => InCulture(culture, () =>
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
        }));
    }

    [Fact]
    public void EqualsStillTellsNumbersApartAndARangeComparesTheValue()
    {
        WithGrid(grid => InCulture("en-US", () =>
        {
            var row = new QueryStoreRow(new QueryStorePlan { AvgCpuTimeUs = 12345.6 }, new ServerUtcOffset());

            Assert.False(Matches(grid, row, "AvgCpu", FilterOperator.Equals, "12.4"));
            Assert.True(Matches(grid, row, "AvgCpu", FilterOperator.GreaterThan, "12.3"));

            // A value too small for one decimal is shown with more, and is equal to what it shows.
            var tiny = new QueryStoreRow(new QueryStorePlan { AvgCpuTimeUs = 3 }, new ServerUtcOffset());
            Assert.True(Matches(grid, tiny, "AvgCpu", FilterOperator.Equals, "0.003"));
            Assert.False(Matches(grid, tiny, "AvgCpu", FilterOperator.Equals, "0"));
        }));
    }

    // ---- the filter popup -----------------------------------------------------------------------

    [Fact]
    public void ANumberColumnSaysWhatEqualsCompares()
    {
        HeadlessUi.Run(() =>
        {
            var popup = new ColumnFilterPopup();
            var value = popup.FindControl<TextBox>("ValueTextBox")!;

            popup.Initialize("AvgCpu", "Avg CPU (ms)", null, canSearchServer: true);
            var tip = Assert.IsType<string>(ToolTip.GetTip(value));
            foreach (var part in new[] { "Equals", "Not Equals", "text matches", "as the cell shows it" })
                Assert.Contains(part, tip);
            // The search is over plans, so a query can come back with another of its plans.
            Assert.Contains("plan", ToolTip.GetTip(popup.FindControl<Button>("SearchServerButton")!) as string);

            popup.Initialize("QueryText", "Query Text", null, canSearchServer: true);
            Assert.Null(ToolTip.GetTip(value));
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

    /// <summary>What the flat fetch sends for the query-text search.</summary>
    private static void AssertSends(QueryStoreFilter filter, string pattern)
    {
        var (sql, parameters) = QueryStoreService.BuildTopPlansSql(25, "cpu", 24, filter, null, null);
        Assert.Contains(@"LIKE @filterQueryText ESCAPE '\'", sql);
        Assert.Equal(pattern, parameters.Single(p => p.ParameterName == "@filterQueryText").Value);
    }

    private static void InCulture(string name, Action test)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
        try
        {
            test();
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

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
