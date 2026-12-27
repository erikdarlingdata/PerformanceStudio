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
/// The group rows of a grouped Query Store view. The server sends the top 5 children of a group
/// and, separately, the totals of the whole group: the group row must show the latter. Its wait
/// profile is the wait time of its plans over their duration, not a sum of per-plan ratios.
/// </summary>
public class QueryStoreGroupTotalsTests
{
    private static readonly DateTime Earlier = new(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Latest = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void GroupRowShowsTheTotalsOfTheWholeGroup_NotOfItsTopFiveChildren(QueryStoreGroupBy mode)
    {
        HeadlessUi.Run(() =>
        {
            // A group of 7 children. The server returns 5 of them and the totals of all 7; one of
            // the two that were cut ran last, and it was aborted.
            var grouped = new QueryStoreGroupedResult();
            for (var i = 1; i <= 5; i++)
                grouped.IntermediateRows.Add(Child(mode, i));
            grouped.GroupRows.Add(new QueryStoreGroupedPlanRow
            {
                ModuleName = mode == QueryStoreGroupBy.Module ? "dbo.busy" : "",
                QueryHash = mode == QueryStoreGroupBy.QueryHash ? "0xAA" : "",
                CountExecutions = 1050,
                TotalCpuTimeUs = 9000,
                TotalDurationUs = 21000,
                TotalLogicalIoReads = 2100,
                TotalLogicalIoWrites = 420,
                TotalPhysicalIoReads = 210,
                TotalMemoryGrantPages = 105,
                LastExecutedUtc = Latest,
                ExecutionTypeDesc = "Aborted",
            });

            var root = Assert.Single(Build(mode, grouped));

            Assert.Equal(5, root.Children.Count);
            Assert.Equal(1050, root.ExecsSort);
            Assert.Equal(9000, root.TotalCpuSort);
            Assert.Equal(21000, root.TotalDurSort);
            Assert.Equal(2100, root.TotalReadsSort);
            Assert.Equal(420, root.TotalWritesSort);
            Assert.Equal(210, root.TotalPhysReadsSort);
            Assert.Equal(105, root.TotalMemSort);
            Assert.Equal(9000.0 / 1050, root.AvgCpuSort, 9);
            Assert.Equal(20.0, root.AvgDurSort, 9);
            Assert.Equal(2.0, root.AvgReadsSort, 9);
            Assert.Equal(0.4, root.AvgWritesSort, 9);
            Assert.Equal(0.2, root.AvgPhysReadsSort, 9);
            Assert.Equal(0.1, root.AvgMemSort, 9);
            Assert.Equal(Latest, root.Plan.LastExecutedUtc);
            Assert.Equal("Aborted", root.ExecutionTypeDesc);
            Assert.Equal(mode == QueryStoreGroupBy.QueryHash ? "0xAA" : "dbo.busy",
                mode == QueryStoreGroupBy.QueryHash ? root.QueryHash : root.ModuleName);
        });
    }

    [Fact]
    public void GroupWaitRatio_IsWaitTimeOverDuration_NotTheSumOfTheChildRatios()
    {
        // Each plan waited half of its run time, so the groups above them did too.
        var waits = new Dictionary<long, List<WaitCategoryTotal>>();
        var a = WaitLeaf(waits, 100, 0.5);
        var b = WaitLeaf(waits, 101, 0.5);
        var mid = Group(1, a, b);
        var root = Group(0, mid);

        Consolidate(root, new Dictionary<long, double> { [100] = 10, [101] = 1_000_000 }, waits);

        Assert.Equal(0.5, mid.WaitProfile!.GrandTotalRatio, 9);
        Assert.Equal(0.5, root.WaitProfile!.GrandTotalRatio, 9);
    }

    [Fact]
    public void GroupWaitRatio_CountsTheDurationOfAPlanThatNeverWaited()
    {
        var waits = new Dictionary<long, List<WaitCategoryTotal>>();
        var waited = WaitLeaf(waits, 100, 0.5);
        var neverWaited = WaitLeaf(waits, 101, null);
        var root = Group(0, Group(1, waited), Group(1, neverWaited));

        // 5 ms of wait in 1,000 ms of run time.
        Consolidate(root, new Dictionary<long, double> { [100] = 10, [101] = 990 }, waits);

        Assert.Equal(0.005, root.WaitProfile!.GrandTotalRatio, 9);
    }

    /// <summary>
    /// The wait profile of a group covers the same plans as its totals: the leaves shown, the plans
    /// of a child row that are not shown, and the plans of the children that were cut off.
    /// </summary>
    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash, true)]
    [InlineData(QueryStoreGroupBy.Module, true)]
    [InlineData(QueryStoreGroupBy.QueryHash, false)]
    [InlineData(QueryStoreGroupBy.Module, false)]
    public void GroupWaitProfile_CoversThePlansBehindTheTotals(QueryStoreGroupBy mode, bool planKeysSent)
    {
        HeadlessUi.Run(() =>
        {
            var grid = WaitGrid(mode, planKeysSent, (ids, durations) => Task.FromResult(Waits(ids, durations)));
            try
            {
                var (root, mid) = FetchGroups(grid);

                // With no plan list from the server, the leaves under a row stand for it.
                Assert.Equal(planKeysSent ? 650.0 / 1000 : 50.0 / 200, mid.WaitProfile!.GrandTotalRatio, 9);
                Assert.Equal(planKeysSent ? 750.0 / 2000 : 50.0 / 200, root.WaitProfile!.GrandTotalRatio, 9);
                // A leaf keeps its own plan's waits.
                Assert.Equal(0.5, Leaf(mid, 1).WaitProfile!.GrandTotalRatio, 9);
                Assert.Null(Leaf(mid, 2).WaitProfile);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    /// <summary>
    /// The leaves' waits come in a call of their own, so they are on screen while the other plans behind
    /// the groups are still being read, and a failure of that read leaves them there. No group profile
    /// is made from the leaves alone: it would describe other plans than the totals.
    /// </summary>
    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void AFailedReadOfTheGroupWaitsKeepsTheLeafWaitsAndSaysSo(QueryStoreGroupBy mode)
    {
        HeadlessUi.Run(() =>
        {
            var calls = new List<long[]>();
            var others = new TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>();
            var grid = WaitGrid(mode, planKeysSent: true, (ids, durations) =>
            {
                calls.Add(ids.ToArray());
                return calls.Count == 1 ? Task.FromResult(Waits(ids, durations)) : others.Task;
            });
            try
            {
                var (root, mid) = FetchGroups(grid);

                Assert.Equal(2, calls.Count);
                Assert.Equal(new long[] { 1, 2 }, calls[0]);
                Assert.Equal(new long[] { 3, 4 }, calls[1]);
                Assert.Equal(0.5, Leaf(mid, 1).WaitProfile!.GrandTotalRatio, 9);
                Assert.Null(mid.WaitProfile);
                var count = Status(grid);
                Assert.StartsWith("1 group", count);

                others.SetException(new InvalidOperationException("Timeout expired."));
                Pump();

                Assert.Equal($"{count}. The waits of the groups could not be read: Timeout expired.", Status(grid));
                Assert.Equal(0.5, Leaf(mid, 1).WaitProfile!.GrandTotalRatio, 9);
                Assert.Null(mid.WaitProfile);
                Assert.Null(root.WaitProfile);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Fact]
    public void AFailedReadOfTheLeafWaitsSaysSoAndAsksForNothingMore()
    {
        HeadlessUi.Run(() =>
        {
            var calls = 0;
            var leaves = new TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>();
            var grid = WaitGrid(QueryStoreGroupBy.QueryHash, planKeysSent: true, (_, _) =>
            {
                calls++;
                return leaves.Task;
            });
            try
            {
                var (root, mid) = FetchGroups(grid);
                var count = Status(grid);

                leaves.SetException(new InvalidOperationException("Timeout expired."));
                Pump();

                Assert.Equal($"{count}. Wait stats could not be read: Timeout expired.", Status(grid));
                Assert.Equal(1, calls);
                Assert.Null(Leaf(mid, 1).WaitProfile);
                Assert.Null(mid.WaitProfile);
                Assert.Null(root.WaitProfile);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    /// <summary>A wait read the grid called off says nothing, however it ends, and nothing follows it.</summary>
    [Theory]
    [InlineData(1, "answers")]
    [InlineData(1, "fails")]
    [InlineData(2, "answers")]
    [InlineData(2, "fails")]
    public void ACalledOffWaitReadSaysNothing(int heldCall, string ending)
    {
        HeadlessUi.Run(() =>
        {
            var calls = 0;
            var held = new TaskCompletionSource<List<(long PlanId, WaitCategoryTotal Wait)>>();
            var grid = WaitGrid(QueryStoreGroupBy.QueryHash, planKeysSent: true,
                (ids, durations) => ++calls == heldCall ? held.Task : Task.FromResult(Waits(ids, durations)));
            try
            {
                var (root, mid) = FetchGroups(grid);
                var count = Status(grid);

                grid.CancelFetch();
                if (ending == "fails")
                    held.SetException(new InvalidOperationException("A severe error occurred."));
                else
                    held.SetResult([]);
                Pump();

                Assert.Equal(count, Status(grid));
                Assert.Equal(heldCall, calls);
                Assert.Null(mid.WaitProfile);
                Assert.Null(root.WaitProfile);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    /// <summary>The plans behind the groups are only read for their waits.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheGroupedFetchAsksForThePlansBehindTheGroupsOnlyWithWaitStats(bool supportsWaitStats)
    {
        HeadlessUi.Run(() =>
        {
            bool? asked = null;
            var grid = NewGrid(QueryStoreGroupBy.QueryHash, supportsWaitStats);
            try
            {
                grid.GroupedFetcher = (_, planKeys, _) =>
                {
                    asked = planKeys;
                    return Task.FromResult(new QueryStoreGroupedResult());
                };

                StartFetch(grid);

                Assert.Equal(supportsWaitStats, asked);
            }
            finally
            {
                grid.CancelFetch();
            }
        });
    }

    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void AGroupWithNoTotalsRowShowsTheSumOfItsLeaves(QueryStoreGroupBy mode)
    {
        HeadlessUi.Run(() =>
        {
            var grouped = new QueryStoreGroupedResult();
            grouped.IntermediateRows.Add(Child(mode, 1));
            grouped.LeafRows.Add(Leaf(mode, planId: 1));
            var later = Leaf(mode, planId: 2);
            later.LastExecutedUtc = Latest;
            later.ExecutionTypeDesc = "Aborted";
            grouped.LeafRows.Add(later);

            var root = Assert.Single(Build(mode, grouped));

            Assert.Equal(6, root.ExecsSort);
            Assert.Equal(200, root.TotalCpuSort);
            Assert.Equal(400, root.TotalDurSort);
            Assert.Equal(20, root.TotalReadsSort);
            Assert.Equal(40, root.TotalWritesSort);
            Assert.Equal(60, root.TotalPhysReadsSort);
            Assert.Equal(80, root.TotalMemSort);
            Assert.Equal(Latest, root.Plan.LastExecutedUtc);
            Assert.Equal("Aborted", root.ExecutionTypeDesc);
            Assert.Equal(mode == QueryStoreGroupBy.QueryHash ? "0xAA" : "dbo.busy",
                mode == QueryStoreGroupBy.QueryHash ? root.QueryHash : root.ModuleName);
        });
    }

    /// <summary>A case-sensitive database can hold two modules whose names differ only in case.</summary>
    [Fact]
    public void ModulesThatDifferOnlyInCaseKeepTheirOwnTotals()
    {
        HeadlessUi.Run(() =>
        {
            var grouped = new QueryStoreGroupedResult();
            foreach (var (name, executions) in new[] { ("dbo.busy", 7L), ("dbo.Busy", 9L) })
            {
                var child = Child(QueryStoreGroupBy.Module, 1);
                child.ModuleName = name;
                grouped.IntermediateRows.Add(child);
                grouped.GroupRows.Add(new QueryStoreGroupedPlanRow { ModuleName = name, CountExecutions = executions });
            }

            var roots = Build(QueryStoreGroupBy.Module, grouped);

            Assert.Equal(7, roots.Single(r => r.ModuleName == "dbo.busy").ExecsSort);
            Assert.Equal(9, roots.Single(r => r.ModuleName == "dbo.Busy").ExecsSort);
        });
    }

    /// <summary>
    /// A grid over one group with one child row shown: plans 1 and 2 are its leaves, plan 3 is another
    /// plan of that child, and plan 4 belongs to a child that was cut off.
    /// </summary>
    private static QueryStoreGridControl WaitGrid(
        QueryStoreGroupBy mode, bool planKeysSent,
        Func<IReadOnlyList<long>, IDictionary<long, double>, Task<List<(long PlanId, WaitCategoryTotal Wait)>>> planWaits)
    {
        var grouped = new QueryStoreGroupedResult();
        grouped.IntermediateRows.Add(Child(mode, 1));
        grouped.GroupRows.Add(Total(mode));
        // The top and the bottom plan of the one child shown.
        grouped.LeafRows.Add(Leaf(mode, planId: 1));
        grouped.LeafRows.Add(Leaf(mode, planId: 2));
        if (planKeysSent)
        {
            foreach (var (child, planId) in new[] { (1, 1L), (1, 2L), (1, 3L), (2, 4L) })
            {
                var row = Child(mode, child);
                grouped.PlanKeys.Add(new QueryStoreGroupedPlanKey(
                    row.ModuleName, row.QueryHash, row.QueryPlanHash, planId));
            }
        }

        var grid = NewGrid(mode, supportsWaitStats: true);
        /* The constructor posts the first fetch. Run it now, on a slicer with nothing to show, or it
           lands in a test's own Pump and writes over what that test is about to read. */
        grid.TimeSliceFetcher = (_, _) => Task.FromResult(new List<QueryStoreTimeSlice>());
        Pump();
        Set(grid, "_slicerStartUtc", Earlier);
        Set(grid, "_slicerEndUtc", Latest);
        grid.GroupedFetcher = (_, _, _) => Task.FromResult(grouped);
        grid.GlobalWaitsFetcher = (_, _, _) => new TaskCompletionSource<List<WaitCategoryTotal>>().Task;
        grid.PlanWaitsFetcher = (ids, durations, _, _) => planWaits(ids, durations!);
        return grid;
    }

    /// <summary>Plan id, its duration in ms, and its ratio of waiting (plan 2 never waited).</summary>
    private static List<(long PlanId, WaitCategoryTotal Wait)> Waits(
        IReadOnlyList<long> ids, IDictionary<long, double> planDurationsMs)
    {
        var durations = new Dictionary<long, double> { [1] = 100, [2] = 100, [3] = 800, [4] = 1000 };
        var ratios = new Dictionary<long, double> { [1] = 0.5, [3] = 0.75, [4] = 0.1 };
        foreach (var id in ids)
            planDurationsMs[id] = durations[id];
        return ids.Where(ratios.ContainsKey)
            .Select(id => (id, new WaitCategoryTotal
            {
                WaitCategory = 3, WaitCategoryDesc = "Lock", WaitRatio = ratios[id],
            }))
            .ToList();
    }

    private static void StartFetch(QueryStoreGridControl grid) =>
        _ = (Task)typeof(QueryStoreGridControl)
            .GetMethod("FetchPlansForRangeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(grid, null)!;

    /// <summary>Fetches and hands back the one group row and its one child row.</summary>
    private static (QueryStoreRow Root, QueryStoreRow Mid) FetchGroups(QueryStoreGridControl grid)
    {
        StartFetch(grid);
        var root = Assert.Single((List<QueryStoreRow>)typeof(QueryStoreGridControl)
            .GetField("_groupedRootRows", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(grid)!);
        return (root, Assert.Single(root.Children));
    }

    private static QueryStoreRow Leaf(QueryStoreRow mid, long planId) =>
        mid.Children.Single(l => l.PlanId == planId);

    private static string Status(QueryStoreGridControl grid) =>
        grid.FindControl<TextBlock>("StatusText")!.Text ?? "";

    private static void Pump()
    {
        for (var i = 0; i < 20; i++)
            Dispatcher.UIThread.RunJobs();
    }

    private static QueryStoreGroupedPlanRow Total(QueryStoreGroupBy mode) => new()
    {
        ModuleName = mode == QueryStoreGroupBy.Module ? "dbo.busy" : "",
        QueryHash = mode == QueryStoreGroupBy.QueryHash ? "0xAA" : "",
        CountExecutions = 40,
        LastExecutedUtc = Latest,
    };

    private static QueryStoreGroupedPlanRow Leaf(QueryStoreGroupBy mode, long planId)
    {
        var row = Child(mode, 1);
        row.QueryId = planId;
        row.PlanId = planId;
        row.CountExecutions = 3;
        row.TotalCpuTimeUs = 100;
        row.TotalDurationUs = 200;
        row.TotalLogicalIoReads = 10;
        row.TotalLogicalIoWrites = 20;
        row.TotalPhysicalIoReads = 30;
        row.TotalMemoryGrantPages = 40;
        return row;
    }

    private static void Set(QueryStoreGridControl grid, string field, object value) =>
        typeof(QueryStoreGridControl)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(grid, value);

    private static QueryStoreGridControl NewGrid(QueryStoreGroupBy mode, bool supportsWaitStats = false)
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset(),
            initialDatabase: "master",
            databases: new List<string> { "master" },
            supportsWaitStats: supportsWaitStats);
        Set(grid, "_groupByMode", mode);
        return grid;
    }

    private static QueryStoreGroupedPlanRow Child(QueryStoreGroupBy mode, int i) => new()
    {
        ModuleName = mode == QueryStoreGroupBy.Module ? "dbo.busy" : "",
        QueryHash = mode == QueryStoreGroupBy.QueryHash ? "0xAA" : $"0x0{i}",
        QueryPlanHash = mode == QueryStoreGroupBy.QueryHash ? $"0x0{i}" : "",
        CountExecutions = 10,
        TotalCpuTimeUs = 1000,
        TotalDurationUs = 2000,
        TotalLogicalIoReads = 30,
        TotalLogicalIoWrites = 4,
        TotalPhysicalIoReads = 5,
        TotalMemoryGrantPages = 6,
        LastExecutedUtc = Earlier,
        ExecutionTypeDesc = "Regular",
    };

    private static List<QueryStoreRow> Build(QueryStoreGroupBy mode, QueryStoreGroupedResult grouped)
    {
        var grid = NewGrid(mode);
        try
        {
            return (List<QueryStoreRow>)typeof(QueryStoreGridControl)
                .GetMethod("BuildGroupedRows", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(grid, [grouped])!;
        }
        finally
        {
            // Its posted first fetch would otherwise run during a later test.
            grid.CancelFetch();
        }
    }

    private static QueryStoreRow WaitLeaf(
        Dictionary<long, List<WaitCategoryTotal>> waits, long planId, double? waitRatio)
    {
        if (waitRatio is { } ratio)
            waits[planId] = [new WaitCategoryTotal { WaitCategory = 3, WaitCategoryDesc = "Lock", WaitRatio = ratio }];
        return new QueryStoreRow(new QueryStorePlan { PlanId = planId }, new ServerUtcOffset());
    }

    private static QueryStoreRow Group(int level, params QueryStoreRow[] children) =>
        new(new QueryStorePlan(), level, children.ToList(), new ServerUtcOffset());

    private static void Consolidate(
        QueryStoreRow root, IReadOnlyDictionary<long, double> planDurationsMs,
        IReadOnlyDictionary<long, List<WaitCategoryTotal>> planWaits) =>
        typeof(QueryStoreGridControl)
            .GetMethod("ConsolidateWaitProfileUpward", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [root, planDurationsMs, planWaits]);

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
