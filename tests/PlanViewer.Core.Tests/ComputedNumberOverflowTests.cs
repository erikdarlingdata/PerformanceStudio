using System.Text.Json;
using PlanViewer.App.Mcp;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Every number in a plan file is finite, but a difference, a sum, a product or a quotient of two of
/// them may not be, and JSON cannot write infinity (#992).
/// </summary>
public sealed class ComputedNumberOverflowTests
{
    [Fact]
    public async Task AnOwnCostThatOverflows_IsTheLargestNumber_AndRanksFirst()
    {
        var answers = await Answers(
            Statement("plain", """<RelOp NodeId="0" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateRows="1" EstimatedTotalSubtreeCost="5"><ConstantScan /></RelOp>""", "5"),
            Statement("overflow", """<RelOp NodeId="0" PhysicalOp="Sort" LogicalOp="Sort" EstimateRows="1" EstimatedTotalSubtreeCost="1e308"><Sort><RelOp NodeId="1" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateRows="1" EstimatedTotalSubtreeCost="-1e308"><ConstantScan /></RelOp></Sort></RelOp>""", "1e308"));

        using var operators = JsonDocument.Parse(answers.Operators);
        var first = operators.RootElement.GetProperty("operators")[0];
        Assert.Equal("overflow", first.GetProperty("statement").GetString());
        Assert.Equal(double.MaxValue, first.GetProperty("estimated_cost").GetDouble());

        using var analysis = JsonDocument.Parse(answers.Analysis, AnalysisJson.Document);
        Assert.Equal(double.MaxValue, Root(analysis, 1).GetProperty("estimated_cost").GetDouble());
    }

    [Fact]
    public async Task EstimatedExecutionsThatOverflow_AreTheLargestNumber()
    {
        var answers = await Answers(
            Statement("rebinds", """<RelOp NodeId="0" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateRows="0" EstimateRebinds="1e308" EstimateRewinds="1e308" EstimatedTotalSubtreeCost="1"><ConstantScan /></RelOp>""", "1"));

        using var analysis = JsonDocument.Parse(answers.Analysis, AnalysisJson.Document);
        Assert.Equal(double.MaxValue, Root(analysis, 0).GetProperty("estimated_executions").GetDouble());
    }

    [Fact]
    public async Task ExpectedRowsThatOverflow_AreTheLargestNumber()
    {
        const string counters = """<RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="1" ActualExecutions="10" ActualElapsedms="{0}" ActualCPUms="0" /></RunTimeInformation>""";
        var answers = await Answers(
            Statement("join",
                """<RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="1" EstimatedTotalSubtreeCost="3">"""
                + string.Format(counters, 1)
                + """<NestedLoops><RelOp NodeId="1" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateRows="1" EstimatedTotalSubtreeCost="1">"""
                + string.Format(counters, 1)
                + """<ConstantScan /></RelOp><RelOp NodeId="2" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateRows="1e308" EstimatedTotalSubtreeCost="1">"""
                + string.Format(counters, 5)
                + """<ConstantScan /></RelOp></NestedLoops></RelOp>""",
                "3"));

        using var operators = JsonDocument.Parse(answers.Operators);
        Assert.Contains(
            operators.RootElement.GetProperty("operators").EnumerateArray(),
            item => item.GetProperty("node_id").GetInt32() == 2
                && item.GetProperty("expected_rows").GetDouble() == double.MaxValue);

        using var analysis = JsonDocument.Parse(answers.Analysis, AnalysisJson.Document);
        Assert.Equal(
            double.MaxValue,
            Root(analysis, 0).GetProperty("children")[1].GetProperty("expected_rows").GetDouble());
    }

    [Fact]
    public async Task AModifiedPercentThatOverflows_IsTheLargestNumber()
    {
        var answers = await Answers(
            Statement("stats",
                """<RelOp NodeId="0" PhysicalOp="Table Scan" LogicalOp="Table Scan" EstimateRows="1" TableCardinality="1e-320" EstimatedTotalSubtreeCost="1"><TableScan><Object Database="[d]" Schema="[s]" Table="[t]" /></TableScan></RelOp>""",
                "1",
                """<OptimizerStatsUsage><StatisticsInfo Database="[d]" Schema="[s]" Table="[t]" Statistics="[st]" ModificationCount="1000" SamplingPercent="100" /></OptimizerStatsUsage>"""));

        using var analysis = JsonDocument.Parse(answers.Analysis, AnalysisJson.Document);
        var statistic = analysis.RootElement.GetProperty("statements")[0].GetProperty("statistics_loaded")[0];
        Assert.Equal(double.MaxValue, statistic.GetProperty("modified_percent").GetDouble());
    }

    [Theory]
    [InlineData(double.PositiveInfinity, double.MaxValue)]
    [InlineData(double.NegativeInfinity, double.MinValue)]
    [InlineData(double.NaN, 0)]
    [InlineData(12.5, 12.5)]
    public void Clamp_GivesANumberThatJsonCanWrite(double value, double expected) =>
        Assert.Equal(expected, FiniteNumber.Clamp(value));

    // No rows per run is no rows, however many runs. Times an infinite count of runs it was NaN.
    [Fact]
    public void NoRowsTimesExecutionsThatOverflow_IsNoRows()
    {
        var node = new PlanNode { EstimateRows = 0, EstimateRebinds = 1e308, EstimateRewinds = 1e308 };

        Assert.Equal(0, RowEstimateHelper.GetEstimatedRowsAllExecutions(node));
    }

    // A child's subtree cost below zero, over a statement cost near zero, is minus infinity percent.
    [Theory]
    [InlineData("Filter Operator")]
    [InlineData("Nested Loops High Executions")]
    public void ABenefitBelowZero_IsZero(string warningType)
    {
        var warning = new PlanWarning { WarningType = warningType };
        var node = new PlanNode();
        node.Warnings.Add(warning);
        node.Children.Add(new PlanNode { Parent = node, EstimatedTotalSubtreeCost = -1e308 });
        node.Children.Add(new PlanNode { Parent = node, EstimatedTotalSubtreeCost = -1e307 });
        var batch = new PlanBatch();
        batch.Statements.Add(new PlanStatement { StatementSubTreeCost = 1e-10, RootNode = node });
        var plan = new ParsedPlan();
        plan.Batches.Add(batch);

        BenefitScorer.Score(plan);

        Assert.Equal(0, warning.MaxBenefitPercent);
    }

    // The root operator of a statement, under the statement's own node.
    private static JsonElement Root(JsonDocument analysis, int statement)
    {
        var node = analysis.RootElement.GetProperty("statements")[statement].GetProperty("operator_tree");
        return node.GetProperty("node_id").GetInt32() < 0 ? node.GetProperty("children")[0] : node;
    }

    private static string Statement(string name, string relOp, string cost, string beforeRelOp = "") =>
        $"""<StmtSimple StatementId="1" StatementText="{name}" StatementSubTreeCost="{cost}"><QueryPlan>{beforeRelOp}{relOp}</QueryPlan></StmtSimple>""";

    private static async Task<(string Analysis, string Operators)> Answers(params string[] statements)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"overflow-{Guid.NewGuid():N}.sqlplan");
        try
        {
            await File.WriteAllTextAsync(
                path,
                """<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan"><BatchSequence><Batch><Statements>"""
                + string.Concat(statements)
                + "</Statements></Batch></BatchSequence></ShowPlanXML>",
                cancellationToken);
            var manager = new PlanSessionManager();
            var operations = new PlanOperations(manager);
            var opened = await operations.OpenAsync(path, cancellationToken);

            return (
                await McpPlanTools.AnalyzePlan(manager, operations, opened.SessionId, cancellationToken),
                McpPlanTools.GetExpensiveOperators(manager, operations, opened.SessionId, 10));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
