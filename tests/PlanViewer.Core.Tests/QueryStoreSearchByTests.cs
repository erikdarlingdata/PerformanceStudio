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
/// The Query Store grid's toolbar "Search by" box and the ids it leaves in the server filter. A value
/// that does not parse ("31,121" in Query ID) was dropped with a status line that the fetch wrote
/// over a moment later, so nothing said why. Query and plan ids belong to one database, yet their
/// chips stayed after the Database box changed, and the next fetch searched the new database for the
/// old one's ids.
/// </summary>
public class QueryStoreSearchByTests
{
    // ---- the parse helper ---------------------------------------------------------------------

    [Theory]
    [InlineData("query-id", "61459")]
    [InlineData("query-id", " 61459 ")]
    [InlineData("query-id", "0")]
    [InlineData("plan-id", "10579")]
    [InlineData("query-hash", "0x0123456789ABCDEF")]
    [InlineData("query-hash", "0x0123456789abcdef")]
    [InlineData("plan-hash", "0XABCDEF0123456789")]
    [InlineData("module", "anything at all")]
    [InlineData("query-text", "31,121")]
    [InlineData("", "31,121")]
    [InlineData(null, "31,121")]
    public void ACommittableValueHasNoRefusal(string? searchType, string value)
    {
        Assert.Null(QueryStoreServerFilterState.CheckSearchValue(searchType, value));
    }

    [Fact]
    public void AListInTheQueryIdBoxIsRefusedWithWhatIsAccepted()
    {
        Assert.Equal(
            "Query ID must be a whole number: \"31,121\" was not applied.",
            QueryStoreServerFilterState.CheckSearchValue("query-id", "31,121"));
    }

    [Theory]
    [InlineData("query-id", "abc", "Query ID")]
    [InlineData("query-id", "12.5", "Query ID")]
    [InlineData("query-id", "99999999999999999999", "Query ID")]
    [InlineData("plan-id", "1 2", "Plan ID")]
    [InlineData("plan-id", "x", "Plan ID")]
    public void AnIdThatIsNotAWholeNumberIsRefused(string searchType, string value, string label)
    {
        var message = QueryStoreServerFilterState.CheckSearchValue(searchType, value);

        Assert.NotNull(message);
        Assert.StartsWith(label + " must be a whole number", message, StringComparison.Ordinal);
        Assert.Contains($"\"{value}\" was not applied.", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("query-hash", "0x1AB2C3", "Query Hash")]                 // too short: can match nothing
    [InlineData("query-hash", "1AB2C3D4E5F60718", "Query Hash")]         // no 0x
    [InlineData("query-hash", "0x0123456789ABCDEG", "Query Hash")]       // not hex
    [InlineData("query-hash", "0x0123456789ABCDEF0", "Query Hash")]      // too long
    [InlineData("plan-hash", "0x1AB2C3", "Plan Hash")]
    [InlineData("plan-hash", "hello", "Plan Hash")]
    public void AHashThatIsNotWholeIsRefused(string searchType, string value, string label)
    {
        var message = QueryStoreServerFilterState.CheckSearchValue(searchType, value);

        Assert.NotNull(message);
        Assert.StartsWith(label + " must be 0x followed by 16 hex digits", message, StringComparison.Ordinal);
        Assert.Contains($"\"{value}\" was not applied.", message, StringComparison.Ordinal);
    }

    // ---- database-scoped ids ------------------------------------------------------------------

    [Fact]
    public void ClearDatabaseScopedKeepsHashesAndThresholdsOnly()
    {
        var state = new QueryStoreServerFilterState();
        state.SetQueryId(61459);
        state.SetPlanId(10579);
        state.SetIncludeQueryIds(new long[] { 1, 2 });
        state.SetIgnoreQueryIds(new long[] { 3 });
        state.SetIncludePlanIds(new long[] { 4 });
        state.SetIgnorePlanIds(new long[] { 5 });
        state.SetQueryHash("0x0123456789ABCDEF");
        state.SetQueryPlanHash("0xFEDCBA9876543210");
        state.SetMinCpuMs(100);
        state.SetQueryTextSearch("select");

        state.ClearDatabaseScoped();

        var kinds = state.GetActiveChips().Select(c => c.Kind).ToList();
        Assert.Equal(
            new[]
            {
                ServerFilterKind.MinCpuMs,
                ServerFilterKind.QueryTextSearch,
                ServerFilterKind.QueryHash,
                ServerFilterKind.QueryPlanHash,
            },
            kinds);
    }

    // ---- the grid -----------------------------------------------------------------------------

    private static QueryStoreGridControl NewGrid()
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset(),
            initialDatabase: "master",
            databases: new List<string> { "master" });

        SetField(grid, "_connectionString", "this is not a connection string");
        return grid;
    }

    private static QueryStoreServerFilterState StateOf(QueryStoreGridControl grid) =>
        (QueryStoreServerFilterState)GetField(grid, "_serverFilterState")!;

    private static void ChooseSearch(QueryStoreGridControl grid, string tag, string value)
    {
        var type = grid.FindControl<ComboBox>("SearchTypeBox")!;
        type.SelectedItem = type.Items.OfType<ComboBoxItem>().First(i => (string?)i.Tag == tag);
        grid.FindControl<TextBox>("SearchValueBox")!.Text = value;
    }

    [Fact]
    public void ADatabaseSwitchDropsTheIdChipsAndKeepsTheRest()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var state = StateOf(grid);
            state.SetQueryId(61459);
            state.SetPlanId(10579);
            state.SetQueryHash("0x0123456789ABCDEF");
            state.SetMinCpuMs(100);
            Invoke(grid, "RebuildChips");
            grid.FindControl<TextBox>("IncludeQueryIdsBox")!.Text = "1,2";
            state.SetIncludeQueryIds(new long[] { 1, 2 });

            Invoke(grid, "SwitchToDatabase", "other", "this is not a connection string", false);

            Assert.Equal(
                new[] { ServerFilterKind.MinCpuMs, ServerFilterKind.QueryHash },
                state.GetActiveChips().Select(c => c.Kind).ToArray());
            // The chip strip is rebuilt from the state, and the panel's id box does not hold the stale list.
            var shown = grid.FindControl<ItemsControl>("ChipItems")!.ItemsSource!.Cast<ServerFilterChip>().Select(c => c.Kind).ToArray();
            Assert.Equal(new[] { ServerFilterKind.MinCpuMs, ServerFilterKind.QueryHash }, shown);
            Assert.True(grid.FindControl<Control>("ChipStrip")!.IsVisible);
            Assert.Equal("", grid.FindControl<TextBox>("IncludeQueryIdsBox")!.Text);
        });
    }

    [Fact]
    public void ADatabaseSwitchWithOnlyIdChipsHidesTheStrip()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            StateOf(grid).SetQueryId(61459);
            Invoke(grid, "RebuildChips");
            Assert.True(grid.FindControl<Control>("ChipStrip")!.IsVisible);

            Invoke(grid, "SwitchToDatabase", "other", "this is not a connection string", false);

            Assert.True(StateOf(grid).IsEmpty);
            Assert.False(grid.FindControl<Control>("ChipStrip")!.IsVisible);
        });
    }

    [Fact]
    public void ABadSearchValueSaysWhyAndLeavesTheFilterAndTheBoxAlone()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                ChooseSearch(grid, "query-id", "31,121");

                Invoke(grid, "Fetch_Click", grid, new RoutedEventArgs());

                Assert.Equal(
                    "Query ID must be a whole number: \"31,121\" was not applied.",
                    grid.FindControl<TextBlock>("StatusText")!.Text);
                Assert.True(StateOf(grid).IsEmpty);
                // The value stays in the box to be corrected, and no fetch started to write over the message.
                Assert.Equal("31,121", grid.FindControl<TextBox>("SearchValueBox")!.Text);
                Assert.True(grid.FindControl<Button>("FetchButton")!.IsEnabled);
            }
            finally { grid.CancelFetch(); }
        });
    }

    [Fact]
    public void ABadHashSaysWhyToo()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                ChooseSearch(grid, "plan-hash", "0x1AB2C3");

                Invoke(grid, "Fetch_Click", grid, new RoutedEventArgs());

                Assert.StartsWith("Plan Hash must be 0x followed by 16 hex digits", grid.FindControl<TextBlock>("StatusText")!.Text, StringComparison.Ordinal);
                Assert.True(StateOf(grid).IsEmpty);
            }
            finally { grid.CancelFetch(); }
        });
    }

    [Fact]
    public void AGoodSearchValueIsCommittedAndTheBoxResets()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                ChooseSearch(grid, "query-id", "61459");

                Invoke(grid, "Fetch_Click", grid, new RoutedEventArgs());

                Assert.Equal(
                    new[] { new ServerFilterChip(ServerFilterKind.QueryId, "query id: 61459") },
                    StateOf(grid).GetActiveChips().ToArray());
                Assert.Equal("", grid.FindControl<TextBox>("SearchValueBox")!.Text);
            }
            finally { grid.CancelFetch(); }
        });
    }

    // ---- reflection helpers -------------------------------------------------------------------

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

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
