using System.Text.Json.Serialization;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Output;

/// <summary>
/// Top-level JSON output from plan analysis. Designed to be consumed by LLMs
/// and CI pipelines — everything needed to understand plan quality without
/// reading raw XML.
/// </summary>
public class AnalysisResult
{
    [JsonPropertyName("plan_source")]
    public string PlanSource { get; set; } = "";

    [JsonPropertyName("sql_server_version")]
    public string? SqlServerVersion { get; set; }

    [JsonPropertyName("sql_server_build")]
    public string? SqlServerBuild { get; set; }

    [JsonPropertyName("statements")]
    public List<StatementResult> Statements { get; set; } = new();

    [JsonPropertyName("summary")]
    public AnalysisSummary Summary { get; set; } = new();

    [JsonPropertyName("server_context")]
    public ServerContextResult? ServerContext { get; set; }
}

public class AnalysisSummary
{
    [JsonPropertyName("total_statements")]
    public int TotalStatements { get; set; }

    /// <summary>Critical and warning findings. Info findings are in info_findings.</summary>
    [JsonPropertyName("total_warnings")]
    public int TotalWarnings { get; set; }

    [JsonPropertyName("critical_warnings")]
    public int CriticalWarnings { get; set; }

    [JsonPropertyName("info_findings")]
    public int InfoFindings { get; set; }

    /// <summary>
    /// Findings a suppression in .planview.json matched (#651). They are left out of
    /// total_warnings, critical_warnings, info_findings and warning_types.
    /// </summary>
    [JsonPropertyName("suppressed_warnings")]
    public int SuppressedWarnings { get; set; }

    [JsonPropertyName("missing_indexes")]
    public int MissingIndexes { get; set; }

    [JsonPropertyName("has_actual_stats")]
    public bool HasActualStats { get; set; }

    [JsonPropertyName("max_estimated_cost")]
    public double MaxEstimatedCost { get; set; }

    [JsonPropertyName("warning_types")]
    public List<string> WarningTypes { get; set; } = new();
}

public class StatementResult
{
    /// <summary>
    /// The statement, with the plan's captured parameter values put back where the engine left
    /// <c>@0</c>, <c>@1</c> … (#482). Identical to what the plan records for any statement with
    /// nothing to substitute, which is nearly all of them.
    /// </summary>
    [JsonPropertyName("statement_text")]
    public string StatementText { get; set; } = "";

    /// <summary>
    /// The statement exactly as the plan records it, present only when
    /// <see cref="StatementText"/> had values substituted into it and therefore says something
    /// different.
    ///
    /// <para>This is the text that matches the plan cache and Query Store, and the text that has to
    /// be paired with a declared parameter list — <c>get_repro_script</c> builds an
    /// <c>sp_executesql</c> call around it, and a body with the literals already inlined would
    /// declare parameters it never uses and stop reproducing the parameterized compile the script
    /// exists to reproduce.</para>
    ///
    /// <para>Not to be confused with <c>PlanStatement.ParameterizedText</c>, which is showplan's own
    /// <c>ParameterizedText</c> element and comes from the plan rather than from this mapping.</para>
    /// </summary>
    [JsonPropertyName("parameterized_statement_text")]
    public string? ParameterizedStatementText { get; set; }

    [JsonPropertyName("statement_type")]
    public string StatementType { get; set; } = "";

    /// <summary>
    /// The procedure or function the statement ran in, with its callers in front of it, or null for
    /// a statement of the batch itself. The plan has each name as the caller typed it.
    /// </summary>
    [JsonIgnore]
    public string? ModulePath { get; set; }

    /// <summary>The object id of the procedure or function the statement is in, 0 for the batch
    /// itself, or null when the plan does not say. An actual plan has this and no path.</summary>
    [JsonIgnore]
    public int? ParentObjectId { get; set; }

    [JsonPropertyName("estimated_cost")]
    public double EstimatedCost { get; set; }

    [JsonPropertyName("estimated_rows")]
    public double EstimatedRows { get; set; }

    // Compilation metadata
    [JsonPropertyName("optimization_level")]
    public string? OptimizationLevel { get; set; }

    [JsonPropertyName("early_abort_reason")]
    public string? EarlyAbortReason { get; set; }

    [JsonPropertyName("cardinality_estimation_model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CardinalityEstimationModel { get; set; }

    [JsonPropertyName("compile_time_ms")]
    public long CompileTimeMs { get; set; }

    [JsonPropertyName("compile_memory_kb")]
    public long CompileMemoryKB { get; set; }

    [JsonPropertyName("cached_plan_size_kb")]
    public long CachedPlanSizeKB { get; set; }

    // Parallelism
    [JsonPropertyName("degree_of_parallelism")]
    public int DegreeOfParallelism { get; set; }

    [JsonPropertyName("non_parallel_reason")]
    public string? NonParallelReason { get; set; }

    // Hashes for identification
    [JsonPropertyName("query_hash")]
    public string? QueryHash { get; set; }

    [JsonPropertyName("query_plan_hash")]
    public string? QueryPlanHash { get; set; }

    // Memory grant
    [JsonPropertyName("memory_grant")]
    public MemoryGrantResult? MemoryGrant { get; set; }

    // Runtime stats (actual plans only)
    [JsonPropertyName("query_time")]
    public QueryTimeResult? QueryTime { get; set; }

    // Parameters
    [JsonPropertyName("parameters")]
    public List<ParameterResult> Parameters { get; set; } = new();

    // Analysis results
    [JsonPropertyName("warnings")]
    public List<WarningResult> Warnings { get; set; } = new();

    /// <summary>
    /// <see cref="Warnings"/> as the text report and the advice cards list them: without SQL Server's
    /// "Excessive Grant" warning when an "Excessive Memory Grant" finding gives the same grant and use.
    /// Neither one of the two may be suppressed. The other kinds of grant warning say something no
    /// finding of ours does, and "Large Memory Grant" does not say how much was used.
    /// </summary>
    public IEnumerable<WarningResult> WarningsToList()
    {
        var saysExcessive = Warnings.Any(w => w.Type == "Excessive Memory Grant" && !w.IsSuppressed);
        return Warnings.Where(w => !(saysExcessive && !w.IsSuppressed && w.Type == "Memory Grant"
            && w.Message.StartsWith("Excessive Grant:", StringComparison.Ordinal)));
    }

    [JsonPropertyName("missing_indexes")]
    public List<MissingIndexResult> MissingIndexes { get; set; } = new();

    // Operator tree
    [JsonPropertyName("operator_tree")]
    public OperatorResult? OperatorTree { get; set; }

    /// <summary>
    /// The warnings of the statement's operators, in plan order, each with its node_id and operator. Set
    /// only when the operator tree is left out (the command line's --warnings-only), so that leaving out
    /// the tree does not lose them. Null everywhere else, where they are in <see cref="OperatorTree"/>,
    /// and then the key is not written.
    /// </summary>
    [JsonPropertyName("operator_warnings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WarningResult>? OperatorWarnings { get; set; }

    // Plan features
    [JsonPropertyName("plan_guide")]
    public string? PlanGuide { get; set; }

    [JsonPropertyName("query_store_hint")]
    public string? QueryStoreHint { get; set; }

    [JsonPropertyName("trace_flags")]
    public List<string> TraceFlags { get; set; } = new();

    [JsonPropertyName("batch_mode_on_rowstore")]
    public bool BatchModeOnRowStore { get; set; }

    // Wait stats (actual plans only)
    [JsonPropertyName("wait_stats")]
    public List<WaitStatResult> WaitStats { get; set; } = new();

    // Wait stats benefit analysis
    [JsonPropertyName("wait_benefits")]
    public List<WaitBenefitResult> WaitBenefits { get; set; } = new();

    // Cursor metadata
    [JsonPropertyName("cursor")]
    public CursorResult? Cursor { get; set; }

    /// <summary>
    /// Whether the plan recorded the statistics the optimizer loaded: <c>recorded</c> when the QueryPlan
    /// carries OptimizerStatsUsage (even an empty one), <c>not_in_plan</c> when it has a QueryPlan and no
    /// such element (SQL Server before 2017 / 2016 SP2, or a plan that loaded none), <c>no_query_plan</c>
    /// when the statement has no QueryPlan of its own (DECLARE, SET, the EXEC shell of a procedure call).
    /// </summary>
    [JsonPropertyName("statistics_status")]
    public string StatisticsStatus { get; set; } = "";

    /// <summary>Set for <c>not_in_plan</c> only: says the state of the statistics at compile is unknown.</summary>
    [JsonPropertyName("statistics_note")]
    public string? StatisticsNote { get; set; }

    [JsonPropertyName("statistics_cap")]
    public int StatisticsCap { get; set; }

    [JsonPropertyName("statistics_returned")]
    public int StatisticsReturned { get; set; }

    [JsonPropertyName("total_statistics")]
    public int TotalStatistics { get; set; }

    [JsonPropertyName("statistics_truncated")]
    public bool StatisticsTruncated { get; set; }

    /// <summary>
    /// The statistics the optimizer loaded while compiling the statement, as of compile, most-modified
    /// first and cut at <see cref="StatisticsCap"/>. The plan does not say which of them drove the estimates.
    /// </summary>
    [JsonPropertyName("statistics_loaded")]
    public List<StatisticLoadedResult> StatisticsLoaded { get; set; } = new();
}

public class StatisticLoadedResult
{
    [JsonPropertyName("database")]
    public string? Database { get; set; }

    [JsonPropertyName("schema")]
    public string? Schema { get; set; }

    [JsonPropertyName("table")]
    public string Table { get; set; } = "";

    [JsonPropertyName("statistic")]
    public string Statistic { get; set; } = "";

    [JsonPropertyName("modification_count")]
    public long ModificationCount { get; set; }

    /// <summary>
    /// The plan's own TableCardinality for the statistic's table: the largest among the operators that
    /// read it and recorded one. Null when no operator in the statement records one; an unknown value is
    /// never shown as 0.
    /// </summary>
    [JsonPropertyName("table_rows")]
    public double? TableRows { get; set; }

    /// <summary>Modifications as a share of <see cref="TableRows"/>; null when the rows are unknown or 0.</summary>
    [JsonPropertyName("modified_percent")]
    public double? ModifiedPercent { get; set; }

    /// <summary>
    /// True when the modification count at compile passed the SQL Server 2016+ automatic update threshold
    /// at compatibility level 130 or higher, using <see cref="TableRows"/>; null when the rows are unknown.
    /// A lead about the statistic's state at compile, not a cause of the estimate or the plan shape, and
    /// approximate: SQL Server measures the rows at the statistic's last update, temp tables use other
    /// thresholds, and compatibility levels below 130 use 500 + 20% of the rows.
    /// </summary>
    [JsonPropertyName("stale_at_compile")]
    public bool? StaleAtCompile { get; set; }

    /// <summary>Verbatim from the plan: the server's local time.</summary>
    [JsonPropertyName("last_update")]
    public string? LastUpdate { get; set; }

    [JsonPropertyName("sampling_percent")]
    public double SamplingPercent { get; set; }
}

/// <summary>A figure the plan does not have is null, so the JSON leaves it out. A cached plan has no run time figures.</summary>
public class MemoryGrantResult
{
    [JsonPropertyName("requested_kb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RequestedKB { get; set; }

    [JsonPropertyName("granted_kb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? GrantedKB { get; set; }

    [JsonPropertyName("max_used_kb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MaxUsedKB { get; set; }

    [JsonPropertyName("grant_wait_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? GrantWaitMs { get; set; }

    [JsonPropertyName("feedback_adjusted")]
    public string? FeedbackAdjusted { get; set; }

    [JsonPropertyName("estimated_available_memory_grant_kb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? EstimatedAvailableMemoryGrantKB { get; set; }

    /// <summary>
    /// Optimizer's pre-execution "desired" grant (parallel-adjusted).
    /// Non-zero on estimated plans; pairs with DesiredKB serial-required as fallback
    /// when no runtime-granted memory exists (#215 E6).
    /// When the plan records only the serial desired figure, this is that figure.
    /// </summary>
    [JsonPropertyName("desired_kb")]
    public long DesiredKB { get; set; }

    /// <summary>
    /// Optimizer's pre-execution serial-required grant (memory minimum before DOP scaling).
    /// </summary>
    [JsonPropertyName("serial_required_kb")]
    public long SerialRequiredKB { get; set; }
}

public class QueryTimeResult
{
    [JsonPropertyName("cpu_time_ms")]
    public long CpuTimeMs { get; set; }

    [JsonPropertyName("elapsed_time_ms")]
    public long ElapsedTimeMs { get; set; }

    /// <summary>
    /// Elapsed time plus the memory grant wait and the compile of this run, which elapsed leaves out.
    /// An operator's share of the time is a share of this. Null in a result saved before it was added.
    /// </summary>
    [JsonPropertyName("waited_ms")]
    public long? WaitedMs { get; set; }

    /// <summary>
    /// Sum of external/preemptive wait time (MEMORY_ALLOCATION_*, PREEMPTIVE_*) —
    /// these waits are CPU-busy in kernel and inflate CpuTimeMs vs real query CPU.
    /// Subtract from CpuTimeMs for a truer CPU:Elapsed ratio.
    /// </summary>
    [JsonPropertyName("external_wait_ms")]
    public long ExternalWaitMs { get; set; }
}

public class ParameterResult
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("data_type")]
    public string DataType { get; set; } = "";

    [JsonPropertyName("compiled_value")]
    public string? CompiledValue { get; set; }

    [JsonPropertyName("runtime_value")]
    public string? RuntimeValue { get; set; }

    [JsonPropertyName("sniffing_issue")]
    public bool SniffingIssue { get; set; }

    /// <summary>With <see cref="SniffingIssue"/>, why the compiled value may have come from a hint instead.
    /// Written only when there is a reason.</summary>
    [JsonPropertyName("sniffing_doubt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SniffingDoubt { get; set; }

    /// <summary>The statement's OPTIMIZE FOR hint gives this one UNKNOWN, so it has no compiled value.
    /// Written only when true.</summary>
    [JsonPropertyName("optimize_for_unknown")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OptimizeForUnknown { get; set; }

    /// <summary>The compiled value as the reports print it: "?" when the plan has none and no hint says why.</summary>
    [JsonIgnore]
    public string CompiledText => CompiledValue ?? (OptimizeForUnknown ? "UNKNOWN" : "?");

    /// <summary>
    /// The one value when the plan was compiled and run with it, or has only the compiled one. Otherwise
    /// each value with its name: a local variable has only a runtime value, and a parameter that an
    /// OPTIMIZE FOR hint gives UNKNOWN was compiled for that. "?" when the plan says nothing.
    /// </summary>
    [JsonIgnore]
    public string ValueText
    {
        get
        {
            var compiled = !string.IsNullOrEmpty(CompiledValue) ? CompiledValue : OptimizeForUnknown ? "UNKNOWN" : null;
            var runtime = string.IsNullOrEmpty(RuntimeValue) ? null : RuntimeValue;
            if (runtime == null || runtime == compiled)
                return compiled ?? "?";
            return compiled == null ? $"runtime {runtime}" : $"compiled {compiled}, runtime {runtime}";
        }
    }
}

public class WarningResult
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("severity")]
    public string Severity { get; set; } = "";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("operator")]
    public string? Operator { get; set; }

    [JsonPropertyName("node_id")]
    public int? NodeId { get; set; }

    [JsonPropertyName("max_benefit_percent")]
    public double? MaxBenefitPercent { get; set; }

    [JsonPropertyName("actionable_fix")]
    public string? ActionableFix { get; set; }

    /// <summary>
    /// True for rules predating the benefit-scoring framework. Renderers show a
    /// "legacy" badge to distinguish from new-framework warnings.
    /// </summary>
    [JsonPropertyName("is_legacy")]
    public bool IsLegacy { get; set; }

    /// <summary>
    /// The analyzer rule number that produced this finding. Omitted for the engine's own warnings
    /// and for the wait-stats findings, which no numbered rule produces.
    /// </summary>
    [JsonPropertyName("rule")]
    public int? Rule { get; set; }

    /// <summary>True when a suppression in .planview.json matched this finding (#651).</summary>
    [JsonPropertyName("suppressed")]
    public bool IsSuppressed { get; set; }

    [JsonPropertyName("suppression_reason")]
    public string? SuppressionReason { get; set; }

    /// <summary>
    /// "SqlServer" when the engine wrote this into the plan's own &lt;Warnings&gt; element, or
    /// "PerformanceStudio" when it is one of our rules inferring it from plan shape (#436). Values
    /// match <see cref="PlanViewer.Core.Models.PlanWarningSource"/>, spelled the same way
    /// <see cref="Severity"/> spells its enum.
    /// </summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    /// <summary>
    /// Node ids of the operators this finding came from, empty when it has no operator origin —
    /// "High Compile CPU" happened before any operator ran (#440). Distinct from
    /// <see cref="NodeId"/>, which says where the warning is ATTACHED in this output; these say
    /// where it came FROM, and for a statement-level warning there is no NodeId at all.
    /// </summary>
    [JsonPropertyName("origin_node_ids")]
    public List<int> OriginNodeIds { get; set; } = [];
}

public class MissingIndexResult
{
    [JsonIgnore]
    public string Database { get; set; } = "";

    [JsonIgnore]
    public string SchemaName { get; set; } = "";

    [JsonIgnore]
    public string BareTable { get; set; } = "";

    [JsonPropertyName("table")]
    public string Table { get; set; } = "";

    [JsonPropertyName("impact")]
    public double Impact { get; set; }

    [JsonPropertyName("equality_columns")]
    public List<string> EqualityColumns { get; set; } = new();

    [JsonPropertyName("inequality_columns")]
    public List<string> InequalityColumns { get; set; } = new();

    [JsonPropertyName("include_columns")]
    public List<string> IncludeColumns { get; set; } = new();

    [JsonPropertyName("create_statement")]
    public string CreateStatement { get; set; } = "";
}

public class OperatorResult
{
    [JsonPropertyName("node_id")]
    public int NodeId { get; set; }

    [JsonPropertyName("physical_op")]
    public string PhysicalOp { get; set; } = "";

    [JsonPropertyName("logical_op")]
    public string LogicalOp { get; set; } = "";

    [JsonPropertyName("cost_percent")]
    public int CostPercent { get; set; }

    /// <summary>
    /// Set when the operator's own cost cannot be told, and then <see cref="CostPercent"/> and
    /// <see cref="EstimatedCost"/> are 0 rather than a measurement: its subtree cost was capped at
    /// the statement cost, or a child's was (#741). Omitted when null.
    /// </summary>
    [JsonPropertyName("cost_note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CostNote { get; set; }

    /// <summary>Why the operator is listed apart from the cost ranking; null for an operator whose cost is known.</summary>
    [JsonIgnore]
    public string? CostNotRankedReason { get; set; }

    [JsonPropertyName("estimated_rows")]
    public double EstimatedRows { get; set; }

    /// <summary>
    /// How often the optimizer expects the operator to run: one plus its rebinds plus its rewinds,
    /// from <see cref="Services.RowEstimateHelper.GetEstimatedExecutions"/> (#677).
    /// <see cref="EstimatedRows"/> is per execution; this is what it multiplies by.
    /// </summary>
    [JsonPropertyName("estimated_executions")]
    public double EstimatedExecutions { get; set; }

    [JsonPropertyName("estimated_cost")]
    public double EstimatedCost { get; set; }

    [JsonPropertyName("estimated_io")]
    public double EstimatedIO { get; set; }

    [JsonPropertyName("estimated_cpu")]
    public double EstimatedCPU { get; set; }

    [JsonPropertyName("estimated_row_size")]
    public int EstimatedRowSize { get; set; }

    // Object context
    [JsonPropertyName("object_name")]
    public string? ObjectName { get; set; }

    [JsonIgnore]
    public string? BareObjectName { get; set; }

    [JsonPropertyName("index_name")]
    public string? IndexName { get; set; }

    [JsonPropertyName("database_name")]
    public string? DatabaseName { get; set; }

    // Predicates — key for understanding what the operator does
    [JsonPropertyName("seek_predicates")]
    public string? SeekPredicates { get; set; }

    [JsonPropertyName("predicate")]
    public string? Predicate { get; set; }

    [JsonPropertyName("output_columns")]
    public string? OutputColumns { get; set; }

    // Join details
    [JsonPropertyName("hash_keys_build")]
    public string? HashKeysBuild { get; set; }

    [JsonPropertyName("hash_keys_probe")]
    public string? HashKeysProbe { get; set; }

    [JsonPropertyName("outer_references")]
    public string? OuterReferences { get; set; }

    // Sort/aggregate
    [JsonPropertyName("order_by")]
    public string? OrderBy { get; set; }

    [JsonPropertyName("group_by")]
    public string? GroupBy { get; set; }

    // Parallelism
    [JsonPropertyName("parallel")]
    public bool Parallel { get; set; }

    [JsonPropertyName("execution_mode")]
    public string? ExecutionMode { get; set; }

    [JsonPropertyName("actual_execution_mode")]
    public string? ActualExecutionMode { get; set; }

    // Actual stats (when available)
    [JsonPropertyName("actual_rows")]
    public long? ActualRows { get; set; }

    [JsonPropertyName("actual_executions")]
    public long? ActualExecutions { get; set; }

    /// <summary>
    /// The estimate to set beside <see cref="ActualRows"/>: estimated rows times actual executions
    /// on the inner side of a Nested Loops join, estimated rows everywhere else (#594).
    /// </summary>
    [JsonPropertyName("expected_rows")]
    public double? ExpectedRows { get; set; }

    [JsonPropertyName("actual_elapsed_ms")]
    public long? ActualElapsedMs { get; set; }

    [JsonPropertyName("actual_cpu_ms")]
    public long? ActualCpuMs { get; set; }

    /// <summary>
    /// This operator's own elapsed time, children subtracted (slowest worker thread).
    /// <see cref="ActualElapsedMs"/> is cumulative in row mode and is not this.
    /// </summary>
    [JsonPropertyName("own_elapsed_ms")]
    public long? OwnElapsedMs { get; set; }

    /// <summary>
    /// This operator's own CPU, children subtracted, summed across threads.
    /// <see cref="ActualCpuMs"/> is cumulative in row mode and is not this.
    /// </summary>
    [JsonPropertyName("own_cpu_ms")]
    public long? OwnCpuMs { get; set; }

    [JsonPropertyName("actual_logical_reads")]
    public long? ActualLogicalReads { get; set; }

    [JsonPropertyName("actual_physical_reads")]
    public long? ActualPhysicalReads { get; set; }

    /// <summary>Pages read ahead of the operator asking for them. They came from disk, and
    /// <see cref="ActualPhysicalReads"/> does not count them.</summary>
    [JsonPropertyName("actual_read_aheads")]
    public long? ActualReadAheads { get; set; }

    /// <summary>Reads of large object pages, which the three figures above do not count. A
    /// columnstore scan reads its segments this way, so all of its reads can be here.</summary>
    [JsonPropertyName("actual_lob_logical_reads")]
    public long? ActualLobLogicalReads { get; set; }

    [JsonPropertyName("actual_lob_physical_reads")]
    public long? ActualLobPhysicalReads { get; set; }

    [JsonPropertyName("actual_lob_read_aheads")]
    public long? ActualLobReadAheads { get; set; }

    /// <summary>The counters above that this operator should have and the plan does not record, so
    /// their 0 is not a measurement. None for an operator that reads no data itself.</summary>
    [JsonIgnore]
    public ReadCounters ReadsNotRecorded { get; set; }

    // Warnings on this operator
    [JsonPropertyName("warnings")]
    public List<WarningResult> Warnings { get; set; } = new();

    // Children
    [JsonPropertyName("children")]
    public List<OperatorResult> Children { get; set; } = new();
}

public class WaitStatResult
{
    [JsonPropertyName("wait_type")]
    public string WaitType { get; set; } = "";

    [JsonPropertyName("wait_time_ms")]
    public long WaitTimeMs { get; set; }

    [JsonPropertyName("wait_count")]
    public long WaitCount { get; set; }
}

public class WaitBenefitResult
{
    [JsonPropertyName("wait_type")]
    public string WaitType { get; set; } = "";

    [JsonPropertyName("max_benefit_percent")]
    public double MaxBenefitPercent { get; set; }

    [JsonPropertyName("category")]
    public string Category { get; set; } = "";
}

public class CursorResult
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("actual_type")]
    public string? ActualType { get; set; }

    [JsonPropertyName("requested_type")]
    public string? RequestedType { get; set; }

    [JsonPropertyName("concurrency")]
    public string? Concurrency { get; set; }

    [JsonPropertyName("forward_only")]
    public bool ForwardOnly { get; set; }
}

public class ServerContextResult
{
    [JsonPropertyName("server_name")]
    public string? ServerName { get; set; }

    [JsonPropertyName("product_version")]
    public string? ProductVersion { get; set; }

    [JsonPropertyName("product_level")]
    public string? ProductLevel { get; set; }

    [JsonPropertyName("edition")]
    public string? Edition { get; set; }

    [JsonPropertyName("is_azure")]
    public bool IsAzure { get; set; }

    /* Present only when is_azure, where it tells the services apart: 5 is Azure SQL Database,
       which cannot USE another database, and 8 is Managed Instance, which can. */
    [JsonPropertyName("engine_edition")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EngineEdition { get; set; }

    /// <summary>
    /// What the reports call the edition. Azure SQL Database, Managed Instance and SQL database in
    /// Fabric are "Azure SQL". Synapse and the Fabric warehouse (6 and 11) are not, so they read as
    /// the server's own edition string, as a server of one's own does.
    /// </summary>
    public string? EditionLabel()
    {
        if (IsAzure && EngineEdition is not (6 or 11))
            return "Azure SQL";

        var bitness = Edition?.IndexOf(" (64-bit)", StringComparison.Ordinal) ?? -1;
        return bitness > 0 ? Edition![..bitness] : Edition;
    }

    /* 0 means unknown (sys.dm_os_sys_info needs VIEW SERVER STATE), so the key is left out. */
    [JsonPropertyName("cpu_count")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int CpuCount { get; set; }

    [JsonPropertyName("physical_memory_mb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long PhysicalMemoryMB { get; set; }

    /* Present only when the hardware read failed. */
    [JsonPropertyName("hardware_note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HardwareNote { get; set; }

    /* Null when the settings could not be read, so the keys are left out: 0 is a real MAXDOP. */
    [JsonPropertyName("max_dop")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxDop { get; set; }

    [JsonPropertyName("cost_threshold_for_parallelism")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CostThresholdForParallelism { get; set; }

    [JsonPropertyName("max_server_memory_mb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MaxServerMemoryMB { get; set; }

    /* Present only when the settings read failed. */
    [JsonPropertyName("settings_note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SettingsNote { get; set; }

    [JsonPropertyName("database")]
    public DatabaseContextResult? Database { get; set; }

    /// <summary>Why there is no <see cref="Database"/>, when the facts were asked for.</summary>
    [JsonPropertyName("database_note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DatabaseNote { get; set; }

    /* With database_note only. The scoped settings are read on their own, so what was read stays
       when the database has no row. Otherwise both are inside database. */
    [JsonPropertyName("non_default_scoped_configs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ScopedConfigResult>? NonDefaultScopedConfigs { get; set; }

    [JsonPropertyName("non_default_scoped_configs_note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScopedConfigsNote { get; set; }
}

public class DatabaseContextResult
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("compatibility_level")]
    public int CompatibilityLevel { get; set; }

    [JsonPropertyName("collation")]
    public string CollationName { get; set; } = "";

    // Isolation
    [JsonPropertyName("snapshot_isolation_state")]
    public int SnapshotIsolationState { get; set; }

    [JsonPropertyName("read_committed_snapshot")]
    public bool ReadCommittedSnapshot { get; set; }

    // Stats
    [JsonPropertyName("auto_create_stats")]
    public bool AutoCreateStats { get; set; }

    [JsonPropertyName("auto_update_stats")]
    public bool AutoUpdateStats { get; set; }

    [JsonPropertyName("auto_update_stats_async")]
    public bool AutoUpdateStatsAsync { get; set; }

    // Parameterization
    [JsonPropertyName("parameterization_forced")]
    public bool ParameterizationForced { get; set; }

    [JsonPropertyName("non_default_scoped_configs")]
    public List<ScopedConfigResult> NonDefaultScopedConfigs { get; set; } = new();

    /* Present only when the scoped settings could not be read: the empty list above then
       does not mean that all of them are at their defaults. */
    [JsonPropertyName("non_default_scoped_configs_note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScopedConfigsNote { get; set; }
}

public class ScopedConfigResult
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("value")]
    public string Value { get; set; } = "";

    [JsonPropertyName("value_for_secondary")]
    public string? ValueForSecondary { get; set; }

    /// <summary>
    /// The setting as a line of a report. A different value on the secondaries is labelled, so
    /// that it cannot be read as the primary's.
    /// </summary>
    public string Describe() =>
        ValueForSecondary == null || ValueForSecondary == Value
            ? $"{Name} = {Value}"
            : $"{Name} = {Value} (secondary: {ValueForSecondary})";
}
