using System.Text.Json;
using PlanViewer.App.Mcp;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>get_expensive_operators with costs a ranking can trip on (#889).</summary>
public sealed class ExpensiveOperatorCostTests
{
    [Fact]
    public async Task ACostThatIsNotAFiniteNumber_IsZero_AndTheOrderStands()
    {
        var operators = await Rank(
            10,
            Statement("nan", "NaN"),
            Statement("infinity", "Infinity"),
            Statement("overflow", "1e400"),
            Statement("small", "1"),
            Statement("large", "2"),
            Statement("child", "3", "Infinity"));

        Assert.Equal(
            ["child", "large", "small", "nan", "infinity", "overflow", "child"],
            operators.Select(item => item.Statement));
        Assert.Equal([3, 2, 1, 0, 0, 0, 0], operators.Select(item => item.Cost));
    }

    [Fact]
    public async Task EqualCostsThatDifferByRoundingNoise_KeepStatementOrder()
    {
        // 1.0101 - 1.0001 is 0.010000000000000009, and 0.0101 - 0.0001 is 0.01.
        var statements = new[]
        {
            Statement("first", "0.0101", "0.0001"),
            Statement("second", "1.0101", "1.0001"),
            Statement("third", "0.0101", "0.0001")
        };

        var all = await Rank(10, statements);
        Assert.Equal(["first", "second", "third"], all.Where(item => item.Op == "Sort").Select(item => item.Statement));

        // The tie also decides which one is left when the list is cut.
        var two = await Rank(2, statements);
        Assert.Equal(
            [("second", "Constant Scan"), ("first", "Sort")],
            two.Select(item => (item.Statement, item.Op)));
    }

    private static string Statement(string name, string cost, string? childCost = null)
    {
        var child = childCost is null
            ? ""
            : $"""<Sort><RelOp NodeId="1" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateRows="1" EstimatedTotalSubtreeCost="{childCost}"><ConstantScan /></RelOp></Sort>""";
        return $"""<StmtSimple StatementId="1" StatementText="{name}" StatementSubTreeCost="{cost}"><QueryPlan><RelOp NodeId="0" PhysicalOp="Sort" LogicalOp="Sort" EstimateRows="{cost}" EstimatedTotalSubtreeCost="{cost}">{child}</RelOp></QueryPlan></StmtSimple>""";
    }

    private static async Task<List<(string Statement, string Op, double Cost)>> Rank(
        int top, params string[] statements)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"odd-costs-{Guid.NewGuid():N}.sqlplan");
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

            using var json = JsonDocument.Parse(
                McpPlanTools.GetExpensiveOperators(manager, operations, opened.SessionId, top));

            return json.RootElement.GetProperty("operators").EnumerateArray()
                .Select(item => (
                    item.GetProperty("statement").GetString()!,
                    item.GetProperty("physical_op").GetString()!,
                    item.GetProperty("estimated_cost").GetDouble()))
                .ToList();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
