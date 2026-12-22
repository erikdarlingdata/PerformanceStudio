using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #821: the grid opens grouped the way its box says, a column filter offers and applies only what
/// its column can do, a cleared search takes its promoted column filters with it, and Execution
/// Type sorts by itself. Nothing here dials anything.
/// </summary>
public class QueryStoreGridColumnFilterTests
{
    private const string NotAConnectionString = "this is not a connection string";

    [Theory]
    [InlineData("None", QueryStoreGroupBy.None, false)]
    [InlineData("Module", QueryStoreGroupBy.Module, true)]
    [InlineData("QueryHash", QueryStoreGroupBy.QueryHash, true)]
    public void TheGridOpensInTheGroupingItsSettingNames(string setting, QueryStoreGroupBy mode, bool expandColumn)
    {
        HeadlessUi.Run(() =>
        {
            var settings = AppSettingsService.Load();
            var before = settings.QueryStoreDefaultGroupBy;
            settings.QueryStoreDefaultGroupBy = setting;
            QueryStoreGridControl? grid = null;
            try
            {
                grid = NewGrid();

                Assert.Equal(mode, (QueryStoreGroupBy)GetField(grid, "_groupByMode")!);
                Assert.Equal(expandColumn, Results(grid).Columns[0].IsVisible);
            }
            finally
            {
                settings.QueryStoreDefaultGroupBy = before;
                grid?.CancelFetch();
            }
        });
    }

    // ---- what a column offers ---------------------------------------------------------------

    [Theory]
    [InlineData("QueryHash", false, true)]
    [InlineData("QueryText", false, true)]
    [InlineData("ModuleName", false, true)]
    [InlineData("LastExecuted", true, false)]
    [InlineData("TotalCpu", true, false)]
    public void APopupOffersTheOperatorsItsColumnSupports(string column, bool compares, bool empty)
    {
        HeadlessUi.Run(() =>
        {
            var popup = new ColumnFilterPopup();
            popup.Initialize(column, column, null, false);

            var offered = popup.FindControl<ComboBox>("OperatorComboBox")!.Items.Cast<string>().ToList();

            Assert.Equal(compares, offered.Any(o => o.StartsWith("Greater Than", StringComparison.Ordinal)));
            Assert.Equal(compares, offered.Any(o => o.StartsWith("Less Than", StringComparison.Ordinal)));
            Assert.Equal(empty, offered.Contains("Is Empty"));
            Assert.Contains("Contains", offered);
        });
    }

    [Theory]
    [InlineData("TotalCpu", "Greater Than (>)", "lots")]
    [InlineData("QueryId", "Equals (=)", "abc")]
    [InlineData("QueryId", "Greater Than (>)", "1.5")]
    [InlineData("PlanId", "Equals (=)", "12.0")]
    [InlineData("LastExecuted", "Less Than (<)", "yesterday")]
    [InlineData("LastExecuted", "Equals (=)", "12")]
    public void AValueThatCannotBeReadIsRefusedBesideTheBox(string column, string op, string value)
    {
        HeadlessUi.Run(() =>
        {
            var popup = new ColumnFilterPopup();
            var applied = 0;
            popup.FilterApplied += (_, _) => applied++;
            popup.SearchServerRequested += (_, _) => applied++;
            popup.Initialize(column, column, null, true);
            popup.FindControl<ComboBox>("OperatorComboBox")!.SelectedItem = op;
            popup.FindControl<TextBox>("ValueTextBox")!.Text = value;

            Invoke(popup, "ApplyButton_Click", null, new RoutedEventArgs());
            Invoke(popup, "SearchServerButton_Click", null, new RoutedEventArgs());

            var error = popup.FindControl<TextBlock>("ValueError");
            Assert.NotNull(error);
            Assert.True(error!.IsVisible);
            Assert.False(string.IsNullOrEmpty(error.Text));
            Assert.Equal(0, applied);
        });
    }

    [Theory]
    [InlineData("QueryId", "Equals (=)", "12")]
    [InlineData("PlanId", "Less Than (<)", "-1")]
    [InlineData("TotalCpu", "Greater Than (>)", "1.5")]
    [InlineData("PlanId", "Contains", "1.5")]
    public void AValueTheColumnCanReadIsApplied(string column, string op, string value)
    {
        HeadlessUi.Run(() =>
        {
            var popup = new ColumnFilterPopup();
            var applied = 0;
            popup.FilterApplied += (_, _) => applied++;
            popup.Initialize(column, column, null, false);
            popup.FindControl<ComboBox>("OperatorComboBox")!.SelectedItem = op;
            popup.FindControl<TextBox>("ValueTextBox")!.Text = value;

            Invoke(popup, "ApplyButton_Click", null, new RoutedEventArgs());

            Assert.Equal(1, applied);
        });
    }

    // ---- Last Executed as a date ------------------------------------------------------------

    [Theory]
    [InlineData(FilterOperator.GreaterThan, "2026-12-20", "2,3")]
    [InlineData(FilterOperator.GreaterThanOrEqual, "2026-12-20", "1,2,3")]
    [InlineData(FilterOperator.LessThan, "2026-12-21", "1")]
    [InlineData(FilterOperator.LessThanOrEqual, "2026-12-21 08:00", "1,2")]
    [InlineData(FilterOperator.Equals, "2026-12-21", "2,3")]
    [InlineData(FilterOperator.NotEquals, "2026-12-21 08:00", "1,3")]
    public void LastExecutedIsComparedAsADate(FilterOperator op, string value, string ids)
    {
        InUtc(grid =>
        {
            Apply(grid, "LastExecuted", op, value);

            Assert.Equal(ids, VisibleIds(grid));
        });
    }

    /// <summary>The column shows server time ten hours ahead of UTC, so the filter compares in it,
    /// and is applied again when the display mode changes.</summary>
    [Fact]
    public void AChangeOfTimeDisplayAppliesTheLastExecutedFilterAgain()
    {
        InUtc(grid =>
        {
            Apply(grid, "LastExecuted", FilterOperator.GreaterThanOrEqual, "2026-12-21 12:00");
            Assert.Equal("3", VisibleIds(grid));

            TimeDisplayHelper.Current = TimeDisplayMode.Server;
            Invoke(grid, "ShowTimeDisplayMode");

            Assert.Equal("2,3", VisibleIds(grid));
        });
    }

    // ---- promoted column filters ------------------------------------------------------------

    [Fact]
    public void ClearDropsThePromotedColumnFilterAndNoOther()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Apply(grid, "QueryText", FilterOperator.Contains, "select");
                Promote(grid, "Executions", FilterOperator.GreaterThan, "5");

                Invoke(grid, "ClearSearch_Click", null, new RoutedEventArgs());

                Assert.Equal(new[] { "QueryText" }, Filters(grid).Keys.ToArray());
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public void AThresholdBoxThatNoLongerSaysThePromotedValueDropsItsColumnFilter(int? box)
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Promote(grid, "AvgCpu", FilterOperator.GreaterThan, "7");
                Promote(grid, "Executions", FilterOperator.GreaterThan, "5");

                grid.FindControl<NumericUpDown>("MinExecBox")!.Value = box;
                Invoke(grid, "ApplyServerFilters_Click", null, new RoutedEventArgs());

                Assert.Equal(new[] { "AvgCpu" }, Filters(grid).Keys.ToArray());
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    /// <summary>"&gt; 0.5" is sent as no threshold at all, with 0 in the box: applying the panel
    /// unchanged keeps the column filter that does the narrowing.</summary>
    [Theory]
    [InlineData("5")]
    [InlineData("0.5")]
    public void ApplyingThePanelUnchangedKeepsThePromotedColumnFilter(string typed)
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                Promote(grid, "Executions", FilterOperator.GreaterThan, typed);

                Invoke(grid, "ApplyServerFilters_Click", null, new RoutedEventArgs());

                Assert.True(Filters(grid).ContainsKey("Executions"));
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    // ---- sorting ------------------------------------------------------------------------------

    [Fact]
    public void ExecutionTypeSortsByExecutionType()
    {
        HeadlessUi.Run(() =>
        {
            var grid = NewGrid();
            try
            {
                SetField(grid, "_groupByMode", QueryStoreGroupBy.None);
                Add(grid, 1, new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc), "Regular");
                Add(grid, 2, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc), "Aborted");
                Add(grid, 3, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), "Exception");
                var column = Results(grid).Columns.First(c => c.SortMemberPath == "ExecutionTypeDesc");

                Invoke(grid, "ResultsGrid_Sorting", Results(grid), new DataGridColumnEventArgs(column));

                Assert.Equal("1,3,2", string.Join(",", Visible(grid).Select(r => r.QueryId)));
                var header = Assert.IsType<StackPanel>(column.Header);
                Assert.Equal("Execution Type ▼", header.Children.OfType<TextBlock>().Single().Text);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    // ---- plumbing -----------------------------------------------------------------------------

    /// <summary>Three rows around midnight of 2026-12-21 UTC, shown in UTC, on a server ten hours ahead.</summary>
    private static void InUtc(Action<QueryStoreGridControl> test)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            QueryStoreGridControl? grid = null;
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                grid = NewGrid(offsetMinutes: 600);
                SetField(grid, "_groupByMode", QueryStoreGroupBy.None);
                Add(grid, 1, new DateTime(2026, 12, 20, 1, 0, 0, DateTimeKind.Utc));
                Add(grid, 2, new DateTime(2026, 12, 21, 8, 0, 30, DateTimeKind.Utc));
                Add(grid, 3, new DateTime(2026, 12, 21, 23, 0, 0, DateTimeKind.Utc));

                test(grid);
            }
            finally
            {
                TimeDisplayHelper.Current = before;
                grid?.CancelFetch();
            }
        });
    }

    private static QueryStoreGridControl NewGrid(int offsetMinutes = 0)
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset { Minutes = offsetMinutes },
            initialDatabase: "master",
            databases: new List<string> { "master" });

        SetField(grid, "_connectionString", NotAConnectionString);
        return grid;
    }

    private static void Add(QueryStoreGridControl grid, long id, DateTime lastUtc, string executionType = "Regular")
    {
        var row = new QueryStoreRow(new QueryStorePlan
        {
            QueryId = id,
            PlanId = id,
            QueryText = "select 1;",
            LastExecutedUtc = lastUtc,
            ExecutionTypeDesc = executionType,
        }, (ServerUtcOffset)GetField(grid, "_serverOffset")!);
        ((ICollection<QueryStoreRow>)GetField(grid, "_rows")!).Add(row);
        ((ICollection<QueryStoreRow>)GetField(grid, "_filteredRows")!).Add(row);
    }

    private static void Apply(QueryStoreGridControl grid, string column, FilterOperator op, string value) =>
        Invoke(grid, "OnFilterApplied", null, new FilterAppliedEventArgs
        {
            FilterState = new ColumnFilterState { ColumnName = column, Operator = op, Value = value },
        });

    private static void Promote(QueryStoreGridControl grid, string column, FilterOperator op, string value) =>
        Invoke(grid, "PromoteColumnFilterToServer", column,
            new ColumnFilterState { ColumnName = column, Operator = op, Value = value });

    private static Dictionary<string, ColumnFilterState> Filters(QueryStoreGridControl grid) =>
        (Dictionary<string, ColumnFilterState>)GetField(grid, "_activeFilters")!;

    private static DataGrid Results(QueryStoreGridControl grid) => grid.FindControl<DataGrid>("ResultsGrid")!;

    private static IEnumerable<QueryStoreRow> Visible(QueryStoreGridControl grid) =>
        (IEnumerable<QueryStoreRow>)GetField(grid, "_filteredRows")!;

    private static string VisibleIds(QueryStoreGridControl grid) =>
        string.Join(",", Visible(grid).Select(r => r.QueryId).OrderBy(i => i));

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

    /// <summary>Windows-auth credentials so the grid's connection-string build asks for nothing.</summary>
    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
