using System.Text.Json.Serialization;

namespace PlanViewer.Core.Output;


public sealed class PlanCloseResult
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("closed")]
    public bool Closed { get; init; }
}

public sealed class PlanSummaryResult
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("label")]
    public string Label { get; init; } = "";

    [JsonPropertyName("source")]
    public string Source { get; init; } = "";

    [JsonPropertyName("total_statements")]
    public int TotalStatements { get; init; }

    [JsonPropertyName("total_warnings")]
    public int TotalWarnings { get; init; }

    [JsonPropertyName("critical_warnings")]
    public int CriticalWarnings { get; init; }

    [JsonPropertyName("info_findings")]
    public int InfoFindings { get; init; }

    [JsonPropertyName("suppressed_warnings")]
    public int SuppressedWarnings { get; init; }

    [JsonPropertyName("missing_indexes")]
    public int MissingIndexes { get; init; }

    [JsonPropertyName("has_actual_stats")]
    public bool HasActualStats { get; init; }

    [JsonPropertyName("max_estimated_cost")]
    public double MaxEstimatedCost { get; init; }

    [JsonPropertyName("warning_types")]
    public IReadOnlyList<string> WarningTypes { get; init; } = [];
}


public sealed class PlanWarningsResult
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; init; } = "";

    /// <summary>Critical and warning findings that match the request. Info findings are in info_count, and suppressed
    /// ones in suppressed_count.</summary>
    [JsonPropertyName("warning_count")]
    public int WarningCount { get; init; }

    /// <summary>The critical and warning findings in <see cref="Warnings"/>.</summary>
    [JsonPropertyName("returned_warning_count")]
    public int ReturnedWarningCount { get; init; }

    [JsonPropertyName("info_count")]
    public int InfoCount { get; init; }

    /// <summary>The info findings in <see cref="Warnings"/>.</summary>
    [JsonPropertyName("returned_info_count")]
    public int ReturnedInfoCount { get; init; }

    /// <summary>The findings marked as accepted. <see cref="Warnings"/> lists them too, and no other count has them.</summary>
    [JsonPropertyName("suppressed_count")]
    public int SuppressedCount { get; init; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }

    [JsonPropertyName("warnings")]
    public IReadOnlyList<PlanWarningItem> Warnings { get; init; } = [];
}

public sealed class PlanWarningItem
{
    [JsonPropertyName("severity")]
    public string Severity { get; init; } = "";

    [JsonPropertyName("type")]
    public string Type { get; init; } = "";

    [JsonPropertyName("message")]
    public string Message { get; init; } = "";

    [JsonPropertyName("node_id")]
    public int? NodeId { get; init; }

    [JsonPropertyName("operator")]
    public string? Operator { get; init; }

    [JsonPropertyName("statement")]
    public string Statement { get; init; } = "";

    [JsonPropertyName("rule")]
    public int? Rule { get; init; }

    [JsonPropertyName("suppressed")]
    public bool IsSuppressed { get; init; }

    [JsonPropertyName("suppression_reason")]
    public string? SuppressionReason { get; init; }
}


public sealed class ExpensiveOperatorsResult
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("ranked_by")]
    public string RankedBy { get; init; } = "";

    [JsonPropertyName("operators")]
    public IReadOnlyList<ExpensiveOperatorItem> Operators { get; init; } = [];

    /// <summary>
    /// Operators of an estimated plan whose own cost cannot be told, so they are never ranked by
    /// cost: their subtree cost was capped at the statement cost, or a child's was (#741). Null,
    /// and omitted from the JSON, when there are none or the ranking is by own time.
    /// </summary>
    [JsonPropertyName("not_ranked_cost_unknown")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UnrankedOperatorItem>? NotRankedCostUnknown { get; init; }
}

public sealed class UnrankedOperatorItem
{
    [JsonPropertyName("node_id")]
    public int NodeId { get; init; }

    [JsonPropertyName("physical_op")]
    public string PhysicalOp { get; init; } = "";

    [JsonPropertyName("logical_op")]
    public string LogicalOp { get; init; } = "";

    [JsonPropertyName("object_name")]
    public string? ObjectName { get; init; }

    [JsonPropertyName("statement")]
    public string Statement { get; init; } = "";

    [JsonPropertyName("reason")]
    public string Reason { get; init; } = "";
}

public sealed class ExpensiveOperatorItem
{
    [JsonPropertyName("node_id")]
    public int NodeId { get; init; }

    [JsonPropertyName("physical_op")]
    public string PhysicalOp { get; init; } = "";

    [JsonPropertyName("logical_op")]
    public string LogicalOp { get; init; } = "";

    /// <summary>The operator's share of its own statement's cost.</summary>
    [JsonPropertyName("cost_percent")]
    public int CostPercent { get; init; }

    /// <summary>The operator's own estimated cost; estimated plans are ranked by it.</summary>
    [JsonPropertyName("estimated_cost")]
    public double EstimatedCost { get; init; }

    /// <summary>The optimizer's estimate for one execution of the operator.</summary>
    [JsonPropertyName("estimated_rows")]
    public double EstimatedRows { get; init; }

    /// <summary>
    /// The estimate to set beside <see cref="ActualRows"/>: <see cref="EstimatedRows"/> times
    /// <see cref="ActualExecutions"/> on the inner side of a Nested Loops join, where the executions
    /// are a true loop count, and <see cref="EstimatedRows"/> itself everywhere else; the figure the
    /// viewer's node label and the analyzer's row-estimate rules share through
    /// <c>RowEstimateHelper.GetExpectedRows</c>. Null without runtime statistics: on an estimated
    /// plan, and on an operator of an actual plan that reports no RunTimeInformation of its own.
    /// </summary>
    [JsonPropertyName("expected_rows")]
    public double? ExpectedRows { get; init; }

    /// <summary>The total rows across every execution. Null without runtime statistics, as are the times and reads below.</summary>
    [JsonPropertyName("actual_rows")]
    public long? ActualRows { get; init; }

    /// <summary>How many times the operator ran, summed across threads. Null without runtime statistics.</summary>
    [JsonPropertyName("actual_executions")]
    public long? ActualExecutions { get; init; }

    /// <summary>
    /// Elapsed time reported for the operator. In row mode this is cumulative (it includes every
    /// operator below it), so it is not the operator's own work; see <see cref="OwnElapsedMs"/>.
    /// </summary>
    [JsonPropertyName("actual_elapsed_ms")]
    public long? ActualElapsedMs { get; init; }

    /// <summary>
    /// CPU time reported for the operator. In row mode this is cumulative (it includes every
    /// operator below it), so it is not the operator's own work; see <see cref="OwnCpuMs"/>.
    /// </summary>
    [JsonPropertyName("actual_cpu_ms")]
    public long? ActualCpuMs { get; init; }

    /// <summary>The operator's own elapsed time, children subtracted. Null without runtime statistics.</summary>
    [JsonPropertyName("own_elapsed_ms")]
    public long? OwnElapsedMs { get; init; }

    /// <summary>The operator's own CPU time, children subtracted. Null without runtime statistics.</summary>
    [JsonPropertyName("own_cpu_ms")]
    public long? OwnCpuMs { get; init; }

    [JsonPropertyName("logical_reads")]
    public long? LogicalReads { get; init; }

    [JsonPropertyName("physical_reads")]
    public long? PhysicalReads { get; init; }

    [JsonPropertyName("read_aheads")]
    public long? ReadAheads { get; init; }

    [JsonPropertyName("lob_logical_reads")]
    public long? LobLogicalReads { get; init; }

    [JsonPropertyName("lob_physical_reads")]
    public long? LobPhysicalReads { get; init; }

    [JsonPropertyName("lob_read_aheads")]
    public long? LobReadAheads { get; init; }

    [JsonPropertyName("object_name")]
    public string? ObjectName { get; init; }

    [JsonPropertyName("statement")]
    public string Statement { get; init; } = "";
}


public sealed class MissingIndexesResult
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("missing_index_count")]
    public int MissingIndexCount { get; init; }

    [JsonPropertyName("returned_index_count")]
    public int ReturnedIndexCount { get; init; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }

    [JsonPropertyName("indexes")]
    public IReadOnlyList<MissingIndexItem> Indexes { get; init; } = [];
}

public sealed class MissingIndexItem
{
    [JsonPropertyName("database")]
    public string? Database { get; init; }

    [JsonPropertyName("schema_name")]
    public string? SchemaName { get; init; }

    [JsonPropertyName("table")]
    public string Table { get; init; } = "";

    [JsonPropertyName("impact")]
    public double Impact { get; init; }

    [JsonPropertyName("equality_columns")]
    public IReadOnlyList<string> EqualityColumns { get; init; } = [];

    [JsonPropertyName("inequality_columns")]
    public IReadOnlyList<string> InequalityColumns { get; init; } = [];

    [JsonPropertyName("include_columns")]
    public IReadOnlyList<string> IncludeColumns { get; init; } = [];

    [JsonPropertyName("create_statement")]
    public string CreateStatement { get; init; } = "";

    [JsonPropertyName("columns_truncated")]
    public bool ColumnsTruncated { get; init; }
}
