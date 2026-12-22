using System.Text.Json;
using PlanViewer.App.Mcp;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using CorePlanSession = PlanViewer.Core.Models.PlanSession;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #741: SQL Server lowers any operator's subtree cost to the statement cost, so the key lookup at
/// node 7 shows 0.998834 (the statement) above its parent's 0.994586. Its real cost is unknown and
/// larger, and its parent, which subtracts that subtree, cannot tell its own cost either. The
/// fixture is the CROSS APPLY ... TOP (2) over 100 employees repro, an estimated plan. The cases
/// mirror the claude-plugins CappedCost and EstimatedExecutions tests.
/// </summary>
public sealed class CappedCostTests
{
    private const string Fixture = "capped-key-lookup-cost.sqlplan";
    private const string CappedNote = "subtree cost capped at the statement cost: own cost unknown and larger";
    private const string Rebinds398 = "EstimateRebinds=\"398\"";
    private const string Node7Cost = "EstimatedTotalSubtreeCost=\"0.998834\" TableCardinality";

    private static string FixtureText() =>
        File.ReadAllText(Path.Combine("Plans", Fixture)).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");

    private static ParsedPlan Variant(params (string Old, string New)[] edits)
    {
        var text = FixtureText();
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

    private static PlanNode Node(ParsedPlan plan, int nodeId) =>
        PlanTestHelper.FindNode(PlanTestHelper.FirstStatement(plan).RootNode!, nodeId)!;

    private static IEnumerable<PlanNode> AllNodes(PlanNode node)
    {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in AllNodes(child))
                yield return descendant;
    }

    private static OperatorResult Find(OperatorResult node, int id) =>
        node.NodeId == id ? node : node.Children.Select(c => Find(c, id)).FirstOrDefault(f => f is not null)!;

    [Fact]
    public void CappedLookup_IsCapped_AndItsParentIsUnknownWithTheChildId()
    {
        var plan = PlanTestHelper.LoadAndAnalyze(Fixture);

        var lookup = Node(plan, 7);
        Assert.True(lookup.CostCapped);
        Assert.Null(lookup.CappedChildNodeId);
        Assert.True(lookup.OperatorCostUnknown);
        Assert.Equal(0, lookup.CostPercent);
        Assert.Equal(0, lookup.EstimatedOperatorCost);
        Assert.False(lookup.IsExpensive);

        var parent = Node(plan, 3);
        Assert.False(parent.CostCapped);
        Assert.Equal(7, parent.CappedChildNodeId);
        Assert.True(parent.OperatorCostUnknown);
        Assert.Equal(0, parent.CostPercent);
        Assert.Equal(0, parent.EstimatedOperatorCost);
    }

    [Fact]
    public void Root_AtTheStatementCost_IsNotCapped_AndNeitherIsTheSyntheticStatementNode()
    {
        var plan = PlanTestHelper.LoadAndAnalyze(Fixture);
        var synthetic = PlanTestHelper.FirstStatement(plan).RootNode!;

        Assert.Equal(-1, synthetic.NodeId);
        Assert.False(synthetic.CostCapped);
        Assert.Null(synthetic.CappedChildNodeId);

        var root = Node(plan, 0);
        Assert.False(root.CostCapped);
        Assert.Null(root.CappedChildNodeId);
        Assert.False(root.OperatorCostUnknown);
        // Only the capped lookup and its parent are unknown; every other operator keeps its cost.
        Assert.Equal(new[] { 3, 7 }, AllNodes(synthetic).Where(n => n.OperatorCostUnknown).Select(n => n.NodeId).OrderBy(i => i));
    }

    [Fact]
    public void NodeThatOnlyEqualsItsParent_IsNotCapped()
    {
        // Same cost as the statement, but the parent costs the same: nothing was lowered below it.
        var plan = Variant(
            ("EstimatedTotalSubtreeCost=\"0.994586\"", "EstimatedTotalSubtreeCost=\"0.998834\""),
            ("EstimatedTotalSubtreeCost=\"0.994606\"", "EstimatedTotalSubtreeCost=\"0.998834\""));

        Assert.DoesNotContain(AllNodes(PlanTestHelper.FirstStatement(plan).RootNode!), n => n.OperatorCostUnknown);
    }

    [Fact]
    public void RoundingInTheLastPrintedDigit_StillCounts_AsCapped()
    {
        var plan = Variant((Node7Cost, "EstimatedTotalSubtreeCost=\"0.998835\" TableCardinality"));

        Assert.True(Node(plan, 7).CostCapped);
        Assert.Equal(7, Node(plan, 3).CappedChildNodeId);
    }

    [Fact]
    public void NodeCheaperThanTheStatement_IsNeverCapped()
    {
        var plan = Variant((Node7Cost, "EstimatedTotalSubtreeCost=\"0.99\" TableCardinality"));

        Assert.DoesNotContain(AllNodes(PlanTestHelper.FirstStatement(plan).RootNode!), n => n.OperatorCostUnknown);
        Assert.True(Node(plan, 7).CostPercent > 0);
    }

    [Fact]
    public void CostNote_IsOnTheCappedNodeAndItsParent_AndOmittedFromJsonOtherwise()
    {
        var plan = PlanTestHelper.LoadAndAnalyze(Fixture);
        var result = ResultMapper.Map(plan, Fixture);
        var root = result.Statements[0].OperatorTree!;

        Assert.Equal(CappedNote, Find(root, 7).CostNote);
        Assert.Equal("unknown, the subtree cost of child node 7 is capped at the statement cost", Find(root, 3).CostNote);
        Assert.Null(Find(root, 5).CostNote);
        Assert.Null(Find(root, 0).CostNote);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result, AnalysisJson.Indented));
        var seen = new List<string>();
        void Walk(JsonElement element)
        {
            if (element.TryGetProperty("node_id", out var id))
                seen.Add($"{id.GetInt32()}:{element.TryGetProperty("cost_note", out _)}");
            if (element.TryGetProperty("children", out var children))
                foreach (var child in children.EnumerateArray())
                    Walk(child);
        }
        Walk(document.RootElement.GetProperty("statements")[0].GetProperty("operator_tree"));
        Assert.Contains("7:True", seen);
        Assert.Contains("3:True", seen);
        Assert.Contains("0:False", seen);
        Assert.Contains("5:False", seen);
    }

    [Fact]
    public void NoCostNote_OnAPlanWithoutACap()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("row_goal_plan.sqlplan");
        var json = JsonSerializer.Serialize(ResultMapper.Map(plan, "row_goal_plan.sqlplan"), AnalysisJson.Indented);

        Assert.DoesNotContain("cost_note", json);
    }

    [Fact]
    public void ExpensiveOperators_DoNotRankTheCappedNodeOrItsParent_AndListThemApart()
    {
        var session = CreateSession();
        var result = new PlanOperations(new InMemoryPlanCatalog()).GetExpensiveOperators(session, 10, TestContext.Current.CancellationToken);

        Assert.Equal("estimated_cost", result.RankedBy);
        Assert.DoesNotContain(result.Operators, o => o.NodeId is 7 or 3);
        Assert.Contains(result.Operators, o => o.NodeId == 5);

        var unranked = Assert.IsAssignableFrom<IReadOnlyList<UnrankedOperatorItem>>(result.NotRankedCostUnknown);
        Assert.Equal(new[] { 3, 7 }, unranked.Select(o => o.NodeId).OrderBy(i => i));
        Assert.Equal(CappedNote, unranked.Single(o => o.NodeId == 7).Reason);
        Assert.Equal("child node 7 is capped, so subtracting it tells nothing", unranked.Single(o => o.NodeId == 3).Reason);
    }

    [Fact]
    public void ExpensiveOperators_McpJson_CarriesTheUnrankedList_AndOmitsItWithoutOne()
    {
        var manager = new PlanSessionManager();
        var session = CreateSession();
        manager.Register(session);
        using var capped = JsonDocument.Parse(
            McpPlanTools.GetExpensiveOperators(manager, new PlanOperations(manager), session.SessionId, 10));
        var unranked = capped.RootElement.GetProperty("not_ranked_cost_unknown").EnumerateArray().ToList();
        Assert.Equal(2, unranked.Count);
        Assert.Contains(unranked, o => o.GetProperty("node_id").GetInt32() == 7
            && o.GetProperty("reason").GetString() == CappedNote);

        var plain = CreateSession("row_goal_plan.sqlplan");
        manager.Register(plain);
        using var normal = JsonDocument.Parse(
            McpPlanTools.GetExpensiveOperators(manager, new PlanOperations(manager), plain.SessionId, 10));
        Assert.False(normal.RootElement.TryGetProperty("not_ranked_cost_unknown", out _));
    }

    [Fact]
    public void KeyLookup_OfACappedNode_StaysWarning_AndClaimsNoBenefit()
    {
        var plan = PlanTestHelper.LoadAndAnalyze(Fixture);
        var lookup = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Key Lookup"));

        Assert.Equal(PlanWarningSeverity.Warning, lookup.Severity);
        Assert.Null(lookup.MaxBenefitPercent);
    }

    [Fact]
    public void KeyLookup_BelowTheCap_KeepsItsCostGradeAndBenefit()
    {
        var plan = Variant((Node7Cost, "EstimatedTotalSubtreeCost=\"0.99\" TableCardinality"));
        var lookup = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Key Lookup"));

        Assert.Equal(PlanWarningSeverity.Warning, lookup.Severity);
        Assert.NotNull(lookup.MaxBenefitPercent);
    }

    [Fact]
    public void EstimateExecutions_WinsWhenTheAttributeIsPresent()
    {
        var plan = Variant((Rebinds398, Rebinds398 + " EstimateExecutions=\"200\""));
        var lookup = Node(plan, 7);

        Assert.Equal(200, lookup.EstimateExecutions);
        Assert.Equal(200, RowEstimateHelper.GetEstimatedExecutions(lookup));
        Assert.Equal(200, RowEstimateHelper.GetEstimatedRowsAllExecutions(lookup));
    }

    [Fact]
    public void EstimatedExecutions_FallBackToRebindsPlusRewindsPlusOne()
    {
        var plan = PlanTestHelper.LoadAndAnalyze(Fixture);

        Assert.Equal(399, RowEstimateHelper.GetEstimatedExecutions(Node(plan, 7)));
        Assert.Equal(399, RowEstimateHelper.GetEstimatedRowsAllExecutions(Node(plan, 7)));
        Assert.Equal(100, RowEstimateHelper.GetEstimatedExecutions(Node(plan, 5)));
        Assert.Equal(200, RowEstimateHelper.GetEstimatedRowsAllExecutions(Node(plan, 5)));
    }

    [Fact]
    public void ExecutionsInJson_UseTheSameCount()
    {
        var plan = Variant((Rebinds398, Rebinds398 + " EstimateExecutions=\"200\""));
        var result = ResultMapper.Map(plan, Fixture);

        Assert.Equal(200, Find(result.Statements[0].OperatorTree!, 7).EstimatedExecutions);
    }

    private static CorePlanSession CreateSession(string planFileName = Fixture)
    {
        var plan = PlanTestHelper.LoadAndAnalyze(planFileName);
        var analysis = ResultMapper.Map(plan, planFileName);
        return new CorePlanSession
        {
            SessionId = $"capped-{Guid.NewGuid():N}",
            Label = planFileName,
            Source = planFileName,
            Plan = plan,
            StatementCount = analysis.Summary.TotalStatements,
            HasActualStats = analysis.Summary.HasActualStats,
            WarningCount = analysis.Summary.TotalWarnings,
            CriticalWarningCount = analysis.Summary.CriticalWarnings,
            MissingIndexCount = analysis.Summary.MissingIndexes
        };
    }
}
