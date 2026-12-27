using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

public static partial class QueryStoreService
{
    /// <summary>
    /// Checks whether Query Store wait stats capture is enabled for the connected database.
    /// Returns false when capture is OFF, and on SQL Server 2016, where the option doesn't exist
    /// (error 207, invalid column name). Every other failure, a cancel included, is thrown.
    /// </summary>
    public static async Task<bool> IsWaitStatsCaptureEnabledAsync(
        string connectionString, CancellationToken ct = default)
    {
        const string sql = @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT CASE
    WHEN EXISTS (
        SELECT 1 FROM sys.database_query_store_options
        WHERE wait_stats_capture_mode_desc = 'ON'
    ) THEN 1 ELSE 0 END;";

        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 10 };
            var result = await cmd.ExecuteScalarAsync(ct);
            return result is int i && i == 1;
        }
        catch (SqlException ex) when (IsMissingColumn(ex.Number))
        {
            return false;
        }
    }

    /// <summary>
    /// Error 207, invalid column name: what the capture check gets on SQL Server 2016, which has no
    /// wait stats capture option.
    /// </summary>
    internal static bool IsMissingColumn(int errorNumber) => errorNumber == 207;

    /// <summary>
    /// Keeps a wait query, and the durations under it, to the execution types the grid's metrics are
    /// filtered to. With none given it adds nothing: the metrics then cover every type.
    /// </summary>
    private static string ExecutionTypeClause(string alias, int executionTypeCount) =>
        executionTypeCount == 0
            ? ""
            : $"\nAND   {alias}.execution_type_desc IN ({string.Join(", ", Enumerable.Range(0, executionTypeCount).Select(i => $"@executionType{i}"))})";

    private static void AddExecutionTypes(SqlCommand cmd, IReadOnlyList<string>? executionTypeDescs)
    {
        for (var i = 0; i < (executionTypeDescs?.Count ?? 0); i++)
            cmd.Parameters.Add(new SqlParameter($"@executionType{i}", executionTypeDescs![i]));
    }

    /// <summary>The query of <see cref="FetchGlobalWaitStatsAsync"/>.</summary>
    internal static string BuildGlobalWaitStatsSql(int executionTypeCount = 0) => @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT
    ws.wait_category,
    ws.wait_category_desc,
    wait_seconds = SUM(ws.total_query_wait_time_ms) / 1000.0
FROM sys.query_store_wait_stats ws
JOIN sys.query_store_runtime_stats_interval rsi
    ON ws.runtime_stats_interval_id = rsi.runtime_stats_interval_id
WHERE rsi.end_time > @start AND rsi.start_time < @end" + ExecutionTypeClause("ws", executionTypeCount) + @"
" + WaitCategoryExclusion + @"
GROUP BY ws.wait_category, ws.wait_category_desc
ORDER BY wait_seconds DESC;";

    /// <summary>
    /// Global wait stats aggregated across all plans for a time range, grouped by category.
    /// Gives WaitSeconds. The rate needs the time that the intervals read cover: <see cref="WaitRate.TimeCovered"/>.
    /// <paramref name="executionTypeDescs"/> is the filter's list; null or empty covers every type.
    /// </summary>
    public static async Task<List<WaitCategoryTotal>> FetchGlobalWaitStatsAsync(
        string connectionString, DateTime startUtc, DateTime endUtc,
        CancellationToken ct = default, IReadOnlyList<string>? executionTypeDescs = null)
    {
        var sql = BuildGlobalWaitStatsSql(executionTypeDescs?.Count ?? 0);

        var rows = new List<WaitCategoryTotal>();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.Add(new SqlParameter("@start", startUtc));
        cmd.Parameters.Add(new SqlParameter("@end", endUtc));
        AddExecutionTypes(cmd, executionTypeDescs);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new WaitCategoryTotal
            {
                WaitCategory = reader.GetInt16(0),
                WaitCategoryDesc = reader.GetString(1),
                WaitSeconds = (double)reader.GetDecimal(2),
            });
        }
        return rows;
    }

    /// <summary>
    /// Per-plan wait stats aggregated for a time range, grouped by plan_id + category.
    /// WaitRatio = SUM(total_query_wait_time_ms) / (SUM(avg_duration * count_executions) / 1000.0), both in milliseconds.
    /// This differs from the global/hourly WTR (which divides by wall-clock interval) because
    /// at plan level we measure what fraction of actual execution time was spent waiting.
    /// When <paramref name="planIds"/> is provided, only those plan IDs are queried (via temp table).
    /// When <paramref name="planDurationsMs"/> is given, it receives each plan's duration (the
    /// denominator above), for the plans that never waited too: the ratios of several plans can
    /// only be combined through it. Without it, a plan that never waited returns no row.
    /// </summary>
    public static async Task<List<(long PlanId, WaitCategoryTotal Wait)>> FetchPlanWaitStatsAsync(
        string connectionString, DateTime startUtc, DateTime endUtc,
        IEnumerable<long>? planIds = null,
        CancellationToken ct = default,
        IDictionary<long, double>? planDurationsMs = null,
        IReadOnlyList<string>? executionTypeDescs = null)
    {
        var rows = new List<(long, WaitCategoryTotal)>();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        // When plan IDs are supplied, load them into a temp table for an efficient JOIN filter.
        if (planIds != null)
        {
            var ids = planIds.Distinct().ToList();
            if (ids.Count == 0)
                return rows;

            const string createTmp = @"
CREATE TABLE #plan_ids (plan_id bigint NOT NULL PRIMARY KEY);";
            await using (var createCmd = new SqlCommand(createTmp, conn))
                await createCmd.ExecuteNonQueryAsync(ct);

            // Bulk-insert in batches of 1000 using VALUES rows
            for (int i = 0; i < ids.Count; i += 1000)
            {
                var batch = ids.Skip(i).Take(1000);
                var valuesSql = "INSERT INTO #plan_ids (plan_id) VALUES " +
                    string.Join(",", batch.Select(id => $"({id})")) + ";";
                await using var insertCmd = new SqlCommand(valuesSql, conn);
                await insertCmd.ExecuteNonQueryAsync(ct);
            }
        }

        var sql = BuildPlanWaitStatsSql(planIds != null, includeDurations: planDurationsMs != null,
            executionTypeCount: executionTypeDescs?.Count ?? 0);

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.Add(new SqlParameter("@start", startUtc));
        cmd.Parameters.Add(new SqlParameter("@end", endUtc));
        AddExecutionTypes(cmd, executionTypeDescs);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var planId = reader.GetInt64(0);
            if (planDurationsMs != null)
                planDurationsMs[planId] = reader.GetDouble(4);
            if (reader.IsDBNull(1))
                continue; // a plan that never waited: duration only

            rows.Add((planId, new WaitCategoryTotal
            {
                WaitCategory = reader.GetInt16(1),
                WaitCategoryDesc = reader.GetString(2),
                WaitRatio = reader.GetDouble(3),
            }));
        }
        return rows;
    }

    /// <summary>
    /// Builds the per-plan wait ratio query. The duration denominator is computed once per plan
    /// (a derived table over the runtime stats in the range, in milliseconds) and each category's
    /// wait sum is divided by that same figure, so the per-category ratios add up to the plan's real
    /// wait fraction. Both sides cover the same execution types: every type, or the
    /// <paramref name="executionTypeCount"/> of the filter. Each side is summed to the plan before
    /// the join, so a plan with several types is not counted twice.
    /// With <paramref name="includeDurations"/>, a plan that never waited returns a row too, with no
    /// category, for its duration.
    /// </summary>
    internal static string BuildPlanWaitStatsSql(
        bool filterByPlanIds, bool includeDurations = false, int executionTypeCount = 0)
    {
        var wsPlanFilter = filterByPlanIds
            ? "\nAND   EXISTS (SELECT 1 FROM #plan_ids pid WHERE pid.plan_id = ws.plan_id)"
            : "";
        var rsPlanFilter = filterByPlanIds
            ? "\n    AND   EXISTS (SELECT 1 FROM #plan_ids pid WHERE pid.plan_id = rs.plan_id)"
            : "";

        return @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT
    d.plan_id,
    w.wait_category,
    w.wait_category_desc,
    wait_ratio = 1.0 * w.total_wait_ms / d.total_duration_ms,
    d.total_duration_ms
FROM
(
    -- avg_duration is in microseconds; wait time is in milliseconds, so divide by 1000.0.
    SELECT
        rs.plan_id,
        total_duration_ms = SUM(rs.avg_duration * rs.count_executions) / 1000.0
    FROM sys.query_store_runtime_stats rs
    JOIN sys.query_store_runtime_stats_interval rsi2
        ON rs.runtime_stats_interval_id = rsi2.runtime_stats_interval_id
    WHERE rsi2.end_time > @start AND rsi2.start_time < @end" + ExecutionTypeClause("rs", executionTypeCount) + rsPlanFilter + @"
    GROUP BY rs.plan_id
) d
" + (includeDurations
            ? "/* LEFT JOIN: a plan that never waited still returns its duration. */\nLEFT JOIN"
            : "JOIN") + @"
(
    SELECT
        ws.plan_id,
        ws.wait_category,
        ws.wait_category_desc,
        total_wait_ms = SUM(ws.total_query_wait_time_ms)
    FROM sys.query_store_wait_stats ws
    JOIN sys.query_store_runtime_stats_interval rsi
        ON ws.runtime_stats_interval_id = rsi.runtime_stats_interval_id
    WHERE rsi.end_time > @start AND rsi.start_time < @end" + ExecutionTypeClause("ws", executionTypeCount) + @"
    " + WaitCategoryExclusion + wsPlanFilter + @"
    GROUP BY ws.plan_id, ws.wait_category, ws.wait_category_desc
) w
    ON w.plan_id = d.plan_id
WHERE d.total_duration_ms > 0
ORDER BY d.plan_id, wait_ratio DESC;";
    }

    /// <summary>The query of <see cref="FetchGlobalWaitStatsRibbonAsync"/>.</summary>
    internal static string BuildWaitRibbonSql(int executionTypeCount = 0) => @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT
    w.bucket_hour,
    w.wait_category,
    w.wait_category_desc,
    w.wait_ratio,
    h.bucket_minutes
FROM
(
    SELECT
        bucket_hour = DATEADD(HOUR, DATEDIFF(HOUR, 0, rsi.start_time), 0),
        ws.wait_category,
        ws.wait_category_desc,
        wait_ratio = 1.0 * SUM(ws.total_query_wait_time_ms) / (3600.0 * 1000.0)
    FROM sys.query_store_wait_stats AS ws
    JOIN sys.query_store_runtime_stats_interval AS rsi
        ON ws.runtime_stats_interval_id = rsi.runtime_stats_interval_id
    WHERE rsi.end_time > @start AND rsi.start_time < @end" + ExecutionTypeClause("ws", executionTypeCount) + @"
    " + WaitCategoryExclusion + @"
    GROUP BY
        DATEADD(HOUR, DATEDIFF(HOUR, 0, rsi.start_time), 0),
        ws.wait_category,
        ws.wait_category_desc
) AS w
/* The hour's length comes from all of its intervals, as on the bar. A quiet one has no wait rows. */
JOIN
(
    SELECT
        bucket_hour = DATEADD(HOUR, DATEDIFF(HOUR, 0, rsi.start_time), 0),
        bucket_minutes = " + BucketMinutes + @"
    FROM sys.query_store_runtime_stats_interval AS rsi
    WHERE rsi.end_time > @start AND rsi.start_time < @end
    GROUP BY
        DATEADD(HOUR, DATEDIFF(HOUR, 0, rsi.start_time), 0)
) AS h
    ON h.bucket_hour = w.bucket_hour
ORDER BY w.bucket_hour, w.wait_ratio DESC;";

    /// <summary>
    /// Wait stats for the ribbon chart, grouped by the hour the interval started + category.
    /// WaitRatio = SUM(total_query_wait_time_ms) / the bucket's length in ms: an hour, or up to where
    /// the last of the hour's intervals ends when that is later (<see cref="BucketMinutes"/>). The
    /// open interval counts at its full length, so the newest bar reads low until it closes.
    /// </summary>
    public static async Task<List<WaitCategoryTimeSlice>> FetchGlobalWaitStatsRibbonAsync(
        string connectionString, DateTime startUtc, DateTime endUtc,
        CancellationToken ct = default, IReadOnlyList<string>? executionTypeDescs = null)
    {
        var sql = BuildWaitRibbonSql(executionTypeDescs?.Count ?? 0);

        var rows = new List<WaitCategoryTimeSlice>();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.Add(new SqlParameter("@start", startUtc));
        cmd.Parameters.Add(new SqlParameter("@end", endUtc));
        AddExecutionTypes(cmd, executionTypeDescs);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var bucketHour = reader.GetDateTime(0);
            int? minutes = reader.IsDBNull(4) ? null : reader.GetInt32(4);
            rows.Add(new WaitCategoryTimeSlice
            {
                IntervalStartUtc = DateTime.SpecifyKind(bucketHour, DateTimeKind.Utc),
                BucketMinutes = minutes,
                WaitCategory = reader.GetInt16(1),
                WaitCategoryDesc = reader.GetString(2),
                WaitRatio = (double)reader.GetDecimal(3) / Math.Max(1.0, (minutes ?? 60) / 60.0),
            });
        }
        return rows;
    }

    /// <summary>
    /// Builds a WaitProfile from raw category totals.
    /// Top 3 categories are kept; everything else is consolidated into "Others".
    /// </summary>
    public static WaitProfile BuildWaitProfile(IEnumerable<WaitCategoryTotal> waits)
    {
        var sorted = waits.OrderByDescending(w => w.WaitRatio).ToList();
        var grand = sorted.Sum(w => w.WaitRatio);
        if (grand <= 0) return new WaitProfile();

        var profile = new WaitProfile { GrandTotalRatio = grand };
        double othersRatio = 0;
        for (int i = 0; i < sorted.Count; i++)
        {
            var category = sorted[i].WaitCategoryDesc;
            profile.CategoryRatios[category] =
                profile.CategoryRatios.GetValueOrDefault(category) + sorted[i].WaitRatio;

            if (i < 3)
            {
                profile.Segments.Add(new WaitProfileSegment
                {
                    Category = sorted[i].WaitCategoryDesc,
                    WaitRatio = sorted[i].WaitRatio,
                    Ratio = sorted[i].WaitRatio / grand,
                    IsNamed = true,
                });
            }
            else
            {
                othersRatio += sorted[i].WaitRatio;
            }
        }
        if (othersRatio > 0)
        {
            profile.Segments.Add(new WaitProfileSegment
            {
                Category = "Others",
                WaitRatio = othersRatio,
                Ratio = othersRatio / grand,
                IsNamed = false,
            });
        }
        return profile;
    }
}
