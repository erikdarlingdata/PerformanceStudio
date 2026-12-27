using System.Linq;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Rules that read an operator's own runtime counters and so went quiet or wrong when a row-mode
/// Compute Scalar, which usually carries none, sat in the way (rules 1 and 16), and rules whose
/// text or arithmetic mixed a per-execution figure with a total (rules 5 and 32). The plans are
/// built in code.
/// </summary>
public class AnalyzerLookThroughTests
{
    private static ParsedPlan AnalyzeAndScore(PlanStatement stmt)
    {
        var plan = new ParsedPlan { Batches = [new PlanBatch { Statements = [stmt] }] };
        PlanAnalyzer.Analyze(plan);
        BenefitScorer.Score(plan);
        return plan;
    }

    private static PlanNode Link(PlanNode parent, params PlanNode[] children)
    {
        foreach (var child in children)
        {
            child.Parent = parent;
            parent.Children.Add(child);
        }
        return parent;
    }

    // ---- Rule 1: a Compute Scalar with no counters between the Filter and the work ------------

    [Fact]
    public void Rule01_FilterOverStatlessComputeScalar_ReadsRowsAndTimeFromBelow()
    {
        var work = new PlanNode
        {
            PhysicalOp = "Sequence Project",
            LogicalOp = "Compute Scalar",
            HasActualStats = true,
            ActualRows = 1000,
            ActualElapsedMs = 5000,
            ActualLogicalReads = 1000
        };
        var computeScalar = new PlanNode { PhysicalOp = "Compute Scalar", LogicalOp = "Compute Scalar" };
        var filter = new PlanNode
        {
            PhysicalOp = "Filter",
            LogicalOp = "Filter",
            Predicate = "[Expr1002]=(1)",
            HasActualStats = true,
            ActualRows = 10,
            ActualElapsedMs = 5100
        };
        Link(computeScalar, work);
        Link(filter, computeScalar);
        var stmt = new PlanStatement
        {
            RootNode = filter,
            QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = 5200 }
        };

        AnalyzeAndScore(stmt);

        var warning = Assert.Single(filter.Warnings, w => w.WarningType == "Filter Operator");
        Assert.Contains("990 of 1,000 rows discarded (99%)", warning.Message);
        Assert.Contains("5,000ms elapsed below", warning.Message);
        Assert.Equal(95.2, warning.MaxBenefitPercent); // 99% of the 5,000 ms below
    }

    [Fact]
    public void Rule01_FilterOverCheapBatchChildOverColumnstoreReads_IsNotTrivial()
    {
        // The columnstore scan records its segment reads as LOB reads, none as logical reads, and
        // the batch child's own time is under 10 ms, so the gate used to drop the finding.
        var scan = new PlanNode
        {
            PhysicalOp = "Columnstore Index Scan",
            LogicalOp = "Index Scan",
            ExecutionMode = "Batch",
            ActualExecutionMode = "Batch",
            HasActualStats = true,
            ActualRows = 1_000_000,
            ActualElapsedMs = 2,
            ActualLogicalReads = 0,
            ActualLobLogicalReads = 5000
        };
        var aggregate = new PlanNode
        {
            PhysicalOp = "Hash Match",
            LogicalOp = "Aggregate",
            ExecutionMode = "Batch",
            ActualExecutionMode = "Batch",
            HasActualStats = true,
            ActualRows = 900_000,
            ActualElapsedMs = 2
        };
        var filter = new PlanNode
        {
            PhysicalOp = "Filter",
            LogicalOp = "Filter",
            Predicate = "[Expr1003]>(5)",
            HasActualStats = true,
            ActualRows = 10
        };
        Link(aggregate, scan);
        Link(filter, aggregate);
        var stmt = new PlanStatement { RootNode = filter };

        AnalyzeAndScore(stmt);

        var warning = Assert.Single(filter.Warnings, w => w.WarningType == "Filter Operator");
        // LOB reads open the gate only: the text must not call them logical reads.
        Assert.DoesNotContain("logical read", warning.Message);
    }

    // ---- Rule 16: a Compute Scalar with no counters first on the inner side -------------------

    [Fact]
    public void Rule16_StatlessComputeScalarOnInnerSide_StillFiresWithTimeAndBenefit()
    {
        var seek = new PlanNode
        {
            PhysicalOp = "Index Seek",
            LogicalOp = "Index Seek",
            HasActualStats = true,
            ActualRows = 200_000,
            ActualExecutions = 200_000,
            ActualElapsedMs = 3000
        };
        var aggregate = new PlanNode
        {
            PhysicalOp = "Stream Aggregate",
            LogicalOp = "Aggregate",
            HasActualStats = true,
            ActualRows = 200_000,
            ActualExecutions = 200_000,
            ActualElapsedMs = 3000
        };
        var computeScalar = new PlanNode { PhysicalOp = "Compute Scalar", LogicalOp = "Compute Scalar" };
        var outer = new PlanNode
        {
            PhysicalOp = "Clustered Index Scan",
            LogicalOp = "Clustered Index Scan",
            HasActualStats = true,
            ActualRows = 200_000,
            ActualExecutions = 1,
            EstimateRows = 200_000
        };
        var nl = new PlanNode
        {
            PhysicalOp = "Nested Loops",
            LogicalOp = "Left Outer Join",
            HasActualStats = true
        };
        Link(aggregate, seek);
        Link(computeScalar, aggregate);
        Link(nl, outer, computeScalar);
        var stmt = new PlanStatement
        {
            RootNode = nl,
            QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = 10_000 }
        };

        AnalyzeAndScore(stmt);

        var warning = Assert.Single(nl.Warnings, w => w.WarningType == "Nested Loops High Executions");
        Assert.Contains("executed 200,000 times", warning.Message);
        Assert.Contains("Inner side time: 3,000ms (30% of statement)", warning.Message);
        Assert.Equal(30.0, warning.MaxBenefitPercent);
    }

    // ---- Rule 5: under one row per execution ---------------------------------------------------

    [Fact]
    public void Rule05_UnderOneRowPerExecution_DoesNotPrintZeroRowsTimesExecutions()
    {
        var outer = new PlanNode { PhysicalOp = "Clustered Index Scan" };
        var inner = new PlanNode
        {
            PhysicalOp = "Index Seek",
            LogicalOp = "Index Seek",
            HasActualStats = true,
            EstimateRows = 5,
            ActualRows = 300,
            ActualExecutions = 1000
        };
        var nl = new PlanNode { PhysicalOp = "Nested Loops", LogicalOp = "Inner Join" };
        Link(nl, outer, inner);

        AnalyzeAndScore(new PlanStatement { RootNode = nl });

        var warning = Assert.Single(inner.Warnings, w => w.WarningType == "Row Estimate Mismatch");
        Assert.Contains("Actual 300 over 1,000 executions", warning.Message);
        Assert.DoesNotContain("0 rows x", warning.Message);
    }

    // ---- Rule 32: compare like with like on a Nested Loops inner side --------------------------

    [Fact]
    public void Rule32_InnerSideScan_ScalesTheEstimateByTheExecutions()
    {
        // 100 estimated per execution, 2 actual per execution over 1,000 executions: the real
        // overestimate is 50x. Dividing the per-execution estimate by the total gave 0.05x.
        var outer = new PlanNode { PhysicalOp = "Clustered Index Scan" };
        var scan = new PlanNode
        {
            PhysicalOp = "Index Scan",
            LogicalOp = "Index Scan",
            HasActualStats = true,
            EstimateRows = 100,
            ActualRows = 2000,
            ActualRowsRead = 100_000,
            ActualExecutions = 1000,
            EstimatedTotalSubtreeCost = 8
        };
        var nl = new PlanNode { PhysicalOp = "Nested Loops", LogicalOp = "Inner Join" };
        Link(nl, outer, scan);

        AnalyzeAndScore(new PlanStatement { RootNode = nl, StatementSubTreeCost = 10 });

        var warning = Assert.Single(scan.Warnings, w => w.WarningType == "Scan Cardinality Misestimate");
        Assert.Contains("Estimated 100 rows per execution (100,000 across 1,000 executions) but only 2,000 returned", warning.Message);
        Assert.Contains("The 50x overestimate", warning.Message);
    }

    [Fact]
    public void Rule32_ScanOutsideANestedLoopsInnerSide_KeepsThePlainEstimateText()
    {
        var scan = new PlanNode
        {
            PhysicalOp = "Index Scan",
            LogicalOp = "Index Scan",
            HasActualStats = true,
            EstimateRows = 100_000,
            ActualRows = 2000,
            ActualRowsRead = 1_000_000,
            ActualExecutions = 1,
            EstimatedTotalSubtreeCost = 8
        };

        AnalyzeAndScore(new PlanStatement { RootNode = scan, StatementSubTreeCost = 10 });

        var warning = Assert.Single(scan.Warnings, w => w.WarningType == "Scan Cardinality Misestimate");
        Assert.Contains("Estimated 100,000 rows but only 2,000 returned", warning.Message);
        Assert.Contains("The 50x overestimate", warning.Message);
    }
}
