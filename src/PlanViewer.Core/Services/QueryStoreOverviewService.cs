using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>
/// Service for fetching Query Store overview data across multiple databases in parallel.
/// </summary>
public static class QueryStoreOverviewService
{
    /// <summary>
    /// Fetches Query Store state for all user databases in parallel.
    /// </summary>
    public static async Task<List<DatabaseQueryStoreState>> FetchAllStatesAsync(
        string masterConnectionString,
        int maxDegreeOfParallelism = 8,
        CancellationToken ct = default)
    {
        var databases = await GetUserDatabasesAsync(masterConnectionString, ct);
        var results = new ConcurrentBag<DatabaseQueryStoreState>();
        var semaphore = new SemaphoreSlim(maxDegreeOfParallelism);

        var tasks = databases.Select(async db =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var state = await GetQueryStoreStateAsync(masterConnectionString, db, ct);
                results.Add(new DatabaseQueryStoreState { DatabaseName = db, State = state });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                /* The token decides as well as the type: SqlClient reports a cancel that lands while
                   the server is still running the query as a SqlException, which used to be recorded
                   here as this database's error, and the cancelled load went on to draw it (#628).
                   It goes to the caller as an OperationCanceledException instead, the contract the
                   slicer load and the MCP Query Store tools keep, so a caller that catches only
                   that type still sees a cancel. */
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(ex.Message, ex, ct);

                results.Add(new DatabaseQueryStoreState { DatabaseName = db, State = QueryStoreState.Error, ErrorMessage = ex.Message });
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);
        return results.OrderBy(r => r.DatabaseName).ToList();
    }

    /// <summary>
    /// Fetches aggregated metrics for active Query Store databases in parallel. A database that
    /// could not be read gets no row, which would read as zero load: it is in Errors instead.
    /// </summary>
    public static async Task<(List<DatabaseMetrics> Metrics, List<(string Database, string Error)> Errors)> FetchAllMetricsAsync(
        string masterConnectionString,
        List<string> activeDatabases,
        DateTime startUtc,
        DateTime endUtc,
        int maxDegreeOfParallelism = 8,
        CancellationToken ct = default)
    {
        var results = new ConcurrentBag<DatabaseMetrics>();
        var errors = new ConcurrentBag<(string Database, string Error)>();
        var semaphore = new SemaphoreSlim(maxDegreeOfParallelism);

        var tasks = activeDatabases.Select(async db =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var metrics = await FetchDatabaseMetricsAsync(masterConnectionString, db, startUtc, endUtc, ct);
                results.Add(metrics);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The token decides as well as the type, as in FetchAllStatesAsync (#628).
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(ex.Message, ex, ct);

                errors.Add((db, ex.Message));
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);
        return (results.OrderBy(r => r.DatabaseName).ToList(), errors.ToList());
    }

    /// <summary>
    /// Fetches time slice data for active Query Store databases in parallel. A database that could
    /// not be read is in Errors.
    /// </summary>
    public static async Task<(List<DatabaseTimeSlice> Slices, List<(string Database, string Error)> Errors)> FetchAllTimeSlicesAsync(
        string masterConnectionString,
        List<string> activeDatabases,
        int daysBack = 30,
        int maxDegreeOfParallelism = 8,
        CancellationToken ct = default)
    {
        var results = new ConcurrentBag<DatabaseTimeSlice>();
        var errors = new ConcurrentBag<(string Database, string Error)>();
        var semaphore = new SemaphoreSlim(maxDegreeOfParallelism);

        var tasks = activeDatabases.Select(async db =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var slices = await FetchDatabaseTimeSlicesAsync(masterConnectionString, db, daysBack, ct);
                foreach (var s in slices)
                    results.Add(s);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The token decides as well as the type, as in FetchAllStatesAsync (#628).
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(ex.Message, ex, ct);

                errors.Add((db, ex.Message));
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);
        return (results.OrderBy(r => r.IntervalStartUtc).ToList(), errors.ToList());
    }

    /// <summary>
    /// Fetches wait stats ribbon data for active databases in parallel.
    /// </summary>
    public static async Task<List<DatabaseWaitAmountTimeSlice>> FetchAllWaitStatsAsync(
        string masterConnectionString,
        List<string> activeDatabases,
        DateTime startUtc,
        DateTime endUtc,
        int maxDegreeOfParallelism = 8,
        CancellationToken ct = default)
    {
        var results = new ConcurrentBag<DatabaseWaitAmountTimeSlice>();
        var semaphore = new SemaphoreSlim(maxDegreeOfParallelism);

        var tasks = activeDatabases.Select(async db =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var slices = await FetchDatabaseWaitAmountAsync(masterConnectionString, db, startUtc, endUtc, ct);
                foreach (var s in slices)
                    results.Add(s);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* skip database on error */ }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);
        return results.OrderBy(r => r.IntervalStartUtc).ToList();
    }

    /// <summary>
    /// Fetches wait stats with error reporting per database.
    /// </summary>
    public static async Task<(List<DatabaseWaitAmountTimeSlice> Slices, List<(string Database, string Error)> Errors)> FetchAllWaitStatsWithErrorsAsync(
        string masterConnectionString,
        List<string> activeDatabases,
        DateTime startUtc,
        DateTime endUtc,
        int maxDegreeOfParallelism = 8,
        CancellationToken ct = default)
    {
        var results = new ConcurrentBag<DatabaseWaitAmountTimeSlice>();
        var errors = new ConcurrentBag<(string Database, string Error)>();
        var semaphore = new SemaphoreSlim(maxDegreeOfParallelism);

        var tasks = activeDatabases.Select(async db =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var slices = await FetchDatabaseWaitAmountAsync(masterConnectionString, db, startUtc, endUtc, ct);
                foreach (var s in slices)
                    results.Add(s);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The token decides as well as the type, as in FetchAllStatesAsync (#628).
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(ex.Message, ex, ct);

                errors.Add((db, ex.Message));
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);
        return (results.OrderBy(r => r.IntervalStartUtc).ToList(), errors.ToList());
    }

    // ── Private helpers ──────────────────────────────────────────────────────

    private static async Task<List<string>> GetUserDatabasesAsync(
        string connectionString, CancellationToken ct)
    {
        const string sql = @"
SELECT name FROM sys.databases
WHERE database_id > 4
  AND state_desc = 'ONLINE'
ORDER BY name;";

        var databases = new List<string>();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 };
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            databases.Add(reader.GetString(0));
        return databases;
    }

    private static string BuildDbConnectionString(string masterConnectionString, string database)
    {
        var builder = new SqlConnectionStringBuilder(masterConnectionString)
        {
            InitialCatalog = database
        };
        return builder.ConnectionString;
    }

    private static async Task<QueryStoreState> GetQueryStoreStateAsync(
        string masterConnectionString, string database, CancellationToken ct)
    {
        var connStr = BuildDbConnectionString(masterConnectionString, database);
        const string sql = @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT
    actual_state_desc,
    read_only_replica =
        CONVERT(bit, CASE WHEN DATABASEPROPERTYEX(DB_NAME(), 'Updateability') = 'READ_ONLY' THEN 1 ELSE 0 END),
    has_query_store_data =
        CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM sys.query_store_query) THEN 1 ELSE 0 END)
FROM sys.database_query_store_options;";

        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 10 };
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        // No row means Query Store has never been configured on this database.
        if (!await reader.ReadAsync(ct))
            return QueryStoreState.Off;

        var state = reader.IsDBNull(0) ? null : reader.GetString(0);
        var readOnlyReplica = !reader.IsDBNull(1) && reader.GetBoolean(1);
        var hasData = !reader.IsDBNull(2) && reader.GetBoolean(2);
        return MapQueryStoreState(state, readOnlyReplica, hasData);
    }

    /// <summary>
    /// Maps the local Query Store state to the overview's states. The gate is whether Query Store
    /// has readable data (<see cref="QueryStoreService.IsQueryStoreReadable"/>, issue #378), not
    /// the capture state alone: READ_CAPTURE_SECONDARY and a read-only replica whose local state
    /// is OFF but which holds the primary's data are readable, so they are not "Off".
    /// </summary>
    internal static QueryStoreState MapQueryStoreState(string? state, bool readOnlyReplica, bool hasData)
    {
        if (string.Equals(state, "READ_WRITE", StringComparison.OrdinalIgnoreCase))
            return QueryStoreState.ReadWrite;
        if (string.Equals(state, "READ_ONLY", StringComparison.OrdinalIgnoreCase))
            return QueryStoreState.ReadOnly;
        if (string.Equals(state, "READ_CAPTURE_SECONDARY", StringComparison.OrdinalIgnoreCase))
            return QueryStoreState.ReadCaptureSecondary;
        if (!QueryStoreService.IsQueryStoreReadable(state, readOnlyReplica, hasData))
            return QueryStoreState.Off;

        // Readable but not one of the named states: a read-only replica holding replicated data
        // (local state OFF), or a READ* state this build does not know yet.
        return state != null && state.StartsWith("READ", StringComparison.OrdinalIgnoreCase)
            ? QueryStoreState.ReadOnly
            : QueryStoreState.ReadOnlyReplica;
    }

    /// <summary>
    /// One database's totals over a range. An interval that is only partly in the range gives the
    /// part of its totals that its time in the range is of the whole, as
    /// <see cref="QueryStoreTimeline.Spread"/> does for the slicer: the open interval is shared up to
    /// the end of the current hour.
    /// </summary>
    internal const string DatabaseMetricsSql = @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT
    SUM(rs.avg_cpu_time * rs.count_executions * s.share) / 1000.0,
    SUM(rs.avg_duration * rs.count_executions * s.share) / 1000.0,
    SUM(rs.count_executions * s.share),
    SUM(rs.avg_logical_io_reads * rs.count_executions * s.share),
    SUM(rs.avg_logical_io_writes * rs.count_executions * s.share),
    SUM(rs.avg_physical_io_reads * rs.count_executions * s.share),
    SUM(rs.avg_query_max_used_memory * rs.count_executions * s.share) * 8.0 / 1024.0
FROM sys.query_store_runtime_stats AS rs
JOIN sys.query_store_runtime_stats_interval AS rsi
    ON rs.runtime_stats_interval_id = rsi.runtime_stats_interval_id
CROSS APPLY
(
    SELECT
        current_hour_end = DATEADD(HOUR, DATEDIFF(HOUR, 0, GETUTCDATE()) + 1, 0)
) AS n
CROSS APPLY
(
    SELECT
        covered_to =
            CASE
                WHEN n.current_hour_end > rsi.start_time
                AND  n.current_hour_end < rsi.end_time
                THEN n.current_hour_end
                ELSE rsi.end_time
            END
) AS c
CROSS APPLY
(
    SELECT
        share =
            CASE
                WHEN c.covered_to <= @start
                THEN 0e0
                WHEN rsi.start_time >= @start
                AND  c.covered_to <= @end
                THEN 1e0
                ELSE
                    1e0 *
                    DATEDIFF
                    (
                        SECOND,
                        CASE WHEN rsi.start_time > @start THEN rsi.start_time ELSE @start END,
                        CASE WHEN c.covered_to < @end THEN c.covered_to ELSE @end END
                    ) /
                    DATEDIFF(SECOND, rsi.start_time, c.covered_to)
            END
) AS s
WHERE rsi.end_time > @start AND rsi.start_time < @end;";

    private static async Task<DatabaseMetrics> FetchDatabaseMetricsAsync(
        string masterConnectionString, string database,
        DateTime startUtc, DateTime endUtc, CancellationToken ct)
    {
        var connStr = BuildDbConnectionString(masterConnectionString, database);
        const string sql = DatabaseMetricsSql;

        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.Add(new SqlParameter("@start", startUtc));
        cmd.Parameters.Add(new SqlParameter("@end", endUtc));
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var metrics = new DatabaseMetrics { DatabaseName = database };
        if (await reader.ReadAsync(ct) && !reader.IsDBNull(0))
        {
            metrics.TotalCpu = reader.GetDouble(0);
            metrics.TotalDuration = reader.GetDouble(1);
            metrics.TotalExecutions = reader.GetDouble(2);
            metrics.TotalReads = reader.GetDouble(3);
            metrics.TotalWrites = reader.GetDouble(4);
            metrics.TotalPhysicalReads = reader.GetDouble(5);
            metrics.TotalMemory = reader.GetDouble(6);
        }
        return metrics;
    }

    /// <summary>One database's hourly buckets for the overview's slicer.</summary>
    internal const string DatabaseTimeSlicesSql = @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT
    DATEADD(HOUR, DATEDIFF(HOUR, 0, rsi.start_time), 0) AS bucket_hour,
    SUM(rs.avg_cpu_time * rs.count_executions) / 1000.0,
    SUM(rs.avg_duration * rs.count_executions) / 1000.0,
    SUM(rs.avg_logical_io_reads * rs.count_executions),
    SUM(rs.avg_logical_io_writes * rs.count_executions),
    SUM(rs.avg_physical_io_reads * rs.count_executions),
    SUM(rs.avg_query_max_used_memory * rs.count_executions) * 8.0 / 1024.0,
    SUM(rs.count_executions),
    " + QueryStoreService.BucketMinutes + @" AS bucket_minutes
FROM sys.query_store_runtime_stats rs
JOIN sys.query_store_runtime_stats_interval rsi
    ON rs.runtime_stats_interval_id = rsi.runtime_stats_interval_id
WHERE rsi.end_time > DATEADD(DAY, -@daysBack, GETUTCDATE())
GROUP BY DATEADD(HOUR, DATEDIFF(HOUR, 0, rsi.start_time), 0)
ORDER BY bucket_hour;";

    private static async Task<List<DatabaseTimeSlice>> FetchDatabaseTimeSlicesAsync(
        string masterConnectionString, string database, int daysBack, CancellationToken ct)
    {
        var connStr = BuildDbConnectionString(masterConnectionString, database);
        const string sql = DatabaseTimeSlicesSql;

        var rows = new List<DatabaseTimeSlice>();
        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.Add(new SqlParameter("@daysBack", daysBack));
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            rows.Add(new DatabaseTimeSlice
            {
                DatabaseName = database,
                IntervalStartUtc = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
                TotalCpu = reader.GetDouble(1),
                TotalDuration = reader.GetDouble(2),
                TotalReads = reader.GetDouble(3),
                TotalWrites = reader.GetDouble(4),
                TotalPhysicalReads = reader.GetDouble(5),
                TotalMemory = reader.GetDouble(6),
                TotalExecutions = reader.GetInt64(7),
                BucketMinutes = reader.IsDBNull(8) ? null : reader.GetInt32(8),
            });
        }
        return rows;
    }

    /// <summary>
    /// Wait amount for one database, by the hour an interval started in. Idle and User Wait are left
    /// out, the same exclusion the per-database wait ribbon uses, so the overview and the ribbon
    /// count the same waits. Every execution type counts, as in the overview's other figures. The
    /// wait_ratio is per hour: <see cref="ReadWaitAmount"/> divides it by the hours the bucket
    /// covers, which come from all of its intervals, as on the ribbon.
    /// </summary>
    internal const string DatabaseWaitAmountSql = @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT
    w.bucket_hour,
    w.wait_ratio,
    h.bucket_minutes
FROM
(
    SELECT
        bucket_hour = DATEADD(HOUR, DATEDIFF(HOUR, 0, rsi.start_time), 0),
        wait_ratio =
            CAST
            (
                COALESCE(1.0 * SUM(ws.total_query_wait_time_ms) / (3600.0 * 1000.0), 0.0)
                AS float
            )
    FROM sys.query_store_wait_stats AS ws
    JOIN sys.query_store_runtime_stats_interval AS rsi
        ON ws.runtime_stats_interval_id = rsi.runtime_stats_interval_id
    WHERE rsi.end_time > @start AND rsi.start_time < @end
    " + QueryStoreService.WaitCategoryExclusion + @"
    GROUP BY
        DATEADD(HOUR, DATEDIFF(HOUR, 0, rsi.start_time), 0)
) AS w
/* The hour's length comes from all of its intervals. A quiet one has no wait rows. */
JOIN
(
    SELECT
        bucket_hour = DATEADD(HOUR, DATEDIFF(HOUR, 0, rsi.start_time), 0),
        bucket_minutes = " + QueryStoreService.BucketMinutes + @"
    FROM sys.query_store_runtime_stats_interval AS rsi
    WHERE rsi.end_time > @start AND rsi.start_time < @end
    GROUP BY
        DATEADD(HOUR, DATEDIFF(HOUR, 0, rsi.start_time), 0)
) AS h
    ON h.bucket_hour = w.bucket_hour
ORDER BY w.bucket_hour;";

    /// <summary>
    /// One row of <see cref="DatabaseWaitAmountSql"/>. The ratio is the bucket's waits over the time
    /// it covers: an hour, or a day for a daily interval, the open one at its full length.
    /// </summary>
    internal static DatabaseWaitAmountTimeSlice ReadWaitAmount(IDataRecord row, string database)
    {
        int? minutes = row.IsDBNull(2) ? null : row.GetInt32(2);
        return new DatabaseWaitAmountTimeSlice
        {
            DatabaseName = database,
            IntervalStartUtc = DateTime.SpecifyKind(row.GetDateTime(0), DateTimeKind.Utc),
            WaitAmountHours = row.GetDouble(1) / QueryStoreTimeline.Coverage(minutes).TotalHours,
            BucketMinutes = minutes,
        };
    }

	private static async Task<List<DatabaseWaitAmountTimeSlice>> FetchDatabaseWaitAmountAsync(
		string masterConnectionString, string database,
		DateTime startUtc, DateTime endUtc, CancellationToken ct)
	{
		var connStr = BuildDbConnectionString(masterConnectionString, database);
		const string sql = DatabaseWaitAmountSql;

		var rows = new List<DatabaseWaitAmountTimeSlice>();
		await using var conn = new SqlConnection(connStr);
		await conn.OpenAsync(ct);
		await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
		cmd.Parameters.Add(new SqlParameter("@start", startUtc));
		cmd.Parameters.Add(new SqlParameter("@end", endUtc));
		await using var reader = await cmd.ExecuteReaderAsync(ct);

		while (await reader.ReadAsync(ct))
		{
			rows.Add(ReadWaitAmount(reader, database));
		}
		return rows;
	}
}
