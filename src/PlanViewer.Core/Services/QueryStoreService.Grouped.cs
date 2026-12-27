using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

public static partial class QueryStoreService
{
    // The object a query belongs to. Query Store keeps each plan variant (SQL Server 2022 and later)
    // as a query of its own with object_id 0, and the module is on the parent query. Every read of a
    // query's object goes through this expression, with the join below after the join to
    // sys.query_store_query AS q.
    private const string QueryObjectIdSql = "ISNULL(vm.object_id, q.object_id)";

    private const string VariantModuleJoinSql = "LEFT JOIN #variant_modules AS vm ON vm.query_id = q.query_id";

    // Fills #variant_modules at the start of a batch: each variant query with the object of its parent.
    // The view does not exist before SQL Server 2022, where a direct reference does not compile, so the
    // read goes through sp_executesql and the table stays empty. A variant can be listed once for each
    // dispatcher plan, hence the GROUP BY.
    private const string VariantModulesSql = @"/* Plan variants take the module of their parent query */
DROP TABLE IF EXISTS #variant_modules;
CREATE TABLE #variant_modules (query_id bigint NOT NULL PRIMARY KEY CLUSTERED, object_id bigint NOT NULL);
IF OBJECT_ID(N'sys.query_store_query_variant', N'V') IS NOT NULL
BEGIN
    EXECUTE sys.sp_executesql N'
INSERT INTO #variant_modules (query_id, object_id)
SELECT
    v.query_variant_query_id,
    MAX(pq.object_id)
FROM sys.query_store_query_variant AS v
JOIN sys.query_store_query AS pq
  ON pq.query_id = v.parent_query_id
WHERE pq.object_id <> 0
GROUP BY
    v.query_variant_query_id
OPTION (RECOMPILE);';
END;";

    // Module name for the module-mode steps. A NULL name (a dropped procedure, or a login that may not
    // see the object) gets a placeholder built from the object id: a NULL group takes a top-N slot and
    // then never joins to its children, because NULL = NULL is never true. The same text is used in
    // every step, so the name is stable and each dropped object stays its own group.
    private const string ModuleNameSql = $@"CASE WHEN {QueryObjectIdSql} <> 0
         THEN ISNULL(OBJECT_SCHEMA_NAME({QueryObjectIdSql}) + N'.' + OBJECT_NAME({QueryObjectIdSql}),
                     N'(object_id ' + CAST({QueryObjectIdSql} AS nvarchar(20)) + N')')
         ELSE N'' END";

    // Module name for the query-hash steps, where it is only a label and part of the child row's key.
    // A NULL name reads as blank here, the same as an ad hoc query, so the child rows and the plans
    // listed for them match.
    private const string ModuleLabelSql = $@"CASE WHEN {QueryObjectIdSql} <> 0
             THEN ISNULL(OBJECT_SCHEMA_NAME({QueryObjectIdSql}) + N'.' + OBJECT_NAME({QueryObjectIdSql}), N'')
             ELSE N'' END";

    // Execution type of a group: the type of the plan that ran last. MAX over the type name is biased
    // toward 'Regular' ('Regular' sorts above 'Exception' and 'Aborted'), so any Regular row would win.
    // Same approach as the #plan_stats fill: sort on the last execution time, then read the type behind it.
    private const string LatestExecutionTypeSql = @"RTRIM(CAST(SUBSTRING(MAX(
            CONVERT(char(27), CAST(ps.last_execution_time AS datetime2(7)), 121)
            + CAST(ISNULL(ps.execution_type_desc, '') AS char(60))
        ), 28, 60) AS nvarchar(60)))";

    // What a grouped fetch ranks on, for a group (over its #plan_stats rows) and for one plan. An
    // avg- metric is the total divided by the executions, as the flat view ranks it. A group's average
    // is rounded: it comes from float sums, whose last bit depends on the order the engine adds in, and
    // two equal averages must stay equal for the key after them to settle the order. Four decimals of a
    // microsecond, a read or a page are far below what the grid shows.
    private static (string Group, string Plan) GroupRankSql(string orderBy)
    {
        var (col, perExecution) = ResolveGroupMetric(orderBy);
        return perExecution
            ? ($"ROUND(SUM(ps.{col}) / NULLIF(SUM(ps.total_executions), 0), 4)", $"ps.{col} / NULLIF(ps.total_executions, 0)")
            : ($"SUM(ps.{col})", $"ps.{col}");
    }

    // The totals of each group over every plan that passed the filters. Step 1 computes them, before
    // the top 5 cut of step 2, and the group row shows them.
    private const string GroupTotalsSql = @"total_cpu_us = SUM(ps.total_cpu_us),
        total_duration_us = SUM(ps.total_duration_us),
        total_reads = SUM(ps.total_reads),
        total_writes = SUM(ps.total_writes),
        total_physical_reads = SUM(ps.total_physical_reads),
        total_memory_pages = SUM(ps.total_memory_pages),
        total_executions = SUM(ps.total_executions),
        last_execution_time = MAX(ps.last_execution_time)";

    // The columns of the group result set after its key, in the order ReadGroupRowsAsync reads them.
    private const string GroupRowColumnsSql = @"total_cpu_us = CAST(g.total_cpu_us AS bigint),
    total_duration_us = CAST(g.total_duration_us AS bigint),
    total_reads = CAST(g.total_reads AS bigint),
    total_writes = CAST(g.total_writes AS bigint),
    total_physical_reads = CAST(g.total_physical_reads AS bigint),
    total_memory_pages = CAST(g.total_memory_pages AS bigint),
    g.total_executions,
    g.last_execution_time,
    g.execution_type_desc";

    /// <summary>
    /// Reads the fourth result set of a grouped batch: the plans behind the shown groups. A batch that
    /// did not ask for them has no such set, and the list stays empty.
    /// </summary>
    internal static async Task ReadPlanKeysAsync(
        DbDataReader reader, QueryStoreGroupedResult result, CancellationToken ct)
    {
        if (!await reader.NextResultAsync(ct))
            return;

        while (await reader.ReadAsync(ct))
        {
            result.PlanKeys.Add(new QueryStoreGroupedPlanKey(
                reader.IsDBNull(0) ? "" : reader.GetString(0),
                reader.IsDBNull(1) ? "" : reader.GetString(1),
                reader.IsDBNull(2) ? "" : reader.GetString(2),
                reader.GetInt64(3)));
        }
    }

    /// <summary>Reads the group result set, the third of a grouped batch.</summary>
    /// <param name="withModules">Two more columns follow, for the modules a query hash covers.</param>
    internal static async Task ReadGroupRowsAsync(
        DbDataReader reader, QueryStoreGroupedResult result, bool withModules,
        Action<QueryStoreGroupedPlanRow, string> setKey, CancellationToken ct)
    {
        if (!await reader.NextResultAsync(ct))
            return;

        while (await reader.ReadAsync(ct))
        {
            var row = new QueryStoreGroupedPlanRow
            {
                TotalCpuTimeUs = reader.GetInt64(1),
                TotalDurationUs = reader.GetInt64(2),
                TotalLogicalIoReads = reader.GetInt64(3),
                TotalLogicalIoWrites = reader.GetInt64(4),
                TotalPhysicalIoReads = reader.GetInt64(5),
                TotalMemoryGrantPages = reader.GetInt64(6),
                CountExecutions = reader.GetInt64(7),
                LastExecutedUtc = ((DateTimeOffset)reader.GetValue(8)).UtcDateTime,
                ExecutionTypeDesc = reader.IsDBNull(9) ? "" : reader.GetString(9),
            };
            if (withModules)
            {
                row.ModuleCount = reader.GetInt32(10);
                row.CoversAdHoc = reader.GetInt32(11) == 1;
            }
            setKey(row, reader.IsDBNull(0) ? "" : reader.GetString(0));
            result.GroupRows.Add(row);
        }
    }

    /// <summary>
    /// Fetches grouped-by-QueryHash results.
    /// Step 1: Top X query hashes by metric.
    /// Step 2: Top 5 plan hashes per query hash with metrics.
    /// Step 3: Top and bottom QueryId/PlanId per query_hash/plan_hash.
    /// Final : Fetch Query Text and Plan XML for the identified QueryId/PlanId.
    /// Returns group (query_hash totals), intermediate (plan_hash level) and leaf (query_id/plan_id level) rows.
    /// </summary>
    public static async Task<QueryStoreGroupedResult> FetchGroupedByQueryHashAsync(
        string connectionString, int topN = 25, string orderBy = "cpu",
        QueryStoreFilter? filter = null, CancellationToken ct = default,
        DateTime? startUtc = null, DateTime? endUtc = null, bool includePlanKeys = true)
    {
        var (sql, parameters) = BuildGroupedByQueryHashSql(
            topN, orderBy, filter, startUtc, endUtc, includePlanKeys);

        var result = new QueryStoreGroupedResult();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        foreach (var p in parameters) cmd.Parameters.Add(p);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        // Result set 1: Leaf rows (top/bottom per query_hash/plan_hash)
        while (await reader.ReadAsync(ct))
        {
            result.LeafRows.Add(new QueryStoreGroupedPlanRow
            {
                QueryHash = reader.IsDBNull(0) ? "" : reader.GetString(0),
                QueryPlanHash = reader.IsDBNull(1) ? "" : reader.GetString(1),
                QueryId = reader.GetInt64(2),
                PlanId = reader.GetInt64(3),
                QueryText = reader.IsDBNull(4) ? "" : reader.GetString(4),
                PlanXml = reader.IsDBNull(5) ? "" : reader.GetString(5),
                ModuleName = reader.IsDBNull(6) ? "" : reader.GetString(6),
                TotalCpuTimeUs = reader.GetInt64(7),
                TotalDurationUs = reader.GetInt64(8),
                TotalLogicalIoReads = reader.GetInt64(9),
                TotalLogicalIoWrites = reader.GetInt64(10),
                TotalPhysicalIoReads = reader.GetInt64(11),
                TotalMemoryGrantPages = reader.GetInt64(12),
                CountExecutions = reader.GetInt64(13),
                LastExecutedUtc = ((DateTimeOffset)reader.GetValue(14)).UtcDateTime,
                IsTopRepresentative = reader.GetInt32(15) == 1,
                ExecutionTypeDesc = reader.IsDBNull(16) ? "" : reader.GetString(16),
            });
        }

        // Result set 2: Intermediate rows (plan_hash level aggregated)
        if (await reader.NextResultAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                result.IntermediateRows.Add(new QueryStoreGroupedPlanRow
                {
                    QueryHash = reader.IsDBNull(0) ? "" : reader.GetString(0),
                    QueryPlanHash = reader.IsDBNull(1) ? "" : reader.GetString(1),
                    ModuleName = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    TotalCpuTimeUs = reader.GetInt64(3),
                    TotalDurationUs = reader.GetInt64(4),
                    TotalLogicalIoReads = reader.GetInt64(5),
                    TotalLogicalIoWrites = reader.GetInt64(6),
                    TotalPhysicalIoReads = reader.GetInt64(7),
                    TotalMemoryGrantPages = reader.GetInt64(8),
                    CountExecutions = reader.GetInt64(9),
                    LastExecutedUtc = ((DateTimeOffset)reader.GetValue(10)).UtcDateTime,
                    ExecutionTypeDesc = reader.IsDBNull(11) ? "" : reader.GetString(11),
                    GroupChildCount = reader.GetInt64(12),
                    PlanCount = reader.GetInt64(13),
                });
            }
        }

        // Result set 3: Group rows (query_hash totals)
        await ReadGroupRowsAsync(reader, result, withModules: true, (row, key) => row.QueryHash = key, ct);

        // Result set 4: the plans behind the group rows
        await ReadPlanKeysAsync(reader, result, ct);

        return result;
    }

    /// <summary>Adds the condition of one number filter on <paramref name="expression"/>, which is in
    /// the unit the grid shows.</summary>
    private static void AddNumberFilter(
        List<string> clauses, List<SqlParameter> parameters, QueryStoreNumberFilter? filter,
        string expression, string name, string prefix)
    {
        if (filter == null)
            return;

        var ends = new List<string>();
        if (filter.Low is { } low)
        {
            ends.Add($"{expression} {(filter.LowOpen ? ">" : ">=")} @{name}Low");
            parameters.Add(new SqlParameter($"@{name}Low", low));
        }
        if (filter.High is { } high)
        {
            ends.Add($"{expression} {(filter.HighOpen ? "<" : "<=")} @{name}High");
            parameters.Add(new SqlParameter($"@{name}High", high));
        }
        if (ends.Count > 0)
            clauses.Add($"{prefix}{(filter.Outside ? "NOT " : "")}({string.Join(" AND ", ends)})");
    }

    /// <summary>
    /// Builds the filter predicates shared by both grouped fetches. The aliases are the ones every
    /// ranking step uses: ps (#plan_stats), p (sys.query_store_plan), q (sys.query_store_query) and,
    /// for the module, vm (#variant_modules).
    /// The same text goes in the WHERE of every step (rank, children, leaves), so a filtered-out
    /// plan is neither ranked nor shown nor counted in a group total. The execution-type clause is
    /// separate: it applies when #plan_stats is filled, so it already covers every step.
    /// <para>The thresholds (executions, average CPU, average duration) are about the group row, so
    /// they are a HAVING on the ranking step only. A group of many small plans passes on its total,
    /// and a group that passes keeps all of its plans.</para>
    /// </summary>
    private static (string FilterSql, string HavingSql, string ExecutionTypeClause) BuildGroupedFilterSql(
        QueryStoreFilter? filter, List<SqlParameter> parameters)
    {
        // Filter clauses
        var filterClauses = new List<string>();
        if (filter?.QueryId != null)
        {
            filterClauses.Add("AND q.query_id = @filterQueryId");
            parameters.Add(new SqlParameter("@filterQueryId", filter.QueryId.Value));
        }
        if (!string.IsNullOrWhiteSpace(filter?.QueryHash))
        {
            filterClauses.Add("AND q.query_hash = CONVERT(binary(8), @filterQueryHash, 1)");
            parameters.Add(new SqlParameter("@filterQueryHash", filter.QueryHash.Trim()));
        }
        if (filter?.PlanId != null)
        {
            filterClauses.Add("AND ps.plan_id = @filterPlanId");
            parameters.Add(new SqlParameter("@filterPlanId", filter.PlanId.Value));
        }
        if (!string.IsNullOrWhiteSpace(filter?.QueryPlanHash))
        {
            filterClauses.Add("AND p.query_plan_hash = CONVERT(binary(8), @filterPlanHash, 1)");
            parameters.Add(new SqlParameter("@filterPlanHash", filter.QueryPlanHash.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(filter?.ModuleName))
        {
            var moduleVal = filter.ModuleName.Trim();
            if (!filter.ModuleNameIsExact && moduleVal.Contains('%'))
                filterClauses.Add($"AND OBJECT_SCHEMA_NAME({QueryObjectIdSql}) + N'.' + OBJECT_NAME({QueryObjectIdSql}) LIKE @filterModule");
            else
                filterClauses.Add($"AND OBJECT_SCHEMA_NAME({QueryObjectIdSql}) + N'.' + OBJECT_NAME({QueryObjectIdSql}) = @filterModule");
            parameters.Add(new SqlParameter("@filterModule", moduleVal));
        }
        var escapeBrackets = filter?.EscapeBrackets ?? false;
        var escapeSuffix = escapeBrackets ? " ESCAPE '\\'" : "";
        /* A plain search has every wildcard escaped, whatever the literal mode says. */
        var isPlainText = filter?.QueryTextSearchIsPlain ?? false;
        var isExactText = filter?.QueryTextSearchIsExact == true && !string.IsNullOrWhiteSpace(filter.QueryTextSearch);
        var queryTextPattern = isExactText
            ? filter!.QueryTextSearch
            : isPlainText
            ? QueryStoreFilter.BuildPlainTextSearchPattern(filter?.QueryTextSearch)
            : QueryStoreFilter.BuildQueryTextSearchPattern(filter?.QueryTextSearch, escapeBrackets);
        // = pads the shorter side with spaces, so the lengths are compared too.
        var queryTextMatch = isExactText
            ? "= @filterQueryText AND DATALENGTH(qsqt.query_sql_text) = DATALENGTH(@filterQueryText)"
            : $"LIKE @filterQueryText{(isPlainText ? " ESCAPE '\\'" : escapeSuffix)}";
        if (queryTextPattern != null)
        {
            filterClauses.Add($@"AND EXISTS (
            SELECT 1
            FROM sys.query_store_query AS qsq
            JOIN sys.query_store_query_text AS qsqt
                ON qsqt.query_text_id = qsq.query_text_id
            WHERE qsq.query_id = p.query_id
            AND qsqt.query_sql_text {queryTextMatch})");
            parameters.Add(new SqlParameter("@filterQueryText", queryTextPattern));
        }
        var queryTextNotPattern = QueryStoreFilter.BuildQueryTextSearchPattern(filter?.QueryTextSearchNot, escapeBrackets);
        if (queryTextNotPattern != null)
        {
            filterClauses.Add($@"AND NOT EXISTS (
            SELECT 1
            FROM sys.query_store_query AS qsq
            JOIN sys.query_store_query_text AS qsqt
                ON qsqt.query_text_id = qsq.query_text_id
            WHERE qsq.query_id = p.query_id
            AND qsqt.query_sql_text LIKE @filterQueryTextNot{escapeSuffix})");
            parameters.Add(new SqlParameter("@filterQueryTextNot", queryTextNotPattern));
        }
        var havingClauses = new List<string>();
        if (filter?.MinExecutions > 0)
        {
            havingClauses.Add("SUM(ps.total_executions) >= @minExecutions");
            parameters.Add(new SqlParameter("@minExecutions", filter.MinExecutions.Value));
        }
        if (filter?.MinDurationMs > 0)
        {
            havingClauses.Add("SUM(ps.total_duration_us) >= (@minDurationMs * 1000e0 * SUM(ps.total_executions))");
            parameters.Add(new SqlParameter("@minDurationMs", filter.MinDurationMs.Value));
        }
        if (filter?.MinCpuMs > 0)
        {
            havingClauses.Add("SUM(ps.total_cpu_us) >= (@minCpuMs * 1000e0 * SUM(ps.total_executions))");
            parameters.Add(new SqlParameter("@minCpuMs", filter.MinCpuMs.Value));
        }
        /* The same arithmetic as the grid, so the server and the column filter agree on every row. */
        AddNumberFilter(havingClauses, parameters, filter?.Executions, "SUM(ps.total_executions)", "executions", "");
        AddNumberFilter(havingClauses, parameters, filter?.AvgCpuMs, "CAST(CAST(SUM(ps.total_cpu_us) AS bigint) AS float) / NULLIF(SUM(ps.total_executions), 0) / 1000e0", "avgCpuMs", "");
        AddNumberFilter(havingClauses, parameters, filter?.AvgDurationMs, "CAST(CAST(SUM(ps.total_duration_us) AS bigint) AS float) / NULLIF(SUM(ps.total_executions), 0) / 1000e0", "avgDurationMs", "");
        if (filter?.IncludeQueryIds is { Length: > 0 })
        {
            var paramNames = filter.IncludeQueryIds
                .Select((_, i) => $"@includeQueryId{i}")
                .ToList();
            filterClauses.Add($"AND q.query_id IN ({string.Join(", ", paramNames)})");
            for (var i = 0; i < filter.IncludeQueryIds.Length; i++)
                parameters.Add(new SqlParameter($"@includeQueryId{i}", filter.IncludeQueryIds[i]));
        }
        if (filter?.IgnoreQueryIds is { Length: > 0 })
        {
            var paramNames = filter.IgnoreQueryIds
                .Select((_, i) => $"@ignoreQueryId{i}")
                .ToList();
            filterClauses.Add($"AND q.query_id NOT IN ({string.Join(", ", paramNames)})");
            for (var i = 0; i < filter.IgnoreQueryIds.Length; i++)
                parameters.Add(new SqlParameter($"@ignoreQueryId{i}", filter.IgnoreQueryIds[i]));
        }
        if (filter?.IncludePlanIds is { Length: > 0 })
        {
            var paramNames = filter.IncludePlanIds
                .Select((_, i) => $"@includePlanId{i}")
                .ToList();
            filterClauses.Add($"AND ps.plan_id IN ({string.Join(", ", paramNames)})");
            for (var i = 0; i < filter.IncludePlanIds.Length; i++)
                parameters.Add(new SqlParameter($"@includePlanId{i}", filter.IncludePlanIds[i]));
        }
        if (filter?.IgnorePlanIds is { Length: > 0 })
        {
            var paramNames = filter.IgnorePlanIds
                .Select((_, i) => $"@ignorePlanId{i}")
                .ToList();
            filterClauses.Add($"AND ps.plan_id NOT IN ({string.Join(", ", paramNames)})");
            for (var i = 0; i < filter.IgnorePlanIds.Length; i++)
                parameters.Add(new SqlParameter($"@ignorePlanId{i}", filter.IgnorePlanIds[i]));
        }
        var filterSql = filterClauses.Count > 0 ? "\n" + string.Join("\n", filterClauses) : "";
        var havingSql = havingClauses.Count > 0 ? "\n    HAVING " + string.Join("\n    AND ", havingClauses) : "";
        var phase2ExecutionTypeClause = "";
        if (filter?.ExecutionTypeDescs?.Length > 0)
        {
            var etParamNames = filter.ExecutionTypeDescs
                .Select((_, i) => $"@executionType{i}")
                .ToList();
            phase2ExecutionTypeClause = $"\nAND rs.execution_type_desc IN ({string.Join(", ", etParamNames)})";
            for (var i = 0; i < filter.ExecutionTypeDescs.Length; i++)
                parameters.Add(new SqlParameter($"@executionType{i}", filter.ExecutionTypeDescs[i]));
        }

        return (filterSql, havingSql, phase2ExecutionTypeClause);
    }

    /// <summary>
    /// Builds the T-SQL batch and parameters for the group-by-query-hash fetch.
    /// Split out of the fetch so tests can assert on the generated text.
    /// </summary>
    internal static (string Sql, List<SqlParameter> Parameters) BuildGroupedByQueryHashSql(
        int topN, string orderBy, QueryStoreFilter? filter, DateTime? startUtc, DateTime? endUtc,
        bool includePlanKeys = true)
    {
        var (groupRank, planRank) = GroupRankSql(orderBy);
        var parameters = new List<SqlParameter>();

        // Time-range filter
        string intervalWhereClause;
        if (startUtc.HasValue && endUtc.HasValue)
        {
            intervalWhereClause = "WHERE rsi.end_time > @rangeStart AND rsi.start_time < @rangeEnd";
            parameters.Add(new SqlParameter("@rangeStart", startUtc.Value));
            parameters.Add(new SqlParameter("@rangeEnd", endUtc.Value));
        }
        else
        {
            intervalWhereClause = "WHERE rsi.end_time > DATEADD(HOUR, -24, GETUTCDATE())";
        }

        var (filterSql, havingSql, phase2ExecutionTypeClause) = BuildGroupedFilterSql(filter, parameters);

        var sql = $@"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;

{VariantModulesSql}

/* Phase 1: Pre-filter matching interval IDs */
DROP TABLE IF EXISTS #intervals;
CREATE TABLE #intervals (runtime_stats_interval_id bigint NOT NULL PRIMARY KEY CLUSTERED);
INSERT INTO #intervals (runtime_stats_interval_id)
SELECT rsi.runtime_stats_interval_id
FROM sys.query_store_runtime_stats_interval AS rsi
{intervalWhereClause}
OPTION (RECOMPILE);

/* Phase 2: Aggregate runtime stats by plan_id */
DROP TABLE IF EXISTS #plan_stats;
CREATE TABLE #plan_stats (
    plan_id bigint NOT NULL PRIMARY KEY CLUSTERED,
    total_cpu_us float NOT NULL,
    total_duration_us float NOT NULL,
    total_reads float NOT NULL,
    total_writes float NOT NULL,
    total_physical_reads float NOT NULL,
    total_memory_pages float NOT NULL,
    total_executions bigint NOT NULL,
    last_execution_time datetimeoffset NOT NULL,
    execution_type_desc nvarchar(60) NOT NULL
);
INSERT INTO #plan_stats
SELECT
    rs.plan_id,
    SUM(rs.avg_cpu_time * rs.count_executions),
    SUM(rs.avg_duration * rs.count_executions),
    SUM(rs.avg_logical_io_reads * rs.count_executions),
    SUM(rs.avg_logical_io_writes * rs.count_executions),
    SUM(rs.avg_physical_io_reads * rs.count_executions),
    SUM(rs.avg_query_max_used_memory * rs.count_executions),
    SUM(rs.count_executions),
    MAX(rs.last_execution_time),
    RTRIM(CAST(SUBSTRING(MAX(
        CONVERT(char(27), CAST(rs.last_execution_time AS datetime2(7)), 121)
        + CAST(ISNULL(rs.execution_type_desc, '') AS char(60))
    ), 28, 60) AS nvarchar(60)))
FROM sys.query_store_runtime_stats AS rs
WHERE EXISTS (SELECT 1 FROM #intervals AS i WHERE i.runtime_stats_interval_id = rs.runtime_stats_interval_id){phase2ExecutionTypeClause}
GROUP BY rs.plan_id
OPTION (RECOMPILE);

/* Step 1: Top X query hashes by metric, with the totals of all of each one's plans */
DROP TABLE IF EXISTS #top_hashes;
;WITH qh AS (
    SELECT
        q.query_hash,
        {GroupTotalsSql},
        module_count = COUNT(DISTINCT CASE WHEN {QueryObjectIdSql} <> 0 THEN {QueryObjectIdSql} END),
        covers_ad_hoc = MAX(CASE WHEN {QueryObjectIdSql} = 0 THEN 1 ELSE 0 END),
        execution_type_desc = {LatestExecutionTypeSql},
        metric_value = {groupRank}
    FROM #plan_stats ps
    JOIN sys.query_store_plan p ON ps.plan_id = p.plan_id
    JOIN sys.query_store_query q ON p.query_id = q.query_id
    {VariantModuleJoinSql}
    WHERE 1=1{filterSql}
    GROUP BY q.query_hash{havingSql}
)
SELECT TOP ({topN}) *
INTO #top_hashes
FROM qh
ORDER BY metric_value DESC, query_hash;

/* Step 2: Top 5 plan hashes per query hash with metrics */
DROP TABLE IF EXISTS #plan_hash_rows;
;WITH ph AS (
    SELECT
        CONVERT(varchar(18), q.query_hash, 1) AS query_hash,
        CONVERT(varchar(18), p.query_plan_hash, 1) AS plan_hash,
        {ModuleLabelSql} AS module_name,
        SUM(ps.total_cpu_us) AS total_cpu_us,
        SUM(ps.total_duration_us) AS total_duration_us,
        SUM(ps.total_reads) AS total_reads,
        SUM(ps.total_writes) AS total_writes,
        SUM(ps.total_physical_reads) AS total_physical_reads,
        SUM(ps.total_memory_pages) AS total_memory_pages,
        SUM(ps.total_executions) AS total_executions,
        MAX(ps.last_execution_time) AS last_execution_time,
        {LatestExecutionTypeSql} AS execution_type_desc,
        ROW_NUMBER() OVER (PARTITION BY q.query_hash
            ORDER BY {groupRank} DESC, p.query_plan_hash,
            {ModuleLabelSql}) AS rnum,
        child_count = COUNT_BIG(*) OVER (PARTITION BY q.query_hash),
        plan_count = COUNT_BIG(*)
    FROM #plan_stats ps
    JOIN sys.query_store_plan p ON ps.plan_id = p.plan_id
    JOIN sys.query_store_query q ON p.query_id = q.query_id
    {VariantModuleJoinSql}
    WHERE EXISTS (SELECT 1 FROM #top_hashes th WHERE th.query_hash = q.query_hash){filterSql}
    GROUP BY q.query_hash, p.query_plan_hash,
             {ModuleLabelSql}
)
SELECT query_hash, plan_hash, module_name,
       CAST(total_cpu_us AS bigint) AS total_cpu_us,
       CAST(total_duration_us AS bigint) AS total_duration_us,
       CAST(total_reads AS bigint) AS total_reads,
       CAST(total_writes AS bigint) AS total_writes,
       CAST(total_physical_reads AS bigint) AS total_physical_reads,
       CAST(total_memory_pages AS bigint) AS total_memory_pages,
       total_executions,
       last_execution_time,
       execution_type_desc,
       child_count,
       plan_count
INTO #plan_hash_rows
FROM ph WHERE rnum <= 5;

/* Step 3: Top and bottom QueryId/PlanId per query_hash/plan_hash/module, the key of a step 2 row */
;WITH ranked AS (
    SELECT
        CONVERT(varchar(18), q.query_hash, 1) AS query_hash,
        CONVERT(varchar(18), p.query_plan_hash, 1) AS plan_hash,
        q.query_id,
        ps.plan_id,
        q.query_text_id,
        {ModuleLabelSql} AS module_name,
        CAST(ps.total_cpu_us AS bigint) AS total_cpu_us,
        CAST(ps.total_duration_us AS bigint) AS total_duration_us,
        CAST(ps.total_reads AS bigint) AS total_reads,
        CAST(ps.total_writes AS bigint) AS total_writes,
        CAST(ps.total_physical_reads AS bigint) AS total_physical_reads,
        CAST(ps.total_memory_pages AS bigint) AS total_memory_pages,
        ps.total_executions,
        ps.last_execution_time,
        ps.execution_type_desc,
        ROW_NUMBER() OVER (PARTITION BY q.query_hash, p.query_plan_hash,
            {ModuleLabelSql}
            ORDER BY {planRank} DESC, ps.plan_id) AS rn_top,
        ROW_NUMBER() OVER (PARTITION BY q.query_hash, p.query_plan_hash,
            {ModuleLabelSql}
            ORDER BY {planRank} ASC, ps.plan_id DESC) AS rn_bottom
    FROM #plan_stats ps
    JOIN sys.query_store_plan p ON ps.plan_id = p.plan_id
    JOIN sys.query_store_query q ON p.query_id = q.query_id
    {VariantModuleJoinSql}
    WHERE EXISTS (SELECT 1 FROM #plan_hash_rows phr
                  WHERE phr.query_hash = CONVERT(varchar(18), q.query_hash, 1)
                    AND phr.plan_hash = CONVERT(varchar(18), p.query_plan_hash, 1)
                    AND phr.module_name = {ModuleLabelSql}){filterSql}
)
SELECT *
into #ranked_light
FROM ranked
WHERE rn_top = 1 OR rn_bottom = 1;

/* Final select: join heavy elements (query_text, plan_xml) only for the top/bottom representatives */
SELECT 
r.query_hash, 
r.plan_hash, 
r.query_id, 
r.plan_id, 
qt.query_sql_text, 
p.query_plan AS plan_xml,
r.module_name, 
r.total_cpu_us, 
r.total_duration_us, 
r.total_reads, 
r.total_writes,
r.total_physical_reads, 
r.total_memory_pages, 
r.total_executions, 
r.last_execution_time,
CASE WHEN r.rn_top = 1 THEN 1 ELSE 0 END AS is_top,
r.execution_type_desc
FROM #ranked_light r
JOIN sys.query_store_query_text qt ON r.query_text_id = qt.query_text_id
JOIN sys.query_store_plan p ON r.plan_id = p.plan_id
ORDER BY r.query_hash, r.plan_hash, r.plan_id;

/* Return intermediate rows (result set 2) */
SELECT * FROM #plan_hash_rows ORDER BY query_hash, total_executions DESC, plan_hash, module_name;

/* Return group rows (result set 3) */
SELECT
    query_hash = CONVERT(varchar(18), g.query_hash, 1),
    {GroupRowColumnsSql},
    g.module_count,
    g.covers_ad_hoc
FROM #top_hashes AS g
ORDER BY g.query_hash;
";

        if (includePlanKeys)
        {
            sql += $@"
/* Return every plan behind the totals of the shown groups (result set 4), for their wait profiles */
SELECT
    module_name = {ModuleLabelSql},
    query_hash = CONVERT(varchar(18), q.query_hash, 1),
    plan_hash = CONVERT(varchar(18), p.query_plan_hash, 1),
    ps.plan_id
FROM #plan_stats AS ps
JOIN sys.query_store_plan AS p ON ps.plan_id = p.plan_id
JOIN sys.query_store_query AS q ON p.query_id = q.query_id
{VariantModuleJoinSql}
WHERE EXISTS (SELECT 1 FROM #top_hashes AS th WHERE th.query_hash = q.query_hash){filterSql};
";
        }

        return (sql, parameters);
    }

    /// <summary>
    /// Fetches grouped-by-Module results.
    /// Step 1: Top X modules by metric.
    /// Step 2: Top 5 query hashes per module with metrics.
    /// Step 3: Top and bottom QueryId/PlanId per module/query_hash.
    /// Final Step: Fetch Query Text and Plan XML for the identified QueryId/PlanId.
    /// Returns group (module totals), intermediate (query_hash level) and leaf (query_id/plan_id level) rows.
    /// </summary>
    public static async Task<QueryStoreGroupedResult> FetchGroupedByModuleAsync(
        string connectionString, int topN = 25, string orderBy = "cpu",
        QueryStoreFilter? filter = null, CancellationToken ct = default,
        DateTime? startUtc = null, DateTime? endUtc = null, bool includePlanKeys = true)
    {
        var (sql, parameters) = BuildGroupedByModuleSql(
            topN, orderBy, filter, startUtc, endUtc, includePlanKeys);

        var result = new QueryStoreGroupedResult();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        foreach (var p in parameters) cmd.Parameters.Add(p);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        // Result set 1: Leaf rows (top/bottom per module/query_hash)
        while (await reader.ReadAsync(ct))
        {
            result.LeafRows.Add(new QueryStoreGroupedPlanRow
            {
                ModuleName = reader.IsDBNull(0) ? "" : reader.GetString(0),
                QueryHash = reader.IsDBNull(1) ? "" : reader.GetString(1),
                QueryPlanHash = reader.IsDBNull(2) ? "" : reader.GetString(2),
                QueryId = reader.GetInt64(3),
                PlanId = reader.GetInt64(4),
                QueryText = reader.IsDBNull(5) ? "" : reader.GetString(5),
                PlanXml = reader.IsDBNull(6) ? "" : reader.GetString(6),
                TotalCpuTimeUs = reader.GetInt64(7),
                TotalDurationUs = reader.GetInt64(8),
                TotalLogicalIoReads = reader.GetInt64(9),
                TotalLogicalIoWrites = reader.GetInt64(10),
                TotalPhysicalIoReads = reader.GetInt64(11),
                TotalMemoryGrantPages = reader.GetInt64(12),
                CountExecutions = reader.GetInt64(13),
                LastExecutedUtc = ((DateTimeOffset)reader.GetValue(14)).UtcDateTime,
                IsTopRepresentative = reader.GetInt32(15) == 1,
                ExecutionTypeDesc = reader.IsDBNull(16) ? "" : reader.GetString(16),
            });
        }

        // Result set 2: Intermediate rows (query_hash level aggregated under module)
        if (await reader.NextResultAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                result.IntermediateRows.Add(new QueryStoreGroupedPlanRow
                {
                    ModuleName = reader.IsDBNull(0) ? "" : reader.GetString(0),
                    QueryHash = reader.IsDBNull(1) ? "" : reader.GetString(1),
                    TotalCpuTimeUs = reader.GetInt64(2),
                    TotalDurationUs = reader.GetInt64(3),
                    TotalLogicalIoReads = reader.GetInt64(4),
                    TotalLogicalIoWrites = reader.GetInt64(5),
                    TotalPhysicalIoReads = reader.GetInt64(6),
                    TotalMemoryGrantPages = reader.GetInt64(7),
                    CountExecutions = reader.GetInt64(8),
                    LastExecutedUtc = ((DateTimeOffset)reader.GetValue(9)).UtcDateTime,
                    ExecutionTypeDesc = reader.IsDBNull(10) ? "" : reader.GetString(10),
                    GroupChildCount = reader.GetInt64(11),
                    PlanCount = reader.GetInt64(12),
                });
            }
        }

        // Result set 3: Group rows (module totals)
        await ReadGroupRowsAsync(reader, result, withModules: false, (row, key) => row.ModuleName = key, ct);

        // Result set 4: the plans behind the group rows
        await ReadPlanKeysAsync(reader, result, ct);

        return result;
    }

    /// <summary>
    /// Builds the T-SQL batch and parameters for the group-by-module fetch.
    /// Split out of the fetch so tests can assert on the generated text.
    /// </summary>
    internal static (string Sql, List<SqlParameter> Parameters) BuildGroupedByModuleSql(
        int topN, string orderBy, QueryStoreFilter? filter, DateTime? startUtc, DateTime? endUtc,
        bool includePlanKeys = true)
    {
        var (groupRank, planRank) = GroupRankSql(orderBy);
        var parameters = new List<SqlParameter>();

        // Time-range filter
        string intervalWhereClause;
        if (startUtc.HasValue && endUtc.HasValue)
        {
            intervalWhereClause = "WHERE rsi.end_time > @rangeStart AND rsi.start_time < @rangeEnd";
            parameters.Add(new SqlParameter("@rangeStart", startUtc.Value));
            parameters.Add(new SqlParameter("@rangeEnd", endUtc.Value));
        }
        else
        {
            intervalWhereClause = "WHERE rsi.end_time > DATEADD(HOUR, -24, GETUTCDATE())";
        }

        var (filterSql, havingSql, phase2ExecutionTypeClause) = BuildGroupedFilterSql(filter, parameters);

        var sql = $@"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;

{VariantModulesSql}

/* Phase 1: Pre-filter matching interval IDs */
DROP TABLE IF EXISTS #intervals;
CREATE TABLE #intervals (runtime_stats_interval_id bigint NOT NULL PRIMARY KEY CLUSTERED);
INSERT INTO #intervals (runtime_stats_interval_id)
SELECT rsi.runtime_stats_interval_id
FROM sys.query_store_runtime_stats_interval AS rsi
{intervalWhereClause}
OPTION (RECOMPILE);

/* Phase 2: Aggregate runtime stats by plan_id */
DROP TABLE IF EXISTS #plan_stats;
CREATE TABLE #plan_stats (
    plan_id bigint NOT NULL PRIMARY KEY CLUSTERED,
    total_cpu_us float NOT NULL,
    total_duration_us float NOT NULL,
    total_reads float NOT NULL,
    total_writes float NOT NULL,
    total_physical_reads float NOT NULL,
    total_memory_pages float NOT NULL,
    total_executions bigint NOT NULL,
    last_execution_time datetimeoffset NOT NULL,
    execution_type_desc nvarchar(60) NOT NULL
);
INSERT INTO #plan_stats
SELECT
    rs.plan_id,
    SUM(rs.avg_cpu_time * rs.count_executions),
    SUM(rs.avg_duration * rs.count_executions),
    SUM(rs.avg_logical_io_reads * rs.count_executions),
    SUM(rs.avg_logical_io_writes * rs.count_executions),
    SUM(rs.avg_physical_io_reads * rs.count_executions),
    SUM(rs.avg_query_max_used_memory * rs.count_executions),
    SUM(rs.count_executions),
    MAX(rs.last_execution_time),
    RTRIM(CAST(SUBSTRING(MAX(
        CONVERT(char(27), CAST(rs.last_execution_time AS datetime2(7)), 121)
        + CAST(ISNULL(rs.execution_type_desc, '') AS char(60))
    ), 28, 60) AS nvarchar(60)))
FROM sys.query_store_runtime_stats AS rs
WHERE EXISTS (SELECT 1 FROM #intervals AS i WHERE i.runtime_stats_interval_id = rs.runtime_stats_interval_id){phase2ExecutionTypeClause}
GROUP BY rs.plan_id
OPTION (RECOMPILE);

/* Step 1: Top X modules by metric, with the totals of all of each one's plans */
DROP TABLE IF EXISTS #top_modules;
;WITH md AS (
    SELECT
        {ModuleNameSql} AS module_name,
        {GroupTotalsSql},
        execution_type_desc = {LatestExecutionTypeSql},
        metric_value = {groupRank}
    FROM #plan_stats ps
    JOIN sys.query_store_plan p ON ps.plan_id = p.plan_id
    JOIN sys.query_store_query q ON p.query_id = q.query_id
    {VariantModuleJoinSql}
    WHERE {QueryObjectIdSql} <> 0{filterSql}
    GROUP BY {ModuleNameSql}{havingSql}
)
SELECT TOP ({topN}) *
INTO #top_modules
FROM md
ORDER BY metric_value DESC, module_name;

/* Step 2: Top 5 query hashes per module with metrics */
DROP TABLE IF EXISTS #qhash_rows;
;WITH qh AS (
    SELECT
        {ModuleNameSql} AS module_name,
        CONVERT(varchar(18), q.query_hash, 1) AS query_hash,
        SUM(ps.total_cpu_us) AS total_cpu_us,
        SUM(ps.total_duration_us) AS total_duration_us,
        SUM(ps.total_reads) AS total_reads,
        SUM(ps.total_writes) AS total_writes,
        SUM(ps.total_physical_reads) AS total_physical_reads,
        SUM(ps.total_memory_pages) AS total_memory_pages,
        SUM(ps.total_executions) AS total_executions,
        MAX(ps.last_execution_time) AS last_execution_time,
        {LatestExecutionTypeSql} AS execution_type_desc,
        ROW_NUMBER() OVER (PARTITION BY
            {ModuleNameSql}
            ORDER BY {groupRank} DESC, q.query_hash) AS rnum,
        child_count = COUNT_BIG(*) OVER (PARTITION BY
            {ModuleNameSql}),
        plan_count = COUNT_BIG(*)
    FROM #plan_stats ps
    JOIN sys.query_store_plan p ON ps.plan_id = p.plan_id
    JOIN sys.query_store_query q ON p.query_id = q.query_id
    {VariantModuleJoinSql}
    WHERE EXISTS (SELECT 1 FROM #top_modules tm
                  WHERE tm.module_name = {ModuleNameSql}){filterSql}
    GROUP BY {ModuleNameSql},
             q.query_hash
)
SELECT module_name, query_hash,
       CAST(total_cpu_us AS bigint) AS total_cpu_us,
       CAST(total_duration_us AS bigint) AS total_duration_us,
       CAST(total_reads AS bigint) AS total_reads,
       CAST(total_writes AS bigint) AS total_writes,
       CAST(total_physical_reads AS bigint) AS total_physical_reads,
       CAST(total_memory_pages AS bigint) AS total_memory_pages,
       total_executions,
       last_execution_time,
       execution_type_desc,
       child_count,
       plan_count
INTO #qhash_rows
FROM qh WHERE rnum <= 5;

/* Step 3: Top and bottom QueryId/PlanId per module/query_hash */
;WITH ranked AS (
    SELECT
        {ModuleNameSql} AS module_name,
        CONVERT(varchar(18), q.query_hash, 1) AS query_hash,
        CONVERT(varchar(18), p.query_plan_hash, 1) AS plan_hash,
        q.query_id,
        ps.plan_id,
        q.query_text_id,
        CAST(ps.total_cpu_us AS bigint) AS total_cpu_us,
        CAST(ps.total_duration_us AS bigint) AS total_duration_us,
        CAST(ps.total_reads AS bigint) AS total_reads,
        CAST(ps.total_writes AS bigint) AS total_writes,
        CAST(ps.total_physical_reads AS bigint) AS total_physical_reads,
        CAST(ps.total_memory_pages AS bigint) AS total_memory_pages,
        ps.total_executions,
        ps.last_execution_time,
        ps.execution_type_desc,
        ROW_NUMBER() OVER (PARTITION BY
            {ModuleNameSql},
            q.query_hash
            ORDER BY {planRank} DESC, ps.plan_id) AS rn_top,
        ROW_NUMBER() OVER (PARTITION BY
            {ModuleNameSql},
            q.query_hash
            ORDER BY {planRank} ASC, ps.plan_id DESC) AS rn_bottom
    FROM #plan_stats ps
    JOIN sys.query_store_plan p ON ps.plan_id = p.plan_id
    JOIN sys.query_store_query q ON p.query_id = q.query_id
    {VariantModuleJoinSql}
    WHERE EXISTS (SELECT 1 FROM #qhash_rows qhr
                  WHERE qhr.module_name = {ModuleNameSql}
                    AND qhr.query_hash = CONVERT(varchar(18), q.query_hash, 1)){filterSql}
)
SELECT *
into #ranked_light
FROM ranked
WHERE rn_top = 1 OR rn_bottom = 1;

/* Final select: join heavy elements (query_text, plan_xml) only for the top/bottom representatives */
SELECT 
    r.module_name, 
    r.query_hash, 
    r.plan_hash, 
    r.query_id, 
    r.plan_id, 
    qt.query_sql_text, 
    p.query_plan AS plan_xml,
    r.total_cpu_us, 
    r.total_duration_us, 
    r.total_reads, 
    r.total_writes,
    r.total_physical_reads, 
    r.total_memory_pages, 
    r.total_executions, 
    r.last_execution_time,
    CASE WHEN r.rn_top = 1 THEN 1 ELSE 0 END AS is_top,
    r.execution_type_desc
FROM #ranked_light r
JOIN sys.query_store_query_text qt ON r.query_text_id = qt.query_text_id
JOIN sys.query_store_plan p ON r.plan_id = p.plan_id
ORDER BY r.module_name, r.query_hash, r.plan_id;

/* Return intermediate rows (result set 2) */
SELECT * FROM #qhash_rows ORDER BY module_name, total_executions DESC, query_hash;

/* Return group rows (result set 3) */
SELECT
    g.module_name,
    {GroupRowColumnsSql}
FROM #top_modules AS g
ORDER BY g.module_name;
";

        if (includePlanKeys)
        {
            sql += $@"
/* Return every plan behind the totals of the shown groups (result set 4), for their wait profiles */
SELECT
    module_name = {ModuleNameSql},
    query_hash = CONVERT(varchar(18), q.query_hash, 1),
    plan_hash = N'',
    ps.plan_id
FROM #plan_stats AS ps
JOIN sys.query_store_plan AS p ON ps.plan_id = p.plan_id
JOIN sys.query_store_query AS q ON p.query_id = q.query_id
{VariantModuleJoinSql}
WHERE EXISTS (SELECT 1 FROM #top_modules AS tm WHERE tm.module_name = {ModuleNameSql}){filterSql};
";
        }

        return (sql, parameters);
    }
}
