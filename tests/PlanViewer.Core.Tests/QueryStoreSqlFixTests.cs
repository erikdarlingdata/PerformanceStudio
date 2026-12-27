using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

// Pins the shape of the Query Store queries and the overview state mapping. The queries run
// against a live server, so the seam is the generated SQL text.
public class QueryStoreSqlFixTests
{
    private static string Flatten(string sql) => Regex.Replace(sql, @"\s+", " ");

    // ── History: total memory and execution type ─────────────────────────────

    [Fact]
    public void History_TotalMemory_IsConvertedFromPagesToMb()
    {
        var sql = Flatten(QueryStoreService.BuildAggregateHistorySql(""));

        // The total column: the sum of pages times 8 / 1024 (8 KB pages to MB), with no division
        // by the execution count in between. The average column keeps its own conversion.
        var totals = Regex.Matches(
            sql, @"SUM\(rs\.avg_query_max_used_memory \* rs\.count_executions\) \* 8\.0 / 1024\.0,");
        Assert.Single(totals);

        // No bare sum of pages left as a select column.
        Assert.DoesNotMatch(
            @"SUM\(rs\.avg_query_max_used_memory \* rs\.count_executions\),", sql);
    }

    [Fact]
    public void History_ExecutionType_ComesFromTheLatestRow_NotAlphabeticalMax()
    {
        var sql = Flatten(QueryStoreService.BuildAggregateHistorySql(""));

        Assert.DoesNotContain("MAX(rs.execution_type_desc)", sql);
        Assert.Contains("CAST(rs.last_execution_time AS datetime2(7))", sql);
        Assert.Contains("CAST(ISNULL(rs.execution_type_desc, '') AS char(60))", sql);
    }

    [Fact]
    public void History_TimeFilter_IsStillSubstituted()
    {
        var sql = QueryStoreService.BuildAggregateHistorySql("AND rsi.start_time >= @rangeStart");
        Assert.Contains("AND rsi.start_time >= @rangeStart", sql);
    }

    // ── Per-plan wait ratio ──────────────────────────────────────────────────

    [Fact]
    public void PlanWaitRatio_DurationDenominator_IsMillisecondsFromOneDerivedTable()
    {
        var sql = Flatten(QueryStoreService.BuildPlanWaitStatsSql(filterByPlanIds: false));

        // avg_duration is in microseconds, the wait time in milliseconds.
        Assert.Contains("SUM(rs.avg_duration * rs.count_executions) / 1000.0", sql);

        // One denominator per plan: the wait sum is divided by the derived table's figure.
        Assert.Contains("total_wait_ms = SUM(ws.total_query_wait_time_ms)", sql);
        Assert.Contains("1.0 * w.total_wait_ms / d.total_duration_ms", sql);
        Assert.Contains("GROUP BY rs.plan_id", sql);
        Assert.Contains("GROUP BY ws.plan_id, ws.wait_category, ws.wait_category_desc )", sql);

        // The wait rows are not joined to runtime stats directly, so a plan's regular and
        // aborted rows in one interval cannot multiply the wait rows.
        Assert.DoesNotContain("JOIN sys.query_store_runtime_stats rs ON", sql);
        Assert.Single(Regex.Matches(sql, @"rs\.avg_duration"));
    }

    [Fact]
    public void PlanWaitRatio_ReturnsTheDurationOfAPlanThatNeverWaited()
    {
        var sql = Flatten(QueryStoreService.BuildPlanWaitStatsSql(filterByPlanIds: false, includeDurations: true));

        // The durations drive the join, so a plan without wait rows keeps its row.
        Assert.Matches(@"GROUP BY rs\.plan_id \) d /\*.*?\*/ LEFT JOIN \(", sql);
        Assert.Contains("SELECT d.plan_id,", sql);
    }

    /// <summary>A caller that does not ask for durations has no use for a plan that never waited.</summary>
    [Theory]
    [InlineData(false, QualifiedJoinType.Inner)]
    [InlineData(true, QualifiedJoinType.LeftOuter)]
    public void PlanWaitRatio_ReturnsAPlanThatNeverWaitedOnlyWhenDurationsAreAsked(
        bool includeDurations, QualifiedJoinType expected)
    {
        var script = QueryStoreTimeWindowTests.Parse(
            QueryStoreService.BuildPlanWaitStatsSql(filterByPlanIds: false, includeDurations));
        var finder = new DurationToWaitJoin();
        script.Accept(finder);

        Assert.Equal(expected, Assert.Single(finder.Found).QualifiedJoinType);
    }

    /// <summary>The join of the duration table to the wait table: both of its sides are derived tables.</summary>
    private sealed class DurationToWaitJoin : TSqlFragmentVisitor
    {
        public readonly List<QualifiedJoin> Found = new();

        public override void Visit(QualifiedJoin join)
        {
            if (join.FirstTableReference is QueryDerivedTable && join.SecondTableReference is QueryDerivedTable)
                Found.Add(join);
        }
    }

    [Fact]
    public void PlanWaitRatio_DerivedTable_UsesTheSameExecutionTypeAndRangeAsTheWaitRows()
    {
        var sql = Flatten(QueryStoreService.BuildPlanWaitStatsSql(filterByPlanIds: false, executionTypeCount: 2));

        Assert.Contains("AND rs.execution_type_desc IN (@executionType0, @executionType1)", sql);
        Assert.Contains("AND ws.execution_type_desc IN (@executionType0, @executionType1)", sql);
        Assert.Contains("rsi2.end_time > @start AND rsi2.start_time < @end", sql);
        Assert.Contains("rsi.end_time > @start AND rsi.start_time < @end", sql);
        Assert.Contains(QueryStoreService.WaitCategoryExclusion, sql);
    }

    [Fact]
    public void PlanWaitRatio_PlanIdFilter_AppliesToBothSides_OnlyWhenAsked()
    {
        var without = QueryStoreService.BuildPlanWaitStatsSql(filterByPlanIds: false);
        Assert.DoesNotContain("#plan_ids", without);

        var with = QueryStoreService.BuildPlanWaitStatsSql(filterByPlanIds: true);
        Assert.Contains("pid.plan_id = ws.plan_id", with);
        Assert.Contains("pid.plan_id = rs.plan_id", with);
    }

    // ── Overview waits ───────────────────────────────────────────────────────

    [Fact]
    public void OverviewWaitAmount_ExcludesIdleAndUserWait_LikeTheWaitRibbon()
    {
        Assert.Contains("NOT IN (11, 18)", QueryStoreService.WaitCategoryExclusion);
        Assert.Contains(QueryStoreService.WaitCategoryExclusion, QueryStoreOverviewService.DatabaseWaitAmountSql);
    }

    // ── Overview states ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("READ_WRITE", false, false, QueryStoreState.ReadWrite)]
    [InlineData("READ_ONLY", false, false, QueryStoreState.ReadOnly)]
    // A read-only database (SET READ_ONLY) reports READ_ONLY and its data reads.
    [InlineData("READ_ONLY", true, true, QueryStoreState.ReadOnly)]
    // Secondary-replica capture is a state of its own, not "Off".
    [InlineData("READ_CAPTURE_SECONDARY", true, true, QueryStoreState.ReadCaptureSecondary)]
    // Read-only replica: local state OFF, primary's data replicated (#378).
    [InlineData("OFF", true, true, QueryStoreState.ReadOnlyReplica)]
    // Read-only replica with no data yet, or a writable database that is off: nothing to read.
    [InlineData("OFF", true, false, QueryStoreState.Off)]
    [InlineData("OFF", false, false, QueryStoreState.Off)]
    [InlineData("OFF", false, true, QueryStoreState.Off)]
    [InlineData("ERROR", false, false, QueryStoreState.Off)]
    [InlineData(null, false, false, QueryStoreState.Off)]
    public void MapQueryStoreState_GatesOnReadableData(
        string? state, bool readOnlyReplica, bool hasData, QueryStoreState expected)
    {
        Assert.Equal(expected, QueryStoreOverviewService.MapQueryStoreState(state, readOnlyReplica, hasData));
    }

    [Fact]
    public void HasReadableData_IsTrueForEveryStateButOffAndError()
    {
        Assert.True(QueryStoreState.ReadWrite.HasReadableData());
        Assert.True(QueryStoreState.ReadOnly.HasReadableData());
        Assert.True(QueryStoreState.ReadCaptureSecondary.HasReadableData());
        Assert.True(QueryStoreState.ReadOnlyReplica.HasReadableData());
        Assert.False(QueryStoreState.Off.HasReadableData());
        Assert.False(QueryStoreState.Error.HasReadableData());
    }

    // ── Plan by hash ─────────────────────────────────────────────────────────

    [Fact]
    public void PlanByHash_WithQueryHash_PinsTheQuery()
    {
        var sql = QueryStoreService.BuildPlanByHashSql(oldest: true, filterByQueryHash: true);

        Assert.Contains("q.query_hash = CONVERT(binary(8), @queryHash, 1)", sql);
        Assert.Contains("p.query_plan_hash = CONVERT(binary(8), @planHash, 1)", sql);
        Assert.EndsWith("ORDER BY p.plan_id ASC;", sql);
    }

    [Fact]
    public void PlanByHash_WithoutQueryHash_KeepsThePlanHashOnlyLookup()
    {
        var sql = QueryStoreService.BuildPlanByHashSql(oldest: false, filterByQueryHash: false);

        Assert.DoesNotContain("@queryHash", sql);
        Assert.EndsWith("ORDER BY p.plan_id DESC;", sql);
    }
}
