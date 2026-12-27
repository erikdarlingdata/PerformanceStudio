using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Server;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

#pragma warning disable CA1707 // Identifiers should not contain underscores (MCP snake_case convention)

namespace PlanViewer.App.Mcp;

[McpServerToolType]
public sealed class McpQueryStoreTools
{
    [McpServerTool(Name = "check_query_store")]
    [Description("Checks whether Query Store is enabled and accessible on a database. " +
        "Use this before calling get_query_store_top to verify the target database supports Query Store.")]
    public static async Task<string> CheckQueryStore(
        ConnectionStore connectionStore,
        ICredentialService credentialService,
        [Description("Server name from get_connections.")] string connection_name,
        [Description("Database name to check.")] string database,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var conn = FindConnection(connectionStore, connection_name);
            if (conn == null)
                return ConnectionNotFound(connectionStore, connection_name);

            var connectionString = conn.GetConnectionString(credentialService, database);
            var (enabled, state, readOnlyReplica) = await QueryStoreService
                .CheckEnabledAsync(connectionString, cancellationToken)
                .ConfigureAwait(false);

            return JsonSerializer.Serialize(new
            {
                server = conn.ServerName,
                database,
                query_store_enabled = enabled,
                state,
                read_only_replica = readOnlyReplica
            }, McpHelpers.JsonOptions);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            /* The client cancelled the call, so there is nothing to report to it. SqlClient reports
               a cancel that lands while the server is still running the query as a SqlException
               ("Operation cancelled by user."), not an OperationCanceledException, so it would be
               returned below as a failure (#628). */
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (Exception ex)
        {
            return McpHelpers.FormatError("check_query_store", ex);
        }
    }

    [McpServerTool(Name = "get_query_store_top")]
    [Description("Fetches the top N queries from Query Store ranked by the specified metric. " +
        "Uses the application's built-in Query Store query: no arbitrary SQL is executed. " +
        "Each fetched plan is automatically loaded into the application for further analysis " +
        "with analyze_plan, get_plan_warnings, etc. Returns summary stats and session IDs. " +
        "Each plan has its total and per-execution average CPU, duration, logical reads, logical writes, " +
        "physical reads and memory used (in MB). " +
        "When the application is full, the oldest plans an earlier call loaded are closed to make room " +
        "and their ids are listed in evicted_session_ids; plans opened in the application's tabs are never closed. " +
        "Optional filters narrow results server-side by query_id, plan_id, query_hash, " +
        "plan_hash, module name (schema.name, supports % wildcards), query text (query_text_search / query_text_search_not), " +
        "minimum execution count or average duration/CPU thresholds, execution type, and query-id / plan-id include/ignore lists.")]
    public static async Task<string> GetQueryStoreTop(
        PlanSessionManager sessionManager,
        PlanOperations operations,
        ConnectionStore connectionStore,
        ICredentialService credentialService,
        [Description("Server name from get_connections.")] string connection_name,
        [Description("Database name to query.")] string database,
        CancellationToken cancellationToken,
        [TopWithinSessionLimit(PlanOperations.DefaultMaxSessions)] int top = 10,
        [Description("Ranking metric: cpu, avg-cpu, duration, avg-duration, reads, avg-reads, " +
            "writes, avg-writes, physical-reads, avg-physical-reads, memory, avg-memory, executions. " +
            "Default: cpu.")] string order_by = "cpu",
        [Description("Hours of history to include. Default 24, max 168.")] int hours_back = 24,
        [Description("Filter by Query Store query ID. Returns every plan of that query in the time window, not only its top plan.")] long? query_id = null,
        [Description("Filter by Query Store plan ID.")] long? plan_id = null,
        [Description("Filter by query hash: 16 hex digits, with or without 0x, e.g. 0x1AB2C3D4E5F60718.")] string? query_hash = null,
        [Description("Filter by query plan hash: 16 hex digits, with or without 0x, e.g. 0x1AB2C3D4E5F60718.")] string? plan_hash = null,
        [Description("Filter by module name (schema.name, supports % wildcards).")] string? module = null,
        [Description("Filter to queries whose SQL text contains this string. Matched with SQL LIKE (auto-wrapped in %); % _ [ ] act as wildcards.")] string? query_text_search = null,
        [Description("Exclude queries whose SQL text contains this string. Matched with SQL LIKE (auto-wrapped in %); % _ [ ] act as wildcards. Inverse of query_text_search.")] string? query_text_search_not = null,
        [Description("When true, treat [ ] _ in query_text_search / query_text_search_not as literal characters instead of LIKE wildcards. Default false.")] bool escape_brackets = false,
        [Description("Filter by execution type: regular, aborted, exception, or failed (= aborted + exception).")] string? execution_type = null,
        [Description("Only include plans executed at least this many times (the plan's total execution count over the selected time window). Values <= 0 mean no filter.")] long? min_executions = null,
        [Description("Only include plans whose average duration per execution over the selected time window is at least this many milliseconds. Values <= 0 mean no filter.")] long? min_duration_ms = null,
        [Description("Only include plans whose average CPU time per execution over the selected time window is at least this many milliseconds. Values <= 0 mean no filter.")] long? min_cpu_ms = null,
        [Description("Comma-separated Query Store query IDs to include, e.g. \"123,456\". Only these query IDs are returned, with every plan of each in the time window.")] string? include_query_ids = null,
        [Description("Comma-separated Query Store query IDs to exclude, e.g. \"123,456\".")] string? ignore_query_ids = null,
        [Description("Comma-separated Query Store plan IDs to include, e.g. \"12,34\".")] string? include_plan_ids = null,
        [Description("Comma-separated Query Store plan IDs to exclude, e.g. \"12,34\".")] string? ignore_plan_ids = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        /* Taken before the plans are fetched: this call may close only the MCP sessions that exist
           now. A session opened later, by this call or by one running beside it, is out of reach. */
        var evictCeiling = sessionManager.BeginMcpCall();
        try
        {
            // Validate parameters
            /* Every plan returned is opened as a session, so a larger number could not all load. */
            if (top < 1 || top > PlanOperations.DefaultMaxSessions)
                return $"Invalid top value. Must be between 1 and {PlanOperations.DefaultMaxSessions}.";
            if (hours_back < 1 || hours_back > 168)
                return "Invalid hours_back value. Must be between 1 and 168.";
            /* The query lowercases order_by and ranks by CPU for a value it does not know, so a
               misspelled metric would come back labelled with the misspelling (the CLI refuses it
               too). */
            if (!QueryStoreService.IsKnownOrderBy(order_by))
                return $"Invalid order_by value '{McpHelpers.Truncate(order_by, 64)}'. " +
                    $"Must be one of: {string.Join(", ", QueryStoreService.OrderByValues)}.";

            /* The query converts a hash to binary(8), so a value it cannot convert is refused here, by
               argument name (#941). */
            if (!string.IsNullOrWhiteSpace(query_hash))
            {
                if (!QueryStoreFilter.TryNormalizeHash(query_hash, out var hash))
                    return BadHashMessage("query_hash");
                query_hash = hash;
            }
            if (!string.IsNullOrWhiteSpace(plan_hash))
            {
                if (!QueryStoreFilter.TryNormalizeHash(plan_hash, out var hash))
                    return BadHashMessage("plan_hash");
                plan_hash = hash;
            }

            var conn = FindConnection(connectionStore, connection_name);
            if (conn == null)
                return ConnectionNotFound(connectionStore, connection_name);

            string[]? executionTypes;
            long[]? includeQueryIds;
            long[]? ignoreQueryIds;
            long[]? includePlanIds;
            long[]? ignorePlanIds;
            try
            {
                executionTypes = QueryStoreFilter.ParseExecutionType(execution_type);
                includeQueryIds = QueryStoreFilter.ParseIdList(include_query_ids);
                ignoreQueryIds = QueryStoreFilter.ParseIdList(ignore_query_ids);
                includePlanIds = QueryStoreFilter.ParseIdList(include_plan_ids);
                ignorePlanIds = QueryStoreFilter.ParseIdList(ignore_plan_ids);
            }
            catch (ArgumentException ex)
            {
                return ex.Message;
            }

            QueryStoreFilter? filter = null;
            if (query_id != null || plan_id != null ||
                query_hash != null || plan_hash != null || module != null || query_text_search != null ||
                executionTypes != null ||
                query_text_search_not != null || min_executions != null || min_duration_ms != null || min_cpu_ms != null ||
                includeQueryIds != null || ignoreQueryIds != null || includePlanIds != null || ignorePlanIds != null)
            {
                filter = new QueryStoreFilter
                {
                    QueryId = query_id,
                    PlanId = plan_id,
                    QueryHash = query_hash,
                    QueryPlanHash = plan_hash,
                    ModuleName = module,
                    QueryTextSearch = query_text_search,
                    QueryTextSearchNot = query_text_search_not,
                    EscapeBrackets = escape_brackets,
                    ExecutionTypeDescs = executionTypes,
                    MinExecutions = min_executions,
                    MinDurationMs = min_duration_ms,
                    MinCpuMs = min_cpu_ms,
                    IncludeQueryIds = includeQueryIds,
                    IgnoreQueryIds = ignoreQueryIds,
                    IncludePlanIds = includePlanIds,
                    IgnorePlanIds = ignorePlanIds,
                };
            }

            var connectionString = conn.GetConnectionString(credentialService, database);

            // Check Query Store is enabled first
            var (enabled, state, readOnlyReplica) = await QueryStoreService
                .CheckEnabledAsync(connectionString, cancellationToken)
                .ConfigureAwait(false);
            if (!enabled)
                return NotEnabledMessage(database, state, readOnlyReplica);

            // Fetch plans using the app's built-in query
            var plans = await QueryStoreService.FetchTopPlansAsync(
                connectionString,
                top,
                order_by,
                hours_back,
                filter,
                cancellationToken).ConfigureAwait(false);

            if (plans.Count == 0)
                return NoPlansMessage(database, hours_back, filter);

            // Fetch server metadata for Rule 38 (Standard Edition DOP limitation)
            ServerMetadata? serverMetadata = null;
            try
            {
                serverMetadata = await ServerMetadataService
                    .FetchServerMetadataAsync(connectionString, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Non-fatal: analysis continues without server context
            }

            /* Sessions this call opens belong to MCP. When the catalog is full, the oldest MCP-owned
               sessions from before this call began are closed to make room; sessions opened since
               (by this call or a parallel one) and the ones the desktop opened for its tabs are never
               closed. */
            var evictedSessionIds = new List<string>();

            // Parse and register each plan with PlanSessionManager
            var results = plans.Select(qsPlan => OpenPlan(
                qsPlan, database, conn.ServerName, serverMetadata, sessionManager, operations,
                evictCeiling, evictedSessionIds, cancellationToken)).ToList();

            return JsonSerializer.Serialize(new
            {
                server = conn.ServerName,
                database,
                order_by,
                hours_back,
                plan_count = results.Count,
                evicted_session_ids = evictedSessionIds,
                evicted_note = evictedSessionIds.Count == 0 ? null : EvictedNote,
                plans = results
            }, McpHelpers.JsonOptions);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            /* The client cancelled the call, so there is nothing to report to it. SqlClient reports
               a cancel that lands while the server is still running the query as a SqlException
               ("Operation cancelled by user."), not an OperationCanceledException, so it would be
               returned below as a failure (#628). */
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (Exception ex)
        {
            return McpHelpers.FormatError("get_query_store_top", ex);
        }
    }

    /// <summary>
    /// Opens one fetched plan as an MCP session and gives its row of the answer. A plan that cannot
    /// be opened gives a row that says why.
    /// </summary>
    internal static object OpenPlan(
        QueryStorePlan qsPlan, string database, string serverName, ServerMetadata? serverMetadata,
        PlanSessionManager sessionManager, PlanOperations operations, long evictCeiling,
        List<string> evictedSessionIds, CancellationToken cancellationToken)
    {
        var sessionId = Guid.NewGuid().ToString();
        var label = $"QS:{database} Q{qsPlan.QueryId} P{qsPlan.PlanId}";

        if (string.IsNullOrEmpty(qsPlan.PlanXml))
            return PlanRow(
                qsPlan, "", label, warningCount: 0, missingIndexCount: 0,
                loadError: NoStoredPlan);

        try
        {
            var xml = qsPlan.PlanXml
                .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
            /* Refuse a plan over the admission size limit before the parse and analysis
               spend time on it. */
            var sourceBytes = MeasurePlanXml(xml);
            cancellationToken.ThrowIfCancellationRequested();
            var parsed = PlanAnalysisPipeline.Analyze(
                xml,
                AnalyzerConfig.Default,
                serverMetadata,
                cancellationToken);
            /* #589: a plan the parser refuses, such as one past the depth limit, comes
               back with ParseError set and no statements. Report it in load_error, not
               as a loaded plan with no warnings. */
            if (!string.IsNullOrWhiteSpace(parsed.ParseError))
                throw new InvalidOperationException($"Could not parse plan XML: {parsed.ParseError}");
            var session = CaptureSession(
                sessionId,
                label,
                parsed,
                qsPlan.QueryText,
                serverName, database,
                AzureSql.IsAzureSqlDatabase(serverMetadata?.EngineEdition, serverName),
                serverMetadata);
            AdmitMcpSession(
                sessionManager,
                operations,
                session,
                sourceBytes,
                evictCeiling,
                evictedSessionIds,
                cancellationToken);

            return PlanRow(
                qsPlan, sessionId, label, session.WarningCount, session.MissingIndexCount, loadError: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Return bounded failure context without exposing a stack trace.
            return PlanRow(
                qsPlan, "", label, warningCount: 0, missingIndexCount: 0,
                loadError: McpHelpers.Truncate(ex.Message, 512));
        }
    }

    internal const string NoStoredPlan = "No plan stored: Query Store has no plan XML for this plan.";

    /// <summary>
    /// One plan of the answer, opened (<paramref name="loadError"/> null) or not. It carries the total
    /// and the average behind every order_by value. Memory is the memory used, which Query Store keeps
    /// in 8 KB pages, given in MB as the application's grid shows it.
    /// </summary>
    internal static object PlanRow(
        QueryStorePlan qsPlan,
        string sessionId,
        string label,
        int warningCount,
        int missingIndexCount,
        string? loadError) => new
    {
        session_id = sessionId,
        query_id = qsPlan.QueryId,
        plan_id = qsPlan.PlanId,
        query_hash = qsPlan.QueryHash,
        query_plan_hash = qsPlan.QueryPlanHash,
        module_name = string.IsNullOrEmpty(qsPlan.ModuleName) ? null : qsPlan.ModuleName,
        label,
        query_text = McpHelpers.Truncate(qsPlan.QueryText, 500),
        executions = qsPlan.CountExecutions,
        total_cpu_ms = qsPlan.TotalCpuTimeUs / 1000.0,
        avg_cpu_ms = qsPlan.AvgCpuTimeUs / 1000.0,
        total_duration_ms = qsPlan.TotalDurationUs / 1000.0,
        avg_duration_ms = qsPlan.AvgDurationUs / 1000.0,
        total_logical_reads = qsPlan.TotalLogicalIoReads,
        avg_logical_reads = qsPlan.AvgLogicalIoReads,
        total_logical_writes = qsPlan.TotalLogicalIoWrites,
        avg_logical_writes = qsPlan.AvgLogicalIoWrites,
        total_physical_reads = qsPlan.TotalPhysicalIoReads,
        avg_physical_reads = qsPlan.AvgPhysicalIoReads,
        total_memory_mb = qsPlan.TotalMemoryGrantPages * 8.0 / 1024.0,
        avg_memory_mb = qsPlan.AvgMemoryGrantPages * 8.0 / 1024.0,
        warning_count = warningCount,
        missing_index_count = missingIndexCount,
        last_executed_utc = qsPlan.LastExecutedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        loaded = loadError is null,
        load_error = loadError
    };

    private static string BadHashMessage(string argument) =>
        $"Invalid {argument} value. Use 16 hex digits, with or without 0x, such as 0x1AB2C3D4E5F60718.";

    internal const string EvictedNote =
        "The application keeps a limited number of plans open. To make room for these plans it closed " +
        "the oldest plans an earlier Query Store call loaded (the ids in evicted_session_ids). " +
        "Fetch such a plan again with get_query_store_top to analyze it. Plans opened in the " +
        "application's own tabs are never closed this way.";

    /// <summary>
    /// The tool arguments of <paramref name="filter"/> that narrow the fetch, named as the tool names
    /// them. A value the query ignores (blank text, a threshold of 0 or less, an empty list, an
    /// execution type of "any") is not listed.
    /// </summary>
    internal static List<string> ActiveFilterNames(QueryStoreFilter? filter)
    {
        var names = new List<string>();
        if (filter == null)
            return names;
        if (filter.QueryId != null) names.Add("query_id");
        if (filter.PlanId != null) names.Add("plan_id");
        if (!string.IsNullOrWhiteSpace(filter.QueryHash)) names.Add("query_hash");
        if (!string.IsNullOrWhiteSpace(filter.QueryPlanHash)) names.Add("plan_hash");
        if (!string.IsNullOrWhiteSpace(filter.ModuleName)) names.Add("module");
        if (!string.IsNullOrWhiteSpace(filter.QueryTextSearch)) names.Add("query_text_search");
        if (!string.IsNullOrWhiteSpace(filter.QueryTextSearchNot)) names.Add("query_text_search_not");
        if (filter.ExecutionTypeDescs is { Length: > 0 }) names.Add("execution_type");
        if (filter.MinExecutions > 0) names.Add("min_executions");
        if (filter.MinDurationMs > 0) names.Add("min_duration_ms");
        if (filter.MinCpuMs > 0) names.Add("min_cpu_ms");
        if (filter.IncludeQueryIds is { Length: > 0 }) names.Add("include_query_ids");
        if (filter.IgnoreQueryIds is { Length: > 0 }) names.Add("ignore_query_ids");
        if (filter.IncludePlanIds is { Length: > 0 }) names.Add("include_plan_ids");
        if (filter.IgnorePlanIds is { Length: > 0 }) names.Add("ignore_plan_ids");
        return names;
    }

    /// <summary>The answer for a database whose Query Store cannot be read.</summary>
    internal static string NotEnabledMessage(string database, string? state, bool readOnlyReplica)
    {
        var named = !string.IsNullOrEmpty(state);
        return readOnlyReplica
            ? $"[{database}] is a read-only replica with no Query Store data to read{(named ? $" (state: {state})" : "")}. Enable Query Store on the primary replica."
            : $"Query Store is not enabled on [{database}].{(named ? $" State: {state}." : "")}";
    }

    /// <summary>
    /// The answer for a fetch that returned no plans. With a filter in play the window may well hold
    /// data that the filter excludes, so the message says that no query matched and names the filters,
    /// instead of claiming the database has no Query Store data.
    /// </summary>
    internal static string NoPlansMessage(string database, int hoursBack, QueryStoreFilter? filter)
    {
        var names = ActiveFilterNames(filter);
        return names.Count == 0
            ? $"No Query Store data found in [{database}] for the last {hoursBack} hours."
            : $"No query in [{database}] matched the filters ({string.Join(", ", names)}) " +
              $"in the last {hoursBack} hours.";
    }

    internal const string NoRoomMessage =
        "No room to open this plan: the open plans in the application (its own tabs and " +
        "the plans from this call) fill the session limit or the memory budget. " +
        "Close plans in the application, or ask for fewer plans.";

    internal const string HeldByAnotherLoadMessage =
        "No room to open this plan: another Query Store load running at the same time as this one " +
        "holds the room. Try again when it ends.";

    internal const string PlanTooLargeMessage =
        "This plan is too large to open: its XML is over the size limit for a plan.";

    /// <summary>
    /// The size of a plan's XML in UTF-8 bytes, the figure the budget charges for its source. Throws a
    /// fixed message, without touching the plan text, when that is over the limit a plan may have, so
    /// the parse and analysis never start on it. The parser itself refuses a plan over
    /// <c>PlanXml.MaxCharacters</c> characters, but a plan of mostly multi-byte characters can be under
    /// that count and still over this byte limit.
    /// </summary>
    internal static long MeasurePlanXml(string planXml)
    {
        ArgumentNullException.ThrowIfNull(planXml);
        var bytes = Encoding.UTF8.GetByteCount(planXml);
        if (bytes > PlanOperations.DefaultMaxPlanFileBytes)
            throw new InvalidOperationException(PlanTooLargeMessage);
        return bytes;
    }

    /// <summary>
    /// Admits a Query Store plan as an MCP-owned session. When the session count or the retained-bytes
    /// budget has no room, closes the oldest MCP-owned session numbered at or below
    /// <paramref name="evictCeiling"/> (see <see cref="PlanSessionManager.BeginMcpCall"/>) and tries
    /// again, recording each closed id in <paramref name="evicted"/>. Only those two refusals lead to a
    /// close. A plan that alone is over the whole budget closes nothing, and neither does a plan for
    /// which closing every session in reach could not make room: it fails with a message that says why,
    /// and the earlier plans stay open. Sessions opened after the ceiling was taken and desktop-owned
    /// sessions are never closed. Any other failure, such as a duplicate session id, propagates with its
    /// own message and closes nothing.
    /// </summary>
    internal static void AdmitMcpSession(
        PlanSessionManager sessionManager,
        PlanOperations operations,
        PlanSession session,
        long sourceBytes,
        long evictCeiling,
        IList<string> evicted,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var result = operations.TryAdmitSnapshot(session, sourceBytes, cancellationToken, out _);
            switch (result)
            {
                case PlanOperations.PlanAdmissionResult.Admitted:
                    sessionManager.MarkMcpOwned(session.SessionId, evictCeiling);
                    return;

                case PlanOperations.PlanAdmissionResult.TooLargeForBudget:
                    throw new InvalidOperationException(
                        "This plan is too large to open: its estimated memory use is over the whole " +
                        "retained-analysis budget, so closing other plans would not make room for it.");

                default:
                    /* Closing a plan nobody can get back is only right when it can cure the refusal.
                       The desktop's own tabs fill the catalog without a cap, and the plans this call
                       opened fill the budget, so closing every earlier plan can still leave no room. */
                    var evictable = sessionManager.GetEvictableMcpSessions(evictCeiling);
                    var estimate = PlanOperations.EstimateSnapshotBytes(session, sourceBytes, cancellationToken);
                    if (evictable.Count == 0 || !operations.CanMakeRoomByClosing(evictable, estimate))
                    {
                        /* When the plans of a load running beside this one are what is in the way, the
                           user has nothing to close: the same call gets in once that load ends (#941). */
                        var beside = sessionManager.GetMcpSessionsOpenedBeside(evictCeiling);
                        throw new InvalidOperationException(
                            beside.Count > 0 && operations.CanMakeRoomByClosing(evictable.Concat(beside), estimate)
                                ? HeldByAnotherLoadMessage
                                : NoRoomMessage);
                    }

                    var closed = sessionManager.EvictOldestMcpOwned(operations, evictCeiling);
                    if (closed is null)
                        throw new InvalidOperationException(NoRoomMessage);

                    evicted.Add(closed);
                    break;
            }
        }
    }

    internal static PlanSession CaptureSession(
        string sessionId,
        string label,
        ParsedPlan parsed,
        string? queryText,
        string connectionInfo,
        string? database,
        bool isAzureSqlDb,
        ServerMetadata? serverMetadata = null)
    {
        /* Query Store keeps the full query_sql_text, so a statement past the showplan cap gets its
           complete text in the analysis the same way a session-captured plan does (#502). */
        var analysis = ResultMapper.Map(parsed, "query-store", serverMetadata, queryText);

        /* #456 follow-up: the counts used to come from a second walk over batch.Statements while
           the Analysis stored on this very session is mapped from PlanStatements.EnumerateAll —
           stored procedure and UDF bodies included, node-level warnings counted — so a Query
           Store EXEC plan registered statement_count 1 and warning_count 0 alongside an analysis
           full of findings. The counts now come from that analysis's own summary: one source, and
           nothing left to disagree with what an MCP client reads. */
        var session = new PlanSession
        {
            SessionId = sessionId,
            Label = label,
            Source = "query-store",
            Plan = parsed,
            Analysis = analysis,
            RawPlanXml = parsed.RawXml,
            DatabaseName = database,
            QueryText = queryText,
            ConnectionInfo = connectionInfo,
            CapturedOnAzureSqlDatabase = () => isAzureSqlDb,
            StatementCount = analysis.Summary.TotalStatements,
            HasActualStats = analysis.Summary.HasActualStats,
            WarningCount = analysis.Summary.TotalWarnings,
            CriticalWarningCount = analysis.Summary.CriticalWarnings,
            MissingIndexCount = analysis.Summary.MissingIndexes
        };

        parsed.RawXml = string.Empty;
        parsed.Batches.Clear();
        return session;
    }

    private static Core.Models.ServerConnection? FindConnection(
        ConnectionStore store, string name)
    {
        var connections = store.Load();
        return connections.FirstOrDefault(c =>
            c.ServerName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(c.DisplayName) &&
             c.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase)));
    }

    private static string ConnectionNotFound(ConnectionStore store, string name)
    {
        var connections = store.Load();
        if (connections.Count == 0)
            return "No saved connections. Add a connection in the application via the query editor toolbar.";
        var available = string.Join(", ", connections.Select(c =>
            string.IsNullOrEmpty(c.DisplayName) ? c.ServerName : $"{c.DisplayName} ({c.ServerName})"));
        return $"Connection '{name}' not found. Available: {available}";
    }
}

/// <summary>
/// The description of <c>get_query_store_top</c>'s <c>top</c>. An attribute argument cannot build a
/// string from a number, so the limit is handed over and the text made here.
/// </summary>
internal sealed class TopWithinSessionLimitAttribute(int limit)
    : DescriptionAttribute($"Number of top queries to return. Default 10, max {limit}.");
