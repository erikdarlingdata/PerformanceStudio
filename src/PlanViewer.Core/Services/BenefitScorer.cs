using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>
/// Second-pass analysis that calculates MaxBenefitPercent for each PlanWarning.
/// Runs after PlanAnalyzer.Analyze() — the analyzer creates findings, the scorer quantifies them.
/// Benefit = maximum % of the time the user waited (<see cref="WaitedMs"/>) that could be saved by
/// addressing the finding.
/// </summary>
public static class BenefitScorer
{
    // Warning types that map to specific scoring strategies
    private static readonly HashSet<string> OperatorTimeRules = new(StringComparer.OrdinalIgnoreCase)
    {
        "Filter Operator",      // Rule 1
        "Eager Index Spool",    // Rule 2
        // Key Lookup / RID Lookup (Rule 10) handled separately by ScoreKeyLookupWarning
        "Scan With Predicate",  // Rule 11
        "Non-SARGable Predicate", // Rule 12
        "Scan Cardinality Misestimate", // Rule 32
        "Bare Scan",            // Rule 34
    };

    public static void Score(ParsedPlan plan) =>
        ScoreCancellable(plan, CancellationToken.None);

    internal static void ScoreCancellable(ParsedPlan plan, CancellationToken cancellationToken)
    {
        /* #456 made the analyzer descend into stored procedure and UDF bodies via
           PlanStatements.EnumerateAll, but this walk was left on batch.Statements. The analyzer
           then CREATED warnings on the body statements and the scorer never visited them, so their
           MaxBenefitPercent stayed null and their wait stats were never scored or surfaced — the
           UI sorts unquantified warnings below quantified ones, which quietly buried every finding
           inside an EXEC <procedure> plan. Same shared traversal as the analyzer so the two passes
           cannot see different statements again. */
        foreach (var stmt in PlanStatements.EnumerateAll(plan))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScoreStatementWarnings(stmt);

            if (stmt.RootNode != null)
                ScoreNodeTree(stmt.RootNode, stmt, cancellationToken);

            if (stmt.WaitStats.Count > 0 && stmt.QueryTimeStats != null)
                ScoreWaitStats(stmt);

            if (stmt.WaitStats.Count > 0)
                EmitWaitStatWarnings(stmt);
        }
    }

    /// <summary>
    /// Emits a PlanWarning per wait stat entry, merging the per-wait benefit %
    /// from ScoreWaitStats with display flags from WaitStatsConfig.
    /// The existing wait-stats chart/card stays as a complementary view.
    /// </summary>
    private static void EmitWaitStatWarnings(PlanStatement stmt)
    {
        // Lookup benefit % by wait type (populated by ScoreWaitStats)
        var benefitByType = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var wb in stmt.WaitBenefits)
            benefitByType[wb.WaitType] = wb.MaxBenefitPercent;

        foreach (var wait in stmt.WaitStats)
        {
            if (wait.WaitTimeMs <= 0) continue;

            double? benefitPct = benefitByType.TryGetValue(wait.WaitType, out var b) ? b : null;

            var msg = new System.Text.StringBuilder();
            msg.Append(wait.WaitType);
            msg.Append(" Observed ").Append(wait.WaitTimeMs.ToString("N0", CultureInfo.InvariantCulture)).Append(" ms");
            if (wait.WaitCount > 0)
                msg.Append(" across ").Append(wait.WaitCount.ToString("N0", CultureInfo.InvariantCulture)).Append(" wait").Append(wait.WaitCount == 1 ? "" : "s");
            msg.Append('.');

            if (WaitStatsConfig.ShowAverageWaitTime(wait.WaitType) && wait.WaitCount > 0)
            {
                var effLatency = (double)wait.WaitTimeMs / wait.WaitCount;
                msg.Append(" Effective latency: ")
                   .Append(FormatLatency(effLatency))
                   .Append(" per wait.");
            }

            var severity = benefitPct switch
            {
                >= 50 => PlanWarningSeverity.Critical,
                >= 10 => PlanWarningSeverity.Warning,
                _ => PlanWarningSeverity.Info,
            };

            // The grant wait has its own warning, rated by the time waited. One wait, one severity.
            if (wait.WaitType.Equals("RESOURCE_SEMAPHORE", StringComparison.OrdinalIgnoreCase))
                severity = stmt.PlanWarnings.FirstOrDefault(w => w.WarningType == "Memory Grant Wait")?.Severity
                    ?? severity;

            stmt.PlanWarnings.Add(new PlanWarning
            {
                WarningType = "Wait: " + wait.WaitType,
                Message = msg.ToString(),
                Severity = severity,
                MaxBenefitPercent = benefitPct,
                ActionableFix = null
            });
        }
    }

    private static string FormatLatency(double ms)
    {
        // The unit comes from the value as it will print, so that 999.6 ms reads in seconds and not
        // as "1,000 ms".
        static double Shown(double value, int decimals) =>
            Math.Round(value, decimals, MidpointRounding.AwayFromZero);

        if (Shown(ms * 1000, 0) < 1000) return string.Create(CultureInfo.InvariantCulture, $"{ms * 1000:N0} µs");
        if (Shown(ms, 1) < 10) return string.Create(CultureInfo.InvariantCulture, $"{ms:N1} ms");
        if (Shown(ms, 0) < 1000) return string.Create(CultureInfo.InvariantCulture, $"{ms:N0} ms");
        return string.Create(CultureInfo.InvariantCulture, $"{ms / 1000:N2} s");
    }

    /// <summary>A wait the statement had before it could run: RESOURCE_SEMAPHORE and
    /// RESOURCE_SEMAPHORE_QUERY_COMPILE.</summary>
    private static bool IsStatementStartWait(string waitType) =>
        waitType.StartsWith("RESOURCE_SEMAPHORE", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The time the user waited for this run of a statement: its elapsed time, and the memory grant wait and
    /// the compile, which elapsed leaves out. Every benefit percent is a share of it. 0 when the plan has no
    /// run time.
    /// </summary>
    internal static long WaitedMs(PlanStatement stmt) =>
        stmt.QueryTimeStats is { } time ? time.ElapsedTimeMs + MemoryGrantWaitMs(stmt) + CompileWaitedMs(stmt) : 0;

    /// <summary>
    /// How long a statement waited for its memory grant: the plan's GrantWaitTime, else its
    /// RESOURCE_SEMAPHORE wait. The one rule for it.
    /// </summary>
    internal static long MemoryGrantWaitMs(PlanStatement stmt) =>
        MemoryGrantWaitMs(stmt.MemoryGrant?.GrantWaitTimeMs, stmt.WaitStats.Select(w => (w.WaitType, w.WaitTimeMs)));

    /// <inheritdoc cref="MemoryGrantWaitMs(PlanStatement)"/>
    internal static long MemoryGrantWaitMs(long? grantWaitTimeMs, IEnumerable<(string WaitType, long WaitTimeMs)> waits) =>
        grantWaitTimeMs is > 0 and var ms
            ? ms
            : waits.Where(w => IsGrantWait(w.WaitType)).Sum(w => w.WaitTimeMs);

    private static bool IsGrantWait(string waitType) =>
        waitType.Equals("RESOURCE_SEMAPHORE", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the plan says that this run compiled it. RetrievedFromCache is true on a first
    /// run too, so only false says so. A procedure WITH RECOMPILE compiles once per call and shows false on
    /// every run of a statement in a loop, with the same CompileTime. The plan does not tell those runs from
    /// a single one, so each of them counts the whole compile.</summary>
    private static bool ThisRunCompiled(PlanStatement stmt) => stmt.RetrievedFromCache == false;

    /// <summary>The compile time of a run that compiled. CompileTime holds the wait for memory to compile
    /// with, so that wait counts by itself only when it is the larger, or when the plan does not say that
    /// this run compiled.</summary>
    private static long CompileWaitedMs(PlanStatement stmt) =>
        Math.Max(
            ThisRunCompiled(stmt) ? stmt.CompileTimeMs : 0,
            stmt.WaitStats.Where(w => IsStatementStartWait(w.WaitType) && !IsGrantWait(w.WaitType)).Sum(w => w.WaitTimeMs));

    private static void ScoreStatementWarnings(PlanStatement stmt)
    {
        var waitedMs = WaitedMs(stmt);

        foreach (var warning in stmt.PlanWarnings)
        {
            switch (warning.WarningType)
            {
                case "Serial Plan": // Rule 3
                    // Per Joe's formula: (cpu * (DOP - 1) / DOP) / elapsed * 100
                    // Assumes DOP 4 when the plan doesn't tell us. No benefit when cost < 1
                    // (trivial plans don't gain from parallelism).
                    if (waitedMs > 0 && stmt.QueryTimeStats != null && stmt.StatementSubTreeCost >= 1.0)
                    {
                        var cpu = stmt.QueryTimeStats.CpuTimeMs;
                        var potentialDop = 4;
                        if (cpu > 0)
                        {
                            var benefit = ((double)cpu * (potentialDop - 1) / potentialDop) / waitedMs * 100;
                            warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
                        }
                    }
                    break;

                case "Memory Grant Wait": // Rule 9
                    // The plan's QueryTimeStats ElapsedTime does NOT include the memory grant wait:
                    // measured on SQL Server 2016, 2019, 2022 and 2025, grant wait plus elapsed
                    // equals the wall clock to within about 20 ms. The parser's separate "Memory
                    // Grant" warning is the engine's own grant note and says nothing about time
                    // waited, so it gets no benefit.
                    // Needs QueryTimeStats (an actual plan with runtime data). With it, an elapsed
                    // of 0 is a real measurement (the statement ran for under a millisecond after
                    // waiting), so the score is a valid 100%.
                    if (stmt.QueryTimeStats != null && stmt.MemoryGrant?.GrantWaitTimeMs > 0)
                    {
                        var benefit = (double)stmt.MemoryGrant.GrantWaitTimeMs / waitedMs * 100;
                        warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
                    }
                    break;

                case "High Compile CPU": // Rule 19
                    // A figure only when the plan says that this run compiled it.
                    if (stmt.QueryTimeStats != null && ThisRunCompiled(stmt) && stmt.CompileTimeMs > 0)
                        warning.MaxBenefitPercent = Math.Round((double)stmt.CompileTimeMs / waitedMs * 100, 1);
                    break;

                case "UDF Execution": // Rule 4, timing recorded on the statement only
                    ScoreUdfWarning(warning, stmt.QueryUdfElapsedTimeMs, waitedMs);
                    break;

                    // Rules that cannot be quantified: leave MaxBenefitPercent as null
                    // Rule 18 (Compile Memory Exceeded), Rule 20 (Local Variables),
                    // Rule 27 (Optimize For Unknown)
            }
        }
    }

    private static void ScoreNodeTree(
        PlanNode node,
        PlanStatement stmt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ScoreNodeWarnings(node, stmt);

        foreach (var child in node.Children)
            ScoreNodeTree(child, stmt, cancellationToken);
    }

    private static void ScoreNodeWarnings(PlanNode node, PlanStatement stmt)
    {
        var waitedMs = WaitedMs(stmt);

        foreach (var warning in node.Warnings)
        {
            // Already scored (e.g., by a different pass)
            if (warning.MaxBenefitPercent != null)
                continue;

            if (warning.WarningType == "UDF Execution") // Rule 4
            {
                ScoreUdfWarning(warning, node.UdfElapsedTimeMs, waitedMs);
            }
            else if (warning.WarningType == "Filter Operator") // Rule 1
            {
                ScoreFilterWarning(warning, node, stmt);
            }
            else if (warning.WarningType == "Nested Loops High Executions") // Rule 16
            {
                ScoreNestedLoopsWarning(warning, node, stmt);
            }
            else if (PlanAnalyzer.IsSpillWarning(warning)) // Rule 7
            {
                ScoreSpillWarning(warning, node, stmt);
            }
            else if (warning.WarningType is "Key Lookup" or "RID Lookup") // Rule 10
            {
                ScoreKeyLookupWarning(warning, node, stmt);
            }
            else if (OperatorTimeRules.Contains(warning.WarningType))
            {
                ScoreByOperatorTime(warning, node, stmt);
            }
            else if (warning.WarningType == "Row Estimate Mismatch") // Rule 5
            {
                ScoreEstimateMismatchWarning(warning, node, stmt);
            }
            // Rules that stay null: Scalar UDF (Rule 6, informational reference),
            // Parallel Skew (Rule 8 — will be integrated per-operator later),
            // Data Type Mismatch (Rule 13),
            // Lazy Spool Ineffective (Rule 14), Join OR Clause (Rule 15),
            // Many-to-Many Merge Join (Rule 17), CTE Multiple References (Rule 21),
            // Table Variable (Rule 22), Table-Valued Function (Rule 23),
            // Top Above Scan (Rule 24), Row Goal (Rule 26),
            // NOT IN with Nullable Column (Rule 28), Implicit Conversion (Rule 29),
            // Wide Index Suggestion (Rule 30), Estimated Plan CE Guess (Rule 33),
            // Nested Loops Inner Executions (Rule 40, estimates only, nothing measures a cost)
        }
    }

    /// <summary>
    /// Rule 4: UDF Execution — benefit is UDF elapsed time / time waited.
    /// </summary>
    private static void ScoreUdfWarning(PlanWarning warning, long udfElapsedMs, long waitedMs)
    {
        if (waitedMs > 0 && udfElapsedMs > 0)
        {
            var benefit = (double)udfElapsedMs / waitedMs * 100;
            warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
        }
    }

    /// <summary>
    /// Rule 1: Filter Operator — benefit is child subtree elapsed / time waited.
    /// The filter discards rows late; eliminating it means the child subtree work was unnecessary.
    /// </summary>
    private static void ScoreFilterWarning(PlanWarning warning, PlanNode node, PlanStatement stmt)
    {
        var stmtMs = WaitedMs(stmt);

        if (node.HasActualStats && stmtMs > 0 && node.Children.Count > 0)
        {
            // Only the work for the rows that the Filter drops was unnecessary.
            var childElapsed = node.Children.Max(PlanAnalyzer.GetEffectiveChildElapsedMs);
            var benefit = (double)childElapsed / stmtMs * 100;
            warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit) * (PlanAnalyzer.FilterDroppedShare(node) ?? 1), 1);
        }
        else if (!node.HasActualStats && stmt.StatementSubTreeCost > 0 && node.Children.Count > 0
            && !node.Children.Any(c => c.CostCapped))
        {
            // Estimated plan fallback: child subtree cost / statement cost. A capped child's
            // subtree cost is the statement cost, not its own, so that figure is no benefit (#741).
            var childCost = node.Children.Sum(c => c.EstimatedTotalSubtreeCost);
            var benefit = childCost / stmt.StatementSubTreeCost * 100;
            warning.MaxBenefitPercent = Math.Round(Math.Clamp(benefit, 0, 100) * (PlanAnalyzer.FilterDroppedShare(node) ?? 1), 1);
        }
    }

    /// <summary>
    /// Rule 16: Nested Loops High Executions — benefit is inner-side elapsed / time waited.
    /// </summary>
    private static void ScoreNestedLoopsWarning(PlanWarning warning, PlanNode node, PlanStatement stmt)
    {
        var stmtMs = WaitedMs(stmt);

        if (node.Children.Count >= 2)
        {
            var innerChild = node.Children[1];

            var innerElapsed = PlanAnalyzer.GetEffectiveChildElapsedMs(innerChild);
            if (PlanAnalyzer.FindFirstNodeWithStats(innerChild) != null && stmtMs > 0 && innerElapsed > 0)
            {
                var benefit = (double)innerElapsed / stmtMs * 100;
                warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
            }
            /* The estimate stands in only when nothing on the inner side was measured. A Compute
               Scalar has no counters of its own, and the operators below it can measure 0 ms (#1003). */
            else if (PlanAnalyzer.FindFirstNodeWithStats(innerChild) == null
                && stmt.StatementSubTreeCost > 0 && !innerChild.CostCapped)
            {
                var benefit = innerChild.EstimatedTotalSubtreeCost / stmt.StatementSubTreeCost * 100;
                warning.MaxBenefitPercent = Math.Round(Math.Clamp(benefit, 0, 100), 1);
            }
        }
    }

    /// <summary>
    /// Rule 7: Spill — benefit is the spilling operator's self-time / time waited.
    /// Exchange spills use the parallelism operator time (unreliable but best we have).
    /// </summary>
    private static void ScoreSpillWarning(PlanWarning warning, PlanNode node, PlanStatement stmt)
    {
        var stmtMs = WaitedMs(stmt);
        if (stmtMs <= 0) return;

        long operatorMs;
        if (PlanAnalyzer.IsExchangeSpill(warning, node))
            operatorMs = GetParallelismOperatorElapsedMs(node);
        else
            operatorMs = PlanAnalyzer.GetOperatorOwnElapsedMs(node);

        if (operatorMs > 0)
        {
            var benefit = (double)operatorMs / stmtMs * 100;
            warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
        }
    }

    /// <summary>
    /// Generic operator-time scoring for rules where the fix would eliminate or
    /// drastically reduce the operator's work: Key Lookup, RID Lookup,
    /// Scan With Predicate, Non-SARGable Predicate, Eager Index Spool,
    /// Scan Cardinality Misestimate.
    /// </summary>
    private static void ScoreByOperatorTime(PlanWarning warning, PlanNode node, PlanStatement stmt)
    {
        var stmtMs = WaitedMs(stmt);

        if (node.HasActualStats && stmtMs > 0)
        {
            var operatorMs = PlanAnalyzer.GetOperatorOwnElapsedMs(node);
            if (operatorMs > 0)
            {
                var benefit = (double)operatorMs / stmtMs * 100;
                warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
            }
            else
            {
                // Operator self-time is 0 — negligible benefit
                warning.MaxBenefitPercent = 0;
            }
        }
        else if (!node.HasActualStats && stmt.StatementSubTreeCost > 0 && !node.OperatorCostUnknown)
        {
            // Estimated plan fallback: use operator cost percentage. An operator whose own cost
            // is unknown has no percentage to use, so no benefit is claimed (#741).
            var benefit = (double)node.CostPercent;
            warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
        }
    }

    /// <summary>
    /// Rule 10: Key Lookup / RID Lookup — benefit includes the lookup operator's time,
    /// plus the parent Nested Loops join when the NL only exists to drive the lookup
    /// (inner child is the lookup, outer child is a seek/scan with no subtree).
    /// </summary>
    private static void ScoreKeyLookupWarning(PlanWarning warning, PlanNode node, PlanStatement stmt)
    {
        var stmtMs = WaitedMs(stmt);

        if (node.HasActualStats && stmtMs > 0)
        {
            var operatorMs = PlanAnalyzer.GetOperatorOwnElapsedMs(node);

            // Check if the parent NL join is purely a lookup driver:
            // - Parent is Nested Loops
            // - Has exactly 2 children
            // - This node (the lookup) is the inner child (index 1)
            // - The outer child (index 0) is a simple seek/scan with no children
            var parent = node.Parent;
            if (parent != null
                && parent.PhysicalOp == "Nested Loops"
                && parent.Children.Count == 2
                && parent.Children[1] == node
                && parent.Children[0].Children.Count == 0)
            {
                operatorMs += PlanAnalyzer.GetOperatorOwnElapsedMs(parent);
            }

            if (operatorMs > 0)
            {
                var benefit = (double)operatorMs / stmtMs * 100;
                warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
            }
            else
            {
                warning.MaxBenefitPercent = 0;
            }
        }
        else if (!node.HasActualStats && stmt.StatementSubTreeCost > 0 && !node.OperatorCostUnknown)
        {
            var benefit = (double)node.CostPercent;
            // Same parent-NL logic for estimated plans
            var parent = node.Parent;
            if (parent != null
                && parent.PhysicalOp == "Nested Loops"
                && parent.Children.Count == 2
                && parent.Children[1] == node
                && parent.Children[0].Children.Count == 0)
            {
                // A parent whose own cost is unknown adds nothing real: claim no benefit (#741).
                if (parent.OperatorCostUnknown) return;
                benefit += parent.CostPercent;
            }
            warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
        }
    }

    /// <summary>
    /// Rule 5: Row Estimate Mismatch — benefit is the harmed operator's time.
    /// If the mismatch caused a spill, benefit = spilling operator time.
    /// If it caused a bad join choice, benefit = join operator time.
    /// Otherwise, benefit is the misestimated operator's own time (conservative).
    /// </summary>
    private static void ScoreEstimateMismatchWarning(PlanWarning warning, PlanNode node, PlanStatement stmt)
    {
        var stmtMs = WaitedMs(stmt);
        if (stmtMs <= 0 || !node.HasActualStats) return;

        // Walk up to find the harmed operator (same logic as AssessEstimateHarm)
        var harmedNode = FindHarmedOperator(node);
        if (harmedNode != null)
        {
            var operatorMs = PlanAnalyzer.GetOperatorOwnElapsedMs(harmedNode);
            if (operatorMs > 0)
            {
                var benefit = (double)operatorMs / stmtMs * 100;
                warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
                return;
            }
        }

        // Fallback: use the misestimated node's own time
        var ownMs = PlanAnalyzer.GetOperatorOwnElapsedMs(node);
        if (ownMs > 0)
        {
            var benefit = (double)ownMs / stmtMs * 100;
            warning.MaxBenefitPercent = Math.Round(Math.Min(100, benefit), 1);
        }
    }

    /// <summary>
    /// Walks up from a node with a bad row estimate to find the operator that was
    /// harmed by it (spilling sort/hash, or join that chose the wrong strategy).
    /// Returns null if no specific harm can be attributed.
    /// </summary>
    private static PlanNode? FindHarmedOperator(PlanNode node)
    {
        var ratio = RowEstimateHelper.GetRowAccuracyRatio(node);

        // The node itself has a spill — it harmed itself.
        if (PlanAnalyzer.IsSpillFromUnderestimate(node, ratio))
            return node;

        // Rule 5 reports a join for its own choice, not for the operator above it.
        if (node.LogicalOp.Contains("Join", StringComparison.OrdinalIgnoreCase) && !node.IsAdaptive)
            return node;

        // Walk up through transparent operators
        var ancestor = node.Parent;
        while (ancestor != null)
        {
            if (ancestor.PhysicalOp == "Parallelism" ||
                ancestor.PhysicalOp == "Compute Scalar" ||
                ancestor.PhysicalOp == "Segment" ||
                ancestor.PhysicalOp == "Sequence Project" ||
                ancestor.PhysicalOp == "Top" ||
                ancestor.PhysicalOp == "Filter")
            {
                ancestor = ancestor.Parent;
                continue;
            }

            // Parent join — bad row count from below caused wrong join choice
            if (ancestor.LogicalOp.Contains("Join", StringComparison.OrdinalIgnoreCase))
            {
                if (ancestor.IsAdaptive)
                    return null; // Adaptive join self-corrects
                return ancestor;
            }

            // Parent Sort/Hash that spilled
            if (PlanAnalyzer.IsSpillFromUnderestimate(ancestor, ratio))
                return ancestor;

            // Parent Sort/Hash with no spill — benign
            if (ancestor.PhysicalOp.Contains("Sort", StringComparison.OrdinalIgnoreCase) ||
                ancestor.PhysicalOp.Contains("Hash", StringComparison.OrdinalIgnoreCase))
                return null;

            break;
        }

        return null;
    }

    /// <summary>
    /// Calculates a Parallelism (exchange) operator's own elapsed time.
    /// Mirrors PlanAnalyzer.GetParallelismOperatorElapsedMs but accessible here.
    /// </summary>
    private static long GetParallelismOperatorElapsedMs(PlanNode node)
    {
        if (node.Children.Count == 0)
            return node.ActualElapsedMs;

        if (node.PerThreadStats.Count > 1)
            return PlanAnalyzer.GetOperatorOwnElapsedMs(node);

        var maxChildElapsed = node.Children.Max(c => c.ActualElapsedMs);
        return Math.Max(0, node.ActualElapsedMs - maxChildElapsed);
    }

    // ---------------------------------------------------------------
    //  Stage 2: Wait Stats Benefit
    // ---------------------------------------------------------------

    /// <summary>
    /// Calculates MaxBenefitPercent for each wait type in the statement's wait stats.
    /// Serial plans: simple ratio of wait time to the time the user waited.
    /// Parallel plans: proportional allocation across relevant operators (Joe's formula).
    /// </summary>
    private static void ScoreWaitStats(PlanStatement stmt)
    {
        var elapsedMs = stmt.QueryTimeStats!.ElapsedTimeMs;
        var waitedMs = WaitedMs(stmt);

        var isParallel = stmt.DegreeOfParallelism > 1 && stmt.RootNode != null;

        // Collect all operators with per-thread stats for parallel benefit calculation
        // Collect operator profiles even for serial plans — the external-wait formula
        // uses sum-of-max-thread-cpu across operators and works for both.
        var operatorProfiles = new List<OperatorWaitProfile>();
        if (stmt.RootNode != null)
            CollectOperatorWaitProfiles(stmt.RootNode, operatorProfiles);

        foreach (var wait in stmt.WaitStats)
        {
            if (wait.WaitTimeMs <= 0) continue;

            var category = ClassifyWaitType(wait.WaitType);
            double benefitPct;

            if (IsStatementStartWait(wait.WaitType))
            {
                /* A wait for a memory grant, or for memory to compile with, holds up the statement and
                   no operator, and the elapsed time leaves it out. The grant's own GrantWaitTime is
                   used when the plan has it, as under the Memory Grant Wait warning, so that the two
                   findings give one figure. An elapsed time of 0 is a real one here. */
                var startWaitMs = IsGrantWait(wait.WaitType) ? MemoryGrantWaitMs(stmt) : wait.WaitTimeMs;
                benefitPct = (double)startWaitMs / waitedMs * 100;
            }
            else if (elapsedMs <= 0)
            {
                continue;
            }
            else if (IsExternalWait(wait.WaitType) && operatorProfiles.Count > 0)
            {
                // External / preemptive waits (MEMORY_ALLOCATION_*, PREEMPTIVE_*): the worker
                // is CPU-busy in kernel, so operator elapsed ≈ operator cpu and the wait
                // barely shows in the per-thread (elapsed - cpu) calculation. Joe's formula:
                //   benefit = (wait_ms / total_cpu_ms) * Σ max_thread_cpu_per_operator / time waited
                benefitPct = CalculateExternalWaitBenefit(wait, operatorProfiles, stmt.QueryTimeStats!.CpuTimeMs, waitedMs);
            }
            else if (category == "Parallelism" && isParallel)
            {
                // CXPACKET/CXCONSUMER/CXSYNC: benefit is the parallelism efficiency gap,
                // not the raw wait time. Threads waiting for other threads is a symptom
                // of imperfect parallelism, not directly addressable time.
                // The gap is bounded by the wait's own share of the time waited (#680). Wait
                // time is summed across threads, so the share is a loose ceiling, but it
                // keeps a few milliseconds of CXCONSUMER on an I/O-bound plan from scoring
                // as the whole gap.
                var ownSharePct = (double)wait.WaitTimeMs / waitedMs * 100;
                var cpu = stmt.QueryTimeStats!.CpuTimeMs;
                var dop = stmt.DegreeOfParallelism;
                if (cpu > 0 && dop > 1)
                {
                    var idealElapsed = (double)cpu / dop;
                    var gapPct = Math.Max(0, (elapsedMs - idealElapsed) / waitedMs * 100);
                    benefitPct = Math.Min(gapPct, ownSharePct);
                }
                else
                {
                    benefitPct = ownSharePct;
                }
            }
            else if (!isParallel || operatorProfiles.Count == 0)
            {
                // Serial plan or no operator data: simple ratio
                benefitPct = (double)wait.WaitTimeMs / waitedMs * 100;
            }
            else
            {
                // Parallel plan: proportional allocation across relevant operators
                benefitPct = CalculateParallelWaitBenefit(wait, category, operatorProfiles, waitedMs);
            }

            stmt.WaitBenefits.Add(new WaitBenefit
            {
                WaitType = wait.WaitType,
                MaxBenefitPercent = Math.Round(Math.Min(100, Math.Max(0, benefitPct)), 1),
                Category = category
            });
        }
    }

    /* Which operators and threads a parallel plan's wait is split over (#1003). CX waits are scored
       from the parallelism gap and external waits from CPU, both above. For the rest:

       Threads: an operator that ran on worker threads counts those threads only, because thread 0 is
       the coordinator. On each thread an operator counts only its own wait, own elapsed less own CPU,
       because a row-mode operator's counters also cover the operators below it.

       Operators, by category:
         I/O              read a table from disk (physical, read-ahead, LOB), or spilled for IO_COMPLETION
         WRITELOG         data modification operators
         CPU              used CPU
         Hash, Sort       the hash operators, the sorts
         Latch            spools and spills
         Lock and others  every operator
       An exchange never counts, because its wait is other operators' time. The one exception is an
       exchange that spilled, for the waits a spill causes (IO_COMPLETION and latches).

       When no operator of the category measured a wait, the split is over every operator that is not
       an exchange. A client wait (network) or a statement-level wait (memory) belongs to no operator,
       so it is the wait over the time waited, as is every wait when no operator measured
       one. The RESOURCE_SEMAPHORE waits are scored above. */

    /// <summary>
    /// Parallel wait benefit using Joe's formula:
    /// benefit = (SUM relevant operator max waits) * (total_wait_for_type) / (SUM relevant operator total waits)
    /// Then convert to % of the time the user waited.
    /// </summary>
    private static double CalculateParallelWaitBenefit(
        WaitStatInfo wait, string category,
        List<OperatorWaitProfile> profiles, long waitedMs)
    {
        var relevant = new List<OperatorWaitProfile>();
        if (category is not ("Network" or "Memory"))
        {
            relevant.AddRange(profiles.Where(p => p.TotalWaitMs > 0 && IsOperatorRelevantForWait(p, wait.WaitType, category)));
            if (relevant.Count == 0)
                relevant.AddRange(profiles.Where(p => p.TotalWaitMs > 0 && !p.IsExchange));
        }

        if (relevant.Count == 0)
            return (double)wait.WaitTimeMs / waitedMs * 100;

        // Joe's formula:
        // sum_max = SUM of each relevant operator's max per-thread wait time
        // sum_total = SUM of each relevant operator's total wait time across all threads
        // benefit_ms = sum_max * wait.WaitTimeMs / sum_total
        double sumMax = 0;
        double sumTotal = 0;
        foreach (var p in relevant)
        {
            sumMax += p.MaxThreadWaitMs;
            sumTotal += p.TotalWaitMs;
        }

        var benefitMs = sumMax * wait.WaitTimeMs / sumTotal;
        return benefitMs / waitedMs * 100;
    }

    /// <summary>
    /// Joe's formula for external/preemptive waits where the worker is CPU-busy in kernel
    /// (MEMORY_ALLOCATION_*, PREEMPTIVE_*). The standard (elapsed-cpu) per-thread
    /// wait accounting misses these because elapsed ≈ cpu for those threads. Use the
    /// wait's share of total CPU, scaled by the plan's critical-path CPU.
    ///   wait_cpu_share = wait_ms / total_cpu_ms
    ///   sum_max_cpu = Σ max_thread_cpu across operators
    ///   benefit_ms  = wait_cpu_share * sum_max_cpu
    /// Then convert to % of the time the user waited.
    /// </summary>
    private static double CalculateExternalWaitBenefit(
        WaitStatInfo wait, List<OperatorWaitProfile> profiles,
        long stmtCpuMs, long waitedMs)
    {
        if (stmtCpuMs <= 0 || waitedMs <= 0)
            return (double)wait.WaitTimeMs / Math.Max(1, waitedMs) * 100;

        long sumMaxCpu = 0;
        foreach (var p in profiles)
            sumMaxCpu += p.MaxThreadCpuMs;

        if (sumMaxCpu <= 0)
            return (double)wait.WaitTimeMs / waitedMs * 100;

        var waitCpuShare = (double)wait.WaitTimeMs / stmtCpuMs;
        var benefitMs = waitCpuShare * sumMaxCpu;
        return benefitMs / waitedMs * 100;
    }

    /// <summary>
    /// External / preemptive waits where the worker is CPU-busy in kernel rather than
    /// descheduled. Their wait time counts toward the query's CPU time, so the usual
    /// (elapsed - cpu) per-thread wait math misses them entirely.
    ///
    /// Per #215, classification lives in Resources/WaitStats.json. Lookup misses
    /// fall back to false, matching the prior default for unrecognized waits.
    /// </summary>
    public static bool IsExternalWait(string waitType)
        => WaitStatsConfig.IsExternal(waitType);

    /// <summary>
    /// How much of its DOP a statement used, 0 to 100: the speedup (CPU time over elapsed time) above
    /// one thread, as a share of DOP minus one. External waits are taken out of the CPU time first,
    /// because their time counts as CPU without doing the query's work. Null when the plan cannot say:
    /// serial, or no CPU or elapsed time. The Plan Insights panel, the text report and the Advice
    /// window all print this figure.
    /// </summary>
    public static double? ParallelEfficiencyPercent(long cpuMs, long externalWaitMs, long elapsedMs, int dop)
    {
        if (dop <= 1 || elapsedMs <= 0 || cpuMs <= 0)
            return null;

        var speedup = (double)Math.Max(0, cpuMs - externalWaitMs) / elapsedMs;
        return Math.Clamp((speedup - 1.0) / (dop - 1.0) * 100.0, 0, 100);
    }

    /// <summary>
    /// Whether an operator is one a wait of the given type and category is split over, by the rule
    /// above <see cref="CalculateParallelWaitBenefit"/>.
    /// </summary>
    private static bool IsOperatorRelevantForWait(OperatorWaitProfile profile, string waitType, string category)
    {
        // The IO_COMPLETION waits come from spills as much as from reads (PlanAnalyzer.GetWaitLabel).
        var spillWait = category == "Latch"
            || waitType.Contains("IO_COMPLETION", StringComparison.OrdinalIgnoreCase);

        if (profile.IsExchange)
            return spillWait && profile.HasSpill;

        return category switch
        {
            "I/O" when waitType.StartsWith("WRITELOG", StringComparison.OrdinalIgnoreCase) => profile.IsDataModification,
            "I/O" => profile.HasDiskReads || (spillWait && profile.HasSpill),
            "CPU" => profile.HasCpuWork,
            "Hash" => profile.IsHashOperator,
            "Sort" => profile.IsSortOperator,
            "Latch" => profile.HasTempDbActivity,
            _ => true,  // locks, and waits with no category of their own
        };
    }

    /// <summary>
    /// Walks the operator tree and collects wait time profiles for each operator.
    /// Wait time per thread = max(0, own elapsed - own cpu) for that thread.
    /// </summary>
    private static void CollectOperatorWaitProfiles(PlanNode node, List<OperatorWaitProfile> profiles)
    {
        if (node.HasActualStats && node.PerThreadStats.Count > 0)
        {
            var waits = PlanAnalyzer.GetOwnWaitByThreadMs(node);
            var maxThreadWait = waits.Max();
            var totalWait = waits.Sum();

            // Max per-thread SELF CPU (non-cumulative) — critical-path CPU contribution
            // from this operator. Used by the external-wait formula.
            var maxThreadCpu = PlanAnalyzer.GetOperatorMaxThreadOwnCpuMs(node);

            if (totalWait > 0 || maxThreadWait > 0 || maxThreadCpu > 0)
            {
                var hasSpill = PlanAnalyzer.HasSpillWarning(node);
                var isHash = node.PhysicalOp.StartsWith("Hash", StringComparison.OrdinalIgnoreCase)
                          || node.PhysicalOp == "Adaptive Join";
                var isSort = node.PhysicalOp.StartsWith("Sort", StringComparison.OrdinalIgnoreCase);
                profiles.Add(new OperatorWaitProfile
                {
                    Node = node,
                    MaxThreadWaitMs = maxThreadWait,
                    TotalWaitMs = totalWait,
                    MaxThreadCpuMs = maxThreadCpu,
                    // A sort or a hash reads no table. Pages it counts are its spill's, from tempdb,
                    // and the spill's waits are IO_COMPLETION.
                    HasDiskReads = !isHash && !isSort
                                && (node.ActualPhysicalReads > 0 || node.ActualReadAheads > 0
                                    || node.ActualLobPhysicalReads > 0 || node.ActualLobReadAheads > 0),
                    HasCpuWork = node.ActualCPUMs > 0,
                    IsExchange = node.PhysicalOp == "Parallelism",
                    IsDataModification = node.PhysicalOp.EndsWith(" Insert", StringComparison.OrdinalIgnoreCase)
                                      || node.PhysicalOp.EndsWith(" Update", StringComparison.OrdinalIgnoreCase)
                                      || node.PhysicalOp.EndsWith(" Delete", StringComparison.OrdinalIgnoreCase)
                                      || node.PhysicalOp.EndsWith(" Merge", StringComparison.OrdinalIgnoreCase),
                    IsHashOperator = isHash,
                    IsSortOperator = isSort,
                    HasSpill = hasSpill,
                    HasTempDbActivity = hasSpill
                                     || node.PhysicalOp.Contains("Spool", StringComparison.OrdinalIgnoreCase)
                });
            }
        }

        foreach (var child in node.Children)
            CollectOperatorWaitProfiles(child, profiles);
    }

    /// <summary>
    /// Classifies a wait type into a category for operator-to-wait mapping.
    /// </summary>
    internal static string ClassifyWaitType(string waitType)
    {
        var wt = waitType.ToUpperInvariant();
        return wt switch
        {
            _ when wt.StartsWith("PAGEIOLATCH") => "I/O",
            _ when wt.Contains("IO_COMPLETION") => "I/O",
            _ when wt.StartsWith("WRITELOG") => "I/O",
            _ when wt == "SOS_SCHEDULER_YIELD" => "CPU",
            _ when wt.StartsWith("CXPACKET") || wt.StartsWith("CXCONSUMER") => "Parallelism",
            _ when wt.StartsWith("CXSYNC") => "Parallelism",
            _ when wt.StartsWith("HT") => "Hash",
            _ when wt == "BPSORT" => "Sort",
            _ when wt == "BMPBUILD" => "Hash",
            _ when wt.StartsWith("PAGELATCH") => "Latch",
            _ when wt.StartsWith("LATCH_") => "Latch",
            _ when wt.StartsWith("LCK_") => "Lock",
            _ when wt == "ASYNC_NETWORK_IO" => "Network",
            _ when wt.Contains("MEMORY_ALLOCATION") => "Memory",
            _ when wt == "SOS_PHYS_PAGE_CACHE" => "Memory",
            _ when wt.StartsWith("RESOURCE_SEMAPHORE") => "Memory",
            _ => "Other"
        };
    }

    /// <summary>
    /// Per-operator wait time profile used for parallel benefit allocation.
    /// </summary>
    private sealed class OperatorWaitProfile
    {
        public PlanNode Node { get; init; } = null!;
        public long MaxThreadWaitMs { get; init; }
        public long TotalWaitMs { get; init; }
        /// <summary>Max CPU time among this operator's threads (critical-path CPU for external-wait formula).</summary>
        public long MaxThreadCpuMs { get; init; }
        /// <summary>Read pages from disk, one at a time or ahead, in-row or LOB.</summary>
        public bool HasDiskReads { get; init; }
        public bool HasCpuWork { get; init; }
        public bool IsExchange { get; init; }
        public bool IsDataModification { get; init; }
        public bool IsHashOperator { get; init; }
        public bool IsSortOperator { get; init; }
        public bool HasSpill { get; init; }
        /// <summary>A spill, or a spool, which writes to tempdb without spilling.</summary>
        public bool HasTempDbActivity { get; init; }
    }
}
