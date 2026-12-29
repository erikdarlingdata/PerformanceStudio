using System.Linq;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Gates that decide whether an analyzer rule fires at all: #577 (rule 5 on operators that never
/// executed), #576 (rule 6 suppressed on the strength of a rule 3 finding that never appeared),
/// #579 (hints and keywords matched inside string literals and comments, in rule 27 and in every
/// other rule that reads the query text) and #578 (rule 30 merging same-named tables from two
/// databases). The plans are built in code, as in the issues' repros.
/// </summary>
public class AnalyzerRuleGateTests
{
    private static ParsedPlan Analyze(PlanStatement stmt, AnalyzerConfig? config = null)
    {
        var plan = new ParsedPlan { Batches = [new PlanBatch { Statements = [stmt] }] };
        PlanAnalyzer.Analyze(plan, config);
        return plan;
    }

    private static AnalyzerConfig Disabled(params int[] rules) =>
        new() { Rules = new RulesConfig { Disabled = rules.ToList() } };

    private static bool Has(PlanStatement stmt, string warningType) =>
        stmt.PlanWarnings.Any(w => w.WarningType == warningType);

    private static bool Has(PlanNode node, string warningType) =>
        node.Warnings.Any(w => w.WarningType == warningType);

    // ---- #577: rule 5 and operators that never executed ------------------------------------

    private static PlanNode UnexecutedSort(long executions) => new()
    {
        PhysicalOp = "Sort",
        LogicalOp = "Sort",
        HasActualStats = true,
        ActualExecutions = executions,
        ActualRows = 0,
        EstimateRows = 1000
    };

    [Fact]
    public void Rule05_OperatorThatNeverExecuted_IsNotAnEstimateMismatch()
    {
        var node = UnexecutedSort(executions: 0);
        Analyze(new PlanStatement { RootNode = node });

        Assert.False(Has(node, "Row Estimate Mismatch"));
    }

    [Fact]
    public void Rule05_OperatorThatExecutedAndReturnedNothing_StillWarns()
    {
        var node = UnexecutedSort(executions: 1);
        Analyze(new PlanStatement { RootNode = node });

        Assert.True(Has(node, "Row Estimate Mismatch"));
    }

    // ---- #576: rule 6 is suppressed only by a rule 3 finding that exists --------------------

    private static (PlanStatement Stmt, PlanNode Node) UdfStatement(double cost)
    {
        var node = new PlanNode
        {
            PhysicalOp = "Compute Scalar",
            LogicalOp = "Compute Scalar",
            ScalarUdfs = [new ScalarUdfReference { FunctionName = "dbo.F" }]
        };
        var stmt = new PlanStatement
        {
            NonParallelPlanReason = "TSQLUserDefinedFunctionsNotParallelizable",
            StatementSubTreeCost = cost,
            RootNode = node
        };
        return (stmt, node);
    }

    [Fact]
    public void Rule06_Rule3Disabled_ScalarUdfWarningStays()
    {
        var (stmt, node) = UdfStatement(cost: 10);
        Analyze(stmt, Disabled(3));

        Assert.False(Has(stmt, "Serial Plan"));
        Assert.True(Has(node, "Scalar UDF"));
    }

    [Fact]
    public void Rule06_Rule3GatedOutByCost_ScalarUdfWarningStays()
    {
        // Rule 3 skips statements that cost under 1: they could never go parallel.
        var (stmt, node) = UdfStatement(cost: 0.5);
        Analyze(stmt);

        Assert.False(Has(stmt, "Serial Plan"));
        Assert.True(Has(node, "Scalar UDF"));
    }

    [Fact]
    public void Rule06_Rule3ExplainsTheUdf_OneFindingNotTwo()
    {
        var (stmt, node) = UdfStatement(cost: 10);
        Analyze(stmt);

        Assert.Single(stmt.PlanWarnings, w => w.WarningType == "Serial Plan");
        Assert.False(Has(node, "Scalar UDF"));
    }

    // ---- #579: text inside string literals and comments is not code -------------------------

    [Theory]
    // String contents and whole comments become spaces; code, quotes and [identifiers] stay put.
    [InlineData("SELECT [it's] /* x */ 'y' -- z\nFROM t", "SELECT [it's]         ' '     \nFROM t")]
    // Block comments nest in T-SQL: the first */ closes only the inner one.
    [InlineData("a /* 1 /* 2 */ 3 */ b", "a                   b")]
    // An unclosed string runs to the end, as SQL Server would read it.
    [InlineData("SELECT 'abc", "SELECT '   ")]
    public void MaskCommentsAndLiterals_BlanksOnlyLiteralsAndComments(string text, string expected)
    {
        var masked = PlanAnalyzer.MaskCommentsAndLiterals(text);

        Assert.Equal(expected, masked);
        Assert.Equal(text.Length, masked.Length);
    }

    [Theory]
    [InlineData("SELECT 'OPTIMIZE FOR UNKNOWN'")]
    [InlineData("SELECT N'it''s OPTIMIZE FOR UNKNOWN'")]
    [InlineData("SELECT a FROM dbo.t -- OPTION (OPTIMIZE FOR UNKNOWN)")]
    [InlineData("SELECT a FROM dbo.t /* OPTION (OPTIMIZE FOR UNKNOWN) */")]
    [InlineData("SELECT a FROM dbo.t /* outer /* inner */ OPTIMIZE FOR UNKNOWN */")]
    public void Rule27_HintTextInLiteralOrComment_DoesNotWarn(string text)
    {
        var stmt = new PlanStatement { StatementText = text };
        Analyze(stmt);

        Assert.False(Has(stmt, "Optimize For Unknown"));
    }

    [Theory]
    [InlineData("SELECT a FROM dbo.t WHERE b = @b OPTION (OPTIMIZE FOR UNKNOWN)")]
    [InlineData("SELECT '--' AS x FROM dbo.t OPTION (OPTIMIZE FOR UNKNOWN)")]
    [InlineData("SELECT [it's] FROM dbo.t OPTION (OPTIMIZE FOR UNKNOWN)")]
    [InlineData("SELECT a FROM dbo.t /* note */ OPTION (OPTIMIZE FOR UNKNOWN)")]
    public void Rule27_RealHint_StillWarns(string text)
    {
        // A dash pair inside a string, a quote inside a bracketed name, and a closed comment
        // before the hint must not hide the hint that follows them.
        var stmt = new PlanStatement { StatementText = text };
        Analyze(stmt);

        Assert.True(Has(stmt, "Optimize For Unknown"));
    }

    [Theory]
    [InlineData("SELECT a FROM dbo.t -- OPTION (MAXDOP 1)", false)]
    [InlineData("SELECT a FROM dbo.t OPTION (MAXDOP 1)", true)]
    public void Rule03_Maxdop1InACommentIsNotAQueryHint(string text, bool expectWarning)
    {
        // Without MAXDOP 1 in the query itself, the setting came from the server, the database or
        // Resource Governor, and rule 3 stays quiet (untruncated text).
        var stmt = new PlanStatement
        {
            NonParallelPlanReason = "MaxDOPSetToOne",
            StatementSubTreeCost = 10,
            StatementText = text
        };
        Analyze(stmt);

        Assert.Equal(expectWarning, Has(stmt, "Serial Plan"));
    }

    [Theory]
    [InlineData("SELECT a FROM dbo.t -- OPTION (MAXDOP 2)", true)]
    [InlineData("SELECT a FROM dbo.t OPTION (MAXDOP 2)", false)]
    public void Rule38_Maxdop2InACommentDoesNotExplainTheDopCap(string text, bool expectWarning)
    {
        // A MAXDOP 2 hint makes DOP 2 intentional, so rule 38 stays quiet. A MAXDOP 2 that is
        // only mentioned in a comment is not a hint. No server metadata: the edition is unknown.
        var stmt = new PlanStatement
        {
            DegreeOfParallelism = 2,
            StatementText = text,
            RootNode = new PlanNode
            {
                PhysicalOp = "Hash Match",
                LogicalOp = "Aggregate",
                ActualExecutionMode = "Batch"
            }
        };
        Analyze(stmt);

        Assert.Equal(expectWarning, Has(stmt, "Standard Edition DOP Limitation"));
    }

    [Theory]
    [InlineData("SELECT a FROM dbo.t WHERE b = @b /* OPTION (RECOMPILE) */", true)]
    [InlineData("SELECT a FROM dbo.t WHERE b = @b OPTION (RECOMPILE)", false)]
    public void Rule20_RecompileInACommentDoesNotSilenceTheWarning(string text, bool expectWarning)
    {
        var stmt = new PlanStatement
        {
            StatementSubTreeCost = 10,
            StatementText = text,
            ParentObjectId = 0,
            StatementParameterizationType = 0,
            Parameters = [new PlanParameter { Name = "@b" }]
        };
        Analyze(stmt);

        Assert.Equal(expectWarning, Has(stmt, "Local Variables"));
    }

    [Theory]
    [InlineData("SELECT a FROM dbo.t WHERE b = @b OPTION (OPTIMIZE FOR UNKNOWN)", false)]
    [InlineData("SELECT a FROM dbo.t WHERE b = @b /* OPTION (OPTIMIZE FOR UNKNOWN) */", true)]
    public void Rule20_YieldsToOptimizeForUnknown(string text, bool expectLocalVariables)
    {
        // OPTIMIZE FOR UNKNOWN also leaves a parameter without a compiled value. Rule 27 reports the
        // hint, so rule 20 leaves the statement to it rather than calling the parameter a local
        // variable as well. The hint inside a comment is not a hint, and rule 20 still reports.
        var stmt = new PlanStatement
        {
            StatementSubTreeCost = 10,
            StatementText = text,
            ParentObjectId = 0,
            StatementParameterizationType = 0,
            Parameters = [new PlanParameter { Name = "@b" }]
        };
        Analyze(stmt);

        Assert.Equal(expectLocalVariables, Has(stmt, "Local Variables"));
        Assert.Equal(!expectLocalVariables, Has(stmt, "Optimize For Unknown"));
    }

    [Theory]
    [InlineData("-- DECLARE c CURSOR FOR SELECT a FROM dbo.t\nSELECT a FROM dbo.t", false)]
    [InlineData("DECLARE c CURSOR /* LOCAL */ FOR SELECT a FROM dbo.t", true)]
    [InlineData("DECLARE c CURSOR LOCAL FOR SELECT a FROM dbo.t", false)]
    public void Rule37_CursorDeclarationReadsOnlyCode(string text, bool expectWarning)
    {
        var stmt = new PlanStatement { StatementText = text };
        Analyze(stmt);

        Assert.Equal(expectWarning, Has(stmt, "Cursor Missing LOCAL"));
    }

    [Theory]
    [InlineData("SELECT a FROM dbo.t WHERE b NOT IN (SELECT c FROM dbo.u)", true)]
    [InlineData("SELECT a FROM dbo.t WHERE NOT EXISTS (SELECT 1 FROM dbo.u) -- was NOT IN", false)]
    public void Rule28_NotInMustBeInTheCode(string text, bool expectWarning)
    {
        var spool = new PlanNode
        {
            PhysicalOp = "Row Count Spool",
            LogicalOp = "Lazy Spool",
            EstimateRewinds = 20000
        };
        var antiSemiJoin = new PlanNode
        {
            PhysicalOp = "Nested Loops",
            LogicalOp = "Left Anti Semi Join",
            Predicate = "[dbo].[u].[c] IS NULL",
            Children = { spool }
        };
        spool.Parent = antiSemiJoin;
        Analyze(new PlanStatement { StatementText = text, RootNode = antiSemiJoin });

        Assert.Equal(expectWarning, Has(spool, "NOT IN with Nullable Column"));
    }

    [Fact]
    public void Rule26_RowGoalCauseIgnoresKeywordsInComments()
    {
        var scan = new PlanNode
        {
            PhysicalOp = "Index Scan",
            LogicalOp = "Index Scan",
            EstimateRows = 1,
            EstimateRowsWithoutRowGoal = 1000
        };
        Analyze(new PlanStatement
        {
            StatementText = "SELECT a FROM dbo.t WHERE EXISTS (SELECT 1 FROM dbo.u) -- was TOP (1)",
            RootNode = scan
        });

        var warning = Assert.Single(scan.Warnings, w => w.WarningType == "Row Goal");
        Assert.Contains("due to EXISTS.", warning.Message);
    }

    // ---- #578: rule 30 keys a table by database, schema and name -----------------------------

    private static MissingIndex Suggestion(string database) =>
        new() { Database = database, Schema = "dbo", Table = "T", Impact = 90 };

    [Fact]
    public void Rule30_SameNamedTablesInTwoDatabases_AreNotDuplicates()
    {
        var stmt = new PlanStatement { MissingIndexes = [Suggestion("A"), Suggestion("B")] };
        Analyze(stmt);

        Assert.False(Has(stmt, "Duplicate Index Suggestions"));
    }

    [Fact]
    public void Rule30_TwoSuggestionsForOneTable_AreStillDuplicates()
    {
        var stmt = new PlanStatement { MissingIndexes = [Suggestion("A"), Suggestion("A")] };
        Analyze(stmt);

        Assert.Single(stmt.PlanWarnings, w => w.WarningType == "Duplicate Index Suggestions");
    }

    /// <summary>
    /// The messages name the database when a table name alone could be two tables, in one statement or
    /// in two. A temp table is not another database.
    /// </summary>
    [Theory]
    [InlineData("A", "B", "T", "A.dbo.T", "B.dbo.T")]
    [InlineData("A", "a", "T", "T", "T")]
    [InlineData("A", "", "T", "T", "T")]
    [InlineData("A", "tempdb", "#t", "T", "#t")]
    public void Rule30_MessagesNameTheDatabaseOnlyWhenThereAreSeveral(
        string database1, string database2, string table2, string name1, string name2)
    {
        static MissingIndex Index(string database, string table, double impact, int keys = 0, int includes = 0) => new()
        {
            Database = database, Schema = "dbo", Table = table, Impact = impact,
            EqualityColumns = Enumerable.Range(0, keys).Select(i => $"k{i}").ToList(),
            IncludeColumns = Enumerable.Range(0, includes).Select(i => $"i{i}").ToList()
        };
        var first = new PlanStatement { MissingIndexes = [Index(database1, "T", 10, includes: 6)] };
        var second = new PlanStatement { MissingIndexes = [Index(database2, table2, 90, keys: 5), Index(database2, table2, 90)] };
        PlanAnalyzer.Analyze(new ParsedPlan { Batches = [new PlanBatch { Statements = [first, second] }] });

        Assert.Equal(2, first.PlanWarnings.Count(w => w.RuleNumber == 30));
        Assert.All(first.PlanWarnings.Where(w => w.RuleNumber == 30), w => Assert.Contains($" for {name1} has", w.Message));
        Assert.Contains($" for {name2} has 5", Assert.Single(second.PlanWarnings, w => w.WarningType == "Wide Index Suggestion").Message);
        Assert.Contains($" target {name2}.", Assert.Single(second.PlanWarnings, w => w.WarningType == "Duplicate Index Suggestions").Message);
    }

    // ---- #594: rule 5 compares ActualRows to an execution-aware estimate — see RowEstimateHelper

    [Fact]
    public void Rule05_NonInnerSideNodeInParallelZone_IsNotOverstatedByThreadCount()
    {
        // Same shape as eager_index_spool_plan.sqlplan's Node 1: a Nested Loops join at DOP 8
        // under a Gather Streams parent. ActualExecutions=8 there is a thread count (each thread
        // ran the join once), not eight real re-executions. A 4.9x overestimate should not clear
        // the 10x gate — the pre-fix bug divided by the thread count and read this as 39x.
        var gatherStreams = new PlanNode { PhysicalOp = "Parallelism", LogicalOp = "Gather Streams" };
        var node = new PlanNode
        {
            PhysicalOp = "Nested Loops",
            LogicalOp = "Inner Join",
            HasActualStats = true,
            EstimateRows = 2983.02,
            ActualRows = 609,
            ActualExecutions = 8,
            Parent = gatherStreams
        };
        gatherStreams.Children.Add(node);
        Analyze(new PlanStatement { RootNode = gatherStreams });

        Assert.False(Has(node, "Row Estimate Mismatch"));
    }

    [Fact]
    public void Rule05_InnerSideNodeWithARealMismatch_StillFiresWithPerExecutionPhrasing()
    {
        // A node on the inner side of a Nested Loops join really does run once per outer row, so
        // a genuine per-execution mismatch must still fire — the fix only changes what counts as
        // "per execution", not whether inner-side nodes are checked at all.
        var outer = new PlanNode { PhysicalOp = "Clustered Index Scan" };
        var inner = new PlanNode
        {
            PhysicalOp = "Index Seek",
            LogicalOp = "Index Seek",
            HasActualStats = true,
            EstimateRows = 1,
            ActualRows = 50_000,
            ActualExecutions = 1000
        };
        var nl = new PlanNode
        {
            PhysicalOp = "Nested Loops",
            LogicalOp = "Inner Join",
            Children = { outer, inner }
        };
        outer.Parent = nl;
        inner.Parent = nl;
        Analyze(new PlanStatement { RootNode = nl });

        var warning = Assert.Single(inner.Warnings, w => w.WarningType == "Row Estimate Mismatch");
        Assert.Contains("50x underestimated", warning.Message);
        Assert.Contains("50 rows x 1,000 executions", warning.Message);
    }

    // ---- #594: rule 16's outer-side mismatch also has to compare like with like ---------------

    [Fact]
    public void Rule16_OuterChildNotInnerSideInParallelZone_UsesTotalActualRowsNotPerThread()
    {
        // outerChild is this join's own OUTER input — not inner-side of anything — but sits in a
        // parallel zone where ActualExecutions (8) is a thread count, not real repeats. The
        // pre-fix bug divided the real actual rows by that thread count unconditionally.
        var outerChild = new PlanNode
        {
            PhysicalOp = "Clustered Index Scan",
            HasActualStats = true,
            EstimateRows = 100,
            ActualRows = 100_000,
            ActualExecutions = 8
        };
        var innerChild = new PlanNode
        {
            PhysicalOp = "Key Lookup",
            HasActualStats = true,
            ActualExecutions = 200_000
        };
        var nl = new PlanNode
        {
            PhysicalOp = "Nested Loops",
            LogicalOp = "Inner Join",
            Children = { outerChild, innerChild }
        };
        outerChild.Parent = nl;
        innerChild.Parent = nl;

        Analyze(new PlanStatement { RootNode = nl });

        var warning = Assert.Single(nl.Warnings, w => w.WarningType == "Nested Loops High Executions");
        // Pre-fix this read "actual 12,500 (125x underestimate)" — the real 100,000 rows divided
        // by the 8-thread count instead of compared directly against the estimate.
        Assert.Contains("Outer side: estimated 100 rows, actual 100,000 (1000x underestimate)", warning.Message);
        Assert.DoesNotContain("12,500", warning.Message);
    }

    // ---- #594: rule 26's row-goal check also has to compare like with like --------------------

    [Fact]
    public void Rule26_NonInnerSideScanInParallelZone_RowGoalCheckUsesTotalActualRows()
    {
        // A scan that isn't inner-side but sits in a parallel zone where ActualExecutions (8) is
        // a thread count. Pre-fix, dividing the real actual by that thread count could make a row
        // goal that did NOT hold (the undivided actual exceeds the reduced estimate) look like it
        // held, silently swallowing the warning.
        var scan = new PlanNode
        {
            PhysicalOp = "Index Scan",
            LogicalOp = "Index Scan",
            HasActualStats = true,
            EstimateRows = 100,
            EstimateRowsWithoutRowGoal = 1000,
            ActualRows = 500,
            ActualExecutions = 8
        };
        Analyze(new PlanStatement { RootNode = scan });

        var warning = Assert.Single(scan.Warnings, w => w.WarningType == "Row Goal");
        Assert.Contains("estimate reduced from 1,000 to 100", warning.Message);
    }

    // ---- #678: rule 10's Key Lookup severity follows what the lookup cost --------------------
    //
    // In an actual plan the lookup's own share of the statement's time grades it on the spill
    // rule's bands (half Critical, a tenth Warning, less Info); without statement time its
    // executions stand in and it never reaches Critical; in an estimated plan the operator's cost
    // share grades it, never past Warning. A severity override from the analyzer config still wins.

    private static PlanNode Lookup(bool actual, long executions = 0, long ownMs = 0, int costPercent = 0) => new()
    {
        NodeId = 0,
        PhysicalOp = "Key Lookup (Clustered)",
        LogicalOp = "Key Lookup",
        Lookup = true,
        HasActualStats = actual,
        ActualExecutions = executions,
        ActualRows = executions,
        ActualElapsedMs = ownMs,
        CostPercent = costPercent
    };

    private static PlanWarning KeyLookupWarning(PlanNode root, long? statementMs, AnalyzerConfig? config = null)
    {
        var stmt = new PlanStatement { RootNode = root };
        if (statementMs is { } ms)
            stmt.QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = ms };
        Analyze(stmt, config);
        return Assert.Single(root.Warnings, w => w.WarningType == "Key Lookup");
    }

    /// <summary>Without runtime figures nobody knows whether the predicate filters, so the advice names it.</summary>
    [Fact]
    public void Rule10_NamesThePredicate_WhenThePlanHasNoRuntimeFigures()
    {
        const string predicate = "[t].[Flag]=(1)";
        var estimated = Lookup(actual: false);
        estimated.Predicate = predicate;
        var actual = Lookup(actual: true, executions: 12);
        actual.Predicate = predicate;

        var advice = KeyLookupWarning(estimated, statementMs: null).Message;
        Assert.Contains($"Predicate checked in the lookup: {predicate}", advice);
        Assert.Contains("columns in the predicate have to be in the nonclustered index too", advice);
        Assert.DoesNotContain("Predicate checked", KeyLookupWarning(Lookup(actual: false), statementMs: null).Message);

        // With runtime figures the message names the predicate only when it filtered rows.
        Assert.DoesNotContain(predicate, KeyLookupWarning(actual, statementMs: 1_000).Message);
    }

    /// <summary>The advice is to index the predicate's columns, so it says when it does not show all of them.</summary>
    [Theory]
    [InlineData(200, false)]
    [InlineData(201, true)]
    public void Rule10_SaysWhenThePredicateIsCut(int length, bool cut)
    {
        var lookup = Lookup(actual: false);
        lookup.Predicate = "[t].[Flag]=(1) AND [t].[Other]=(2)".PadRight(length, ' ');

        var advice = KeyLookupWarning(lookup, statementMs: null).Message;
        Assert.Equal(cut, advice.Contains("The predicate is cut here", StringComparison.Ordinal));
    }

    [Fact]
    public void Rule10_ACheapRareLookup_IsInfo_NotCritical()
    {
        // Twelve lookups that took no measurable time in a one-second statement.
        var warning = KeyLookupWarning(Lookup(actual: true, executions: 12, ownMs: 0), statementMs: 1_000);

        Assert.Equal(PlanWarningSeverity.Info, warning.Severity);
    }

    [Fact]
    public void Rule10_ADominantLookup_IsCritical()
    {
        // A quarter of a million lookups taking 60 percent of the statement.
        var warning = KeyLookupWarning(Lookup(actual: true, executions: 250_000, ownMs: 600), statementMs: 1_000);

        Assert.Equal(PlanWarningSeverity.Critical, warning.Severity);
    }

    [Theory]
    [InlineData(0, PlanWarningSeverity.Info)]
    [InlineData(99, PlanWarningSeverity.Info)]
    [InlineData(100, PlanWarningSeverity.Warning)]
    [InlineData(499, PlanWarningSeverity.Warning)]
    [InlineData(500, PlanWarningSeverity.Critical)]
    public void Rule10_AnActualLookup_IsGradedOnItsShareOfStatementTime(long ownMs, PlanWarningSeverity expected)
    {
        var warning = KeyLookupWarning(Lookup(actual: true, executions: 5_000, ownMs: ownMs), statementMs: 1_000);

        Assert.Equal(expected, warning.Severity);
    }

    [Fact]
    public void Rule10_AnActualLookup_StatesItsTimeShareInTheMessage()
    {
        var warning = KeyLookupWarning(Lookup(actual: true, executions: 5_000, ownMs: 100), statementMs: 1_000);

        Assert.Contains("Operator time: 100ms (10% of statement) over 5,000 lookups.", warning.Message);
    }

    [Theory]
    [InlineData(12, PlanWarningSeverity.Info)]
    [InlineData(999, PlanWarningSeverity.Info)]
    [InlineData(1_000, PlanWarningSeverity.Warning)]
    [InlineData(5_000_000, PlanWarningSeverity.Warning)]
    public void Rule10_WithoutStatementTime_ExecutionsGradeIt_NeverCritical(long executions, PlanWarningSeverity expected)
    {
        var warning = KeyLookupWarning(Lookup(actual: true, executions: executions, ownMs: 0), statementMs: null);

        Assert.Equal(expected, warning.Severity);
        Assert.Contains($"Lookups performed: {executions:N0}. The plan recorded no statement time to grade them against.", warning.Message);
    }

    [Theory]
    [InlineData(5, PlanWarningSeverity.Info)]
    [InlineData(24, PlanWarningSeverity.Info)]
    [InlineData(25, PlanWarningSeverity.Warning)]
    [InlineData(90, PlanWarningSeverity.Warning)]
    public void Rule10_AnEstimatedLookup_IsGradedOnItsCostShare_NeverCritical(int costPercent, PlanWarningSeverity expected)
    {
        var warning = KeyLookupWarning(Lookup(actual: false, costPercent: costPercent), statementMs: null);

        Assert.Equal(expected, warning.Severity);
        // The operator already shows its cost percentage, so the message carries no cost line.
        Assert.DoesNotContain("Operator time:", warning.Message);
        Assert.DoesNotContain("Lookups performed:", warning.Message);
    }

    [Fact]
    public void Rule10_ASeverityOverride_StillWins_EitherWay()
    {
        var up = new AnalyzerConfig { Rules = new RulesConfig { SeverityOverrides = new() { [10] = "Critical" } } };
        var down = new AnalyzerConfig { Rules = new RulesConfig { SeverityOverrides = new() { [10] = "Info" } } };

        Assert.Equal(PlanWarningSeverity.Critical, KeyLookupWarning(Lookup(actual: true, executions: 12, ownMs: 0), statementMs: 1_000, up).Severity);
        Assert.Equal(PlanWarningSeverity.Info, KeyLookupWarning(Lookup(actual: true, executions: 250_000, ownMs: 600), statementMs: 1_000, down).Severity);
    }
}
