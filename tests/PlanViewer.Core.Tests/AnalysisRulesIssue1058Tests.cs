using System.Linq;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>Issue #1058: findings that claimed more than the plan shows, and one that never came.</summary>
public class AnalysisRulesIssue1058Tests
{
    private static PlanNode Node(int id, string op, string logicalOp, long rowsPerThread, int threads, params PlanNode[] children)
    {
        var node = new PlanNode
        {
            NodeId = id,
            PhysicalOp = op,
            LogicalOp = logicalOp,
            HasActualStats = true,
            EstimateRows = 10,
            ActualRows = rowsPerThread * threads,
            ActualExecutions = threads,
            ActualElapsedMs = 500,
        };
        if (threads > 1)
            for (var t = 1; t <= threads; t++)
                node.PerThreadStats.Add(new PerThreadRuntimeInfo { ThreadId = t, ActualRows = rowsPerThread, ActualExecutions = 1 });
        foreach (var child in children)
        {
            child.Parent = node;
            node.Children.Add(child);
        }
        return node;
    }

    private static PlanStatement Analyze(PlanStatement stmt)
    {
        PlanAnalyzer.Analyze(new ParsedPlan { Batches = [new PlanBatch { Statements = [stmt] }] });
        return stmt;
    }

    private static PlanStatement AnalyzeRoot(PlanNode top)
    {
        var select = new PlanNode { NodeId = -1, PhysicalOp = "SELECT", LogicalOp = "SELECT" };
        select.Children.Add(top);
        top.Parent = select;
        return Analyze(new PlanStatement { RootNode = select, QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = 1000 } });
    }

    private static bool Has(PlanNode node, string type) => node.Warnings.Any(w => w.WarningType == type);

    // ---- Rule 5 -------------------------------------------------------------------------------

    [Theory]
    [InlineData("Sort", "Sort", true)]
    [InlineData("Hash Match", "Hash", true)]
    [InlineData("Sort", null, false)]
    // An exchange spills from its own buffers, so its spill is no harm of a bad estimate to the grant.
    [InlineData("Parallelism", "Exchange", false)]
    public void Rule5_ARootOperatorIsReportedWhenItsGrantSpilled(string op, string? spill, bool fires)
    {
        var top = Node(0, op, op, 100_000, 1);
        if (spill != null)
            top.Warnings.Add(new PlanWarning { WarningType = spill + " Spill", Message = "", SpillDetails = new SpillDetail { SpillType = spill, WritesToTempDb = 10 } });

        AnalyzeRoot(top);

        Assert.Equal(fires, Has(top, "Row Estimate Mismatch"));
    }

    // ---- Rule 1 -------------------------------------------------------------------------------

    [Theory]
    [InlineData(1000, 1000, 1, false)]
    [InlineData(1000, 1000, 4, false)]
    [InlineData(990, 1000, 1, false)]
    [InlineData(500, 1000, 4, false)]
    [InlineData(499, 1000, 4, true)]
    [InlineData(0, 1000, 1, true)]
    [InlineData(0, 0, 1, false)]
    public void Rule1_AnActualFilterIsReportedWhenItDiscardsMostRows(long rowsOut, long rowsIn, int threads, bool fires)
    {
        var filter = Node(0, "Filter", "Filter", rowsOut, threads, Node(1, "Hash Match", "Aggregate", rowsIn, threads));
        filter.Predicate = "[Expr1002]>[@minimum]";

        AnalyzeRoot(filter);

        Assert.Equal(fires, Has(filter, "Filter Operator"));
    }

    [Fact]
    public void Rule1_LooksThroughAComputeScalarWithNoCounters()
    {
        var compute = new PlanNode { NodeId = 1, PhysicalOp = "Compute Scalar", LogicalOp = "Compute Scalar" };
        var aggregate = Node(2, "Hash Match", "Aggregate", 1000, 1);
        compute.Children.Add(aggregate);
        aggregate.Parent = compute;
        var filter = Node(0, "Filter", "Filter", 1000, 1, compute);
        filter.Predicate = "[Expr1002]>[@minimum]";

        AnalyzeRoot(filter);

        Assert.False(Has(filter, "Filter Operator"));
    }

    [Fact]
    public void Rule1_AnEstimatedPlanSaysItsRowsAreEstimates()
    {
        var child = new PlanNode { NodeId = 1, PhysicalOp = "Hash Match", LogicalOp = "Aggregate", EstimateRows = 2000, EstimatedTotalSubtreeCost = 10 };
        var filter = new PlanNode { NodeId = 0, PhysicalOp = "Filter", LogicalOp = "Filter", EstimateRows = 600, Predicate = "[Expr1002]>(1)" };
        filter.Children.Add(child);
        child.Parent = filter;

        AnalyzeRoot(filter);

        var message = Assert.Single(filter.Warnings, w => w.WarningType == "Filter Operator").Message;
        Assert.Contains("Estimated", message);
        Assert.Contains("2,000", message);
        Assert.Contains("600", message);
        Assert.DoesNotContain("discard", message);
    }

    // ---- Rule 14 ------------------------------------------------------------------------------

    [Theory]
    [InlineData(1000, 4000, false)]
    [InlineData(1000, 1000, false)]
    [InlineData(1000, 250, true)]
    [InlineData(1000, 0, true)]
    [InlineData(100, 0, false)]
    public void Rule14_FiresWhenTheSpoolMissesMoreOftenThanItHits(long rebinds, long rewinds, bool fires)
    {
        var spool = Node(0, "Table Spool", "Lazy Spool", 1, 1);
        spool.ActualRebinds = rebinds;
        spool.ActualRewinds = rewinds;

        AnalyzeRoot(spool);

        var warning = spool.Warnings.SingleOrDefault(w => w.WarningType == "Lazy Spool Ineffective");
        Assert.Equal(fires, warning != null);
        if (warning != null)
        {
            Assert.Contains(rewinds == 0 ? "0.0%" : "20.0%", warning.Message);
            Assert.DoesNotContain("no benefit", warning.Message);
        }
    }

    // ---- Rule 20 ------------------------------------------------------------------------------

    private const string Off = " OPTION (USE HINT('DISABLE_PARAMETER_SNIFFING'))";
    private const string Query = "SELECT a FROM dbo.t WHERE a = @p";
    private const string Local = "Local Variables";
    private const string Unsniffed = "Unsniffed Parameters";

    /* The attributes are those SQL Server 2022 writes: a procedure's statement has a ParentObjectId, and
       sp_executesql's has StatementParameterizationType 1. Neither says which name is a parameter. */
    [Theory]
    [InlineData(Query, 0, 0, Local)]
    [InlineData(Query + Off, 5, 0, Unsniffed)]
    [InlineData(Query + Off, 0, 1, Unsniffed)]
    [InlineData(Query + " OPTION (USE HINT ('FORCE_LEGACY_CARDINALITY_ESTIMATION', N'disable_parameter_sniffing'))", 5, 0, Unsniffed)]
    [InlineData(Query + " OPTION (QUERYTRACEON 4136)", 5, 0, Unsniffed)]
    // No mark of what turned sniffing off: the database option leaves none.
    [InlineData(Query, 5, 0, Unsniffed)]
    [InlineData(Query, 0, 1, Unsniffed)]
    // The hint's name in a comment or a literal is not the hint.
    [InlineData(Query + " /* USE HINT('DISABLE_PARAMETER_SNIFFING') */", 0, 0, Local)]
    [InlineData(Query + " AND b = 'DISABLE_PARAMETER_SNIFFING'", 0, 0, Local)]
    // The header says which names are parameters.
    [InlineData("CREATE PROCEDURE dbo.x @p int AS " + Query + Off, 0, 0, Unsniffed)]
    [InlineData("CREATE PROCEDURE dbo.x @other int AS " + Query + Off, 0, 0, Local)]
    [InlineData(Query + " OPTION (RECOMPILE, USE HINT('DISABLE_PARAMETER_SNIFFING'))", 5, 0, null)]
    public void Rule20_CallsANameALocalVariableOnlyWhenThePlanShowsIt(string text, int parentObjectId, int parameterization, string? expected)
    {
        var stmt = Analyze(Statement(text, parentObjectId, parameterization, new PlanParameter { Name = "@p" }));

        var types = stmt.PlanWarnings.Where(w => w.RuleNumber == 20).ToList();
        Assert.Equal(expected, types.SingleOrDefault()?.WarningType);
        if (expected != null)
            Assert.Contains("@p", types[0].Message);
        if (parentObjectId != 0)
            Assert.DoesNotContain("or a stored procedure", types.SingleOrDefault()?.Message ?? "");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Rule20_ReadsTheTraceFlagOfCompileTimeOnly(bool compileTime, bool named)
    {
        var stmt = Statement(Query, 5, 0, new PlanParameter { Name = "@p" });
        stmt.TraceFlags.Add(new TraceFlagInfo { Value = 4136, Scope = "Global", IsCompileTime = compileTime });
        Analyze(stmt);

        var warning = Assert.Single(stmt.PlanWarnings, w => w.RuleNumber == 20);
        Assert.Equal(named, warning.Message.Contains("4136"));
    }

    [Theory]
    [InlineData(Query, Local)]
    // OPTIMIZE FOR gives a compiled value with sniffing off too, so that value proves nothing.
    [InlineData(Query + " OPTION (OPTIMIZE FOR (@sniffed = 7))", Unsniffed)]
    public void Rule20_ASniffedParameterShowsThatTheOtherIsLocal(string text, string expected)
    {
        var stmt = Analyze(Statement(text, 5, 0,
            new PlanParameter { Name = "@p" }, new PlanParameter { Name = "@sniffed", CompiledValue = "(7)" }));

        var warning = Assert.Single(stmt.PlanWarnings, w => w.RuleNumber == 20);
        Assert.Equal(expected, warning.WarningType);
        Assert.DoesNotContain("@sniffed", warning.Message);
        Assert.DoesNotContain("or a stored procedure", warning.Message);
    }

    private static PlanStatement Statement(string text, int parentObjectId, int parameterization, params PlanParameter[] parameters) => new()
    {
        StatementText = text,
        StatementSubTreeCost = 5,
        ParentObjectId = parentObjectId,
        StatementParameterizationType = parameterization,
        Parameters = [.. parameters],
    };

    // ---- INSERT ... EXEC ----------------------------------------------------------------------

    [Theory]
    [InlineData("INSERT [a]b] EXEC p @x = @x", false)]
    [InlineData("INSERT [a]]b] EXEC p @x = @x", true)]
    [InlineData("INSERT \"a\"\"b\" EXEC p @x = @x", true)]
    [InlineData("INSERT dbo.t ([a)], [b]]c]) EXEC p @x = @x", true)]
    public void AnInsertIntoADelimitedName_IsSeenAsAnExec(string text, bool isExec)
    {
        var result = ParameterSubstitution.Apply(text, [new PlanParameter { Name = "@x", DataType = "int", CompiledValue = "(1)", RuntimeValue = "(1)" }]);

        Assert.Equal(isExec, result.Text.Contains("EXEC p @x = 1"));
    }
}
