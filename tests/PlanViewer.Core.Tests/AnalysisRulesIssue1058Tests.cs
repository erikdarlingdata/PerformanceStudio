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
    // A hash join's grant holds its build input, and the finding compares its output.
    [InlineData("Hash Match", "Hash", false, "Inner Join")]
    // An exchange spills from its own buffers, so its spill is no harm of a bad estimate to the grant.
    [InlineData("Parallelism", "Exchange", false)]
    public void Rule5_ARootOperatorIsReportedWhenItsGrantSpilled(string op, string? spill, bool fires, string? logicalOp = null)
    {
        var top = Node(0, op, logicalOp ?? op, 100_000, 1);
        if (spill != null)
            top.Warnings.Add(new PlanWarning { WarningType = spill + " Spill", Message = "", SpillDetails = new SpillDetail { SpillType = spill, WritesToTempDb = 10 } });

        AnalyzeRoot(top);

        Assert.Equal(fires, Has(top, "Row Estimate Mismatch"));
    }

    [Theory]
    [InlineData(100_000, 10, true)]
    // The Sort got more memory than its rows needed by the estimate, so the estimate did not make it spill.
    [InlineData(10, 100_000, false)]
    public void Rule5_ASpillIsBlamedOnAnUnderestimateOnly(long actual, double estimate, bool fires)
    {
        var top = Node(0, "Sort", "Sort", actual, 1);
        top.EstimateRows = estimate;
        top.Warnings.Add(new PlanWarning { WarningType = "Sort Spill", Message = "", SpillDetails = new SpillDetail { SpillType = "Sort", WritesToTempDb = 10 } });

        AnalyzeRoot(top);

        Assert.Equal(fires, Has(top, "Row Estimate Mismatch"));
    }

    [Fact]
    public void Rule5_AnExchangeThatSpilled_GivesTheBenefitOfTheJoinAbove()
    {
        var exchange = Node(1, "Parallelism", "Repartition Streams", 100_000, 1);
        exchange.ActualElapsedMs = 300;
        exchange.Warnings.Add(new PlanWarning { WarningType = "Exchange Spill", Message = "", SpillDetails = new SpillDetail { SpillType = "Exchange", WritesToTempDb = 10 } });
        var join = Node(0, "Hash Match", "Inner Join", 10, 1, exchange);
        join.ActualElapsedMs = 900;

        AnalyzeRoot(join);
        BenefitScorer.Score(PlanOf(exchange));

        // The join's own time is 900 - 300 of 1,000 ms, and the exchange's is 300.
        Assert.Equal(60, Assert.Single(exchange.Warnings, w => w.WarningType == "Row Estimate Mismatch").MaxBenefitPercent);
    }

    private static ParsedPlan PlanOf(PlanNode node)
    {
        while (node.Parent != null)
            node = node.Parent;
        return new ParsedPlan { Batches = [new PlanBatch { Statements = [new PlanStatement { RootNode = node, QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = 1000 } }] }] };
    }

    // ---- Rule 1 -------------------------------------------------------------------------------

    [Theory]
    [InlineData(1000, 1000, 1, false)]
    [InlineData(1000, 1000, 4, false)]
    [InlineData(901, 1000, 1, false)]
    [InlineData(900, 1000, 1, true)]
    [InlineData(510, 1000, 4, true)]
    [InlineData(0, 1000, 1, true)]
    [InlineData(0, 0, 1, false)]
    public void Rule1_AnActualFilterIsReportedWhenItDiscardsATenthOfItsRows(long rowsOut, long rowsIn, int threads, bool fires)
    {
        var filter = Node(0, "Filter", "Filter", rowsOut, threads, Node(1, "Hash Match", "Aggregate", rowsIn, threads));
        filter.Predicate = "[Expr1002]>[@minimum]";

        AnalyzeRoot(filter);

        Assert.Equal(fires, Has(filter, "Filter Operator"));
    }

    [Theory]
    [InlineData(0, 50)]
    [InlineData(750, 12.5)]
    [InlineData(900, 5)]
    public void Rule1_TheBenefitIsTheShareOfTheRowsDropped(long rowsOut, double expected)
    {
        var filter = Node(0, "Filter", "Filter", rowsOut, 1, Node(1, "Hash Match", "Aggregate", 1000, 1));
        filter.Predicate = "[Expr1002]>[@minimum]";

        AnalyzeRoot(filter);
        BenefitScorer.Score(PlanOf(filter));

        // The work below took 500 of 1,000 ms.
        Assert.Equal(expected, Assert.Single(filter.Warnings, w => w.WarningType == "Filter Operator").MaxBenefitPercent);
    }

    /* Rows in and out, and the same without the row goal (0 is "not in the plan"). */
    [Theory]
    [InlineData(10, 10, 0, 0, null)]
    [InlineData(10, 10, 20000, 20000, null)]
    // The row goal hides that the Filter drops rows.
    [InlineData(10, 10, 20000, 5000, "5,000")]
    // One side only: the counts with the row goal are the pair that can be compared.
    [InlineData(1000, 100, 20000, 0, "100")]
    [InlineData(100, 100, 20000, 0, null)]
    public void Rule1_AnEstimatedFilterThatKeepsEveryRowIsNotReported(double rowsIn, double rowsOut, double inNoGoal, double outNoGoal, string? shown)
    {
        var child = new PlanNode { NodeId = 1, PhysicalOp = "Sort", LogicalOp = "Sort", EstimateRows = rowsIn, EstimateRowsWithoutRowGoal = inNoGoal, EstimatedTotalSubtreeCost = 10 };
        var filter = new PlanNode { NodeId = 0, PhysicalOp = "Filter", LogicalOp = "Filter", EstimateRows = rowsOut, EstimateRowsWithoutRowGoal = outNoGoal, Predicate = "[a]>(1)" };
        filter.Children.Add(child);
        child.Parent = filter;

        AnalyzeRoot(filter);

        var warning = filter.Warnings.SingleOrDefault(w => w.WarningType == "Filter Operator");
        Assert.Equal(shown != null, warning != null);
        if (shown != null)
            Assert.Contains(shown, warning!.Message);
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
        var spool = Node(0, "Table Spool", "Lazy Spool", 1, 1, Node(1, "Table Scan", "Table Scan", 1, 1));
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

    [Fact]
    public void Rule14_ASecondarySpoolHasNoChildToRunAgain()
    {
        var spool = Node(0, "Table Spool", "Lazy Spool", 1, 1);
        spool.ActualRebinds = 1000;

        AnalyzeRoot(spool);

        Assert.False(Has(spool, "Lazy Spool Ineffective"));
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
    // A batch has no parameters, so the hint changes nothing for its variable.
    [InlineData(Query + Off, 0, 0, Local)]
    [InlineData(Query + " OPTION (QUERYTRACEON 4136)", 0, 0, Local)]
    // The header, or the list in front of a cached sp_executesql statement, says which names are parameters.
    [InlineData("(@p int)" + Query, 0, 1, Unsniffed)]
    [InlineData("(@other int)" + Query, 0, 1, Local)]
    [InlineData("CREATE PROCEDURE dbo.x AS " + Query + Off, 5, 0, Local)]
    // The plan cut the header off inside its list.
    [InlineData("CREATE PROCEDURE dbo.x @other int, @an", 5, 0, Unsniffed)]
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

    /// <summary>The statement as the parser reads it: an attribute that is not there is not the value 0.</summary>
    [Theory]
    [InlineData("", Unsniffed)]
    [InlineData("StatementParameterizationType='0'", Unsniffed)]
    [InlineData("ParentObjectId='0'", Unsniffed)]
    [InlineData("ParentObjectId='0' StatementParameterizationType='0'", Local)]
    [InlineData("ParentObjectId='0' StatementParameterizationType='1'", Unsniffed)]
    [InlineData("QueryStoreStatementHintText='OPTION(OPTIMIZE FOR UNKNOWN)'", "Optimize For Unknown")]
    [InlineData("QueryStoreStatementHintText='OPTION(OPTIMIZE FOR (@p UNKNOWN))'", "Optimize For Unknown")]
    [InlineData("QueryStoreStatementHintText='OPTION(RECOMPILE)'", null)]
    public void Rule20_AMissingAttributeIsNotKnown(string attributes, string? expected)
    {
        var plan = ShowPlanParser.Parse(StatementXml(attributes));
        PlanAnalyzer.Analyze(plan);

        var warnings = plan.Batches[0].Statements[0].PlanWarnings.Where(w => w.RuleNumber is 20 or 27);
        Assert.Equal(expected, warnings.SingleOrDefault()?.WarningType);
    }

    private static string StatementXml(string attributes) =>
        "<ShowPlanXML xmlns='http://schemas.microsoft.com/sqlserver/2004/07/showplan' Version='1.564' Build='16.0.4255.1'><BatchSequence><Batch><Statements>"
        + $"<StmtSimple StatementId='1' StatementType='SELECT' StatementSubTreeCost='5' StatementText='{Query}' {attributes}><QueryPlan>"
        + "<ParameterList><ColumnReference Column='@p' ParameterDataType='int' ParameterRuntimeValue='(1)' /></ParameterList>"
        + "</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";

    /// <summary>A plan guide can add OPTIMIZE FOR (@p UNKNOWN), and the plan has the guide's name only.</summary>
    [Fact]
    public void Rule20_WithAPlanGuide_ASniffedParameterProvesNothingAndTheGuideIsNamed()
    {
        var stmt = Statement(Query, 5, 0, new PlanParameter { Name = "@p" }, new PlanParameter { Name = "@sniffed", CompiledValue = "(7)" });
        stmt.PlanGuideName = "guide_7";
        Analyze(stmt);

        var warning = Assert.Single(stmt.PlanWarnings, w => w.RuleNumber == 20);
        Assert.Equal(Unsniffed, warning.WarningType);
        Assert.Contains("guide_7", warning.Message);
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
