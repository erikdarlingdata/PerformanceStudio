using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #741 rule 40: the inner input of a Nested Loops should be estimated at about the outer input's
/// rows times the join's own executions. The fixture is the CROSS APPLY ... TOP (2) over 100
/// employees repro. Node 3 hands node 7 two rows on each of 100 join executions (200), and node 7 is
/// estimated at 399 executions, a ratio of 2.00. The cases mirror the claude-plugins
/// NestedLoopsInnerCheck tests.
/// </summary>
public sealed class NestedLoopsInnerCheckTests
{
    private const string Fixture = "capped-key-lookup-cost.sqlplan";
    private const string WarningType = "Nested Loops Inner Executions";
    private const string Outer5 = "NodeId=\"5\" PhysicalOp=\"Index Seek\" LogicalOp=\"Index Seek\"";
    private const string Rebinds398 = "EstimateRebinds=\"398\"";

    private static readonly (string Old, string New) Outer5NoRebinds = (
        "EstimateRebinds=\"99\" EstimateRewinds=\"0\" EstimatedExecutionMode=\"Row\"><IndexScan Ordered=\"1\"",
        "EstimateRebinds=\"0\" EstimateRewinds=\"0\" EstimatedExecutionMode=\"Row\"><IndexScan Ordered=\"1\"");

    private static ParsedPlan Variant(params (string Old, string New)[] edits)
    {
        var text = File.ReadAllText(Path.Combine("Plans", Fixture)).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        foreach (var (oldText, newText) in edits)
        {
            Assert.Contains(oldText, text);
            var index = text.IndexOf(oldText, StringComparison.Ordinal);
            text = text.Remove(index, oldText.Length).Insert(index, newText);
        }
        var plan = ShowPlanParser.Parse(text);
        PlanAnalyzer.Analyze(plan);
        BenefitScorer.Score(plan);
        return plan;
    }

    private static List<PlanWarning> Rule40(ParsedPlan plan) => PlanTestHelper.WarningsOfType(plan, WarningType);

    [Fact]
    public void FlagsARatioOfTwoAtTheInnerLoop()
    {
        var plan = PlanTestHelper.LoadAndAnalyze(Fixture);

        var warning = Assert.Single(Rule40(plan));
        Assert.Equal(40, warning.RuleNumber);
        Assert.Equal(PlanWarningSeverity.Info, warning.Severity);
        Assert.Equal(3, Assert.Single(warning.OriginNodeIds));
        Assert.Contains("Inner node 7 (Key Lookup (Clustered))", warning.Message);
        Assert.Contains("outer node 5 (Index Seek)", warning.Message);
        Assert.Contains("399 executions", warning.Message);
        Assert.Contains("200.0 rows", warning.Message);
        Assert.Contains("(2.0 rows × 100 join executions)", warning.Message);
        Assert.Contains("ratio 2.00", warning.Message);
    }

    private static readonly (string Old, string New) Join3NoRebinds = (
        "EstimateRebinds=\"99\" EstimateRewinds=\"0\" EstimatedExecutionMode=\"Row\"><NestedLoops Optimized=\"false\">",
        "EstimateRebinds=\"0\" EstimateRewinds=\"0\" EstimatedExecutionMode=\"Row\"><NestedLoops Optimized=\"false\">");

    [Fact]
    public void SingularExecutionWordForACountOfOne()
    {
        // Join runs once (node 3 has no rebinds) and the inner is estimated at one run: 2 rows
        // expected, ratio 0.50. "1 executions" and "1 join executions" read wrong.
        var plan = Variant(Join3NoRebinds, (Rebinds398, "EstimateRebinds=\"0\""));

        var message = Assert.Single(Rule40(plan)).Message;
        Assert.Contains("estimated at 1 execution,", message);
        Assert.Contains("(2.0 rows × 1 join execution)", message);
        Assert.Contains("ratio 0.50", message);
        Assert.DoesNotContain("1 executions", message);
        Assert.DoesNotContain("1 join executions", message);
    }

    [Fact]
    public void RatioBelowOneHundredthIsNotPrintedAsZero()
    {
        // 1 inner execution against 200 expected: ratio 0.005, which N2 prints as "0.01"/"0.00".
        var small = Variant((Rebinds398, "EstimateRebinds=\"0\""));
        Assert.Contains("ratio 0.005.", Assert.Single(Rule40(small)).Message);

        // 12 inner executions against 1000 rows x 100 join executions: ratio 0.00012.
        var tiny = Variant(
            (Outer5 + " EstimateRows=\"2\"", Outer5 + " EstimateRows=\"1000\""),
            (Rebinds398, "EstimateRebinds=\"11\""));
        Assert.Contains("ratio 0.00012.", Assert.Single(Rule40(tiny)).Message);

        // Ratios at or above 0.01 keep two decimals.
        Assert.Contains("ratio 2.00.", Assert.Single(Rule40(Variant())).Message);
    }

    [Fact]
    public void DoesNotFlagTheOuterLoopAtARatioOfOne()
    {
        // Node 0: 100 outer rows, and the inner Top is estimated at 100 executions. Exactly one
        // warning in the fixture, and it is node 3's.
        var plan = PlanTestHelper.LoadAndAnalyze(Fixture);
        var statement = PlanTestHelper.FirstStatement(plan);

        Assert.DoesNotContain(PlanTestHelper.FindNode(statement.RootNode!, 0)!.Warnings, w => w.WarningType == WarningType);
        Assert.Single(PlanTestHelper.FindNode(statement.RootNode!, 3)!.Warnings, w => w.WarningType == WarningType);
        Assert.Single(Rule40(plan));
    }

    [Fact]
    public void NeverCarriesABenefit()
    {
        var plan = PlanTestHelper.LoadAndAnalyze(Fixture);

        Assert.Null(Assert.Single(Rule40(plan)).MaxBenefitPercent);
    }

    [Fact]
    public void SkipsWhenLessThanOneRowIsExpected()
    {
        var plan = Variant(
            (Outer5 + " EstimateRows=\"2\"", Outer5 + " EstimateRows=\"0.001\""),
            Outer5NoRebinds);

        Assert.Empty(Rule40(plan));
    }

    // An outer side with no rows never runs the inner side, so there is nothing to compare. A join
    // whose rebinds and rewinds add up past the largest double made that 0 x infinity, which is NaN:
    // the rule did not return and warned with "ratio NaN" (#992).
    [Fact]
    public void SkipsAnOuterSideWithNoRowsWhenTheJoinsExecutionsOverflow()
    {
        var plan = Variant(
            (Outer5 + " EstimateRows=\"2\"", Outer5 + " EstimateRows=\"0\""),
            (Join3NoRebinds.Old, Join3NoRebinds.Old.Replace(
                "EstimateRebinds=\"99\" EstimateRewinds=\"0\"",
                "EstimateRebinds=\"1e308\" EstimateRewinds=\"1e308\"")));

        Assert.Empty(Rule40(plan));
    }

    [Fact]
    public void OuterWithNoReboundsOfItsOwnUsesTheJoinsExecutions()
    {
        // A Compute Scalar under a repeated loop carries EstimateRebinds 0 though the join above it
        // runs 100 times. 2 rows x 100 join executions = 200, and the inner is estimated at 200, so
        // the ratio is 1. Multiplying by the outer's own executions (1) expected 2 rows and flagged
        // a ratio of 100.
        var plan = Variant(
            (Outer5, "NodeId=\"5\" PhysicalOp=\"Compute Scalar\" LogicalOp=\"Compute Scalar\""),
            Outer5NoRebinds,
            (Rebinds398, "EstimateRebinds=\"199\""));

        Assert.Empty(Rule40(plan));
    }

    [Fact]
    public void ConstantScanOuterUnderARepeatedLoopIsNotFlagged()
    {
        var plan = Variant(
            (Outer5, "NodeId=\"5\" PhysicalOp=\"Constant Scan\" LogicalOp=\"Constant Scan\""),
            Outer5NoRebinds);

        Assert.Empty(Rule40(plan));
    }

    [Fact]
    public void MergeIntervalOnEitherSideIsNotFlagged()
    {
        // The plain fixture flags node 3 at ratio 2.00. A Merge Interval on the outer side, or on the
        // inner side, takes the check away.
        Assert.Single(Rule40(Variant()));

        var outer = Variant((Outer5, "NodeId=\"5\" PhysicalOp=\"Merge Interval\" LogicalOp=\"Merge Interval\""));
        Assert.Empty(Rule40(outer));

        // Node 7 is a key lookup, which the parser relabels from its Lookup flag, so the variant
        // clears the flag as well as the operator name.
        var inner = Variant(
            ("NodeId=\"7\" PhysicalOp=\"Clustered Index Seek\" LogicalOp=\"Clustered Index Seek\"",
             "NodeId=\"7\" PhysicalOp=\"Merge Interval\" LogicalOp=\"Merge Interval\""),
            ("<IndexScan Lookup=\"true\" Ordered=\"1\"", "<IndexScan Lookup=\"false\" Ordered=\"1\""));
        Assert.Empty(Rule40(inner));
    }

    [Fact]
    public void AdaptiveJoinIsNotChecked()
    {
        var plan = Variant(("NodeId=\"3\" PhysicalOp=\"Nested Loops\"", "NodeId=\"3\" PhysicalOp=\"Adaptive Join\""));

        Assert.Empty(Rule40(plan));
    }

    [Fact]
    public void EstimateExecutionsOnTheInnerNodeWinsOverRebinds()
    {
        // 2022 CU28 and 2025 CU11 omit EstimateExecutions. When a plan carries it, 200 is the inner
        // node's count and it matches the 200 rows node 3 hands it.
        var plan = Variant((Rebinds398, Rebinds398 + " EstimateExecutions=\"200\""));

        Assert.Empty(Rule40(plan));
    }

    [Fact]
    public void CanBeTurnedOffThroughTheConfig()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithConfig(
            Fixture, new AnalyzerConfig { Rules = new RulesConfig { Disabled = { 40 } } });

        Assert.Empty(Rule40(plan));
    }
}
