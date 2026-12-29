using System;
using System.Collections.Generic;
using System.Linq;

namespace PlanViewer.Core.Models;

public class ParsedPlan
{
    public string RawXml { get; set; } = "";
    public string? ParseError { get; set; }

    /// <summary>
    /// True when the text is a ShowPlan document: XML whose root element is <c>ShowPlanXML</c> in the showplan
    /// namespace. Set before the tree walk, so a plan the walk refuses for its depth, or fails on, is still known to
    /// be a plan. False for text that is not XML, for XML that is something else, and for XML the reader refused
    /// before the document was built.
    /// </summary>
    public bool IsShowPlanXml { get; set; }
    public string? BuildVersion { get; set; }
    public string? Build { get; set; }
    public bool ClusteredMode { get; set; }
    public List<PlanBatch> Batches { get; set; } = new();

    /// <summary>
    /// The text of every statement of each batch, in order, those that <see cref="Batches"/> has no
    /// entry for included: a plain IF or WHILE, and a cursor's OPEN and CLOSE (#1043).
    /// </summary>
    public List<List<PlanStatementText>> BatchTexts { get; } = new();

    /* #456 follow-up: analysis output lists a missing index per statement, procedure and UDF
       bodies included, so this rollup must descend the same way — it feeds the MissingIndexCount
       the MCP session registrations report, and an EXEC <procedure> plan whose only missing-index
       suggestions live in the body used to register as having none while the advice discussed
       them. Uses the shared traversal rather than its own descent so it cannot drift from what
       the analysis actually saw. */
    public List<MissingIndex> AllMissingIndexes =>
        Services.PlanStatements.EnumerateAll(this)
        .SelectMany(s => s.MissingIndexes)
        .ToList();
}

/// <summary>One statement's text as the plan records it, for a script of the whole batch.</summary>
/// <param name="Text">The StatementText.</param>
/// <param name="CompId">The statement's number in its batch, or 0 when the plan has none.</param>
/// <param name="IsCondition">Whether it is the condition of an IF or WHILE.</param>
/// <param name="HoldsBranches">Whether the plan ties the condition to the statements it controls. An actual plan does not.</param>
/// <param name="ParameterizationType">StatementParameterizationType: 1 for the caller's own parameters, 2 for the ones that
/// simple parameterization made up for literals, 3 for those of forced parameterization, 0 for none or not known.</param>
/// <param name="Ran">Whether the plan holds what an execution recorded.</param>
/// <param name="Parameters">The statement's own parameters and variables, not those of a module it calls.</param>
/// <param name="StatementId">The statement's place among those of one request that have a plan. A GO batch or a call from the
/// client starts at 1 again, a procedure or an sp_executesql inside a batch does not. 0 when the plan has none.</param>
/// <param name="Module">The object id of the procedure or trigger that the statement is in, "0" for none, or null when
/// the plan does not say, as in a database without Query Store.</param>
/// <param name="Type">The StatementType, as INSERT.</param>
public sealed record PlanStatementText(string Text, int CompId, bool IsCondition, bool HoldsBranches,
    int ParameterizationType, bool Ran, IReadOnlyList<PlanParameter> Parameters, int StatementId, string? Module,
    string Type = "")
{
    /// <summary>Whether the server made the parameters, @1 or @0 and so on, from the literals of the query.</summary>
    public bool HasServerMadeParameters => ParameterizationType is 2 or 3;
}

public class PlanBatch
{
    public List<PlanStatement> Statements { get; set; } = new();
}

public class PlanStatement
{
    /// <summary>
    /// SQL Server caps StatementText at 4,000 characters when it writes showplan XML, so a
    /// statement at or near that length is almost certainly missing its tail. The few characters
    /// of margin absorb the trimming the server does around the boundary (#502).
    /// </summary>
    public const int TruncationLengthThreshold = 3990;

    public string StatementText { get; set; } = "";

    /// <summary>
    /// True when <see cref="StatementText"/> looks like it hit the showplan cap. The plan carries
    /// no marker for this, so length is the only signal there is — and the consequence is not
    /// cosmetic: a statement cut mid-token is not valid T-SQL, so anything that tries to re-run or
    /// format it fails for reasons that look unrelated to the plan (#502).
    /// </summary>
    public bool IsTextTruncated => StatementText.Length >= TruncationLengthThreshold;
    public string StatementType { get; set; } = "";
    public double StatementSubTreeCost { get; set; }
    public double StatementEstRows { get; set; }
    public PlanNode? RootNode { get; set; }
    public List<MissingIndex> MissingIndexes { get; set; } = new();
    public MemoryGrantInfo? MemoryGrant { get; set; }

    // Statement-level metadata
    public int CardinalityEstimationModelVersion { get; set; }
    public long CompileTimeMs { get; set; }
    public long CompileMemoryKB { get; set; }
    public long CompileCPUMs { get; set; }
    public string? NonParallelPlanReason { get; set; }
    public string? QueryHash { get; set; }
    public string? QueryPlanHash { get; set; }
    public long CachedPlanSizeKB { get; set; }
    public int DegreeOfParallelism { get; set; }
    /// <summary>
    /// False when this run compiled the plan and did not cache it. True on a first run too, so it does not
    /// say whether this run compiled. Null when the plan has no such attribute.
    /// </summary>
    public bool? RetrievedFromCache { get; set; }

    // Additional StmtSimple attributes
    public string? StatementOptmLevel { get; set; }
    public string? StatementOptmEarlyAbortReason { get; set; }
    /// <summary>0 for a statement that was not parameterized. Null when the plan does not say.</summary>
    public int? StatementParameterizationType { get; set; }
    /// <summary>The word sys.query_store_query uses for <see cref="StatementParameterizationType"/>.</summary>
    public string? ParameterizationTypeName => StatementParameterizationType switch
    {
        0 => "None",
        1 => "User",
        2 => "Simple",
        3 => "Forced",
        var other => other?.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
    /// <summary>Whether SQL Server made the parameters from literals, by simple or forced parameterization.</summary>
    public bool HasServerMadeParameters => StatementParameterizationType is 2 or 3;
    public string? StatementSqlHandle { get; set; }
    public long DatabaseContextSettingsId { get; set; }
    /// <summary>The procedure, function or trigger the statement is in, 0 for the batch itself. Null when
    /// the plan does not say: it does for a database with Query Store on.</summary>
    public int? ParentObjectId { get; set; }
    public bool SecurityPolicyApplied { get; set; }
    public bool BatchModeOnRowStoreUsed { get; set; }

    // QueryPlan sub-elements
    public OptimizerHardwareInfo? HardwareProperties { get; set; }
    public List<OptimizerStatsUsageItem> StatsUsage { get; set; } = new();
    /// <summary>
    /// The statement carried a QueryPlan element, its own or a condition's or a cursor operation's.
    /// False for DECLARE/ASSIGN shells, the EXEC shell of a procedure call, and MULTIPLE PLAN
    /// statements whose plan was never captured.
    /// </summary>
    public bool HasQueryPlan { get; set; }
    /// <summary>
    /// The QueryPlan carried an OptimizerStatsUsage element, even an empty one. False means the plan
    /// does not record which statistics it loaded (SQL Server before 2017 / 2016 SP2), which is not
    /// the same as loading none.
    /// </summary>
    public bool HasStatsUsage { get; set; }
    public ThreadStatInfo? ThreadStats { get; set; }
    public SetOptionsInfo? SetOptions { get; set; }
    public List<PlanParameter> Parameters { get; set; } = new();
    public List<WaitStatInfo> WaitStats { get; set; } = new();
    public List<WaitBenefit> WaitBenefits { get; set; } = new();
    public QueryTimeInfo? QueryTimeStats { get; set; }

    // MaxQueryMemory + QueryPlan-level warnings
    public long MaxQueryMemoryKB { get; set; }
    public List<PlanWarning> PlanWarnings { get; set; } = new();

    // DOP feedback, plan guide, parameterized text, QS hints, trace flags, indexed views
    public int EffectiveDOP { get; set; }
    public string? DOPFeedbackAdjusted { get; set; }
    public string? PlanGuideDB { get; set; }
    public string? PlanGuideName { get; set; }
    public bool UsePlan { get; set; }
    public string? ParameterizedText { get; set; }
    public int QueryStoreStatementHintId { get; set; }
    public string? QueryStoreStatementHintText { get; set; }
    public string? QueryStoreStatementHintSource { get; set; }
    public List<TraceFlagInfo> TraceFlags { get; set; } = new();
    public List<string> IndexedViews { get; set; } = new();

    // Cursor plan metadata
    public string? CursorName { get; set; }
    public string? CursorActualType { get; set; }
    public string? CursorRequestedType { get; set; }
    public string? CursorConcurrency { get; set; }
    public bool CursorForwardOnly { get; set; }

    // Statement-level identifiers
    public int StatementId { get; set; }
    public int StatementCompId { get; set; }

    // Template plan guide
    public string? TemplatePlanGuideDB { get; set; }
    public string? TemplatePlanGuideName { get; set; }

    // Handle attributes
    public string? ParameterizedPlanHandle { get; set; }
    public string? BatchSqlHandle { get; set; }

    // Feature flags
    public bool ContainsLedgerTables { get; set; }
    public bool ContainsInterleavedExecutionCandidates { get; set; }
    public bool ContainsInlineScalarTsqlUdfs { get; set; }

    // QueryPlan metadata
    public int QueryVariantID { get; set; }
    public string? DispatcherPlanHandle { get; set; }
    public bool ExclusiveProfileTimeActive { get; set; }
    public string? OptimizationReplayScript { get; set; }

    // QueryPlan-level MemoryGrant attribute (unsignedLong)
    public long QueryPlanMemoryGrantKB { get; set; }

    // StmtUseDb: USE database statement
    public string? StmtUseDatabaseName { get; set; }

    // BaseStmtInfoType
    public int QueryCompilationReplay { get; set; }

    // QueryTimeStats UDF totals (statement-level, separate from per-node)
    public long QueryUdfCpuTimeMs { get; set; }
    public long QueryUdfElapsedTimeMs { get; set; }

    // CardinalityFeedback
    public List<CardinalityFeedbackEntry> CardinalityFeedback { get; set; } = new();

    // Dispatcher/PSP
    public DispatcherInfo? Dispatcher { get; set; }

    /// <summary>Whether the statistics the properties list, those of the dispatcher and those used, come from more than
    /// one database. Names that differ only in case are two databases on a case-sensitive server.</summary>
    public bool StatisticsSpanDatabases =>
        StatsUsage.Concat(Dispatcher?.ParameterSensitivePredicates.SelectMany(p => p.Statistics) ?? [])
            .Select(s => s.DatabaseName ?? "").Distinct(StringComparer.Ordinal).Skip(1).Any();

    // UDF/StoredProc sub-plans
    public List<FunctionPlanInfo> UdfPlans { get; set; } = new();
    public FunctionPlanInfo? StoredProcPlan { get; set; }
}

public class PlanNode
{
    // Identity
    public int NodeId { get; set; }
    public string PhysicalOp { get; set; } = "";
    public string LogicalOp { get; set; } = "";

    // Cost metrics
    public double EstimatedTotalSubtreeCost { get; set; }
    public double EstimatedOperatorCost { get; set; }
    public double EstimateRows { get; set; }
    public double EstimateIO { get; set; }
    public double EstimateCPU { get; set; }
    public double EstimateRebinds { get; set; }
    public double EstimateRewinds { get; set; }
    /// <summary>
    /// The RelOp EstimateExecutions attribute when the plan carries it, else 0. Builds such as 2022 CU28
    /// and 2025 CU11 do not write it; <see cref="Services.RowEstimateHelper.GetEstimatedExecutions"/> then
    /// falls back to rebinds + rewinds + 1.
    /// </summary>
    public double EstimateExecutions { get; set; }
    public int EstimatedRowSize { get; set; }

    // Actual runtime stats (0 if estimated plan only)
    public long ActualRows { get; set; }
    public long ActualExecutions { get; set; }
    public long ActualRowsRead { get; set; }
    /// <summary>True when the plan carries ActualRowsRead on at least one thread; a 0 with this false means the plan never recorded it.</summary>
    public bool HasActualRowsRead { get; set; }
    /// <summary>The read counters that at least one thread carries. A 0 in one that is not here was never recorded.</summary>
    public ReadCounters RecordedReads { get; set; }
    public long ActualRebinds { get; set; }
    public long ActualRewinds { get; set; }
    public long ActualElapsedMs { get; set; }
    public long ActualCPUMs { get; set; }
    public long ActualLogicalReads { get; set; }
    public long ActualPhysicalReads { get; set; }
    public bool HasActualStats { get; set; }

    // Parallelism
    public bool Parallel { get; set; }
    public int EstimatedDOP { get; set; }
    public string? ExecutionMode { get; set; }

    // Display
    public string IconName { get; set; } = "iterator_catch_all";
    public int CostPercent { get; set; }
    public bool IsExpensive => CostPercent >= 25;

    /// <summary>
    /// True when SQL Server lowered this operator's subtree cost to the statement cost: a node at the
    /// statement cost that costs more than its parent. Its real cost is unknown and larger, so
    /// <see cref="EstimatedOperatorCost"/> and <see cref="CostPercent"/> are 0 and stay out of rankings.
    /// </summary>
    public bool CostCapped { get; set; }

    /// <summary>NodeId of the first child whose subtree cost is capped, else null. Subtracting a capped child leaves this operator's own cost unknown.</summary>
    public int? CappedChildNodeId { get; set; }

    /// <summary>True when the operator's own cost cannot be told: its subtree cost is capped, or a child's is.</summary>
    public bool OperatorCostUnknown => CostCapped || CappedChildNodeId != null;

    // Detail properties (for tooltip/properties panel)
    public string? DatabaseName { get; set; }
    public string? SchemaName { get; set; }
    public string? ObjectName { get; set; }
    public string? FullObjectName { get; set; }
    public string? IndexName { get; set; }
    /// <summary>The comparisons of the seek, in the order the plan has them.</summary>
    public List<SeekComparison> SeekComparisons { get; set; } = new();
    /// <summary><see cref="SeekComparisons"/> as text, joined with commas. A seek of several ranges has one line for
    /// each, marked "Range 1:" and so on.</summary>
    public string? SeekPredicates { get; set; }
    public string? Predicate { get; set; }
    public string? HashKeysProbe { get; set; }
    public string? HashKeysBuild { get; set; }
    public string? BuildResidual { get; set; }
    public string? ProbeResidual { get; set; }
    public string? OutputColumns { get; set; }
    public bool Ordered { get; set; }
    public string? PartitioningType { get; set; }
    public string? StorageType { get; set; }

    // RelOp-level properties
    public bool Partitioned { get; set; }
    public bool IsAdaptive { get; set; }
    public double AdaptiveThresholdRows { get; set; }
    public string? EstimatedJoinType { get; set; }
    public string? ActualJoinType { get; set; }
    public string? ActualExecutionMode { get; set; }

    // Scan/Seek properties
    public string? ScanDirection { get; set; }
    public bool ForcedIndex { get; set; }
    public bool ForceScan { get; set; }
    public bool ForceSeek { get; set; }
    public bool NoExpandHint { get; set; }
    public bool Lookup { get; set; }
    public bool DynamicSeek { get; set; }

    // Operator-specific properties
    public string? OrderBy { get; set; }
    public string? OuterReferences { get; set; }
    /// <summary>
    /// The <see cref="OuterReferences"/> that name a column and no table, each on its own: in the
    /// joined text a dot in such a column's name reads as a table's.
    /// </summary>
    public List<string> BareOuterReferences { get; } = new();
    public string? InnerSideJoinColumns { get; set; }
    public string? OuterSideJoinColumns { get; set; }
    public string? GroupBy { get; set; }
    public string? PartitionColumns { get; set; }
    public string? DefinedValues { get; set; }
    public double TableCardinality { get; set; }
    /// <summary>The RelOp recorded a TableCardinality, so a 0 is a measured 0 rather than an absent attribute.</summary>
    public bool HasTableCardinality { get; set; }
    public double EstimatedRowsRead { get; set; }
    public string? TopExpression { get; set; }
    public bool IsPercent { get; set; }
    public bool WithTies { get; set; }
    public bool ManyToMany { get; set; }
    public bool BitmapCreator { get; set; }
    public string? SetPredicate { get; set; }
    public string? SegmentColumn { get; set; }
    public bool SortDistinct { get; set; }
    public bool StartupExpression { get; set; }

    // Nested Loops properties
    public bool NLOptimized { get; set; }
    public bool WithOrderedPrefetch { get; set; }
    public bool WithUnorderedPrefetch { get; set; }

    // Parallelism properties
    public bool Remoting { get; set; }
    public bool LocalParallelism { get; set; }

    // Extended actual I/O stats
    public long ActualScans { get; set; }
    public long ActualReadAheads { get; set; }
    public long ActualLobLogicalReads { get; set; }
    public long ActualLobPhysicalReads { get; set; }
    public long ActualLobReadAheads { get; set; }

    // Memory
    public long? MemoryGrantKB { get; set; }
    public long? DesiredMemoryKB { get; set; }
    public long? MaxUsedMemoryKB { get; set; }

    // Per-operator runtime memory grant (from RunTimeCountersPerThread)
    public long InputMemoryGrantKB { get; set; }
    public long OutputMemoryGrantKB { get; set; }
    public long UsedMemoryGrantKB { get; set; }

    // Warnings
    public List<PlanWarning> Warnings { get; set; } = new();
    public bool HasWarnings => Warnings.Count > 0;

    // Tree structure
    public List<PlanNode> Children { get; set; } = new();
    public PlanNode? Parent { get; set; }

    // Layout coordinates (set by layout engine)
    public double X { get; set; }
    public double Y { get; set; }

    // Merge/NL residual + pass-thru, parallelism hash keys, Top extras
    public string? MergeResidual { get; set; }
    public string? PassThru { get; set; }
    public string? HashKeys { get; set; }
    public string? OffsetExpression { get; set; }
    public bool RowCount { get; set; }
    public int TopRows { get; set; }

    // MemoryFractions, RunTimePartitionSummary, Spool, Update DML, Columnstore, UDF
    public double MemoryFractionInput { get; set; }
    public double MemoryFractionOutput { get; set; }
    public int PartitionsAccessed { get; set; }
    public string? PartitionRanges { get; set; }
    public bool SpoolStack { get; set; }
    public int PrimaryNodeId { get; set; }
    public bool DMLRequestSort { get; set; }
    public string? ActionColumn { get; set; }
    public long ActualSegmentReads { get; set; }
    public long ActualSegmentSkips { get; set; }
    public long UdfCpuTimeMs { get; set; }
    public long UdfElapsedTimeMs { get; set; }

    // RelOp-level metadata
    public bool GroupExecuted { get; set; }
    public bool RemoteDataAccess { get; set; }
    public bool OptimizedHalloweenProtectionUsed { get; set; }
    public long StatsCollectionId { get; set; }

    // Object metadata
    public string? ServerName { get; set; }
    public string? ObjectAlias { get; set; }
    public string? IndexKind { get; set; }
    public bool FilteredIndex { get; set; }
    public int TableReferenceId { get; set; }

    // Per-thread runtime data
    public List<PerThreadRuntimeInfo> PerThreadStats { get; set; } = new();

    // Operator-level properties
    public int ForceSeekColumnCount { get; set; }
    public string? PartitionId { get; set; }
    public bool IsStarJoin { get; set; }
    public string? StarJoinOperationType { get; set; }
    public string? ProbeColumn { get; set; }
    public bool InRow { get; set; }
    public bool ComputeSequence { get; set; }
    public int RollupHighestLevel { get; set; }
    public List<int> RollupLevels { get; set; } = new();
    public string? TvfParameters { get; set; }
    public string? OriginalActionColumn { get; set; }
    public List<ScalarUdfReference> ScalarUdfs { get; set; } = new();
    public string? TieColumns { get; set; }
    public string? UdxName { get; set; }
    public List<string> OperatorIndexedViews { get; set; } = new();
    public List<NamedParameterInfo> NamedParameters { get; set; } = new();

    // Eager spool index suggestion
    public string? SuggestedIndex { get; set; }

    // Remote operator metadata
    public string? RemoteDestination { get; set; }
    public string? RemoteSource { get; set; }
    public string? RemoteObject { get; set; }
    public string? RemoteQuery { get; set; }

    // GuessedSelectivity — optimizer guessed selectivity on predicates
    public bool GuessedSelectivity { get; set; }

    // ForeignKeyReferenceCheck attributes
    public int ForeignKeyReferencesCount { get; set; }
    public int NoMatchingIndexCount { get; set; }
    public int PartialMatchingIndexCount { get; set; }

    // Modification operator: nonclustered indexes maintained
    public int NonClusteredIndexCount { get; set; }
    public List<string> NonClusteredIndexNames { get; set; } = new();

    // ConstantScan Values (parsed rows as displayable string)
    public string? ConstantScanValues { get; set; }

    // SpillOccurred detail flag (node-level, from Warnings element)
    public bool SpillOccurredDetail { get; set; }

    // UDX UsedUDXColumns (column references for CLR aggregate operators)
    public string? UdxUsedColumns { get; set; }

    // Row Goal: the optimizer's estimate before TOP/EXISTS reduced it
    public double EstimateRowsWithoutRowGoal { get; set; }
}

public class MissingIndex
{
    public string Database { get; set; } = "";
    public string Schema { get; set; } = "";
    public string Table { get; set; } = "";
    /// <summary>
    /// The table with its database and schema, as plain text. It has the parts that
    /// <see cref="CreateStatement"/> names it with: no database for a temp table, and db..t when
    /// only the schema is missing.
    /// </summary>
    public string FullTableName =>
        !string.IsNullOrEmpty(Database) && !Table.StartsWith('#') ? $"{Database}.{Schema}.{Table}"
        : string.IsNullOrEmpty(Schema) ? Table
        : $"{Schema}.{Table}";
    public double Impact { get; set; }
    public List<string> EqualityColumns { get; set; } = new();
    public List<string> InequalityColumns { get; set; } = new();
    public List<string> IncludeColumns { get; set; } = new();
    public string CreateStatement { get; set; } = "";
}

public class PlanWarning
{
    public string WarningType { get; set; } = "";
    public string Message { get; set; } = "";
    public PlanWarningSeverity Severity { get; set; }
    public SpillDetail? SpillDetails { get; set; }

    /// <summary>
    /// Who says so — SQL Server itself, or us (#436).
    ///
    /// <para>These two carry very different weight and a reader cannot tell them apart from the
    /// message text. A warning SQL Server wrote into the plan's own &lt;Warnings&gt; element is a
    /// statement of fact from the engine that executed the query: it spilled, it converted, it had no
    /// statistics. One of our rules is an inference from plan shape, and inferences can be wrong about
    /// a particular plan in a way the engine's own record cannot be.</para>
    ///
    /// <para>Defaults to <see cref="PlanWarningSource.PerformanceStudio"/> because the analyzer builds
    /// the large majority of them. Everything the parser lifts out of the plan XML is stamped
    /// <see cref="PlanWarningSource.SqlServer"/> in one place, at the single return of
    /// ShowPlanParser.ParseWarningsFromElement, so a new engine warning cannot be added and forgotten.</para>
    /// </summary>
    public PlanWarningSource Source { get; set; } = PlanWarningSource.PerformanceStudio;

    /// <summary>
    /// The analyzer rule that produced this finding, set where the rule emits it (#575). Null for
    /// anything no numbered rule produced: the engine's own warnings and the wait-stats findings.
    ///
    /// <para>Severity overrides key on it. They used to map WarningType back to a rule through a
    /// partial name match against a rule-to-name table, and that table had no entry for rules
    /// 34-37 and 39, for two of rule 30's three finding types, or for rule 10's RID Lookup, so
    /// overrides for those were silently ignored.</para>
    /// </summary>
    public int? RuleNumber { get; set; }

    /// <summary>
    /// The operators this finding actually came from, so a reader can be taken to them (#440).
    ///
    /// <para>A LIST rather than a single id, because the three honest answers are genuinely
    /// different. A key lookup came from exactly one operator. A table variable warning came from
    /// every operator that touched one, which on a big plan is several. And some findings have no
    /// operator at all — "High Compile CPU" happened before a single row was read, and
    /// "UDF Execution" is reported by SQL Server at the statement level only. Those keep this
    /// empty, and the UI offers no navigation rather than picking somewhere arbitrary.</para>
    ///
    /// <para>Sending a reader to the wrong operator is worse than sending them nowhere, because
    /// they would believe it.</para>
    /// </summary>
    public List<int> OriginNodeIds { get; set; } = [];

    /// <summary>
    /// Maximum percentage of the time the user waited (BenefitScorer.WaitedMs) that could be saved by addressing this finding.
    /// null = not quantifiable, 0 = calculated as negligible.
    /// </summary>
    public double? MaxBenefitPercent { get; set; }

    /// <summary>
    /// Short actionable fix suggestion (e.g., "Add INCLUDE (columns) to index").
    /// </summary>
    public string? ActionableFix { get; set; }

    /// <summary>
    /// True for rules that pre-date the benefit-scoring framework (#215) and haven't
    /// been folded into A/B/C/D categorization yet. Joe wanted these visibly marked so
    /// reviewers know which items to hold to a higher bar vs which are known-legacy.
    /// Renderers show a "legacy" badge when true.
    /// </summary>
    public bool IsLegacy { get; set; }

    /// <summary>
    /// True when a suppression in .planview.json matched this finding (#651). The warning is kept,
    /// never removed, so a reader can still see it and why it was set aside.
    /// </summary>
    public bool IsSuppressed { get; set; }

    /// <summary>The "reason" from the matching suppression. Null unless <see cref="IsSuppressed"/>.</summary>
    public string? SuppressionReason { get; set; }
}

public enum PlanWarningSeverity { Info, Warning, Critical }

/// <summary>Where a <see cref="PlanWarning"/> came from. See <see cref="PlanWarning.Source"/>.</summary>
public enum PlanWarningSource
{
    /// <summary>An inference of ours, from the shape of the plan.</summary>
    PerformanceStudio,

    /// <summary>Read out of the plan's own &lt;Warnings&gt; element — the engine's record, not ours.</summary>
    SqlServer
}

public class MemoryGrantInfo
{
    public long SerialRequiredMemoryKB { get; set; }
    public long SerialDesiredMemoryKB { get; set; }
    public long RequiredMemoryKB { get; set; }
    public long DesiredMemoryKB { get; set; }
    public long RequestedMemoryKB { get; set; }
    /// <summary>False when the plan has no RequestedMemory, as in a cached plan: its 0 is then unknown.</summary>
    public bool HasRequestedMemory { get; set; }
    public long GrantedMemoryKB { get; set; }
    /// <summary>False when the plan has no GrantedMemory, as in a cached plan: its 0 is then unknown.</summary>
    public bool HasGrantedMemory { get; set; }
    public long MaxUsedMemoryKB { get; set; }
    /// <summary>
    /// The grant the optimizer wants before the query runs: DesiredMemory, or SerialDesiredMemory when
    /// the plan records only the serial pair, as many estimated plans do. 0 when the query needs none.
    /// </summary>
    public long EstimatedDesiredMemoryKB => DesiredMemoryKB > 0 ? DesiredMemoryKB : SerialDesiredMemoryKB;
    /// <summary>
    /// True when the plan XML carried a MaxUsedMemory attribute. An actual plan does, and there 0
    /// means the query used none of its grant. An estimated plan, or a plan with no runtime grant
    /// info, does not, and there <see cref="MaxUsedMemoryKB"/> is 0 only because nothing was
    /// reported. A rule that acts on "used nothing" must check this first.
    /// </summary>
    public bool HasMaxUsedMemory { get; set; }
    public long GrantWaitTimeMs { get; set; }
    /// <summary>True when the plan carried a GrantWaitTime. The last known actual plan of a query does not.</summary>
    public bool HasGrantWaitTime { get; set; }
    public long LastRequestedMemoryKB { get; set; }
    public string? IsMemoryGrantFeedbackAdjusted { get; set; }
}

public class OptimizerHardwareInfo
{
    public long EstimatedAvailableMemoryGrant { get; set; }
    public long EstimatedPagesCached { get; set; }
    public int EstimatedAvailableDOP { get; set; }
    public long MaxCompileMemory { get; set; }
}

public class OptimizerStatsUsageItem
{
    public string StatisticsName { get; set; } = "";
    public string TableName { get; set; } = "";
    public string? DatabaseName { get; set; }
    public string? SchemaName { get; set; }
    public long ModificationCount { get; set; }
    public double SamplingPercent { get; set; }
    public string? LastUpdate { get; set; }

    /// <summary>
    /// The statistic's name with its table and schema, and with its database when the statistics of
    /// <paramref name="statement"/> come from more than one.
    /// </summary>
    public string DisplayName(PlanStatement statement) =>
        string.Join(".", new[] { statement.StatisticsSpanDatabases ? DatabaseName : null, SchemaName, TableName, StatisticsName }
            .Where(part => !string.IsNullOrEmpty(part)));
}

/// <summary>One comparison of a seek, such as <c>t.a = (1)</c>. The comparisons of one range hold together, and the
/// seek returns the rows of any range.</summary>
/// <param name="Range">The range the comparison belongs to, from 1.</param>
/// <param name="Column">The column, written <c>table.col</c> or <c>col</c>.</param>
/// <param name="Operator">=, a less than or greater than sign, or IS NOT NULL.</param>
/// <param name="Value">The value as the plan writes it. Null for IS NOT NULL.</param>
public sealed record SeekComparison(int Range, string Column, string Operator, string? Value)
{
    public override string ToString() => Value == null ? $"{Column} {Operator}" : $"{Column} {Operator} {Value}";
}

public class ThreadStatInfo
{
    public int Branches { get; set; }
    public int UsedThreads { get; set; }
    public List<ThreadReservation> Reservations { get; set; } = new();
}

public class SetOptionsInfo
{
    public bool AnsiNulls { get; set; }
    public bool AnsiPadding { get; set; }
    public bool AnsiWarnings { get; set; }
    public bool ArithAbort { get; set; }
    public bool ConcatNullYieldsNull { get; set; }
    public bool NumericRoundAbort { get; set; }
    public bool QuotedIdentifier { get; set; }
}

public class PlanParameter
{
    public string Name { get; set; } = "";
    public string DataType { get; set; } = "";
    public string? CompiledValue { get; set; }
    public string? RuntimeValue { get; set; }

    /// <summary>Whether the plan has both values and they differ.</summary>
    public bool RuntimeDiffers =>
        !string.IsNullOrEmpty(CompiledValue) && !string.IsNullOrEmpty(RuntimeValue) && CompiledValue != RuntimeValue;
}

public class WaitBenefit
{
    public string WaitType { get; set; } = "";
    public double MaxBenefitPercent { get; set; }
    public string Category { get; set; } = "";
}

public class WaitStatInfo
{
    public string WaitType { get; set; } = "";
    public long WaitTimeMs { get; set; }
    public long WaitCount { get; set; }
}

public class QueryTimeInfo
{
    public long CpuTimeMs { get; set; }
    public long ElapsedTimeMs { get; set; }
}

public class TraceFlagInfo
{
    public int Value { get; set; }
    public string Scope { get; set; } = "";
    public bool IsCompileTime { get; set; }
}

public class CardinalityFeedbackEntry
{
    public long Key { get; set; }
    public long Value { get; set; }
}

public class ThreadReservation
{
    public int NodeId { get; set; }
    public int ReservedThreads { get; set; }
}

public class DispatcherInfo
{
    public List<ParameterSensitivePredicateInfo> ParameterSensitivePredicates { get; set; } = new();
    public List<OptionalParameterPredicateInfo> OptionalParameterPredicates { get; set; } = new();
}

public class OptionalParameterPredicateInfo
{
    public string? PredicateText { get; set; }
}

public class ParameterSensitivePredicateInfo
{
    public double LowBoundary { get; set; }
    public double HighBoundary { get; set; }
    public string? PredicateText { get; set; }
    public List<OptimizerStatsUsageItem> Statistics { get; set; } = new();
}

/// <summary>The read counters of an operator.</summary>
[Flags]
public enum ReadCounters
{
    None = 0,
    Logical = 1,
    Physical = 2,
    ReadAhead = 4,
    LobLogical = 8,
    LobPhysical = 16,
    LobReadAhead = 32,
    All = Logical | Physical | ReadAhead | LobLogical | LobPhysical | LobReadAhead
}

public class FunctionPlanInfo
{
    public string ProcName { get; set; } = "";
    public bool IsNativelyCompiled { get; set; }
    public List<PlanStatement> Statements { get; set; } = new();
}

public class PerThreadRuntimeInfo
{
    public int ThreadId { get; set; }
    public long ActualRows { get; set; }
    public long ActualExecutions { get; set; }
    public long ActualElapsedMs { get; set; }
    public long ActualCPUMs { get; set; }
    public long ActualRowsRead { get; set; }
    public long ActualLogicalReads { get; set; }
    public long ActualPhysicalReads { get; set; }
    public long ActualScans { get; set; }
    public long ActualReadAheads { get; set; }
    // Timing metadata
    public long FirstActiveTime { get; set; }
    public long LastActiveTime { get; set; }
    public long OpenTime { get; set; }
    public long FirstRowTime { get; set; }
    public long LastRowTime { get; set; }
    public long CloseTime { get; set; }
    // Per-thread memory
    public long InputMemoryGrant { get; set; }
    public long OutputMemoryGrant { get; set; }
    public long UsedMemoryGrant { get; set; }
    // Batch mode
    public long Batches { get; set; }
    public long ActualEndOfScans { get; set; }
    // Other
    public long ActualLocallyAggregatedRows { get; set; }
    public bool IsInterleavedExecuted { get; set; }
    public long RowRequalifications { get; set; }
}

public class SpillDetail
{
    public string SpillType { get; set; } = ""; // "Sort", "Hash", "Exchange"
    public long GrantedMemoryKB { get; set; }
    public long UsedMemoryKB { get; set; }
    public long WritesToTempDb { get; set; }
    public long ReadsFromTempDb { get; set; }
}

public class ScalarUdfReference
{
    public string FunctionName { get; set; } = "";
    public bool IsClrFunction { get; set; }
    public string? ClrAssembly { get; set; }
    public string? ClrClass { get; set; }
    public string? ClrMethod { get; set; }
}

public class NamedParameterInfo
{
    public string Name { get; set; } = "";
    public string? ScalarString { get; set; }
}
