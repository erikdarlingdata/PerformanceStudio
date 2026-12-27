using System.Linq;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Issue #811: rewrites that changed the result set, rules that fired on shapes they do not apply to,
/// and a canvas time walk that disagreed with the analysis.
/// </summary>
public class AnalysisRuleShapeTests
{
    private static ParsedPlan Analyze(PlanNode? root, PlanStatement? statement = null)
    {
        var stmt = statement ?? new PlanStatement();
        stmt.RootNode = root;
        var plan = new ParsedPlan { Batches = [new PlanBatch { Statements = [stmt] }] };
        PlanAnalyzer.Analyze(plan);
        return plan;
    }

    private static PlanNode Node(string physicalOp, params PlanNode[] children)
    {
        var node = new PlanNode { PhysicalOp = physicalOp, LogicalOp = physicalOp };
        foreach (var child in children)
        {
            child.Parent = node;
            node.Children.Add(child);
        }
        return node;
    }

    private static PlanNode Scan(string? predicate, string storage = "RowStore")
    {
        var scan = Node("Clustered Index Scan");
        // The parser gives an object in a schema both of these
        scan.SchemaName = "dbo";
        scan.ObjectName = "dbo.t";
        scan.Predicate = predicate;
        scan.StorageType = storage;
        scan.OutputColumns = "t.a";
        scan.CostPercent = 100;
        scan.EstimateRows = 100_000;
        scan.TableCardinality = 1_000_000;
        scan.HasTableCardinality = true;
        return scan;
    }

    private static string[] Types(ParsedPlan plan) =>
        PlanTestHelper.AllWarnings(plan).Select(w => w.WarningType).ToArray();

    [Fact]
    public void IsnullAdvice_AddsIsNullOnlyWhenTheValueIsTheReplacement()
    {
        var plan = Analyze(Scan("isnull([db].[dbo].[t].[a],'')=[@val]"));

        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate"));
        Assert.Contains("\"WHERE col = @val\" returns the same rows for any @val other than ''", warning.Message);
        Assert.Contains("needed only when @val equals the replacement", warning.Message);
    }

    [Fact]
    public void JoinOrAdvice_LeavesOutTheRowsTheFirstQueryReturned()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("join_or_clause_plan.sqlplan");

        var warning = PlanTestHelper.WarningsOfType(plan, "Join OR Clause").First();
        Assert.Contains("AND (a.x <> b.x OR a.x IS NULL OR b.x IS NULL)", warning.Message);
    }

    [Fact]
    public void ColumnstoreStorage_IsNotARowstoreScan()
    {
        const string predicate = "abs([db].[dbo].[t].[a])=(1)";

        Assert.Contains("Non-SARGable Predicate", Types(Analyze(Scan(predicate))));
        Assert.Empty(Types(Analyze(Scan(predicate, "ColumnStore"))));
        Assert.Contains("Bare Scan", Types(Analyze(Scan(null))));
        Assert.Empty(Types(Analyze(Scan(null, "ColumnStore"))));
    }

    [Theory]
    [InlineData("[db].[dbo].[t].[a] like [@p]+N'%'", null)]
    [InlineData("[db].[dbo].[t].[a] like N'%x'", "Leading wildcard LIKE pattern")]
    [InlineData("[db].[dbo].[t].[a] like (N'%'+[@p])+N'%'", "Leading wildcard LIKE pattern")]
    [InlineData("[db].[dbo].[t].[a] like CONVERT_IMPLICIT(nvarchar(50),'%'+[@p],0)", "Leading wildcard LIKE pattern")]
    [InlineData("[db].[dbo].[t].[a]=CASE WHEN [@p]=(1) THEN [@q] ELSE [@r] END", null)]
    [InlineData("[db].[dbo].[t].[a]=CASE WHEN [@p]=(1) THEN CASE WHEN [@q]=(1) THEN (2) END ELSE (3) END", null)]
    [InlineData("CASE WHEN [db].[dbo].[t].[a]=(1) THEN (1) ELSE (0) END=[@p]", "CASE expression in predicate")]
    [InlineData("[@p]=CASE WHEN [@q]=(1) THEN N'END' ELSE [db].[dbo].[t].[a] END", "CASE expression in predicate")]
    public void PredicatePatterns(string predicate, string? expected) =>
        Assert.Equal(expected, PlanAnalyzer.DetectNonSargablePattern(predicate));

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, "[db].[dbo].[t].[a]=(1)", true)]
    public void PlainTop_NeverGetsOrderByAdvice(bool ordered, string? predicate, bool fires)
    {
        var scan = Scan(predicate);
        scan.Ordered = ordered;
        var warnings = PlanTestHelper.WarningsOfType(Analyze(Node("Top", scan)), "Top Above Scan");

        Assert.Equal(fires, warnings.Count > 0);
        Assert.DoesNotContain(warnings, w => w.Message.Contains("ORDER BY"));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void StartupExpressionFilter_DiscardsNothing(bool startup, bool fires)
    {
        var child = Scan(null);
        child.EstimatedTotalSubtreeCost = 10;
        var filter = Node("Filter", child);
        filter.Predicate = "[@p]=(1)";
        filter.StartupExpression = startup;

        Assert.Equal(fires, PlanTestHelper.WarningsOfType(Analyze(filter), "Filter Operator").Count > 0);
    }

    [Theory]
    [InlineData("OPTION (OPTIMIZE FOR (@p UNKNOWN))", false)]
    [InlineData("OPTION (OPTIMIZE FOR (@q = 1, @p UNKNOWN))", false)]
    [InlineData("OPTION (OPTIMIZE FOR (@q UNKNOWN))", true)]
    public void OptimizeForNamedVariable_IsTheHintAndNotALocalVariable(string option, bool localVariable)
    {
        var stmt = new PlanStatement
        {
            StatementText = "SELECT a FROM dbo.t WHERE a = @p " + option,
            StatementSubTreeCost = 5,
            ParentObjectId = 0,
            StatementParameterizationType = 0,
        };
        stmt.Parameters.Add(new PlanParameter { Name = "@p", DataType = "int" });
        var types = Types(Analyze(null, stmt));

        Assert.Contains("Optimize For Unknown", types);
        Assert.Equal(localVariable, types.Contains("Local Variables"));
    }

    private static PlanNode Timed(string physicalOp, long elapsedMs, params PlanNode[] children)
    {
        var node = Node(physicalOp, children);
        node.HasActualStats = true;
        node.ActualElapsedMs = elapsedMs;
        node.ActualCPUMs = elapsedMs;
        return node;
    }

    [Fact]
    public void CanvasTime_LooksBelowAnExchangeThroughOperatorsWithNoCounters()
    {
        var scan = Timed("Clustered Index Scan", 900);
        var parent = Timed("Nested Loops", 1_000, Node("Parallelism", Node("Compute Scalar", scan)));

        Assert.Equal(100, NodeTimeAttribution.GetOwnElapsedMs(parent));
        Assert.Equal(100, NodeTimeAttribution.GetOwnCpuMs(parent));
        Assert.Equal(100, PlanAnalyzer.GetOperatorOwnElapsedMs(parent));
    }

    [Fact]
    public void CoordinatorOnlyExchange_OwnsNoElapsedTime()
    {
        var exchange = Timed("Parallelism", 1_000, Timed("Clustered Index Scan", 600));
        exchange.PerThreadStats.Add(new PerThreadRuntimeInfo { ThreadId = 0, ActualElapsedMs = 1_000 });

        Assert.Equal(0, NodeTimeAttribution.GetOwnElapsedMs(exchange));
        Assert.Equal(0, PlanAnalyzer.GetOperatorOwnElapsedMs(exchange));
    }
}
