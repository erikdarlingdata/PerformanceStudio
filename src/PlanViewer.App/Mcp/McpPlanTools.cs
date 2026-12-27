using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Server;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

#pragma warning disable CA1707 // Identifiers should not contain underscores (MCP snake_case convention)

namespace PlanViewer.App.Mcp;

[McpServerToolType]
public sealed class McpPlanTools
{
    [McpServerTool(Name = "list_plans")]
    [Description("Lists all execution plans currently loaded in the application. Returns session IDs, labels, " +
        "statement counts, warning counts (critical and warning findings, not info findings), and source type " +
        "(file, pasted, estimated, executed or query-store). " +
        "Label is the name the app's Compare Plans picker shows. server is where the plan came from, null when unknown. " +
        "database is for the whole plan: a Query Store plan's own, else the one its statements name. " +
        "When they name none, it is the database the plan was run in. " +
        "It is null when unknown, or when they name several. Statements inside a function count too. " +
        "get_repro_script chooses the database for each statement on its own. " +
        "Use this first to discover available plans.")]
    public static string ListPlans(PlanSessionManager sessionManager)
    {
        var sessions = sessionManager.GetAllSessions();
        if (sessions.Count == 0)
            return "No plans are currently loaded in the application. Open a .sqlplan file or paste plan XML to get started.";

        return JsonSerializer.Serialize(new { plans = sessions }, McpHelpers.JsonOptions);
    }

    [McpServerTool(Name = "get_connections")]
    [Description("Lists saved SQL Server connections. Returns server names and authentication types only: " +
        "credentials are never exposed. Use connection names with Query Store tools.")]
    public static string GetConnections(ConnectionStore connectionStore)
    {
        var connections = connectionStore.Load();
        if (connections.Count == 0)
            return "No saved connections. Add a connection in the application via the query editor toolbar.";

        var safe = connections.Select(c => new
        {
            name = c.ServerName,
            display_name = string.IsNullOrEmpty(c.DisplayName) ? c.ServerName : c.DisplayName,
            auth_type = c.AuthenticationDisplay
        });

        return JsonSerializer.Serialize(new { connections = safe }, McpHelpers.JsonOptions);
    }

    [McpServerTool(Name = "analyze_plan")]
    [Description("Returns the full JSON analysis result for a loaded plan. Includes all statements, warnings, " +
        "missing indexes, parameters, operator tree, memory grants, and wait stats. " +
        "Each statement also lists statistics_loaded: the statistics the optimizer loaded while compiling the statement " +
        "(OptimizerStatsUsage; the plan does not say which drove the estimates), most-modified first, capped at statistics_cap, " +
        "with modification_count, table_rows, modified_percent, stale_at_compile (true when modification_count passed the " +
        "SQL Server 2016+ automatic update threshold at compatibility level 130 or higher, using the plan's table cardinality n: " +
        "500 when n is 500 or less, otherwise the smaller of 500 + 0.2 x n and sqrt(1000 x n): a lead about the statistic's " +
        "state at compile, not a cause of the estimate or plan shape; approximate, since SQL Server measures rows at the " +
        "statistic's last update and temp tables use other thresholds, and compatibility levels below 130 use 500 + 20% of " +
        "the rows; null when table_rows is null), last_update (server local time) and sampling_percent as of compile; " +
        "statistics_status says recorded, not_in_plan or no_query_plan. " +
        "This is the primary tool for understanding plan quality. Use list_plans first to get session_id values.")]
    public static Task<string> AnalyzePlan(
        PlanSessionManager sessionManager,
        PlanOperations operations,
        [Description("The session_id from list_plans.")] string session_id,
        CancellationToken cancellationToken)
    {
        var session = sessionManager.GetSession(session_id);
        if (session == null)
            return Task.FromResult(SessionNotFound(sessionManager, session_id));

        try
        {
            using var queryScope = operations.AcquireQueryScope(cancellationToken);
            var result = operations.GetAnalysisForRequest(session, cancellationToken);
            return Task.FromResult(AnalysisJson.Serialize(result, McpHelpers.JsonOptions, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Task.FromResult(McpHelpers.FormatError("analyze_plan", ex));
        }
    }

    [McpServerTool(Name = "get_plan_summary")]
    [Description("Returns a concise human-readable text summary of a loaded plan: statement count, warnings, " +
        "missing indexes, cost, DOP, memory grants. Faster than analyze_plan for quick assessment.")]
    public static Task<string> GetPlanSummary(
        PlanSessionManager sessionManager,
        PlanOperations operations,
        [Description("The session_id from list_plans.")] string session_id,
        CancellationToken cancellationToken)
    {
        var session = sessionManager.GetSession(session_id);
        if (session == null)
            return Task.FromResult(SessionNotFound(sessionManager, session_id));

        try
        {
            using var queryScope = operations.AcquireQueryScope(cancellationToken);
            var summary = TextFormatter.FormatCancellable(
                operations.GetAnalysisForRequest(session, cancellationToken),
                cancellationToken);
            return Task.FromResult(summary);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Task.FromResult(McpHelpers.FormatError("get_plan_summary", ex));
        }
    }

    [McpServerTool(Name = "get_plan_warnings")]
    [Description("Returns only the warnings and analysis findings for a loaded plan: the statement-level ones " +
        "and the ones on individual operators. An operator warning carries the node_id and operator it came from. " +
        "Optionally filter by severity (Critical, Warning, or Info).")]
    public static string GetPlanWarnings(
        PlanSessionManager sessionManager,
        PlanOperations operations,
        [Description("The session_id from list_plans.")] string session_id,
        [Description("Optional severity filter: Critical, Warning, or Info.")] string? severity = null)
    {
        /* A severity that matches no warning would answer "No bogus warnings found", as if the plan
           were clean, so an unknown one is refused with the accepted list. */
        if (severity != null && !PlanOperations.IsKnownSeverity(severity))
            return $"Invalid severity value '{McpHelpers.Truncate(severity, 64)}'. " +
                $"Must be one of: {string.Join(", ", PlanOperations.SeverityValues)}.";

        var session = sessionManager.GetSession(session_id);
        if (session == null)
            return SessionNotFound(sessionManager, session_id);

        try
        {
            var result = operations.GetWarnings(
                session,
                severity,
                includeOperatorWarnings: true,
                validateSeverity: false);
            if (result.Warnings.Count == 0)
            {
                return severity != null
                    ? $"No {severity} warnings found in this plan."
                    : "No warnings found in this plan.";
            }

            return JsonSerializer.Serialize(
                new
                {
                    warning_count = result.WarningCount,
                    returned_warning_count = result.ReturnedWarningCount,
                    info_count = result.InfoCount,
                    returned_info_count = result.ReturnedInfoCount,
                    suppressed_count = result.SuppressedCount,
                    truncated = result.Truncated,
                    warnings = result.Warnings
                },
                McpHelpers.JsonOptions);
        }
        catch (Exception ex)
        {
            return McpHelpers.FormatError("get_plan_warnings", ex);
        }
    }

    [McpServerTool(Name = "get_missing_indexes")]
    [Description("Returns missing index suggestions from a loaded plan with impact scores and " +
        "ready-to-run CREATE INDEX statements.")]
    public static string GetMissingIndexes(
        PlanSessionManager sessionManager,
        PlanOperations operations,
        [Description("The session_id from list_plans.")] string session_id)
    {
        var session = sessionManager.GetSession(session_id);
        if (session == null)
            return SessionNotFound(sessionManager, session_id);

        var result = operations.GetMissingIndexes(session);
        if (result.MissingIndexCount == 0)
            return "No missing index suggestions in this plan.";

        return JsonSerializer.Serialize(
            new
            {
                missing_index_count = result.MissingIndexCount,
                returned_index_count = result.ReturnedIndexCount,
                truncated = result.Truncated,
                indexes = result.Indexes
            },
            McpHelpers.JsonOptions);
    }

    [McpServerTool(Name = "get_plan_parameters")]
    [Description("Returns parameter details from a loaded plan including names, data types, " +
        "compiled values, and runtime values. Highlights parameter sniffing when compiled and runtime values differ, " +
        "unless an OPTIMIZE FOR hint in the query gave the compiled value.")]
    public static string GetPlanParameters(
        PlanSessionManager sessionManager,
        [Description("The session_id from list_plans.")] string session_id)
    {
        var session = sessionManager.GetSession(session_id);
        if (session == null)
            return SessionNotFound(sessionManager, session_id);

        var statements = GetAnalysisSnapshot(session).Statements
            .Where(statement => statement.Parameters.Count > 0)
            .Select(statement => new
            {
                statement = McpHelpers.Truncate(statement.StatementText, 200),
                parameters = statement.Parameters.Select(parameter => new
                {
                    name = parameter.Name,
                    data_type = parameter.DataType,
                    compiled_value = parameter.CompiledValue,
                    runtime_value = parameter.RuntimeValue,
                    sniffing_mismatch = parameter.SniffingIssue,
                    sniffing_doubt = parameter.SniffingDoubt
                })
            })
            .ToList();

        if (statements.Count == 0)
            return "No parameters found in this plan (it has none, or the plan does not record them, as with local variables or parameter sniffing off).";

        return JsonSerializer.Serialize(new { statements }, McpHelpers.JsonOptions);
    }

    [McpServerTool(Name = "get_expensive_operators")]
    [Description("Returns the top N most expensive operators from a loaded plan, ranked by each operator's " +
        "own estimated cost (estimated_cost) across every statement for estimated plans, where cost_percent is only the " +
        "share of the operator's own statement, or by own (self) time for actual plans: children subtracted, the larger of own CPU " +
        "and own elapsed (own_time_ms), with exchange (Parallelism) operators excluded. actual_elapsed_ms and " +
        "actual_cpu_ms are cumulative in row mode; use own_elapsed_ms and own_cpu_ms for the operator's own work. " +
        "estimated_rows is the optimizer's estimate for one execution and actual_rows is the total across every " +
        "execution, so set actual_rows beside expected_rows, the estimate times actual_executions on the inner side " +
        "of a Nested Loops join and the estimate itself everywhere else; expected_rows and actual_executions are null " +
        "without runtime statistics, as is every actual and own number: null means the plan did not measure it. On an estimated plan, an operator whose own cost cannot be told (its subtree cost is " +
        "capped at the statement cost, or a child's is) is never ranked; not_ranked_cost_unknown lists it with the reason. " +
        "Useful for quickly finding bottleneck operators.")]
    public static string GetExpensiveOperators(
        PlanSessionManager sessionManager,
        PlanOperations operations,
        [Description("The session_id from list_plans.")] string session_id,
        [Description("Number of operators to return. Default 10.")] int top = 10)
    {
        var session = sessionManager.GetSession(session_id);
        if (session == null)
            return SessionNotFound(sessionManager, session_id);

        var topError = McpHelpers.ValidateTop(top);
        if (topError != null) return topError;

        var result = operations.GetExpensiveOperators(session, top, useBareObjectNames: true);
        return JsonSerializer.Serialize(
            new ExpensiveOperatorsPayload(result.RankedBy, result.Operators, result.NotRankedCostUnknown),
            McpHelpers.JsonOptions);
    }

    /// <summary>
    /// The get_expensive_operators JSON. not_ranked_cost_unknown lists the operators of an estimated
    /// plan whose own cost cannot be told (#741); it is omitted when there are none.
    /// </summary>
    private sealed record ExpensiveOperatorsPayload(
        [property: JsonPropertyName("ranked_by")] string RankedBy,
        [property: JsonPropertyName("operators")] IReadOnlyList<ExpensiveOperatorItem> Operators,
        [property: JsonPropertyName("not_ranked_cost_unknown")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<UnrankedOperatorItem>? NotRankedCostUnknown);

    [McpServerTool(Name = "get_plan_xml")]
    [Description("Returns the raw showplan XML for a loaded plan. Useful when you need to examine " +
        "plan details not captured in the structured analysis. Truncated at 500KB.")]
    public static string GetPlanXml(
        PlanSessionManager sessionManager,
        [Description("The session_id from list_plans.")] string session_id)
    {
        var session = sessionManager.GetSession(session_id);
        if (session == null)
            return SessionNotFound(sessionManager, session_id);

        return McpHelpers.Truncate(GetRawPlanXml(session), 512_000) ?? "No plan XML available.";
    }

    [McpServerTool(Name = "compare_plans")]
    [Description("Compares two loaded plans side by side. Returns differences in cost, DOP, warnings, " +
        "memory grants, runtime stats, and operator shapes. The answer starts with a headline, " +
        "and shows both texts when two different statements were paired.")]
    public static string ComparePlans(
        PlanSessionManager sessionManager,
        [Description("Session ID of the first plan (from list_plans).")] string session_id_a,
        [Description("Session ID of the second plan (from list_plans).")] string session_id_b)
    {
        var sessionA = sessionManager.GetSession(session_id_a);
        if (sessionA == null)
            return SessionNotFound(sessionManager, session_id_a);

        var sessionB = sessionManager.GetSession(session_id_b);
        if (sessionB == null)
            return SessionNotFound(sessionManager, session_id_b);

        try
        {
            var resultA = GetAnalysisSnapshot(sessionA);
            var resultB = GetAnalysisSnapshot(sessionB);
            var labels = PlanSessionManager.ReadLabels([sessionA, sessionB]);
            // Two plans can have one name. The session ids are what the caller knows them by.
            if (labels[0] == labels[1] && session_id_a != session_id_b)
                labels = [$"{labels[0]} ({session_id_a})", $"{labels[1]} ({session_id_b})"];
            return ComparisonFormatter.Compare(resultA, resultB, labels[0], labels[1]);
        }
        catch (Exception ex)
        {
            return McpHelpers.FormatError("compare_plans", ex);
        }
    }

    [McpServerTool(Name = "get_repro_script")]
    [Description("Generates a T-SQL reproduction script from a loaded plan. " +
        "The script is several batches separated by GO lines: the database context and SET options, then the query, " +
        "as a sp_executesql call when the plan has its parameters. " +
        "Run it in a client that splits at GO, such as SSMS or sqlcmd: the server rejects GO sent as text. " +
        "The script embeds the plan's query text, so running it runs whatever the plan says. " +
        "A plan with several statements returns a script for each, or for the one named by statement.")]
    public static string GetReproScript(
        PlanSessionManager sessionManager,
        [Description("The session_id from list_plans.")] string session_id,
        [Description("Which statement, counting from 1 over the statements that have a query plan. Omit for all of them.")]
        int? statement = null) =>
        GetReproScript(sessionManager, session_id, TimeProvider.System, statement);

    /// <summary>
    /// get_repro_script with the clock its Generated: line reads, so a test can hold or move the
    /// second the script is stamped with.
    /// </summary>
    internal static string GetReproScript(
        PlanSessionManager sessionManager,
        string session_id,
        TimeProvider clock,
        int? statementNumber = null)
    {
        var session = sessionManager.GetSession(session_id);
        if (session == null)
            return SessionNotFound(sessionManager, session_id);

        try
        {
            var planXml = GetRawPlanXml(session);
            var (statements, total) = ReproStatements.Read(planXml);

            if (statementNumber is not null && statements.Count == 0)
                return "No statement in this plan has a query plan. Omit statement for the whole query text.";

            if (statementNumber < 1 || statementNumber > statements.Count)
                return $"statement must be from 1 to {statements.Count}: that is how many statements in this plan have a query plan.";

            var count = $"-- This plan has {total} statements, {statements.Count} with a query plan.";

            /* The tab's own query text, which holds every statement. It is the text of the only
               statement too, and the plan can have that one cut off. */
            if (session.QueryText is not null && (statementNumber is null || total == 1))
            {
                var script = BuildScript(session, session.QueryText, planXml, clock, session.RunText?.Warnings,
                    batchValues: session.RunText?.Values);
                return total <= 1
                    ? script
                    : $"{count} The script is for the whole query text.{Environment.NewLine}{script}";
            }

            if (statements.Count == 0)
                return "No executable statement found in this plan.";

            /* #482: the text as the plan has it, with its parameter names. ReproScriptBuilder wraps it in
               sp_executesql with a parameter list read out of the same plan, so a text with the values
               in it would declare parameters that it does not use. */
            if (statements.Count == 1)
            {
                var script = BuildScript(session, statements[0], clock);
                return total <= 1
                    ? script
                    : $"{count} The script is for the one with a query plan.{Environment.NewLine}{script}";
            }

            if (statementNumber is int picked)
            {
                var one = statements[picked - 1];
                return $"{count} This is statement {picked} of those.{Environment.NewLine}" +
                    BuildScript(session, one, clock);
            }

            /* Each script in its own batch: they can declare the same names. */
            var scripts = statements.Select(one => BuildScript(session, one, clock));
            return $"{count} A script for each follows, one batch each. Pass statement to get one.{Environment.NewLine}" +
                string.Join($"GO{Environment.NewLine}{Environment.NewLine}", scripts);
        }
        catch (Exception ex)
        {
            return McpHelpers.FormatError("get_repro_script", ex);
        }
    }

    /* The capture started in OriginDatabase. A USE in the batch, or a procedure of another database,
       can have moved a statement away from it. */
    private static string BuildScript(PlanSession session, ReproStatement statement, TimeProvider clock) =>
        BuildScript(session, statement.Text, statement.PlanXml, clock, statement.Note,
            keepsOrigin: !statement.InModule && !PlanDatabase.ChangesDatabase(session.QueryText));

    private static string BuildScript(PlanSession session, string queryText, string? planXml, TimeProvider clock,
        string? textNote = null, bool keepsOrigin = true,
        IReadOnlyList<IReadOnlyList<QueryParameter>>? batchValues = null)
    {
        var database = PlanDatabase.Choose(
            session.DatabaseName ?? (keepsOrigin ? session.OriginDatabase : null), planXml, queryText);
        return ReproScriptBuilder.BuildReproScript(
            queryText, database.Name, planXml, null,
            isAzureSqlDb: session.CapturedOnAzureSqlDatabase?.Invoke() ?? false,
            clock: clock, databaseNote: database.Note, textNote: textNote,
            batchValues: batchValues);
    }

    private static AnalysisResult GetAnalysisSnapshot(PlanSession session) =>
        session.Analysis ?? ResultMapper.Map(
            session.Plan, session.Source, session.ServerFacts?.Invoke(), session.QueryText);

    private static string? GetRawPlanXml(PlanSession session) =>
        session.RawPlanXml ?? session.Plan.RawXml;

    internal static string SessionNotFound(PlanSessionManager sessionManager, string sessionId)
    {
        /* A Query Store plan an earlier get_query_store_top call loaded can be closed to make room for
           a newer one. Say so, so the caller fetches it again instead of hunting for a typo. */
        if (sessionManager.WasEvicted(sessionId))
            return $"Session '{sessionId}' was closed to make room for newer Query Store plans. " +
                "Fetch the plan again with get_query_store_top, then use the new session_id.";

        if (sessionManager.SessionCount == 0)
            return "No plans are currently loaded in the application.";
        return $"Session '{sessionId}' not found. Use list_plans to see available sessions.";
    }

    private static void CollectNodes(PlanNode node, string statement, List<(PlanNode, string)> nodes)
    {
        nodes.Add((node, statement));
        foreach (var child in node.Children)
            CollectNodes(child, statement, nodes);
    }
}
