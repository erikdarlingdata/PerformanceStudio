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
/// The Query Store grid's whole-number threshold boxes, its count wording, its empty-result
/// message and its default column widths. The three "min" boxes show whole numbers but held what
/// was typed: 2.5 in "Min avg duration" showed "3" while the chip said "duration ms >= 2", and 0.5
/// in "Min avg CPU" showed "1" while the filter read 0 and so was no filter at all. The grid is
/// driven through its private handlers, the way QueryStoreGridControlFindingsTests does it. No
/// test here depends on how wide the headless font measures text.
/// </summary>
public class QueryStoreGridWholeNumberTests
{
    // ---- the helper ---------------------------------------------------------------------------

    [Theory]
    [InlineData("2.5", 3L)]        // the box shows "3"
    [InlineData("0.5", 1L)]        // the box shows "1": a cast read 0, which is no filter
    [InlineData("0.4", 0L)]
    [InlineData("2.49", 2L)]
    [InlineData("2.51", 3L)]
    [InlineData("7", 7L)]
    [InlineData("0", 0L)]
    [InlineData("-0.5", 0L)]       // a negative never filters
    [InlineData("-3", 0L)]
    [InlineData("9223372036854775806.5", long.MaxValue)]   // rounds up past the top of a long
    [InlineData("9223372036854775807", long.MaxValue)]
    [InlineData("79228162514264337593543950335", long.MaxValue)] // decimal.MaxValue: the cast threw
    public void WholeThreshold_IsTheWholeNumberTheBoxShows(string typed, long expected)
    {
        Assert.Equal(expected, QueryStoreServerFilterState.WholeThreshold(decimal.Parse(typed, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void WholeThreshold_NullStaysNull()
    {
        Assert.Null(QueryStoreServerFilterState.WholeThreshold(null));
    }

    [Theory]
    [InlineData(2.5, 2L)]            // floor: the rows the typed ">= 2.5" keeps all pass ">= 2"
    [InlineData(0.5, 0L)]
    [InlineData(5.0, 5L)]
    [InlineData(-4.2, 0L)]
    [InlineData(double.NaN, 0L)]
    [InlineData(1e30, long.MaxValue)]   // an out-of-range cast gave an unspecified value
    [InlineData(double.PositiveInfinity, long.MaxValue)]
    [InlineData(double.NegativeInfinity, 0L)]
    public void FloorThreshold_RoundsDownAndStaysInRange(double typed, long expected)
    {
        Assert.Equal(expected, QueryStoreServerFilterState.FloorThreshold(typed));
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

    private static QueryStoreFilter? ServerFilterOf(QueryStoreGridControl grid)
    {
        var state = GetField(grid, "_serverFilterState")!;
        return (QueryStoreFilter?)state.GetType().GetMethod("BuildFilter")!.Invoke(state, null);
    }

    private static NumericUpDown Box(QueryStoreGridControl grid, string name) => grid.FindControl<NumericUpDown>(name)!;

    private static void Apply(QueryStoreGridControl grid) =>
        Invoke(grid, "ApplyServerFilters_Click", grid, new RoutedEventArgs());

    [Fact]
    public void ApplyingADecimalFiltersOnAndShowsTheWholeNumber()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Box(grid, "MinDurBox").Value = 2.5m;
                Box(grid, "MinCpuBox").Value = 0.5m;
                Box(grid, "MinExecBox").Value = 7.4m;

                Apply(grid);

                var filter = ServerFilterOf(grid)!;
                Assert.Equal(3, filter.MinDurationMs);
                Assert.Equal(1, filter.MinCpuMs);
                Assert.Equal(7, filter.MinExecutions);
                // The box now holds the number it shows, so the box, the chip and the query agree.
                Assert.Equal(3m, Box(grid, "MinDurBox").Value);
                Assert.Equal(1m, Box(grid, "MinCpuBox").Value);
                Assert.Equal(7m, Box(grid, "MinExecBox").Value);
            }
            finally { grid.CancelFetch(); }
        });
    }

    [Fact]
    public void ABoxThatRoundsToZeroIsNoFilterAndShowsZero()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Box(grid, "MinCpuBox").Value = 0.4m;

                Apply(grid);

                Assert.Null(ServerFilterOf(grid)?.MinCpuMs);
                Assert.Equal(0m, Box(grid, "MinCpuBox").Value);
            }
            finally { grid.CancelFetch(); }
        });
    }

    [Fact]
    public void ABoxPastTheRangeOfALongDoesNotThrow()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Box(grid, "MinExecBox").Value = decimal.MaxValue;

                Apply(grid);

                Assert.Equal(long.MaxValue, ServerFilterOf(grid)?.MinExecutions);
            }
            finally { grid.CancelFetch(); }
        });
    }

    [Fact]
    public void APromotedThresholdGoesIntoTheBoxSoALaterApplyKeepsIt()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Invoke(grid, "PromoteColumnFilterToServer", "AvgDuration",
                    new ColumnFilterState { ColumnName = "AvgDuration", Operator = FilterOperator.GreaterThanOrEqual, Value = "2.5" });

                Assert.Equal(2.5, ServerFilterOf(grid)?.AvgDurationMs?.Low);
                Assert.Equal(2m, Box(grid, "MinDurBox").Value);

                // Before, the box stayed empty and this Apply read it and dropped the threshold.
                Apply(grid);

                Assert.Equal(2.5, ServerFilterOf(grid)?.AvgDurationMs?.Low);
            }
            finally { grid.CancelFetch(); }
        });
    }

    // ---- count wording ------------------------------------------------------------------------

    [Theory]
    [InlineData(0, "group", "0 groups")]
    [InlineData(1, "group", "1 group")]
    [InlineData(2, "group", "2 groups")]
    [InlineData(1, "total row", "1 total row")]
    [InlineData(13, "total row", "13 total rows")]
    [InlineData(1, "plan", "1 plan")]
    public void CountOf_AgreesTheNounWithTheCount(int count, string noun, string expected)
    {
        Assert.Equal(expected, QueryStoreGridControl.CountOf(count, noun));
    }

    // ---- empty result -------------------------------------------------------------------------

    [Fact]
    public void AnEmptyResultSaysSoInTheGridAreaAsWellAsTheStrip()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var status = grid.FindControl<TextBlock>("StatusText")!;
            var empty = grid.FindControl<Control>("GridEmptyMessage")!;
            var emptyText = grid.FindControl<TextBlock>("GridEmptyMessageText")!;

            Invoke(grid, "ShowEmptyResult", "No Query Store data found for the selected range.");

            Assert.True(empty.IsVisible);
            Assert.Equal("No Query Store data found for the selected range.", status.Text);
            Assert.Equal(status.Text, emptyText.Text);
        });
    }

    [Fact]
    public void AnEmptyResultUnderAServerFilterNamesTheFilter()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var emptyText = grid.FindControl<TextBlock>("GridEmptyMessageText")!;
            ((QueryStoreServerFilterState)GetField(grid, "_serverFilterState")!).SetMinExecutions(5);

            Invoke(grid, "ShowEmptyResult", "No Query Store data found for the selected range.");

            Assert.Contains("filter", emptyText.Text, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("No Query Store data found", emptyText.Text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ADatabaseSwitchReplacesTheEmptyMessage()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var empty = grid.FindControl<Control>("GridEmptyMessage")!;
            Invoke(grid, "ShowEmptyResult", "No Query Store data found for the selected range.");
            Assert.True(empty.IsVisible);

            Invoke(grid, "SwitchToDatabase", "other", "this is not a connection string", false);

            // The Press Fetch line replaces the old database's "nothing found".
            var text = grid.FindControl<TextBlock>("GridEmptyMessageText")!.Text;
            Assert.True(empty.IsVisible);
            Assert.DoesNotContain("No Query Store data found", text, StringComparison.Ordinal);
            Assert.Contains("Press Fetch", text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void TheStatusTextWrapsAndTrimsInsteadOfRunningOffTheToolbar()
    {
        // The fixed-width toolbar controls add up to about 1290 px, so in a 1280 px window the status
        // sat past the edge. Structure, not text width: the strip is a wrapping panel and the text
        // trims (its tooltip, mirrored from the text, carries the rest).
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var status = grid.FindControl<TextBlock>("StatusText")!;

            // The Panel around the status keeps its place in the strip when a long message hides it.
            Assert.IsType<WrapPanel>(Assert.IsType<Panel>(status.Parent).Parent);
            Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, status.TextTrimming);
        });
    }

    // ---- default column widths ----------------------------------------------------------------

    [Fact]
    public void TheCutOffColumnsStartWiderAndTheOrderIsUnchanged()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            var cols = grid.FindControl<DataGrid>("ResultsGrid")!.Columns;

            // Order and count are as before: the column indexes SetupColumnHeaders and the grouping code use.
            Assert.Equal(24, cols.Count);
            var last = Assert.IsType<StackPanel>(cols[23].Header);
            Assert.Equal("Execution Type", last.Children.OfType<TextBlock>().Single().Text);

            Assert.True(cols[4].Width.Value >= 180, "Query Hash: an 18-character hash");
            Assert.True(cols[5].Width.Value >= 180, "Plan Hash: an 18-character hash");
            Assert.True(cols[16].Width.Value >= 115, "Total Writes");
            Assert.True(cols[18].Width.Value >= 190, "Total Physical Reads");
            Assert.True(cols[19].Width.Value >= 175, "Avg Physical Reads");
            Assert.True(cols[23].Width.Value >= 140, "Execution Type");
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
