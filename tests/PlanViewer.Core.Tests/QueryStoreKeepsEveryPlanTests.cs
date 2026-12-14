using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

// Locks in QueryStoreService.KeepsEveryPlan: the one decision behind "one plan per query" in the
// Query Store top-plans fetch (the grid with no grouping, the MCP tool and the CLI). A filter that
// names queries or plans by id shows every plan of them; anything else keeps the top plan only.
public class QueryStoreKeepsEveryPlanTests
{
    [Fact]
    public void NoFilter_KeepsOnePlanPerQuery()
    {
        Assert.False(QueryStoreService.KeepsEveryPlan(null));
        Assert.False(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter()));
    }

    [Fact]
    public void AQueryId_KeepsEveryPlanOfThatQuery()
    {
        Assert.True(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter { QueryId = 42 }));
    }

    [Fact]
    public void AQueryIdList_KeepsEveryPlanOfThoseQueries()
    {
        Assert.True(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter { IncludeQueryIds = [42, 43] }));
    }

    [Fact]
    public void APlanIdOrAPlanIdList_KeepsEachPlanNamed()
    {
        Assert.True(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter { PlanId = 7 }));
        Assert.True(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter { IncludePlanIds = [7, 8] }));
    }

    [Fact]
    public void AnEmptyIdList_IsNoFilter()
    {
        Assert.False(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter { IncludeQueryIds = [] }));
        Assert.False(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter { IncludePlanIds = [] }));
    }

    [Fact]
    public void FiltersThatDoNotNameAnId_KeepOnePlanPerQuery()
    {
        // The exclude lists narrow the list; they do not name what to show.
        Assert.False(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter { IgnoreQueryIds = [42] }));
        Assert.False(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter { IgnorePlanIds = [7] }));
        Assert.False(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter { QueryHash = "0x1234567890ABCDEF" }));
        Assert.False(QueryStoreService.KeepsEveryPlan(new QueryStoreFilter { QueryTextSearch = "Users" }));
    }
}
