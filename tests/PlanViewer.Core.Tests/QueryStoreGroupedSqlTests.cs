using System;
using System.Linq;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

// The grouped Query Store fetches rank the top groups in step 1, then re-read the plan rows of
// those groups in step 2 (children and group totals) and step 3 (leaf plans). A filter must act in
// all three steps, or an excluded plan comes back as a child row and counts in a group total.
// These tests assert on the generated T-SQL text of each step.
public class QueryStoreGroupedSqlTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    private static string HashSql(QueryStoreFilter? filter) =>
        QueryStoreService.BuildGroupedByQueryHashSql(25, "cpu", filter, Start, End).Sql;

    private static string ModuleSql(QueryStoreFilter? filter) =>
        QueryStoreService.BuildGroupedByModuleSql(25, "cpu", filter, Start, End).Sql;

    /// <summary>Returns the text of step 1, 2 and 3 (step 3 runs to the end of the batch).</summary>
    private static string[] Steps(string sql)
    {
        var s1 = sql.IndexOf("/* Step 1:", StringComparison.Ordinal);
        var s2 = sql.IndexOf("/* Step 2:", StringComparison.Ordinal);
        var s3 = sql.IndexOf("/* Step 3:", StringComparison.Ordinal);
        Assert.True(s1 > 0 && s2 > s1 && s3 > s2, "step markers not found in order");
        return [sql[s1..s2], sql[s2..s3], sql[s3..]];
    }

    private static int Count(string text, string needle)
    {
        var n = 0;
        var i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            n++;
            i += needle.Length;
        }
        return n;
    }

    public static TheoryData<string> Modes => new() { "hash", "module" };

    private static string SqlFor(string mode, QueryStoreFilter? filter) =>
        mode == "hash" ? HashSql(filter) : ModuleSql(filter);

    [Theory]
    [MemberData(nameof(Modes))]
    public void PlanIdFilter_IsInEveryStep(string mode)
    {
        var sql = SqlFor(mode, new QueryStoreFilter { PlanId = 42 });
        foreach (var step in Steps(sql))
            Assert.Contains("AND ps.plan_id = @filterPlanId", step);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void PlanHashFilter_IsInEveryStep(string mode)
    {
        var sql = SqlFor(mode, new QueryStoreFilter { QueryPlanHash = "0xABCDEF0123456789" });
        foreach (var step in Steps(sql))
            Assert.Contains("AND p.query_plan_hash = CONVERT(binary(8), @filterPlanHash, 1)", step);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void QueryIdFilter_IsInEveryStep(string mode)
    {
        // Module mode used to ignore the Query ID filter altogether.
        var sql = SqlFor(mode, new QueryStoreFilter { QueryId = 7 });
        foreach (var step in Steps(sql))
            Assert.Contains("AND q.query_id = @filterQueryId", step);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void TextExcludeAndIgnoreLists_AreInEveryStep(string mode)
    {
        var filter = new QueryStoreFilter
        {
            QueryTextSearchNot = "noise",
            IgnorePlanIds = [5, 6],
            IgnoreQueryIds = [9],
            MinExecutions = 3,
        };
        var sql = SqlFor(mode, filter);
        foreach (var step in Steps(sql))
        {
            Assert.Contains("AND NOT EXISTS", step);
            Assert.Contains("@filterQueryTextNot", step);
            Assert.Contains("AND ps.plan_id NOT IN (@ignorePlanId0, @ignorePlanId1)", step);
            Assert.Contains("AND q.query_id NOT IN (@ignoreQueryId0)", step);
            Assert.Contains("AND ps.total_executions >= @minExecutions", step);
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Parameters_AreAddedOnceEach(string mode)
    {
        var filter = new QueryStoreFilter { PlanId = 42, QueryPlanHash = "0xABCDEF0123456789", QueryId = 7 };
        var parameters = mode == "hash"
            ? QueryStoreService.BuildGroupedByQueryHashSql(25, "cpu", filter, Start, End).Parameters
            : QueryStoreService.BuildGroupedByModuleSql(25, "cpu", filter, Start, End).Parameters;
        var names = parameters.Select(p => p.ParameterName).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.Contains("@filterPlanId", names);
        Assert.Contains("@filterPlanHash", names);
        Assert.Contains("@filterQueryId", names);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void NoFilter_AddsNoFilterPredicates(string mode)
    {
        var sql = SqlFor(mode, null);
        Assert.DoesNotContain("@filterPlanId", sql);
        Assert.DoesNotContain("@filterPlanHash", sql);
        Assert.DoesNotContain("@filterQueryId", sql);
        Assert.DoesNotContain("@filterQueryTextNot", sql);
    }

    [Fact]
    public void ExecutionTypeFilter_StaysInTheStatsFillOnly()
    {
        var filter = new QueryStoreFilter { ExecutionTypeDescs = ["Aborted"] };
        foreach (var sql in new[] { HashSql(filter), ModuleSql(filter) })
        {
            Assert.Equal(1, Count(sql, "rs.execution_type_desc IN (@executionType0)"));
            foreach (var step in Steps(sql))
                Assert.DoesNotContain("@executionType0", step);
        }
    }

    [Fact]
    public void ModuleMode_UsesObjectIdPlaceholderForNullNameInEveryStep()
    {
        var sql = ModuleSql(null);
        const string placeholder = "N'(object_id ' + CAST(q.object_id AS nvarchar(20)) + N')'";

        // Every module-name expression carries the placeholder: none is a bare schema + object name.
        var nameCalls = Count(sql, "OBJECT_NAME(q.object_id)");
        Assert.True(nameCalls > 0);
        Assert.Equal(nameCalls, Count(sql, placeholder));
        Assert.Equal(nameCalls, Count(sql, "ISNULL(OBJECT_SCHEMA_NAME(q.object_id) + N'.' + OBJECT_NAME(q.object_id),"));

        // Step 1 ranks the module, step 2 joins it to #top_modules and groups on it, step 3 joins it to
        // #qhash_rows and partitions on it: the same text in each, so the NULL group joins to its children.
        var steps = Steps(sql);
        foreach (var step in steps)
            Assert.Contains(placeholder, step);
        Assert.Contains("tm.module_name = CASE WHEN q.object_id <> 0", steps[1]);
        Assert.Contains("qhr.module_name = CASE WHEN q.object_id <> 0", steps[2]);
    }

    [Fact]
    public void QueryHashMode_KeepsItsModuleNameOutput()
    {
        // The placeholder is for module grouping, where the name is the group key. Query-hash mode shows
        // the module only as a label, and a blank is what it showed before.
        Assert.DoesNotContain("(object_id ", HashSql(null));
    }

    public static TheoryData<string, string, string> AvgMetrics()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var mode in new[] { "hash", "module" })
        {
            data.Add(mode, "avg-cpu", "total_cpu_us");
            data.Add(mode, "avg-duration", "total_duration_us");
            data.Add(mode, "avg-reads", "total_reads");
            data.Add(mode, "avg-writes", "total_writes");
            data.Add(mode, "avg-physical-reads", "total_physical_reads");
            data.Add(mode, "avg-memory", "total_memory_pages");
        }
        return data;
    }

    private static string SqlForMetric(string mode, string orderBy) => mode == "hash"
        ? QueryStoreService.BuildGroupedByQueryHashSql(25, orderBy, null, Start, End).Sql
        : QueryStoreService.BuildGroupedByModuleSql(25, orderBy, null, Start, End).Sql;

    [Theory]
    [MemberData(nameof(AvgMetrics))]
    public void AvgMetric_RanksGroupsChildrenAndLeavesPerExecution(string mode, string orderBy, string column)
    {
        var steps = Steps(SqlForMetric(mode, orderBy));
        var perGroup = $"SUM(ps.{column}) / NULLIF(SUM(ps.total_executions), 0)";
        var perPlan = $"ps.{column} / NULLIF(ps.total_executions, 0)";

        // Step 1 picks the top groups, step 2 their top 5 children, step 3 the leaf plans.
        Assert.Contains(perGroup, steps[0]);
        Assert.Contains($"ORDER BY {perGroup} DESC", steps[1]);
        Assert.Contains($"ORDER BY {perPlan} DESC", steps[2]);
        Assert.Contains($"ORDER BY {perPlan} ASC", steps[2]);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void TotalMetric_RanksOnTheTotal(string mode)
    {
        var sql = SqlForMetric(mode, "cpu");

        Assert.DoesNotContain("NULLIF", sql);
        Assert.Contains("ORDER BY SUM(ps.total_cpu_us) DESC", Steps(sql)[1]);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GroupExecutionType_IsTheLatestPlansType_NotAlphabeticalMax(string mode)
    {
        var sql = SqlFor(mode, null);
        Assert.DoesNotContain("MAX(ps.execution_type_desc)", sql);

        // Step 2 sorts on the last execution time and reads the type behind it, as the #plan_stats fill does.
        var step2 = Steps(sql)[1];
        Assert.Contains("CONVERT(char(27), CAST(ps.last_execution_time AS datetime2(7)), 121)", step2);
        Assert.Contains("CAST(ISNULL(ps.execution_type_desc, '') AS char(60))", step2);
    }
}
