using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Issues 1053 and 1054: the waits, the chart, the slicer and the group labels of the Query Store grid
/// are about the same executions, range, metric and modules as its rows.
/// </summary>
public class QueryStoreGridIssue1053Tests
{
    private static readonly DateTime Hour = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    // ---- execution types --------------------------------------------------------------------

    /// <summary>The queries with no filter cover every type, as the metrics do.</summary>
    [Theory]
    [InlineData("bar")]
    [InlineData("ribbon")]
    [InlineData("plans")]
    public void AWaitQueryIsLimitedToTheTypesOfTheFilterOnly(string query)
    {
        string Sql(int types) => query switch
        {
            "bar" => QueryStoreService.BuildGlobalWaitStatsSql(types),
            "ribbon" => QueryStoreService.BuildWaitRibbonSql(types),
            _ => QueryStoreService.BuildPlanWaitStatsSql(filterByPlanIds: false, executionTypeCount: types),
        };

        Assert.DoesNotContain("execution_type", Sql(0));
        Assert.Contains("ws.execution_type_desc IN (@executionType0)", Sql(1));
    }

    [Fact]
    public void TheOverviewsWaitsCoverEveryExecutionTypeAsItsMetricsDo() =>
        Assert.DoesNotContain("execution_type", QueryStoreOverviewService.DatabaseWaitAmountSql);

    [Theory]
    [InlineData(QueryStoreGroupBy.None)]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    public void EveryWaitReadTakesTheExecutionTypesOfTheRows(QueryStoreGroupBy mode) => OnGrid(grid =>
    {
        SetField(grid, "_groupByMode", mode);
        var asked = new List<(string Read, string Types)>();
        void Note(string read) => asked.Add((read, string.Join(",", grid.WaitExecutionTypes ?? [])));
        grid.GlobalWaitsFetcher = (_, _) => { Note("bar"); return Task.FromResult(Bar("CPU")); };
        grid.RibbonFetcher = (_, _) => { Note("ribbon"); return Task.FromResult(Ribbon("CPU")); };
        grid.PlanWaitsFetcher = (_, _, _) =>
        {
            Note("plans");
            return Task.FromResult(new List<(long PlanId, WaitCategoryTotal Wait)>());
        };

        Fetch(grid);
        Assert.Equal(new[] { ("bar", ""), ("plans", ""), ("ribbon", "") }, asked.Distinct().Order());

        asked.Clear();
        ((QueryStoreServerFilterState)GetField(grid, "_serverFilterState")!).SetExecutionType(["Aborted", "Exception"]);
        Fetch(grid);
        const string failed = "Aborted,Exception";
        Assert.Equal(new[] { ("bar", failed), ("plans", failed), ("ribbon", failed) }, asked.Distinct().Order());
    });

    // ---- the chart of another range ---------------------------------------------------------

    [Theory]
    [InlineData("range")]
    [InlineData("execution type")]
    public void AnotherScopeClearsTheChartBeforeItsOwnWaitsLand(string change) => OnGrid(grid =>
    {
        Fetch(grid);
        Assert.NotNull(BarOf(grid));
        Assert.Equal(new[] { "Lock" }, RibbonOf(grid));

        var bar = new TaskCompletionSource<List<WaitCategoryTotal>>();
        grid.GlobalWaitsFetcher = (_, _) => bar.Task;
        if (change == "range")
            SetField(grid, "_slicerEndUtc", Hour.AddHours(9));
        else
            ((QueryStoreServerFilterState)GetField(grid, "_serverFilterState")!).SetExecutionType(["Aborted"]);
        Fetch(grid);

        Assert.Null(BarOf(grid));
        Assert.Empty(RibbonOf(grid));

        bar.SetResult(Bar("CPU"));
        Pump();
        Assert.NotNull(BarOf(grid));
        Assert.NotEmpty(RibbonOf(grid));
    });

    [Fact]
    public void ARefreshOfTheSameRangeKeepsTheChartUntilItsWaitsLandOrFail() => OnGrid(grid =>
    {
        Fetch(grid);
        var bar = new TaskCompletionSource<List<WaitCategoryTotal>>();
        grid.GlobalWaitsFetcher = (_, _) => bar.Task;
        Fetch(grid);
        Assert.NotNull(BarOf(grid));
        Assert.NotEmpty(RibbonOf(grid));

        bar.SetException(new InvalidOperationException("Timeout expired."));
        Pump();
        Assert.Null(BarOf(grid));
        Assert.Empty(RibbonOf(grid));
        Assert.Contains("Timeout expired.", grid.FindControl<TextBlock>("StatusText")!.Text);
    });

    [Fact]
    public void ARibbonThatFailsIsEmptyBesideTheBarThatWasRead() => OnGrid(grid =>
    {
        Fetch(grid);
        grid.GlobalWaitsFetcher = (_, _) => Task.FromResult(Bar("Memory"));
        grid.RibbonFetcher = (_, _) =>
            Task.FromException<List<WaitCategoryTimeSlice>>(new InvalidOperationException("Timeout expired."));
        Fetch(grid);

        Assert.Equal("Memory", Assert.Single(BarOf(grid)!.Segments).Category);
        Assert.Empty(RibbonOf(grid));
    });

    // ---- the slicer's metric ----------------------------------------------------------------

    [Fact]
    public void ARangeChangeDuringAMetricRefreshLeavesTheSlicerOnTheNewMetric() => OnGrid(grid =>
    {
        grid.TimeSliceFetcher = (_, _) => Task.FromResult(Enumerable.Range(0, 48)
            .Select(i => new QueryStoreTimeSlice { IntervalStartUtc = Hour.AddHours(i) }).ToList());
        grid.Refresh();
        Pump();
        var slicer = grid.FindControl<TimeRangeSlicerControl>("TimeRangeSlicer")!;
        Assert.Equal("cpu", slicer.Metric);

        grid.TimeSliceFetcher = (_, _) => new TaskCompletionSource<List<QueryStoreTimeSlice>>().Task;
        var box = grid.FindControl<ComboBox>("OrderByBox")!;
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(i => (string?)i.Tag == "reads");
        Pump();
        Invoke(grid, "OnTimeRangeChanged", null, new TimeRangeChangedEventArgs(Hour, Hour.AddHours(2)));
        Pump();

        Assert.Equal("reads", GetField(grid, "_lastFetchedOrderBy"));
        Assert.Equal("reads", slicer.Metric);
        Assert.NotEmpty(Visible(grid));
    });

    // ---- a query hash over several modules --------------------------------------------------

    [Fact]
    public void AGroupOverTwoModulesSaysHowManyAndTakesItsTextFromItsFirstChild() => OnGrid(grid =>
    {
        ShowGroup(grid, null, ("dbo.small", 10), ("dbo.big", 90));

        var root = Assert.Single(Visible(grid));
        Assert.StartsWith("2 ", root.ModuleName);
        Assert.Equal("dbo.big", root.Children[0].ModuleName);
        Assert.Equal(root.Children[0].FullQueryText, root.FullQueryText);
    });

    [Theory]
    [InlineData("dbo.big", 1)]
    [InlineData("dbo.small", 1)]
    [InlineData("dbo.other", 0)]
    [InlineData("modules", 0)]
    public void TheModuleFilterKeepsAGroupWhenOneOfItsModulesMatches(string typed, int kept) => OnGrid(grid =>
    {
        ShowGroup(grid, null, ("dbo.small", 10), ("dbo.big", 90));
        Invoke(grid, "OnFilterApplied", null, new FilterAppliedEventArgs
        {
            FilterState = new ColumnFilterState
            {
                ColumnName = "ModuleName", Operator = FilterOperator.Contains, Value = typed,
            },
        });
        Assert.Equal(kept, Visible(grid).Count);
    });

    /// <summary>The server counts modules past the five children it sends.</summary>
    [Fact]
    public void TheServersCountOfModulesIsShown() => OnGrid(grid =>
    {
        ShowGroup(grid, (7, false), ("dbo.small", 10), ("dbo.big", 90));
        Assert.StartsWith("7 ", Assert.Single(Visible(grid)).ModuleName);
    });

    [Fact]
    public void AGroupOfOneModuleKeepsItsName() => OnGrid(grid =>
    {
        ShowGroup(grid, (1, false), ("dbo.big", 90));
        var root = Assert.Single(Visible(grid));
        Assert.Equal("dbo.big", root.ModuleName);
        Assert.Null(root.CoveredModules);
    });

    [Fact]
    public void AGroupOfAModuleAndAdHocQueriesIsNotGivenTheModulesName() => OnGrid(grid =>
    {
        ShowGroup(grid, (1, true), ("dbo.big", 90), ("", 10));
        var root = Assert.Single(Visible(grid));
        Assert.StartsWith("1 ", root.ModuleName);
        Assert.Contains("dbo.big", root.CoveredModules!);
    });

    private static void ShowGroup(
        QueryStoreGridControl grid, (int Modules, bool AdHoc)? counted, params (string Module, long Cpu)[] children)
    {
        SetField(grid, "_groupByMode", QueryStoreGroupBy.QueryHash);
        var result = new QueryStoreGroupedResult();
        QueryStoreGroupedPlanRow Row(string module, long cpu, long id) => new()
        {
            QueryHash = "0xAA", QueryPlanHash = "0x01", ModuleName = module, QueryId = id, PlanId = id,
            CountExecutions = 1, TotalCpuTimeUs = cpu, IsTopRepresentative = id > 0,
            QueryText = id > 0 ? $"select 1 /* {module} */;" : "",
        };
        if (counted is { } c)
        {
            var total = Row("", 100, 0);
            total.ModuleCount = c.Modules;
            total.CoversAdHoc = c.AdHoc;
            result.GroupRows.Add(total);
        }
        var plan = 0;
        foreach (var (module, cpu) in children)
        {
            result.IntermediateRows.Add(Row(module, cpu, 0));
            result.LeafRows.Add(Row(module, cpu, ++plan));
        }
        grid.GroupedFetcher = (_, _, _) => Task.FromResult(result);
        Fetch(grid);
    }

    // ---- "Others" of the ribbon -------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheRibbonsOthersCoversTheWaitsOutsideItsOwnTopThree(bool ribbonLandsLast) => OnGrid(grid =>
    {
        var ribbon = new TaskCompletionSource<List<WaitCategoryTimeSlice>>();
        grid.RibbonFetcher = (_, _) => ribbon.Task;
        grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1), Plan(2) });
        // Plan 1 folds Lock, one of the ribbon's three, into an "Others" of its own.
        grid.PlanWaitsFetcher = (_, _, _) => Task.FromResult(new List<(long PlanId, WaitCategoryTotal Wait)>
        {
            (1, Total("CPU", 9)), (1, Total("Latch", 8)), (1, Total("Memory", 0.1)), (1, Total("Lock", 0.05)),
            (2, Total("Memory", 0.5)),
        });
        Fetch(grid);

        void Land() { ribbon.SetResult(Ribbon("CPU", "Lock", "Latch", "Memory")); Pump(); }
        if (!ribbonLandsLast) Land();
        Invoke(Chart(grid), "OnCategoryDoubleClicked", true, "Others");
        if (ribbonLandsLast) Land();

        Assert.Equal(new long[] { 2, 1 }, Visible(grid).Select(r => r.PlanId));
        string[] Lit(QueryStoreRow row) => row.WaitProfile!.Segments
            .Where(s => WaitProfileBarControl.IsHighlighted(
                row.WaitProfile, s, row.WaitHighlightCategory!, row.WaitChartCategories))
            .Select(s => s.Category).ToArray();
        Assert.Equal(new[] { "Memory" }, Lit(Visible(grid)[0]));
        Assert.Equal(new[] { "Memory" }, Lit(Visible(grid)[1]));
    });

    // ---- plumbing ---------------------------------------------------------------------------

    private static void OnGrid(Action<QueryStoreGridControl> test) => HeadlessUi.Run(() =>
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(), new ServerUtcOffset(), "A", ["A", "B"], supportsWaitStats: true);
        SetField(grid, "_connectionString", "this is not a connection string");
        SetField(grid, "_groupByMode", QueryStoreGroupBy.None);
        // The constructor posts the first fetch: run it before the test's own steps.
        Pump();
        SetField(grid, "_slicerStartUtc", Hour);
        SetField(grid, "_slicerEndUtc", Hour.AddHours(1));
        grid.GlobalWaitsFetcher = (_, _) => Task.FromResult(Bar("Lock"));
        grid.RibbonFetcher = (_, _) => Task.FromResult(Ribbon("Lock"));
        grid.PlanWaitsFetcher = (_, _, _) => Task.FromResult(new List<(long PlanId, WaitCategoryTotal Wait)>());
        grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan> { Plan(1) });
        grid.GroupedFetcher = (_, _, _) =>
        {
            var result = new QueryStoreGroupedResult();
            result.IntermediateRows.Add(new() { QueryHash = "0xAA", QueryPlanHash = "0x01" });
            result.LeafRows.Add(new() { QueryHash = "0xAA", QueryPlanHash = "0x01", QueryId = 1, PlanId = 1 });
            return Task.FromResult(result);
        };
        try { test(grid); }
        finally { grid.CancelFetch(); }
    });

    private static void Fetch(QueryStoreGridControl grid)
    {
        _ = (Task)Invoke(grid, "FetchPlansForRangeAsync")!;
        Pump();
    }

    private static QueryStorePlan Plan(long id) => new()
    {
        QueryId = id, PlanId = id, QueryText = "select 1;", CountExecutions = 1, LastExecutedUtc = Hour,
    };

    private static WaitCategoryTotal Total(string category, double ratio) =>
        new() { WaitCategoryDesc = category, WaitRatio = ratio };

    private static List<WaitCategoryTotal> Bar(string category) => [Total(category, 1)];

    /// <summary>One bucket, the categories from the longest wait to the shortest.</summary>
    private static List<WaitCategoryTimeSlice> Ribbon(params string[] categories) => categories
        .Select((c, i) => new WaitCategoryTimeSlice
        {
            IntervalStartUtc = Hour, WaitCategoryDesc = c, WaitRatio = categories.Length - i,
        }).ToList();

    private static WaitStatsProfileControl Chart(QueryStoreGridControl grid) =>
        grid.FindControl<WaitStatsProfileControl>("WaitStatsProfile")!;

    private static WaitProfile? BarOf(QueryStoreGridControl grid) =>
        Chart(grid).FindControl<WaitProfileBarControl>("GlobalBar")!.Profile;

    private static IReadOnlyList<string> RibbonOf(QueryStoreGridControl grid) =>
        Chart(grid).FindControl<WaitStatsRibbonControl>("GlobalRibbon")!.TopCategories;

    private static IList<QueryStoreRow> Visible(QueryStoreGridControl grid) =>
        (IList<QueryStoreRow>)GetField(grid, "_filteredRows")!;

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
        public bool CredentialExists(string serverId) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool SaveCredential(string serverId, string username, string password) => true;
        public bool DeleteCredential(string serverId) => true;
        public bool UpdateCredential(string serverId, string username, string password) => true;
    }
}
