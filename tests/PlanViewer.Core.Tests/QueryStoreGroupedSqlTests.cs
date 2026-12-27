using System;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.SqlServer.TransactSql.ScriptDom;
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
        // Module mode applies the Query ID filter too.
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
        };
        var sql = SqlFor(mode, filter);
        foreach (var step in Steps(sql))
        {
            Assert.Contains("AND NOT EXISTS", step);
            Assert.Contains("@filterQueryTextNot", step);
            Assert.Contains("AND ps.plan_id NOT IN (@ignorePlanId0, @ignorePlanId1)", step);
            Assert.Contains("AND q.query_id NOT IN (@ignoreQueryId0)", step);
        }
    }

    /// <summary>A plain search escapes its own wildcards in every step, and the excluded text stays a
    /// pattern (#1018).</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public void PlainTextSearch_IsEscapedInEveryStepAndTheExcludeIsNot(string mode)
    {
        var filter = new QueryStoreFilter
        {
            QueryTextSearch = "50%_off",
            QueryTextSearchIsPlain = true,
            QueryTextSearchNot = "temp[0-9]",
        };
        foreach (var step in Steps(SqlFor(mode, filter)))
        {
            Assert.Contains(@"LIKE @filterQueryText ESCAPE '\')", step);
            Assert.Contains("LIKE @filterQueryTextNot)", step);
        }
    }

    /// <summary>
    /// A threshold is about the group row (#1018): 50 plans of 100 executions are a group of 5,000.
    /// It is a HAVING on the ranking step, and the steps after it keep every plan of a group that passed.
    /// </summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public void Thresholds_AreOnTheGroupAndNotOnItsPlans(string mode)
    {
        var filter = new QueryStoreFilter { MinExecutions = 1000, MinCpuMs = 2, MinDurationMs = 3 };
        var sql = SqlFor(mode, filter);
        var steps = Steps(sql);

        var having = steps[0][steps[0].IndexOf("GROUP BY", StringComparison.Ordinal)..];
        Assert.Contains("HAVING SUM(ps.total_executions) >= @minExecutions", having);
        Assert.Contains("AND SUM(ps.total_cpu_us) >= (@minCpuMs * 1000e0 * SUM(ps.total_executions))", having);
        Assert.Contains("AND SUM(ps.total_duration_us) >= (@minDurationMs * 1000e0 * SUM(ps.total_executions))", having);
        Assert.DoesNotContain("ps.total_executions >= @minExecutions", sql.Replace("SUM(ps.total_executions) >= @minExecutions", ""));

        foreach (var name in new[] { "@minExecutions", "@minCpuMs", "@minDurationMs" })
        {
            Assert.Equal(1, Count(sql, name));
            Assert.DoesNotContain(name, steps[1]);
            Assert.DoesNotContain(name, steps[2]);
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
        Assert.DoesNotContain("HAVING", sql);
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

    /// <summary>
    /// Query Store keeps a plan variant as a query with object_id 0 and puts the module on the parent
    /// query, so every read of a query's object goes through the variant table (#965).
    /// </summary>
    [Theory]
    [InlineData("flat", null)]
    [InlineData("flat", "dbo.p")]
    [InlineData("hash", "dbo.p")]
    [InlineData("module", "dbo.p%")]
    public void ModuleOfAPlanVariant_ComesFromItsParentQuery(string mode, string? module)
    {
        var filter = module == null ? null : new QueryStoreFilter { ModuleName = module };
        var sql = mode switch
        {
            "flat" => QueryStoreService.BuildTopPlansSql(25, "cpu", 24, filter, null, null).Sql,
            "hash" => QueryStoreService.BuildGroupedByQueryHashSql(25, "cpu", filter, null, null).Sql,
            _ => QueryStoreService.BuildGroupedByModuleSql(25, "cpu", filter, null, null).Sql,
        };

        var reads = Regex.Matches(sql, @"\bq\.object_id\b").Count;
        Assert.True(reads > 0);
        Assert.Equal(reads, Regex.Matches(sql, @"ISNULL\(vm\.object_id, q\.object_id\)").Count);
        Assert.Equal(
            Regex.Matches(sql, @"JOIN sys\.query_store_query (AS )?q\b").Count,
            Regex.Matches(sql, @"LEFT JOIN #variant_modules AS vm ON vm\.query_id = q\.query_id").Count);

        /* The view is new in SQL Server 2022: a batch that names it outside dynamic SQL does not
           compile on an older server. */
        var guard = sql.IndexOf("IF OBJECT_ID(N'sys.query_store_query_variant', N'V') IS NOT NULL", StringComparison.Ordinal);
        var dynamic = sql.IndexOf("EXECUTE sys.sp_executesql N'", StringComparison.Ordinal);
        var view = sql.IndexOf("FROM sys.query_store_query_variant", StringComparison.Ordinal);
        Assert.True(guard > 0 && dynamic > guard && view > dynamic);
        Assert.True(sql.IndexOf("END;", view, StringComparison.Ordinal) < sql.IndexOf("#intervals", StringComparison.Ordinal));
    }

    [Fact]
    public void ModuleMode_UsesObjectIdPlaceholderForNullNameInEveryStep()
    {
        var sql = ModuleSql(null);
        const string placeholder = "N'(object_id ' + CAST(ISNULL(vm.object_id, q.object_id) AS nvarchar(20)) + N')'";

        // Every module-name expression carries the placeholder: none is a bare schema + object name.
        var nameCalls = Count(sql, "OBJECT_NAME(ISNULL(vm.object_id, q.object_id))");
        Assert.True(nameCalls > 0);
        Assert.Equal(nameCalls, Count(sql, placeholder));
        Assert.Equal(nameCalls, Count(sql, "ISNULL(OBJECT_SCHEMA_NAME(ISNULL(vm.object_id, q.object_id)) + N'.' + OBJECT_NAME(ISNULL(vm.object_id, q.object_id)),"));

        // Step 1 ranks the module, step 2 joins it to #top_modules and groups on it, step 3 joins it to
        // #qhash_rows and partitions on it: the same text in each, so the NULL group joins to its children.
        var steps = Steps(sql);
        foreach (var step in steps)
            Assert.Contains(placeholder, step);
        Assert.Contains("tm.module_name = CASE WHEN ISNULL(vm.object_id, q.object_id) <> 0", steps[1]);
        Assert.Contains("qhr.module_name = CASE WHEN ISNULL(vm.object_id, q.object_id) <> 0", steps[2]);
    }

    [Fact]
    public void QueryHashMode_KeepsItsModuleNameOutput()
    {
        // The placeholder is for module grouping, where the name is the group key. Query-hash mode shows
        // the module only as a label, so a name that cannot be read is blank there.
        Assert.DoesNotContain("(object_id ", HashSql(null));
    }

    /// <summary>
    /// A child row of a query hash is a plan hash in one module, so its top and bottom plan are taken
    /// within that module. The same statement in two procedures shares both hashes.
    /// </summary>
    [Fact]
    public void QueryHashMode_TakesTheLeavesWithinTheModuleOfTheChildRow()
    {
        var leaves = Steps(HashSql(null))[2];

        Assert.Equal(2, Regex.Matches(leaves,
            @"PARTITION BY q\.query_hash, p\.query_plan_hash,\s+CASE WHEN ISNULL\(vm\.object_id, q\.object_id\) <> 0").Count);
        Assert.Contains("phr.module_name = CASE WHEN ISNULL(vm.object_id, q.object_id) <> 0", leaves);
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
        // A group's average is rounded, so two equal ones stay equal and the key after them settles it.
        var perGroup = $"ROUND(SUM(ps.{column}) / NULLIF(SUM(ps.total_executions), 0), 4)";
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
        var steps = Steps(SqlForMetric(mode, "cpu"));

        foreach (var step in steps)
            Assert.DoesNotContain("NULLIF", step);
        // A total is ranked as it is: only an average is rounded.
        foreach (var step in steps)
            Assert.DoesNotContain("ROUND(", step);
        Assert.Contains("ORDER BY SUM(ps.total_cpu_us) DESC", steps[1]);
    }

    /// <summary>
    /// Exact ties are common, so every order ends in a key: of the group, of the child row, or the
    /// plan id. The bottom plan is the exact reverse of the top one, so two tied plans are both shown.
    /// </summary>
    [Theory]
    [InlineData("hash",
        "metric_value DESC, query_hash",
        "SUM(ps.total_cpu_us) DESC, p.query_plan_hash, <module>",
        "ps.total_cpu_us DESC, ps.plan_id",
        "ps.total_cpu_us ASC, ps.plan_id DESC",
        "r.query_hash, r.plan_hash, r.plan_id",
        "query_hash, total_executions DESC, plan_hash, module_name",
        "g.query_hash")]
    [InlineData("module",
        "metric_value DESC, module_name",
        "SUM(ps.total_cpu_us) DESC, q.query_hash",
        "ps.total_cpu_us DESC, ps.plan_id",
        "ps.total_cpu_us ASC, ps.plan_id DESC",
        "r.module_name, r.query_hash, r.plan_id",
        "module_name, total_executions DESC, query_hash",
        "g.module_name")]
    public void EveryOrderSettlesATie(string mode, params string[] expected)
    {
        var script = QueryStoreTimeWindowTests.Parse(SqlFor(mode, null));

        var orders = Collect<OrderByClause>(script)
            .Select(order => Regex.Replace(
                string.Join(", ", order.OrderByElements.Select(Text)),
                @"CASE WHEN ISNULL\(vm\.object_id, q\.object_id\) <> 0 .*? END", "<module>"))
            .ToArray();

        Assert.Equal(expected, orders);
    }

    /// <summary>The last result set lists the plans the group totals were taken over, under the same
    /// filters.</summary>
    [Theory]
    [InlineData("hash", "#top_hashes")]
    [InlineData("module", "#top_modules")]
    public void TheBatchReturnsThePlansBehindTheShownGroups(string mode, string groups)
    {
        var script = QueryStoreTimeWindowTests.Parse(SqlFor(mode, new QueryStoreFilter { PlanId = 42 }));

        var last = Text(Collect<SelectStatement>(script)[^1]);

        Assert.Contains("FROM #plan_stats AS ps", last);
        Assert.Contains("ps.plan_id", last);
        Assert.Contains($"FROM {groups}", last);
        Assert.Contains("AND ps.plan_id = @filterPlanId", last);
        // Every plan of the group: not the top 5 children, nor the top and bottom leaf.
        Assert.DoesNotContain("TOP (", last);
        Assert.DoesNotContain("rnum", last);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void TheBatchLeavesThePlanListOutWhenItIsNotAskedFor(string mode)
    {
        var with = SqlFor(mode, null);
        var without = mode == "hash"
            ? QueryStoreService.BuildGroupedByQueryHashSql(25, "cpu", null, Start, End, includePlanKeys: false).Sql
            : QueryStoreService.BuildGroupedByModuleSql(25, "cpu", null, Start, End, includePlanKeys: false).Sql;

        Assert.StartsWith(without, with, StringComparison.Ordinal);
        Assert.Contains("(result set 4)", with[without.Length..]);
        var all = Collect<SelectStatement>(QueryStoreTimeWindowTests.Parse(with));
        var rest = Collect<SelectStatement>(QueryStoreTimeWindowTests.Parse(without));
        Assert.Equal(all.Count - 1, rest.Count);
    }

    /// <summary>The batch without the list has no fourth result set, and the reader is content.</summary>
    [Fact]
    public async Task ABatchWithNoPlanListReadsAsAnEmptyOne()
    {
        using var third = new DataTable();
        third.Columns.Add("module_name", typeof(string));
        await using var reader = third.CreateDataReader();
        var result = new QueryStoreGroupedResult();

        await QueryStoreService.ReadPlanKeysAsync(reader, result, TestContext.Current.CancellationToken);

        Assert.Empty(result.PlanKeys);
    }

    /// <summary>The caller says whether the module columns are there, not the number of columns.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheGroupRowsReadTheModuleColumnsOnlyWhenAskedTo(bool withModules)
    {
        using var set = new DataSet();
        set.Tables.Add(new DataTable("second"));
        var third = set.Tables.Add("third");
        third.Columns.Add("key", typeof(string));
        for (var i = 1; i <= 7; i++)
            third.Columns.Add($"total{i}", typeof(long));
        third.Columns.Add("last", typeof(DateTimeOffset));
        third.Columns.Add("type", typeof(string));
        third.Columns.Add("extra1", typeof(int));
        third.Columns.Add("extra2", typeof(int));
        third.Rows.Add("k", 1L, 2L, 3L, 4L, 5L, 6L, 7L, DateTimeOffset.UtcNow, "Regular", 3, 1);
        await using var reader = set.CreateDataReader();
        var result = new QueryStoreGroupedResult();

        await QueryStoreService.ReadGroupRowsAsync(
            reader, result, withModules, (r, key) => r.ModuleName = key, TestContext.Current.CancellationToken);

        var row = Assert.Single(result.GroupRows);
        Assert.Equal(("k", 7L), (row.ModuleName, row.CountExecutions));
        var unread = new QueryStoreGroupedPlanRow();
        Assert.Equal(withModules ? 3 : unread.ModuleCount, row.ModuleCount);
        Assert.Equal(withModules || unread.CoversAdHoc, row.CoversAdHoc);
    }

    private sealed class Collector<T> : TSqlFragmentVisitor where T : TSqlFragment
    {
        public readonly List<T> Found = new();

        public override void Visit(TSqlFragment fragment)
        {
            if (fragment is T found)
                Found.Add(found);
        }
    }

    private static List<T> Collect<T>(TSqlFragment fragment) where T : TSqlFragment
    {
        var collector = new Collector<T>();
        fragment.Accept(collector);
        return collector.Found;
    }

    /// <summary>The fragment's text, with every run of white space as one space.</summary>
    private static string Text(TSqlFragment fragment) => Regex.Replace(
        string.Concat(fragment.ScriptTokenStream
            .Skip(fragment.FirstTokenIndex)
            .Take(fragment.LastTokenIndex - fragment.FirstTokenIndex + 1)
            .Select(token => token.Text)),
        @"\s+", " ");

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
