using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;

namespace PlanViewer.Core.Services;

public static partial class PlanAnalyzer
{
    private static void AnalyzeNodeTree(
        PlanNode node,
        PlanStatement stmt,
        AnalyzerConfig cfg,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AnalyzeNode(node, stmt, cfg);

        foreach (var child in node.Children)
            AnalyzeNodeTree(child, stmt, cfg, cancellationToken);
    }

    private static void AnalyzeNode(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        Rule01_FilterOperator(node, stmt, cfg);
        Rule02_EagerIndexSpool(node, stmt, cfg);
        Rule04_UdfTiming(node, stmt, cfg);
        Rule05_RowEstimateMismatch(node, stmt, cfg);
        Rule06_ScalarUdfReference(node, stmt, cfg);
        Rule07_SpillSeverity(node, stmt, cfg);
        Rule08_ParallelThreadSkew(node, stmt, cfg);
        Rule10_LookupResidual(node, stmt, cfg);
        Rule12_NonSargablePredicate(node, stmt, cfg);
        Rule11_ScanResidual(node, stmt, cfg);
        Rule32_CardinalityMisestimateScan(node, stmt, cfg);
        Rule33_CeGuessDetection(node, stmt, cfg);
        Rule34_BareScanNarrowOutput(node, stmt, cfg);
        Rule13_MismatchedDataTypes(node, stmt, cfg);
        Rule14_LazyTableSpoolRebind(node, stmt, cfg);
        Rule15_JoinOrClause(node, stmt, cfg);
        Rule16_NestedLoopsHighExec(node, stmt, cfg);
        Rule17_ManyToManyMerge(node, stmt, cfg);
        // Rule 22 (table variables) is a statement rule, Rule22Stmt_TableVariable: one warning per
        // statement, with the operators that touch the table variable in OriginNodeIds.
        Rule23_TableValuedFunctions(node, stmt, cfg);
        Rule24_TopAboveScan(node, stmt, cfg);
        Rule26_RowGoal(node, stmt, cfg);
        Rule28_RowCountSpool(node, stmt, cfg);
        Rule29_ImplicitConversionSeek(node, stmt, cfg);
        Rule35_ExpensiveOperator(node, stmt, cfg);
        Rule40_NestedLoopsInnerExecutions(node, stmt, cfg);

        /* #440: an operator warning's origin is the operator it is hanging off, so it is stamped
           here rather than at each of the 26 places above that add one. Same reasoning as the
           provenance stamp in ShowPlanParser: a rule you have to remember at every construction
           site is a rule that eventually gets forgotten, and the one time it is forgotten the UI
           quietly offers no link on a warning that has a perfectly good one.

           Only fills what a rule left empty, so a rule that knows better - one pointing at the
           operator that CAUSED the problem rather than the one reporting it - keeps its own answer. */
        foreach (var warning in node.Warnings)
        {
            if (warning.OriginNodeIds.Count == 0)
                warning.OriginNodeIds.Add(node.NodeId);
        }
    }

    private static void Rule01_FilterOperator(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 1: Filter operators — rows survived the tree just to be discarded
        // Quantify the impact by summing child subtree cost (reads, CPU, time).
        // Suppress when the filter's child subtree is trivial (low I/O, fast, cheap).
        // #811: a startup-expression Filter tests no rows. It decides once whether the branch below runs.
        if (!cfg.IsRuleDisabled(1) && node.PhysicalOp == "Filter" && !string.IsNullOrEmpty(node.Predicate)
            && node.Children.Count > 0 && !node.StartupExpression)
        {
            // Gate: skip trivial filters based on actual stats or estimated cost
            bool isTrivial;
            if (node.HasActualStats)
            {
                // LOB reads count here only: a columnstore scan records its segment reads as LOB
                // reads, and the "logical reads below" text must keep to logical reads.
                long childReads = 0;
                foreach (var child in node.Children)
                    childReads += SumSubtreeReads(child) + SumSubtreeLobReads(child);
                var childElapsed = node.Children.Max(GetEffectiveChildElapsedMs);
                isTrivial = childReads < 128 && childElapsed < 10;
            }
            else
            {
                var childCost = node.Children.Sum(c => c.EstimatedTotalSubtreeCost);
                isTrivial = childCost < 1.0;
            }

            if (!isTrivial && FilterDiscardsEnough(node))
            {
                var impact = QuantifyFilterImpact(node);
                var predicate = Truncate(node.Predicate, 200);
                var (rowsIn, rowsOut, withoutRowGoal) = EstimatedFilterRows(node);
                var message = node.HasActualStats
                    ? "Filter operator discarding rows late in the plan."
                    : string.Create(CultureInfo.InvariantCulture, $"Filter operator tests rows late in the plan. Estimated rows{(withoutRowGoal ? " without the row goal" : "")}: {rowsIn:N0} in, {rowsOut:N0} out.");
                if (!string.IsNullOrEmpty(impact))
                    message += $"\n{impact}";
                message += $"\nPredicate: {predicate}";

                node.Warnings.Add(new PlanWarning
                {
                    RuleNumber = 1,
                    WarningType = "Filter Operator",
                    Message = message,
                    Severity = PlanWarningSeverity.Warning
                });
            }
        }

    }

    /// <summary>The least share of its rows that a Filter drops for rule 1 to report it.</summary>
    private const double FilterMinDroppedShare = 0.1;

    /// <summary>
    /// Whether rule 1 reports the Filter: it dropped, or is estimated to drop, FilterMinDroppedShare of
    /// its rows. With no counters below the Filter of an actual plan there is nothing to compare.
    /// </summary>
    private static bool FilterDiscardsEnough(PlanNode filter) =>
        FilterDroppedShare(filter) is not { } dropped || dropped >= FilterMinDroppedShare;

    /// <summary>
    /// The share of its input rows that a Filter drops, 0 to 1, from the counters of an actual plan or the
    /// estimates of any other. Null when an actual plan has no counters below the Filter.
    /// </summary>
    internal static double? FilterDroppedShare(PlanNode filter)
    {
        double rowsIn, rowsOut;
        if (filter.HasActualStats)
        {
            var inputs = filter.Children.Select(FindFirstNodeWithStats).ToList();
            if (inputs.Contains(null))
                return null;
            (rowsIn, rowsOut) = (inputs.Sum(c => c!.ActualRows), filter.ActualRows);
        }
        else
        {
            (rowsIn, rowsOut, _) = EstimatedFilterRows(filter);
        }

        return rowsIn > 0 ? Math.Max(0, (rowsIn - rowsOut) / rowsIn) : 0;
    }

    /// <summary>
    /// A Filter's estimated rows in and out. A row goal can make the two alike, so the estimates without
    /// it are used where every operator has one.
    /// </summary>
    private static (double In, double Out, bool WithoutRowGoal) EstimatedFilterRows(PlanNode filter) =>
        filter.EstimateRowsWithoutRowGoal > 0 && filter.Children.All(c => c.EstimateRowsWithoutRowGoal > 0)
            ? (filter.Children.Sum(c => c.EstimateRowsWithoutRowGoal), filter.EstimateRowsWithoutRowGoal, true)
            : (filter.Children.Sum(c => c.EstimateRows), filter.EstimateRows, false);

    private static void Rule02_EagerIndexSpool(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 2: Eager Index Spools — optimizer building temporary indexes on the fly
        if (!cfg.IsRuleDisabled(2) && node.LogicalOp == "Eager Spool" &&
            node.PhysicalOp.Contains("Index", StringComparison.OrdinalIgnoreCase))
        {
            var message = "SQL Server is building a temporary index in TempDB at runtime because no suitable permanent index exists. This is expensive: it builds the index from scratch on every execution. Create a permanent index on the underlying table to eliminate this operator entirely.";
            if (!string.IsNullOrEmpty(node.SuggestedIndex))
                message += $"\n\nCreate this index:\n{node.SuggestedIndex}";

            node.Warnings.Add(new PlanWarning
            {
                RuleNumber = 2,
                WarningType = "Eager Index Spool",
                Message = message,
                Severity = PlanWarningSeverity.Critical
            });
        }

    }

    private static void Rule04_UdfTiming(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 4: UDF timing — any node spending time in UDFs (actual plans)
        if (!cfg.IsRuleDisabled(4) && (node.UdfCpuTimeMs > 0 || node.UdfElapsedTimeMs > 0))
        {
            node.Warnings.Add(new PlanWarning
            {
                RuleNumber = 4,
                WarningType = "UDF Execution",
                Message = string.Create(CultureInfo.InvariantCulture, $"Scalar UDF executing on this operator ({node.UdfElapsedTimeMs:N0}ms elapsed, {node.UdfCpuTimeMs:N0}ms CPU). Scalar UDFs run once per row and prevent parallelism. Options: rewrite as an inline table-valued function, assign the result to a variable if only one row is needed, dump results to a #temp table and apply the UDF to the final result set, or on SQL Server 2019+ check if the UDF is eligible for automatic scalar UDF inlining."),
                Severity = node.UdfElapsedTimeMs >= 1000 ? PlanWarningSeverity.Critical : PlanWarningSeverity.Warning
            });
        }

    }

    private static void Rule05_RowEstimateMismatch(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 5: Large estimate vs actual row gaps (actual plans only)
        // Only warn when the bad estimate actually causes observable harm:
        // - The node itself spilled (Sort/Hash with bad memory grant)
        // - A parent join may have chosen the wrong strategy
        // - Root nodes that did not spill have no parent to harm and are skipped
        // - Nodes whose only parents are Parallelism/Top/Sort (no spill) are skipped
        /* #577: an operator that never executed returned zero rows because it never ran, so its
           zero is no evidence that the estimate was wrong. Rules 11, 12 and 29 skip such
           operators the same way. */
        if (!cfg.IsRuleDisabled(5) && node.HasActualStats && node.EstimateRows > 0
            && node.ActualExecutions > 0
            && !node.Lookup) // Key lookups are point lookups (1 row per execution) — per-execution estimate is misleading
        {
            if (node.ActualRows == 0)
            {
                // Zero rows with a significant estimate — only warn on operators that
                // actually allocate meaningful resources (memory grants for hash/sort/spool).
                // Skip Parallelism, Bitmap, Compute Scalar, Filter, Concatenation, etc.
                // where 0 rows is just a consequence of upstream filtering.
                if (node.EstimateRows >= 100 && AllocatesResources(node))
                {
                    node.Warnings.Add(new PlanWarning
                    {
                        RuleNumber = 5,
                        WarningType = "Row Estimate Mismatch",
                        Message = string.Create(CultureInfo.InvariantCulture, $"Estimated {node.EstimateRows:N0} rows but actual 0 rows returned. SQL Server allocated resources for rows that never materialized."),
                        Severity = PlanWarningSeverity.Warning
                    });
                }
            }
            else
            {
                // #594: compare like with like. EstimateRows is per execution; it is scaled by the
                // executions only on the inner side of a Nested Loops join (or an Adaptive Join's
                // nested-loops input), and then by the node's executions as a whole rather than the
                // per-thread sum — everywhere else (including a non-inner node in a parallel zone,
                // where the sum counts threads) RowEstimateHelper leaves the estimate at one
                // execution instead of inflating it by DOP.
                var isInnerSide = RowEstimateHelper.IsInnerSideOfNestedLoops(node);
                var ratio = RowEstimateHelper.GetRowAccuracyRatio(node);
                if (ratio >= 10.0 || ratio <= 0.1)
                {
                    var harm = AssessEstimateHarm(node, ratio);
                    if (harm != null)
                    {
                        var direction = ratio >= 10.0 ? "underestimated" : "overestimated";
                        var factor = ratio >= 10.0 ? ratio : 1.0 / ratio;
                        // The per-execution count is rounded once, the way N0 rounds, and the noun follows the number
                        // shown: a seek that returned one row on each of 500 executions reads "1 row x 500 executions".
                        // Executions of the operator as a whole, the count the ratio used, not the per-thread sum.
                        var executions = RowEstimateHelper.GetActualExecutions(node);
                        // Under one row per execution the product would read "0 rows x N executions" beside
                        // a non-zero total, so say how many executions the rows came from instead.
                        var rowsPerExecution = executions > 0
                            ? (long)Math.Round((double)node.ActualRows / executions, MidpointRounding.ToEven)
                            : 0;
                        var actualDisplay = isInnerSide && executions > 1
                            ? (rowsPerExecution >= 1
                                ? string.Create(CultureInfo.InvariantCulture, $"Actual {node.ActualRows:N0} ({rowsPerExecution:N0} {(rowsPerExecution == 1 ? "row" : "rows")} x {executions:N0} executions)")
                                : string.Create(CultureInfo.InvariantCulture, $"Actual {node.ActualRows:N0} over {executions:N0} executions"))
                            : string.Create(CultureInfo.InvariantCulture, $"Actual {node.ActualRows:N0}");
                        node.Warnings.Add(new PlanWarning
                        {
                            RuleNumber = 5,
                            WarningType = "Row Estimate Mismatch",
                            Message = string.Create(CultureInfo.InvariantCulture, $"Estimated {node.EstimateRows:N0} vs {actualDisplay}: {factor:F0}x {direction}. {harm}"),
                            Severity = factor >= 100 ? PlanWarningSeverity.Critical : PlanWarningSeverity.Warning
                        });
                    }
                }
            }
        }

    }

    private static void Rule06_ScalarUdfReference(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 6: Scalar UDF references (works on estimated plans too)
        // Suppress when Serial Plan warning is already firing for a UDF-related reason —
        // the Serial Plan warning already explains the issue, this would be redundant.
        /* #576: "already firing" has to be checked, not assumed from the reason. Rule 3 can be
           disabled, and it skips statements that cost under 1, TRIVIAL plans and 0 ms runs, so
           the UDF warning used to vanish with nothing in its place. Statement rules run before
           node rules, so rule 3's finding is on the statement by now if it fired. */
        var serialPlanCoversUdf =
            (stmt.NonParallelPlanReason is "TSQLUserDefinedFunctionsNotParallelizable"
                or "CLRUserDefinedFunctionRequiresDataAccess"
                or "CouldNotGenerateValidParallelPlan")
            && stmt.PlanWarnings.Any(w => w.WarningType == "Serial Plan");
        if (!cfg.IsRuleDisabled(6) && !serialPlanCoversUdf)
            foreach (var udf in node.ScalarUdfs)
            {
                var type = udf.IsClrFunction ? "CLR" : "T-SQL";
                node.Warnings.Add(new PlanWarning
                {
                    RuleNumber = 6,
                    WarningType = "Scalar UDF",
                    Message = $"Scalar {type} UDF: {udf.FunctionName}. Scalar UDFs run once per row and prevent parallelism. Options: rewrite as an inline table-valued function, assign the result to a variable if only one row is needed, dump results to a #temp table and apply the UDF to the final result set, or on SQL Server 2019+ check if the UDF is eligible for automatic scalar UDF inlining.",
                    Severity = PlanWarningSeverity.Warning
                });
            }

    }

    private static void Rule07_SpillSeverity(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 7: Spill detection — calculate operator time and set severity
        // based on what percentage of the time waited the spill accounts for.
        // Exchange spills on Parallelism operators get special handling since their
        // timing is unreliable but the write count tells the story.
        if (!cfg.IsRuleDisabled(7))
            foreach (var w in node.Warnings.ToList())
            {
                if (!IsSpillWarning(w))
                    continue;

                if (IsExchangeSpill(w, node))
                {
                    // Exchange spills: severity based on write count since timing is unreliable.
                    // A bare SpillToTempDb has no count of its own: it takes the one beside it.
                    var writes = w.SpillDetails?.WritesToTempDb
                        ?? node.Warnings.Max(x => x.SpillDetails?.SpillType == "Exchange" ? x.SpillDetails.WritesToTempDb : 0);
                    if (writes >= 1_000_000)
                        w.Severity = PlanWarningSeverity.Critical;
                    else if (writes >= 10_000)
                        w.Severity = PlanWarningSeverity.Warning;

                    // Surface Parallelism operator time when available (actual plans)
                    // A bare SpillToTempDb beside an Exchange Spill is the same spill, and that line says it.
                    var saidBeside = w.SpillDetails == null
                        && node.Warnings.Any(x => x.SpillDetails?.SpillType == "Exchange");
                    if (!saidBeside && node.ActualElapsedMs > 0)
                    {
                        var operatorMs = GetParallelismOperatorElapsedMs(node);
                        if (HasStatementElapsed(stmt) && operatorMs > 0)
                        {
                            var pct = (double)operatorMs / BenefitScorer.WaitedMs(stmt);
                            w.Message += string.Create(CultureInfo.InvariantCulture, $" Operator time: {operatorMs:N0}ms ({pct * 100:N0}% {ShareBase(stmt, "of statement")}).");
                        }
                    }
                }
                else if (node.ActualElapsedMs > 0)
                {
                    // Sort/Hash spills: severity based on operator time percentage
                    var operatorMs = GetOperatorOwnElapsedMs(node);

                    if (HasStatementElapsed(stmt))
                    {
                        var pct = (double)operatorMs / BenefitScorer.WaitedMs(stmt);
                        w.Message += string.Create(CultureInfo.InvariantCulture, $" Operator time: {operatorMs:N0}ms ({pct * 100:N0}% {ShareBase(stmt, "of statement")}).");

                        if (pct >= 0.5)
                            w.Severity = PlanWarningSeverity.Critical;
                        else if (pct >= 0.1)
                            w.Severity = PlanWarningSeverity.Warning;
                    }
                }
            }

    }

    private static void Rule08_ParallelThreadSkew(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 8: Parallel thread skew (actual plans with per-thread stats)
        // A serial operator inside a parallel plan runs on one thread by design: nothing to skew.
        if (!node.Parallel) return;

        // Only warn when there are enough rows to meaningfully distribute across threads
        // Filter out thread 0 (coordinator) which typically does 0 rows in parallel operators
        if (!cfg.IsRuleDisabled(8) && node.PerThreadStats.Count > 1)
        {
            var workerThreads = node.PerThreadStats.Where(t => t.ThreadId > 0).ToList();
            // One worker thread has nothing to be skewed against: a Gather Streams above it always puts out its rows on one.
            if (workerThreads.Count < 2) return;
            var totalRows = workerThreads.Sum(t => t.ActualRows);
            var minRowsForSkew = workerThreads.Count * 1000;
            if (totalRows >= minRowsForSkew)
            {
                var maxThread = workerThreads.OrderByDescending(t => t.ActualRows).First();
                var skewRatio = (double)maxThread.ActualRows / totalRows;
                // At DOP 2, a 60/40 split is normal — use higher threshold
                var skewThreshold = workerThreads.Count <= 2 ? 0.80 : 0.50;
                if (skewRatio >= skewThreshold)
                {
                    var message = string.Create(CultureInfo.InvariantCulture, $"Thread {maxThread.ThreadId} processed {skewRatio * 100:N0}% of rows ({maxThread.ActualRows:N0}/{totalRows:N0}). Work is heavily skewed to one thread, so parallelism isn't helping much.");
                    var severity = PlanWarningSeverity.Warning;

                    // Batch mode sorts produce all output on a single thread by design
                    // unless their parent is a batch mode Window Aggregate
                    if (node.PhysicalOp == "Sort"
                        && (node.ActualExecutionMode ?? node.ExecutionMode) == "Batch"
                        && node.Parent?.PhysicalOp != "Window Aggregate")
                    {
                        message += " Batch mode sorts produce all output rows on a single thread by design, unless feeding a batch mode Window Aggregate.";
                        severity = PlanWarningSeverity.Info;
                    }
                    else
                    {
                        // Add practical context — skew is often hard to fix
                        message += " Common causes: uneven data distribution across partitions or hash buckets, or a scan/seek whose predicate sends most rows to one range. Reducing DOP or rewriting the query to avoid the skewed operation may help.";
                    }

                    node.Warnings.Add(new PlanWarning
                    {
                        RuleNumber = 8,
                        WarningType = "Parallel Skew",
                        Message = message,
                        Severity = severity
                    });
                }
            }
        }

    }

    private static void Rule10_LookupResidual(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 10: Key Lookup / RID Lookup with residual predicate
        // Check RID Lookup first — it's more specific (PhysicalOp) and also has Lookup=true
        if (!cfg.IsRuleDisabled(10) && node.PhysicalOp.StartsWith("RID Lookup", StringComparison.OrdinalIgnoreCase))
        {
            var message = "This table is a heap (no clustered index). SQL Server found rows via a nonclustered index but had to follow row identifiers back to unordered heap pages. Heap lookups are more expensive than key lookups because pages are not sorted and may have forwarding pointers. Add a clustered index to the table.";
            if (!string.IsNullOrEmpty(node.Predicate))
                message += $" Predicate: {Truncate(node.Predicate, 200)}";

            node.Warnings.Add(new PlanWarning
            {
                RuleNumber = 10,
                WarningType = "RID Lookup",
                Message = message,
                Severity = PlanWarningSeverity.Warning
            });
        }
        else if (!cfg.IsRuleDisabled(10) && node.Lookup)
        {
            var lookupMsg = "SQL Server found rows via a nonclustered index but had to go back to the clustered index for additional columns.";

            // Show what columns the lookup is fetching
            if (!string.IsNullOrEmpty(node.OutputColumns))
                lookupMsg += $"\nColumns fetched: {Truncate(node.OutputColumns, 200)}";

            // With runtime figures, only call out the predicate if it actually filters rows. Without them that is
            // unknown, so name it: an index that lacks its columns keeps the lookup.
            if (!string.IsNullOrEmpty(node.Predicate) && !node.HasActualStats)
            {
                const int shown = 200;
                lookupMsg += $"\nPredicate checked in the lookup: {Truncate(node.Predicate, shown)}\nThis table's columns in the predicate have to be in the nonclustered index too, or the lookup stays.";
                if (node.Predicate.Length > shown)
                    lookupMsg += " The predicate is cut here and can name more columns: read all of it in the lookup operator.";
            }
            else if (!string.IsNullOrEmpty(node.Predicate))
            {
                var predicateFilters = node.ActualExecutions > 0
                    && node.ActualRows < node.ActualExecutions;
                if (predicateFilters)
                {
                    var filtered = node.ActualExecutions - node.ActualRows;
                    lookupMsg += string.Create(CultureInfo.InvariantCulture, $"\nResidual predicate (filtered {filtered:N0} {(filtered == 1 ? "row" : "rows")}): {Truncate(node.Predicate, 200)}");
                }
            }

            /* #678: the grade follows what the lookup cost (GradeKeyLookup), and the message states the figure it was graded on. */
            var (lookupSeverity, lookupCostLine) = GradeKeyLookup(node, stmt);
            if (lookupCostLine != null)
                lookupMsg += "\n" + lookupCostLine;

            lookupMsg += "\nTo eliminate the lookup, consider adding the needed columns as INCLUDE columns on the nonclustered index. This widens the index, so weigh the read benefit against write and storage overhead.";

            node.Warnings.Add(new PlanWarning
            {
                RuleNumber = 10,
                WarningType = "Key Lookup",
                Message = lookupMsg,
                Severity = lookupSeverity
            });
        }

    }

    /// <summary>
    /// #678: a Key Lookup's severity follows what the lookup cost, not its presence. In an actual plan that
    /// recorded statement time, the lookup's own share of the time waited is graded on the bands Rule 7 uses
    /// for spills: half or more of it is Critical, a tenth or more is Warning, less is Info, so a
    /// lookup that fetched a dozen rows in no measurable time is Info and one that is most of a statement's
    /// time is Critical. When the plan has runtime data but no statement time (QueryTimeStats is absent from
    /// actual plans older than SQL Server 2016), the lookup's executions stand in, since a lookup runs once per
    /// outer row: <see cref="KeyLookupWarningExecutions"/> or more is Warning, fewer is Info, and never Critical,
    /// because without time nothing shows the lookup dominating. An estimated plan has neither, so the
    /// operator's share of the plan's estimated cost grades it with the viewer's own expensive-operator bar
    /// (<see cref="PlanNode.IsExpensive"/>, 25 percent): Warning at or past it, Info below, never Critical,
    /// because cost is an estimate rather than a measurement. A lookup whose subtree cost was capped at the
    /// statement cost (<see cref="PlanNode.CostCapped"/>) has no known share, but its real cost is larger than
    /// the statement's, so it is Warning too (#741). Returns the sentence that states the figure the
    /// grade rests on, or null for an estimated plan, whose cost percentage is already shown on the operator.
    /// A severity override from the analyzer config is applied afterwards, as for every rule.
    /// </summary>
    internal static (PlanWarningSeverity Severity, string? CostLine) GradeKeyLookup(PlanNode node, PlanStatement stmt)
    {
        if (!node.HasActualStats)
            return (node.CostCapped || node.IsExpensive ? PlanWarningSeverity.Warning : PlanWarningSeverity.Info, null);

        if (HasStatementElapsed(stmt))
        {
            var ownMs = GetOperatorOwnElapsedMs(node);
            var pct = (double)ownMs / BenefitScorer.WaitedMs(stmt);
            var severity = pct >= 0.5 ? PlanWarningSeverity.Critical
                : pct >= 0.1 ? PlanWarningSeverity.Warning
                : PlanWarningSeverity.Info;
            // Every number in the sentence is written in the invariant culture, so the text reads the same on
            // every desktop, in the CLI's output and in the MCP tools' output.
            return (severity, string.Create(CultureInfo.InvariantCulture, $"Operator time: {ownMs:N0}ms ({pct * 100:N0}% {ShareBase(stmt, "of statement")}) over {node.ActualExecutions:N0} {(node.ActualExecutions == 1 ? "lookup" : "lookups")}."));
        }

        return (node.ActualExecutions >= KeyLookupWarningExecutions ? PlanWarningSeverity.Warning : PlanWarningSeverity.Info,
            string.Create(CultureInfo.InvariantCulture, $"Lookups performed: {node.ActualExecutions:N0}. The plan recorded no statement time to grade them against."));
    }

    /// <summary>
    /// #678: lookups performed in one execution at or past which a Key Lookup with no statement time to grade
    /// on is a Warning. Each lookup is one clustered-index seek of a few logical reads, so a thousand of them is
    /// a few thousand reads: a real cost, but not one that shows the lookup dominating, which is why this path
    /// stops at Warning. Reasoned, not measured: only the time share in <see cref="GradeKeyLookup"/> measures
    /// the lookup itself. The bar only ever lowers a grade below Critical.
    /// </summary>
    internal const long KeyLookupWarningExecutions = 1_000;

    // Shared by Rule 12 (emits the warning) and Rule 11 (which suppresses its residual-
    // predicate warning when a non-SARGable predicate was already flagged). Pure function
    // of node + cfg, so both rules can compute it independently.
    private static string? GetNonSargableReason(PlanNode node, AnalyzerConfig cfg) =>
        cfg.IsRuleDisabled(12) || (node.HasActualStats && node.ActualExecutions == 0)
            ? null : DetectNonSargablePredicate(node);

    /* A text column read as a number or a date matches every spelling of it, so a text parameter can
       return fewer rows. The plan does not carry the column's type, so the note says "if". Only a
       conversion around the column counts, not one around a parameter beside it. */
    private static string TextSpellingNote(string? expression, ScanIdentity? identity)
    {
        var conversions = ColumnConversions(expression ?? "", identity).OfType<string>().ToList();
        if (conversions.Any(NumberTypeRegex.IsMatch))
            return " If the column holds text, check its values first: '1' and '01' are the same number but not the same text.";

        return conversions.Any(DateTypeRegex.IsMatch)
            ? " If the column holds text, check its values first: '20240101' and '2024-01-01' are the same date but not the same text."
            : "";
    }

    private static void Rule12_NonSargablePredicate(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 12: Non-SARGable predicate on scan
        // Skip for 0-execution nodes — the operator never ran, so the warning is academic
        var nonSargableReason = GetNonSargableReason(node, cfg);
        if (nonSargableReason != null)
        {
            var nonSargableAdvice = nonSargableReason switch
            {
                "Implicit conversion (CONVERT_IMPLICIT)" =>
                    "Implicit conversion (CONVERT_IMPLICIT) prevents an index seek. Match the parameter or variable data type to the column data type."
                    + TextSpellingNote(node.Predicate, BuildScanIdentity(node)),
                /* #811: "OR col IS NULL" returns every NULL row, so it matches the ISNULL predicate only
                   when the compared value is the replacement value. */
                "ISNULL/COALESCE wrapping column" =>
                    "ISNULL/COALESCE wrapping a column prevents an index seek. Rewrite the predicate so the column stands alone. For \"WHERE ISNULL(col, '') = @val\", \"WHERE col = @val\" returns the same rows for any @val other than '', the replacement value. \"OR col IS NULL\" is needed only when @val equals the replacement: \"WHERE col = @val OR (col IS NULL AND @val = '')\" is right for every value.",
                "Leading wildcard LIKE pattern" =>
                    "Leading wildcard LIKE prevents an index seek: SQL Server must scan every row. If substring search performance is critical, consider a full-text index or a trigram-based approach.",
                "CASE expression in predicate" =>
                    "CASE expression in a predicate prevents an index seek. Rewrite as separate conditions combined with OR. CASE takes only the first branch that a row meets, so each condition must also leave out the rows of the branches before it.",
                _ when nonSargableReason.StartsWith("Function call") =>
                    $"{nonSargableReason} prevents an index seek. Compare the bare column instead, with a predicate that returns the same rows: for \"YEAR(col) = 2024\" on a date or datetime column that is \"col >= '20240101' AND col < '20250101'\". Or create a computed column with the expression and index that. Moving the function to the other side is right only when it returns the same rows: \"ABS(col) = @val\" also finds negative values, and \"col = ABS(@val)\" does not.",
                _ =>
                    $"{nonSargableReason} prevents an index seek, forcing a scan."
            };

            node.Warnings.Add(new PlanWarning
            {
                RuleNumber = 12,
                WarningType = "Non-SARGable Predicate",
                Message = $"{nonSargableAdvice}\nPredicate: {Truncate(node.Predicate!, 200)}",
                Severity = PlanWarningSeverity.Warning
            });
        }

    }

    private static void Rule11_ScanResidual(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 11: Scan with residual predicate (skip if non-SARGable already flagged)
        // A PROBE() alone is just a bitmap filter — not a real residual predicate.
        // Skip for 0-execution nodes — the operator never ran
        if (!cfg.IsRuleDisabled(11) && GetNonSargableReason(node, cfg) == null && IsRowstoreScan(node) && !string.IsNullOrEmpty(node.Predicate) &&
            !IsProbeOnly(node.Predicate) && !(node.HasActualStats && node.ActualExecutions == 0) &&
            ScanPredicateIsWorthReporting(node, stmt, out var details))
        {
            var displayPredicate = StripProbeExpressions(node.Predicate);
            var severity = PlanWarningSeverity.Warning;

            /* An actual plan's share is the scan's part of the time waited. The cost share is the optimizer's
               estimate, and the plans worth reading are the ones where that estimate was wrong. An
               estimated plan, or an actual plan that carries no statement time, has only the cost
               share. */
            var sharePct = node.HasActualStats && HasStatementElapsed(stmt) ? details.ElapsedPct : details.CostPct;

            // Elevate to Critical if the scan dominates the plan
            if (sharePct >= 90)
                severity = PlanWarningSeverity.Critical;

            var message = node.HasActualStats && node.ActualRowsRead > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Scan with residual predicate: SQL Server read {node.ActualRowsRead:N0} rows to return {node.ActualRows:N0}, filtering after the fact.")
                : "Scan with residual predicate: SQL Server is reading every row and filtering after the fact.";
            if (!string.IsNullOrEmpty(details.Summary))
                message += $" {details.Summary}";

            // #215 E2: if the statement is executing a dynamic cursor, that's usually
            // the reason an index didn't get used. Call it out so the user looks there
            // first rather than hunting for a missing index.
            var isDynamicCursor = string.Equals(stmt.CursorActualType, "Dynamic",
                StringComparison.OrdinalIgnoreCase);
            if (isDynamicCursor)
                message += " This query is running inside a dynamic cursor, which can prevent index usage; changing the cursor type (FAST_FORWARD / STATIC / KEYSET) often fixes scans like this without any indexing change.";
            else
                message += " Check that you have appropriate indexes.";

            // I/O waits specifically confirm the scan is hitting disk — elevate
            if (HasSignificantIoWaits(stmt.WaitStats) && sharePct >= 50
                && severity != PlanWarningSeverity.Critical)
                severity = PlanWarningSeverity.Critical;

            message += $"\nPredicate: {Truncate(displayPredicate, 200)}";

            node.Warnings.Add(new PlanWarning
            {
                RuleNumber = 11,
                WarningType = "Scan With Predicate",
                Message = message,
                Severity = severity
            });
        }

    }

    private static void Rule32_CardinalityMisestimateScan(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 32: Cardinality misestimate on expensive scan — likely preventing index usage
        // When a scan dominates the plan AND the estimate is vastly higher than actual rows,
        // the optimizer chose a scan because it thought it needed most of the table.
        // With accurate estimates, it would likely seek instead.
        if (!cfg.IsRuleDisabled(32) && node.HasActualStats && IsRowstoreScan(node)
            && node.EstimateRows > 0 && node.ActualRows >= 0 && node.ActualRowsRead > 0)
        {
            var impact = BuildScanImpactDetails(node, stmt);
            // Compare like with like: EstimateRows is per execution and ActualRows is the total over
            // every execution, so scale the estimate on a Nested Loops inner side (the way rule 5 does).
            var expectedRows = RowEstimateHelper.GetExpectedRows(node);
            var overestimateRatio = expectedRows / Math.Max(1.0, node.ActualRows);
            var executions = RowEstimateHelper.IsInnerSideOfNestedLoops(node) ? RowEstimateHelper.GetActualExecutions(node) : 1;
            var estimateText = executions > 1
                ? string.Create(CultureInfo.InvariantCulture, $"{node.EstimateRows:N0} rows per execution ({expectedRows:N0} across {executions:N0} executions)")
                : string.Create(CultureInfo.InvariantCulture, $"{node.EstimateRows:N0} rows");
            var selectivity = (double)node.ActualRows / node.ActualRowsRead;

            // Fire when: scan is >= 50% of plan, estimate is >= 10x actual, and < 10% selectivity
            if ((impact.CostPct >= 50 || impact.ElapsedPct >= 50)
                && overestimateRatio >= 10.0
                && selectivity < 0.10)
            {
                node.Warnings.Add(new PlanWarning
                {
                    RuleNumber = 32,
                    WarningType = "Scan Cardinality Misestimate",
                    Message = string.Create(CultureInfo.InvariantCulture, $"Estimated {estimateText} but only {node.ActualRows:N0} returned ({selectivity * 100:N3}% of {node.ActualRowsRead:N0} rows read). ") +
                              string.Create(CultureInfo.InvariantCulture, $"The {overestimateRatio:N0}x overestimate likely caused the optimizer to choose a scan instead of a seek. ") +
                              $"An index on the predicate columns could dramatically reduce I/O.",
                    Severity = PlanWarningSeverity.Critical
                });
            }
        }

    }

    private static void Rule33_CeGuessDetection(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 33: Estimated plan CE guess detection — scans with telltale default selectivity
        // When the optimizer has no statistics to use (a local variable it can't sniff, a column with
        // no statistics, an expression), it falls back on fixed guesses: 30% for an inequality, 9%
        // for BETWEEN or LIKE, ~16.4% for two inequalities, 10% for comparing two columns, and an
        // equality guess that grows with the table. DetectCeGuess has the measured details and
        // which estimator (CE 70 or 120+) each one belongs to. On large tables, these guesses can
        // hide the need for an index.
        if (!cfg.IsRuleDisabled(33) && !node.HasActualStats && IsRowstoreScan(node)
            && node.TableCardinality >= CeGuessMinTableRows && node.EstimateRows > 0
            && !string.IsNullOrEmpty(node.Predicate))
        {
            var impact = BuildScanImpactDetails(node, stmt);
            if (impact.CostPct >= 50)
            {
                var guessDesc = DetectCeGuess(node.EstimateRows, node.TableCardinality, stmt.CardinalityEstimationModelVersion);
                if (guessDesc != null)
                {
                    node.Warnings.Add(new PlanWarning
                    {
                        RuleNumber = 33,
                        WarningType = "Estimated Plan CE Guess",
                        Message = string.Create(CultureInfo.InvariantCulture, $"Estimated {node.EstimateRows:N0} rows from {node.TableCardinality:N0} row table: {guessDesc}. ") +
                                  $"The optimizer may be using a default guess instead of accurate statistics. " +
                                  $"If actual selectivity is much lower, an index on the predicate columns could help significantly.",
                        Severity = PlanWarningSeverity.Warning
                    });
                }
            }
        }

    }

    // A scan that read this share of the table's cardinality read the table: the cardinality is from
    // compile time, so the rows read seldom match it exactly.
    private const double FullTableReadShare = 0.9;

    /// <summary>
    /// The share of a full scan that an estimated plan expects one execution to do, or null when the
    /// plan has no usable cost. A row goal lowers the scan's subtree cost to the part it expects to
    /// read, and leaves EstimateIO and EstimateCPU at the full scan. When the scan repeats, its I/O is
    /// counted once, because later passes find the pages in memory.
    /// </summary>
    private static double? EstimatedShareOfFullScan(PlanNode scan)
    {
        var fullCost = scan.EstimateIO + scan.EstimateCPU * RowEstimateHelper.GetEstimatedExecutions(scan);
        return scan.CostCapped || fullCost <= 0
            ? null
            : Math.Min(1, scan.EstimatedTotalSubtreeCost / fullCost);
    }

    // What the optimizer charges a rowstore scan for each row.
    private const double ScanCpuCostPerRow = 0.0000011;

    /// <summary>
    /// The rows that an estimated plan expects one execution to read, given the <paramref name="share"/>
    /// of a full scan. EstimatedRowsRead is the full scan on SQL Server 2022 and already carries the row
    /// goal on 2025, so the share is taken of the table's cardinality. A scan of partitions or of a filtered
    /// index can read less than the table: there EstimateCPU, always the full scan, says which of the two the plan has.
    /// </summary>
    private static double EstimatedRowsReadPerExecution(PlanNode scan, double share)
    {
        if (HasKnownCardinality(scan) && !scan.Partitioned && !scan.FilteredIndex)
            return scan.TableCardinality * share;

        var carriesRowGoal = scan.EstimatedRowsRead * ScanCpuCostPerRow < scan.EstimateCPU * FullTableReadShare;
        return carriesRowGoal ? scan.EstimatedRowsRead : scan.EstimatedRowsRead * share;
    }

    // A table variable before compatibility level 150 records 0, whatever it holds.
    private static bool HasKnownCardinality(PlanNode node) => node.HasTableCardinality && node.TableCardinality > 0;

    /// <summary>
    /// What a scan with no predicate reads, as the words that follow the scan's name, and the rows it
    /// reads across every execution (null when an estimated plan does not say).
    /// </summary>
    private static (string Words, double? TotalRows) DescribeBareScanRead(PlanNode node)
    {
        var fullRows = node.TableCardinality * FullTableReadShare;
        double rows;
        double executions;
        string verb;
        if (node.HasActualStats)
        {
            verb = "read";
            executions = Math.Max(1, RowEstimateHelper.GetActualExecutions(node));
            rows = Math.Max(node.ActualRowsRead, node.ActualRows) / executions;
        }
        else
        {
            verb = "is estimated to read";
            executions = RowEstimateHelper.GetEstimatedExecutions(node);
            var share = EstimatedShareOfFullScan(node);
            // EstimatedRowsRead can carry the row goal, so the cardinality comes first.
            var fullScanRows = HasKnownCardinality(node) && !node.Partitioned ? node.TableCardinality : node.EstimatedRowsRead;
            if (share < FullTableReadShare
                || (share == null && node.EstimateRows < fullScanRows * FullTableReadShare))
                rows = node.EstimateRows; // no predicate, so every row read is returned
            else if (node.Partitioned && node.EstimatedRowsRead > 0)
                rows = node.EstimatedRowsRead;
            else if (HasKnownCardinality(node) && node.EstimatedRowsRead >= fullRows)
                rows = node.TableCardinality;
            else
                return ("reads the table with no predicate", null);
        }

        if (HasKnownCardinality(node) && rows >= fullRows)
            return ("reads the full table with no predicate", rows * executions);

        var ofTable = HasKnownCardinality(node)
            ? string.Create(CultureInfo.InvariantCulture, $" of the table's {node.TableCardinality:N0}")
            : "";
        var each = executions > 1 ? " per execution" : "";
        return (string.Create(CultureInfo.InvariantCulture, $"{verb} {rows:N0}{ofTable} rows{each} with no predicate"), rows * executions);
    }

    private static void Rule34_BareScanNarrowOutput(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 34: Bare scan with narrow output — NC index or columnstore candidate.
        // When a Clustered Index Scan or heap Table Scan reads a table with no
        // predicate but only outputs a few columns, a narrower nonclustered index could
        // cover the query with far less I/O. For analytical workloads, columnstore may
        // be a better fit.
        var isBareScanCandidate = (node.PhysicalOp == "Clustered Index Scan" || node.PhysicalOp == "Table Scan")
            && !node.Lookup
            && IsRowstoreScan(node) // #811: a columnstore scan carries the same operator name
            && string.IsNullOrEmpty(node.Predicate)
            && !string.IsNullOrEmpty(node.OutputColumns);
        if (!cfg.IsRuleDisabled(34) && isBareScanCandidate)
        {
            var colCount = node.OutputColumns!.Split(',').Length;
            var (readWords, totalRowsRead) = DescribeBareScanRead(node);

            /* A scan under the rows floor is a few hundred pages at most, and a narrower index cannot
               make it cheaper. An actual plan is judged on the rows it read and the scan's own share of
               the time waited, with any own time at all standing in when the plan carries no
               statement time. An estimated plan is judged on the table's cardinality and the rows the
               scan is expected to read, when the plan carries them, and the scan's share of the
               plan's cost. */
            bool isSignificant;
            if (node.HasActualStats)
            {
                var ownShare = OwnTimeSharePct(node, stmt);
                isSignificant = Math.Max(node.ActualRowsRead, node.ActualRows) >= ScanRuleMinRows
                    && (ownShare.HasValue ? ownShare.Value >= ScanRuleMinOwnTimeSharePct : GetOperatorOwnElapsedMs(node) > 0);
            }
            else
            {
                isSignificant = (!node.HasTableCardinality || node.TableCardinality >= ScanRuleMinRows)
                    && !(totalRowsRead < ScanRuleMinRows)
                    && (node.CostCapped || node.CostPercent >= 20);
            }

            if (isSignificant)
            {
                var scanKind = node.PhysicalOp == "Clustered Index Scan"
                    ? "Clustered index scan"
                    : "Heap table scan";

                if (colCount <= 3)
                {
                    // Narrow output: a nonclustered rowstore index can cover this cheaply.
                    var indexAdvice = node.PhysicalOp == "Clustered Index Scan"
                        ? "Consider a nonclustered index on the output columns (as key or INCLUDE) so SQL Server can read a narrower structure."
                        : "Consider a clustered or nonclustered index on the output columns so SQL Server can read a narrower structure.";

                    node.Warnings.Add(new PlanWarning
                    {
                        RuleNumber = 34,
                        WarningType = "Bare Scan",
                        Message = $"{scanKind} {readWords}, outputting {colCount} {(colCount == 1 ? "column" : "columns")}: {Truncate(node.OutputColumns, 200)}. {indexAdvice} For analytical workloads, a columnstore index may be a better fit.",
                        Severity = PlanWarningSeverity.Warning
                    });
                }
                else
                {
                    // Wider output: rowstore NC index isn't a great fit (would have to
                    // carry too many columns), but columnstore doesn't care about column
                    // count. Suggest it for analytical / aggregate-style workloads.
                    node.Warnings.Add(new PlanWarning
                    {
                        RuleNumber = 34,
                        WarningType = "Bare Scan",
                        Message = $"{scanKind} {readWords}, outputting {colCount} columns. A nonclustered rowstore index isn't a great fit for wide outputs, but if this is an analytical or aggregate-style query, a columnstore index (CCI or NCCI) can scan the same data far more cheaply: column count doesn't penalize columnstore the way it does rowstore indexes.",
                        Severity = PlanWarningSeverity.Warning
                    });
                }
            }
        }

    }

    private static void Rule13_MismatchedDataTypes(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 13: Mismatched data types (GetRangeWithMismatchedTypes / GetRangeThroughConvert)
        if (!cfg.IsRuleDisabled(13) && node.PhysicalOp == "Compute Scalar" && !string.IsNullOrEmpty(node.DefinedValues))
        {
            var hasMismatch = node.DefinedValues.Contains("GetRangeWithMismatchedTypes", StringComparison.OrdinalIgnoreCase);
            var hasConvert = node.DefinedValues.Contains("GetRangeThroughConvert", StringComparison.OrdinalIgnoreCase);

            if (hasMismatch || hasConvert)
            {
                /* GetRangeWithMismatchedTypes and GetRangeThroughConvert are the functions the optimizer
                   uses to build a dynamic seek range through the conversion, so the index is still
                   sought. The cost of the mismatch is the wider range and the guessed estimate for it. */
                var reason = hasMismatch
                    ? "Mismatched data types between the column and the parameter/literal. The optimizer built a dynamic seek range through the conversion, so the index is still sought, but the range is wider than an exact match and the row estimate for it is a guess. Match your data types: don't pass nvarchar to a varchar column, or int to a bigint column."
                    : "CONVERT/CAST wrapping a column in the predicate. The optimizer built a dynamic seek range through the conversion, so the index is still sought, but the range is wider than an exact match and the row estimate for it is a guess. Match your data types: convert the parameter/literal instead of the column.";

                node.Warnings.Add(new PlanWarning
                {
                    RuleNumber = 13,
                    WarningType = "Data Type Mismatch",
                    Message = reason,
                    Severity = PlanWarningSeverity.Warning
                });
            }
        }

    }

    private static void Rule14_LazyTableSpoolRebind(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 14: Lazy Table Spool unfavorable rebind/rewind ratio
        // Rebinds = cache misses (child re-executes), rewinds = cache hits (reuse cached result)
        // Exclude Lazy Index Spools: they cache by correlated parameter value (like a hash table)
        // so rebind/rewind counts are unreliable. See https://www.sql.kiwi/2025/02/lazy-index-spool/
        // A secondary spool reads the rows of another spool and has no child to run again.
        if (!cfg.IsRuleDisabled(14) && node.LogicalOp == "Lazy Spool" && node.Children.Count > 0
            && !node.PhysicalOp.Contains("Index", StringComparison.OrdinalIgnoreCase))
        {
            var rebinds = node.HasActualStats ? (double)node.ActualRebinds : node.EstimateRebinds;
            var rewinds = node.HasActualStats ? (double)node.ActualRewinds : node.EstimateRewinds;
            var source = node.HasActualStats ? "actual" : "estimated";

            // More misses than hits: most accesses ran the child again.
            if (rebinds > 100 && rewinds < rebinds)
            {
                // An estimated plan carries fractional rewinds. The count is rounded once, the way N0 rounds (a
                // midpoint to the even neighbour), and the noun follows the number shown, so 1.3 reads "1 rewind"
                // and 1.5 "2 rewinds". Every number in the sentence is written in the invariant culture, so the
                // text reads the same on every desktop, in the CLI's output and in the MCP tools' output.
                var rewindsShown = (long)Math.Round(rewinds, MidpointRounding.ToEven);
                node.Warnings.Add(new PlanWarning
                {
                    RuleNumber = 14,
                    WarningType = "Lazy Spool Ineffective",
                    Message = string.Create(CultureInfo.InvariantCulture, $"Lazy spool ran its child again more often than it reused a result ({source}): {rebinds:N0} rebinds (cache misses), {rewindsShown:N0} {(rewindsShown == 1 ? "rewind (cache hit)" : "rewinds (cache hits)")}. It reused the stored result on {rewinds / (rebinds + rewinds) * 100:N1}% of accesses. Compare the time and reads of the spool with those below it to see whether storing the rows pays off."),
                    Severity = PlanWarningSeverity.Critical
                });
            }
        }

    }

    private static void Rule15_JoinOrClause(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 15: Join OR clause
        // Pattern: Nested Loops → Merge Interval → TopN Sort → [Compute Scalar] → Concatenation → [Compute Scalar] → 2+ Constant Scans
        if (!cfg.IsRuleDisabled(15) && node.PhysicalOp == "Concatenation")
        {
            var constantScanBranches = node.Children
                .Where(c => c.PhysicalOp == "Constant Scan" ||
                            (c.PhysicalOp == "Compute Scalar" &&
                             c.Children.Any(gc => gc.PhysicalOp == "Constant Scan")))
                .ToList();

            /* #558: WHERE t.A IN (@p1, @p2) builds the same operator chain, as a dynamic seek over
               the parameter values, and there is no join to rewrite. Only a lookup that takes its
               value from another input's row makes the OR a join OR. */
            if (constantScanBranches.Count >= 2 && IsOrExpansionChain(node) &&
                constantScanBranches.Any(LookupReadsAnotherInput))
            {
                node.Warnings.Add(new PlanWarning
                {
                    RuleNumber = 15,
                    WarningType = "Join OR Clause",
                    Message = $"OR in a join predicate. SQL Server rewrote the OR as {constantScanBranches.Count} separate lookups, each evaluated independently: this multiplies the work on the inner side. Rewrite as separate queries joined with UNION ALL, where each later query leaves out the rows that an earlier one returned, or a row pair that matches both conditions comes back twice. For an inner join, change \"FROM a JOIN b ON a.x = b.x OR a.y = b.y\" to \"FROM a JOIN b ON a.x = b.x UNION ALL FROM a JOIN b ON a.y = b.y AND (a.x <> b.x OR a.x IS NULL OR b.x IS NULL)\".",
                    Severity = PlanWarningSeverity.Warning
                });
            }
        }

    }

    private static void Rule16_NestedLoopsHighExec(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 16: Nested Loops high inner-side execution count
        // Deep analysis: combine execution count + outer estimate mismatch + inner cost
        if (!cfg.IsRuleDisabled(16) && node.PhysicalOp == "Nested Loops" &&
            node.LogicalOp.Contains("Join", StringComparison.OrdinalIgnoreCase) &&
            !node.IsAdaptive &&
            node.Children.Count >= 2)
        {
            var outerChild = node.Children[0];
            var innerChild = node.Children[1];

            // A Compute Scalar with no runtime counters can sit first on the inner side; the executions
            // come from the first descendant that has counters.
            var innerWithStats = FindFirstNodeWithStats(innerChild);
            if (innerWithStats != null && innerWithStats.ActualExecutions > 100000)
            {
                var dop = stmt.DegreeOfParallelism > 0 ? stmt.DegreeOfParallelism : 1;
                var details = new List<string>();

                // Core fact
                details.Add(string.Create(CultureInfo.InvariantCulture, $"Nested Loops inner side executed {innerWithStats.ActualExecutions:N0} times (DOP {dop})."));

                // Outer side estimate mismatch — explains WHY the optimizer chose NL.
                // #594: outerChild is this join's OUTER input, but if this Nested Loops is itself
                // nested inside an ancestor join's inner side, outerChild inherits that — walk the
                // whole ancestor chain (RowEstimateHelper) rather than assuming one execution.
                if (outerChild.HasActualStats && outerChild.EstimateRows > 0)
                {
                    var outerIsInnerSide = RowEstimateHelper.IsInnerSideOfNestedLoops(outerChild);
                    var outerRatio = RowEstimateHelper.GetRowAccuracyRatio(outerChild);
                    if (outerRatio >= 10.0)
                    {
                        var outerExecutions = RowEstimateHelper.GetActualExecutions(outerChild);
                        var outerActualDisplay = outerIsInnerSide && outerExecutions > 0
                            ? (double)outerChild.ActualRows / outerExecutions
                            : outerChild.ActualRows;
                        // The estimate is rounded once, the way N0 rounds, and the noun follows the number shown: a
                        // one-row estimate that fed a loop reads "estimated 1 row".
                        var outerEstimateShown = (long)Math.Round(outerChild.EstimateRows, MidpointRounding.ToEven);
                        details.Add(string.Create(CultureInfo.InvariantCulture, $"Outer side: estimated {outerEstimateShown:N0} {(outerEstimateShown == 1 ? "row" : "rows")}, actual {outerActualDisplay:N0} ({outerRatio:F0}x underestimate). The optimizer chose Nested Loops expecting far fewer iterations."));
                    }
                }

                // Inner side cost — reads and time spent doing the repeated work
                long innerReads = SumSubtreeReads(innerChild);
                if (innerReads > 0)
                    details.Add(string.Create(CultureInfo.InvariantCulture, $"Inner side total: {innerReads:N0} {(innerReads == 1 ? "logical read" : "logical reads")}."));

                var innerElapsed = GetEffectiveChildElapsedMs(innerChild);
                if (innerElapsed > 0)
                {
                    if (HasStatementElapsed(stmt))
                    {
                        var pct = (double)innerElapsed / BenefitScorer.WaitedMs(stmt) * 100;
                        details.Add(string.Create(CultureInfo.InvariantCulture, $"Inner side time: {innerElapsed:N0}ms ({pct:N0}% {ShareBase(stmt, "of statement")})."));
                    }
                    else
                    {
                        details.Add(string.Create(CultureInfo.InvariantCulture, $"Inner side time: {innerElapsed:N0}ms."));
                    }
                }

                // Cause/recommendation
                var canBeSniffed = ParameterSubstitution.CanBeSniffed(stmt.StatementText);
                var changed = stmt.Parameters.Where(p => p.RuntimeDiffers).ToList();
                var doubts = changed.Where(p => canBeSniffed(p.Name))
                    .Select(p => ParameterSubstitution.SniffingDoubt(stmt, p.Name, hasFullText: false)).ToList();
                if (doubts.Count > 0)
                {
                    details.Add("This may be caused by parameter sniffing: the optimizer chose Nested Loops based on a sniffed value that produced far fewer outer rows.");
                    // One parameter without a doubt is enough for the sentence above.
                    if (!doubts.Contains(null))
                        details.Add(doubts[0]!);
                }
                else if (changed.Count > 0)
                    details.Add("The optimizer chose Nested Loops for the value in the OPTIMIZE FOR hint, which may have given far fewer outer rows than the value this run used.");
                else
                    details.Add("Consider whether a hash or merge join would be more appropriate for this row count.");

                node.Warnings.Add(new PlanWarning
                {
                    RuleNumber = 16,
                    WarningType = "Nested Loops High Executions",
                    Message = string.Join(" ", details),
                    Severity = innerWithStats.ActualExecutions > 1000000
                        ? PlanWarningSeverity.Critical
                        : PlanWarningSeverity.Warning
                });
            }
            // Estimated plans: the optimizer knew the row count and chose Nested Loops
            // deliberately — don't second-guess it without actual execution data.
        }

    }

    private static void Rule17_ManyToManyMerge(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 17: Many-to-many Merge Join
        // In actual plans, the Merge Join operator reports logical reads when the worktable is used.
        // When ActualLogicalReads is 0, the worktable wasn't hit and the warning is noise.
        if (!cfg.IsRuleDisabled(17) && node.ManyToMany && node.PhysicalOp.Contains("Merge", StringComparison.OrdinalIgnoreCase) &&
            (!node.HasActualStats || node.ActualLogicalReads > 0))
        {
            node.Warnings.Add(new PlanWarning
            {
                RuleNumber = 17,
                WarningType = "Many-to-Many Merge Join",
                Message = node.HasActualStats
                    ? string.Create(CultureInfo.InvariantCulture, $"SQL Server created a worktable in TempDB ({node.ActualLogicalReads:N0} {(node.ActualLogicalReads == 1 ? "logical read" : "logical reads")}) because both sides have duplicate values in the join columns.")
                    : "SQL Server will create a worktable in TempDB because both sides have duplicate values in the join columns.",
                Severity = PlanWarningSeverity.Warning
            });
        }

    }

    private static void Rule23_TableValuedFunctions(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 23: Table-valued functions
        /* A function the engine supplies runs as the same operator: STRING_SPLIT, OPENJSON,
           GENERATE_SERIES, and every DMV and DMF (sys.dm_exec_requests is SYSREQUESTS,
           sys.dm_db_index_physical_stats is INDEXANALYSIS). Its Object names no database and no
           schema, and a function a user wrote always has both. The advice below is about code
           the user can rewrite, so the engine's own functions are skipped. */
        var isEngineFunction = string.IsNullOrEmpty(node.DatabaseName) && string.IsNullOrEmpty(node.SchemaName);
        if (!cfg.IsRuleDisabled(23) && node.LogicalOp == "Table-valued function" && !isEngineFunction)
        {
            var funcName = node.ObjectName ?? node.PhysicalOp;
            node.Warnings.Add(new PlanWarning
            {
                RuleNumber = 23,
                WarningType = "Table-Valued Function",
                Message = $"{funcName}. Multi-statement TVFs have no statistics: SQL Server guesses 1 row (before SQL Server 2014) or 100 rows (SQL Server 2014 and later) regardless of actual size, unless interleaved execution (SQL Server 2017 and later) runs the function first and uses its real row count. Rewrite as an inline table-valued function if possible, or dump the function results into a #temp table and join to that instead.",
                Severity = PlanWarningSeverity.Warning
            });
        }

    }

    /// <summary>
    /// Whether a Top over an ordered scan with a residual predicate left the scan to read a large part
    /// of the table before it found its rows, and the sentence that says so. The Top stops the scan
    /// after enough matching rows, so rare matches mean a long read. A plan that does not say how many
    /// rows were read, or are expected to be, gets no finding. The rows are judged per execution as
    /// well as in total: a scan that stops after five rows did stop early, however often it repeats.
    /// </summary>
    private static bool OrderedScanReadsManyRows(PlanNode scan, PlanStatement stmt, out string details)
    {
        details = "";
        double readPerExecution;
        if (scan.HasActualStats)
        {
            if (!scan.HasActualRowsRead || !ScanPredicateIsWorthReporting(scan, stmt, out _))
                return false;

            var executions = Math.Max(1, RowEstimateHelper.GetActualExecutions(scan));
            readPerExecution = (double)scan.ActualRowsRead / executions;
            var inTotal = executions > 1 ? " in total" : "";
            details = string.Create(CultureInfo.InvariantCulture, $" The scan has a residual predicate, and read {scan.ActualRowsRead:N0} rows{inTotal} to return {scan.ActualRows:N0}.");
        }
        else
        {
            if (EstimatedShareOfFullScan(scan) is not { } share)
                return false;

            var executions = RowEstimateHelper.GetEstimatedExecutions(scan);
            readPerExecution = EstimatedRowsReadPerExecution(scan, share);
            if (readPerExecution * executions < ScanRuleMinRows
                || scan.EstimateRows > readPerExecution * ScanPredicateMaxSelectivity)
                return false;

            var each = executions > 1 ? " per execution" : "";
            details = string.Create(CultureInfo.InvariantCulture, $" The scan has a residual predicate, and is estimated to read about {readPerExecution:N0} rows{each} to return {Math.Max(1, scan.EstimateRows):N0}.");
        }

        return readPerExecution >= ScanRuleMinRows
            || (HasKnownCardinality(scan) && readPerExecution >= scan.TableCardinality * TopScanMinTableShare);
    }

    /// <summary>
    /// The index that a Top over a scan with a predicate asks for, or nothing when no index does what it says. An
    /// index keeps the order only among rows that are equal on its leading columns, so a range gives none for an
    /// ordered scan, and a predicate with no column to seek on gives none at all.
    /// </summary>
    private static string TopScanIndexAdvice(PlanNode scan, bool ordered)
    {
        var seekable = SeekableColumns(scan);
        if (!ordered)
            return seekable.Count == 0
                ? ""
                : " An index on the columns in that predicate could let SQL Server seek to the matching rows.";

        var columns = seekable.Where(c => c.OneValue).Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return columns.Count == 0
            ? ""
            : $" An index on {string.Join(", ", columns)}, followed by the columns that order this scan, could let SQL Server seek to the rows with {(columns.Count == 1 ? "that value" : "those values")} and read them in order.";
    }

    // A Top that let its scan read less than this share of the table did stop it early.
    private const double TopScanMinTableShare = 0.1;

    private static void Rule24_TopAboveScan(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 24: Top above a scan
        // Detects Top or Top N Sort operators feeding from a scan. This often means the
        // query is scanning the entire table/index and sorting just to return a few rows,
        // when an appropriate index could satisfy the request directly.
        if (!cfg.IsRuleDisabled(24))
        {
            var isTop = node.PhysicalOp == "Top";
            var isTopNSort = node.LogicalOp == "Top N Sort";

            if ((isTop || isTopNSort) && node.Children.Count > 0)
            {
                // Walk through pass-through operators below the Top to find the scan
                var scanCandidate = node.Children[0];
                while ((scanCandidate.PhysicalOp == "Compute Scalar" || scanCandidate.PhysicalOp == "Parallelism")
                    && scanCandidate.Children.Count > 0)
                    scanCandidate = scanCandidate.Children[0];

                /* A plain Top over an Ordered scan, reached through streaming operators only, is the
                   shape SELECT TOP (n) ... ORDER BY <index key> compiles to. With no predicate the Top
                   stops the scan after n rows, so there is no scan and sort to index away. With one,
                   it stops after n matching rows, and the plan's row counts say how far that was. A
                   Top N Sort reads the whole scan before it returns a row, and an unordered scan
                   carries no such guarantee, so both keep the finding. */
                var topOverOrderedScan = isTop && scanCandidate.Ordered;

                /* #811: a plain Top over an unordered scan has no ORDER BY to satisfy. It stops the scan
                   as soon as it has its rows, so an index helps only when the scan tests a predicate row
                   by row until then. */
                var hasPredicate = !string.IsNullOrEmpty(scanCandidate.Predicate) && !IsProbeOnly(scanCandidate.Predicate);

                var orderedReadDetails = "";
                if (IsScanOperator(scanCandidate) && (isTopNSort || hasPredicate)
                    && (!topOverOrderedScan || OrderedScanReadsManyRows(scanCandidate, stmt, out orderedReadDetails)))
                {
                    var topLabel = isTopNSort ? "Top N Sort" : "Top";
                    var onInner = node.Parent?.PhysicalOp == "Nested Loops" && node.Parent.Children.Count >= 2
                        && node.Parent.Children[1] == node;
                    var innerNote = onInner
                        ? $" This is on the inner side of Nested Loops (Node {node.Parent!.NodeId}), so the scan repeats for every outer row."
                        : "";
                    var predInfo = topOverOrderedScan ? orderedReadDetails
                        : hasPredicate
                        ? " The scan has a residual predicate, so it may read many rows before the Top is satisfied."
                        : "";
                    var advice = isTopNSort
                        ? " An index on the ORDER BY columns could eliminate the scan and sort entirely."
                        : TopScanIndexAdvice(scanCandidate, topOverOrderedScan);
                    node.Warnings.Add(new PlanWarning
                    {
                        RuleNumber = 24,
                        WarningType = "Top Above Scan",
                        Message = $"{topLabel} reads from {FormatNodeRef(scanCandidate)}.{innerNote}{predInfo}{advice}",
                        Severity = onInner ? PlanWarningSeverity.Critical : PlanWarningSeverity.Warning
                    });
                }
            }
        }

    }

    private static void Rule26_RowGoal(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 26: Row Goal (informational) — optimizer reduced estimate due to TOP/EXISTS/IN
        // Only surface on data access operators (seeks/scans) where the row goal actually matters
        var isDataAccess = node.PhysicalOp != null &&
            (node.PhysicalOp.Contains("Scan") || node.PhysicalOp.Contains("Seek"));
        if (!cfg.IsRuleDisabled(26) && isDataAccess &&
            node.EstimateRowsWithoutRowGoal > 0 && node.EstimateRows > 0 &&
            node.EstimateRowsWithoutRowGoal > node.EstimateRows)
        {
            var reduction = node.EstimateRowsWithoutRowGoal / node.EstimateRows;
            // Require at least a 2x reduction to be worth mentioning — "1 to 1" or
            // tiny floating-point differences that display identically are noise
            if (reduction >= 2.0)
            {
                // If we have actual stats, check whether the row goal prediction was correct.
                // When actual rows ≤ the row goal estimate, the optimizer stopped early as planned — benign.
                var rowGoalWorked = false;
                if (node.HasActualStats)
                {
                    // #594: compare like with like — see RowEstimateHelper. A scan or seek is
                    // routinely the inner side of a Nested Loops join (a key lookup, for one),
                    // where ActualExecutions is a real per-execution count; everywhere else it
                    // must not be treated as one.
                    rowGoalWorked = RowEstimateHelper.GetRowAccuracyRatio(node) <= 1.0;
                }

                if (!rowGoalWorked)
                {
                    // Try to identify the specific row goal cause from the statement text
                    var cause = IdentifyRowGoalCause(stmt.StatementText);

                    node.Warnings.Add(new PlanWarning
                    {
                        RuleNumber = 26,
                        WarningType = "Row Goal",
                        Message = string.Create(CultureInfo.InvariantCulture, $"Row goal active: estimate reduced from {node.EstimateRowsWithoutRowGoal:N0} to {node.EstimateRows:N0} ({reduction:N0}x reduction) due to {cause}. The optimizer chose this plan shape expecting to stop reading early. If the query reads all rows anyway, the plan choice may be suboptimal."),
                        Severity = PlanWarningSeverity.Info
                    });
                }
            }
        }

    }

    private static void Rule28_RowCountSpool(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 28: Row Count Spool — NOT IN with nullable column
        // Pattern: Row Count Spool with high rewinds, an IS NULL test on a join above it or on the
        // subquery's column below it, and statement text contains NOT IN
        if (!cfg.IsRuleDisabled(28) && node.PhysicalOp?.Contains("Row Count Spool") == true)
        {
            var rewinds = node.HasActualStats ? (double)node.ActualRewinds : node.EstimateRewinds;
            if (rewinds > 10000 && HasNotInPattern(node, stmt))
            {
                node.Warnings.Add(new PlanWarning
                {
                    RuleNumber = 28,
                    WarningType = "NOT IN with Nullable Column",
                    Message = string.Create(CultureInfo.InvariantCulture, $"Row Count Spool with {rewinds:N0} rewinds. This pattern occurs when NOT IN is used with a nullable column: SQL Server cannot use an efficient Anti Semi Join because it must check for NULL values on every outer row. NOT EXISTS avoids that check but can change the result: when the subquery returns a NULL, NOT IN returns no rows, and NOT EXISTS returns the rows without a match. It also returns rows whose own outer column is NULL. WHERE column IS NOT NULL in the subquery removes only the check on that column, and changes the result in the same way when the subquery returns a NULL. Check which result you want."),
                    Severity = rewinds > 1_000_000 ? PlanWarningSeverity.Critical : PlanWarningSeverity.Warning
                });
            }
        }

    }

    private static void Rule29_ImplicitConversionSeek(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 29: Enhance implicit conversion warnings — Seek Plan is more severe
        // Skip for 0-execution nodes — the operator never ran
        if (!cfg.IsRuleDisabled(29) && !(node.HasActualStats && node.ActualExecutions == 0))
            foreach (var w in node.Warnings.ToList())
            {
                if (w.WarningType == "Implicit Conversion" && w.Message.StartsWith("Seek Plan"))
                {
                    w.Severity = PlanWarningSeverity.Critical;
                    w.Message = $"Implicit conversion prevented an index seek, forcing a scan instead. Fix the data type mismatch: ensure the parameter or variable type matches the column type exactly.{TextSpellingNote(w.Message, null)} {w.Message}";
                }
            }

    }

    // Rule 35 needs the statement itself to have run long enough that a 20% share
    // means something. Under this floor, a statement of a few ms is dominated by
    // one or two operators just because there's almost nothing else to divide the
    // time among, so the share points at nothing (#562). Same floor rule 19 uses
    // to fire on compile CPU, and the floor rule 4 uses to call UDF time Critical.
    private const int Rule35MinStatementElapsedMs = 1000;

    private static void Rule35_ExpensiveOperator(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        // Rule 35: Expensive Operator — always show operators that take a significant
        // share of the time waited even when no other rule has something to say. Joe
        // (#215 C8) wanted expensive scans that the tool had nothing to suggest on
        // to still surface as top items. Threshold: self-time >= 20% of
        // it. Only emits if no other warning is already on the node to avoid
        // doubling up. The benefit % is that same share.
        // Exchanges (Parallelism) are skipped: their self-time is mostly time spent waiting on the
        // operators that feed them and drain them, not work of their own. On a live plan an exchange
        // feeding a spilling sort showed 21 s of elapsed time on 2.4 s of CPU per thread, and was
        // named as the expensive operator while the sort beside it was the real problem. The text
        // report's "Expensive operators" list skips exchanges for the same reason.
        if (!cfg.IsRuleDisabled(35) && node.HasActualStats && node.Warnings.Count == 0
            && !NodeTimeAttribution.IsExchangeOperator(node)
            && stmt.QueryTimeStats != null && stmt.QueryTimeStats.ElapsedTimeMs >= Rule35MinStatementElapsedMs)
        {
            var selfMs = GetOperatorOwnElapsedMs(node);
            var pct = (double)selfMs / BenefitScorer.WaitedMs(stmt) * 100;
            if (pct >= 20.0)
            {
                node.Warnings.Add(new PlanWarning
                {
                    RuleNumber = 35,
                    WarningType = "Expensive Operator",
                    Message = string.Create(CultureInfo.InvariantCulture, $"{node.PhysicalOp} took {selfMs:N0}ms ({pct:N1}% {ShareBase(stmt, "of statement elapsed")}) but no specific rule identified a fix. Worth investigating: is the row volume necessary? Are upstream estimates driving this operator harder than it should be?"),
                    Severity = pct >= 50 ? PlanWarningSeverity.Critical : PlanWarningSeverity.Warning,
                    MaxBenefitPercent = Math.Round(Math.Min(100.0, pct), 1)
                });
            }
        }
    }

    // Rule 40: the inner input of a Nested Loops runs once per outer row, so its estimated
    // executions should be about the outer input's EstimateRows times the join's own executions.
    // The join's executions, not the outer input's: a Constant Scan or Compute Scalar under a
    // repeated loop carries 0 rebinds, so its own count is 1 while the join runs many times.
    // A ratio well away from 1 means the optimizer costed the inner side for a different number of
    // rows than the outer side hands it (#741). Same predicate as the claude-plugins
    // sqlserver-query-plans nested_loops_inner_checks. An Adaptive Join has another PhysicalOp
    // and is not checked. Constant Scan and Merge Interval are skipped on either side: a Constant
    // Scan is a list of values, and a Merge Interval's EstimateRows is not the row count that
    // drives the seek beneath it, which gave ratios in the millions. Estimates only, so it fires
    // on estimated and actual plans alike. Info, and no benefit figure: nothing here measures a cost.
    private const double Rule40MinRatio = 0.67;
    private const double Rule40MaxRatio = 1.5;
    private const string Rule40Explanation = "A ratio far from 1 means the optimizer costed the inner side for a different number of executions than the outer side feeds it.";

    private static void Rule40_NestedLoopsInnerExecutions(PlanNode node, PlanStatement stmt, AnalyzerConfig cfg)
    {
        if (cfg.IsRuleDisabled(40) || node.PhysicalOp != "Nested Loops" || node.Children.Count < 2)
            return;

        var outer = node.Children[0];
        var inner = node.Children[1];
        if (IsRule40SkippedOperator(outer) || IsRule40SkippedOperator(inner))
            return;

        var joinExecutions = RowEstimateHelper.GetEstimatedExecutions(node);
        var expectedInnerExecutions = outer.EstimateRows * joinExecutions;
        if (expectedInnerExecutions < 1)
            return;

        var innerExecutions = RowEstimateHelper.GetEstimatedExecutions(inner);
        var ratio = innerExecutions / expectedInnerExecutions;
        if (ratio >= Rule40MinRatio && ratio <= Rule40MaxRatio)
            return;

        var culture = CultureInfo.InvariantCulture;
        var innerText = MetricFormatter.FormatEstimatedExecutions(innerExecutions, culture);
        var joinText = MetricFormatter.FormatEstimatedExecutions(joinExecutions, culture);
        node.Warnings.Add(new PlanWarning
        {
            RuleNumber = 40,
            WarningType = "Nested Loops Inner Executions",
            Message = string.Create(culture,
                $"Inner node {inner.NodeId} ({inner.PhysicalOp}) is estimated at {innerText} {ExecutionsWord(innerText)}, but outer node {outer.NodeId} ({outer.PhysicalOp}) is estimated to hand it {MetricFormatter.FormatEstimatedRows(expectedInnerExecutions, culture)} rows ({MetricFormatter.FormatEstimatedRows(outer.EstimateRows, culture)} rows × {joinText} join {ExecutionsWord(joinText)}): ratio {FormatRule40Ratio(ratio, culture)}. ")
                + Rule40Explanation,
            Severity = PlanWarningSeverity.Info
        });
    }

    // "1 executions" reads wrong: the singular goes with a count that prints as "1".
    private static string ExecutionsWord(string formattedCount) =>
        formattedCount == "1" ? "execution" : "executions";

    // N2 turns a ratio of 0.001 into "0.00", which reads as zero. Below 0.01 print two
    // significant digits instead, so 0.001 reads "0.001" and 0.00012 reads "0.00012".
    private static string FormatRule40Ratio(double ratio, CultureInfo culture)
    {
        if (ratio <= 0 || ratio >= 0.01)
            return ratio.ToString("N2", culture);

        var decimals = Math.Min(15, (int)Math.Ceiling(-Math.Log10(ratio)) + 1);
        return ratio.ToString("0." + new string('#', decimals), culture);
    }

    private static bool IsRule40SkippedOperator(PlanNode node) =>
        node.PhysicalOp is "Constant Scan" or "Merge Interval";
}
