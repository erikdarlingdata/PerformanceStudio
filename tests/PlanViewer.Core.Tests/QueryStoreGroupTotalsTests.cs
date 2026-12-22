using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
            Assert.Equal(mode == QueryStoreGroupBy.QueryHash ? "0xAA" : "dbo.busy", root.GroupLabel);
        });
    }

    [Fact]
    public void GroupWaitRatio_IsWaitTimeOverDuration_NotTheSumOfTheChildRatios()
    {
        // Each plan waited half of its run time, so the groups above them did too.
        var a = WaitLeaf(100, 0.5);
        var b = WaitLeaf(101, 0.5);
        var mid = Group(1, a, b);
        var root = Group(0, mid);

        Consolidate(root, new Dictionary<long, double> { [100] = 10, [101] = 1_000_000 });

        Assert.Equal(0.5, mid.WaitProfile!.GrandTotalRatio, 9);
        Assert.Equal(0.5, root.WaitProfile!.GrandTotalRatio, 9);
    }

    [Fact]
    public void GroupWaitRatio_CountsTheDurationOfAPlanThatNeverWaited()
    {
        var waited = WaitLeaf(100, 0.5);
        var neverWaited = WaitLeaf(101, null);
        var root = Group(0, Group(1, waited), Group(1, neverWaited));

        // 5 ms of wait in 1,000 ms of run time.
        Consolidate(root, new Dictionary<long, double> { [100] = 10, [101] = 990 });

        Assert.Equal(0.005, root.WaitProfile!.GrandTotalRatio, 9);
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
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset(),
            initialDatabase: "master",
            databases: new List<string> { "master" });
        typeof(QueryStoreGridControl)
            .GetField("_groupByMode", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(grid, mode);

        return (List<QueryStoreRow>)typeof(QueryStoreGridControl)
            .GetMethod("BuildGroupedRows", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(grid, [grouped])!;
    }

    private static QueryStoreRow WaitLeaf(long planId, double? waitRatio)
    {
        var row = new QueryStoreRow(new QueryStorePlan { PlanId = planId }, new ServerUtcOffset());
        if (waitRatio is { } ratio)
            row.RawWaitCategories = [new WaitCategoryTotal { WaitCategory = 3, WaitCategoryDesc = "Lock", WaitRatio = ratio }];
        return row;
    }

    private static QueryStoreRow Group(int level, params QueryStoreRow[] children) =>
        new(new QueryStorePlan(), level, "group", children.ToList(), new ServerUtcOffset());

    private static void Consolidate(QueryStoreRow root, IReadOnlyDictionary<long, double> planDurationsMs) =>
        typeof(QueryStoreGridControl)
            .GetMethod("ConsolidateWaitProfileUpward", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [root, planDurationsMs]);

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
