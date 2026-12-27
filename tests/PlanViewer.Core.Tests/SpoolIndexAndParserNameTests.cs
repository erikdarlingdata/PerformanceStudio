using System.Linq;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #833: the index suggested for an Eager Index Spool must be a statement that runs, a descending
/// sort column reads as DESC in every spelling of the showplan boolean, an adaptive join reports the
/// join it ran, and a global temp table keeps its whole name.
/// </summary>
public class SpoolIndexAndParserNameTests
{
    // ---------------------------------------------------------------
    // Plan XML pieces
    // ---------------------------------------------------------------

    private static string Col(string column, string table = "t", string schema = "dbo") =>
        $"<ColumnReference Database=\"[db]\" Schema=\"[{schema}]\" Table=\"[{table}]\" Column=\"{column}\" />";

    private const string Expr = "<ColumnReference Column=\"Expr1003\" />";

    private static string RelOp(int nodeId, string physical, string logical, string output, string body) =>
        $"<RelOp NodeId=\"{nodeId}\" PhysicalOp=\"{physical}\" LogicalOp=\"{logical}\">" +
        $"<OutputList>{output}</OutputList>{body}</RelOp>";

    private static string Scan(int nodeId, string table = "t", string schema = "dbo") =>
        RelOp(nodeId, "Table Scan", "Table Scan", "",
            $"<TableScan><Object Database=\"[db]\" Schema=\"[{schema}]\" Table=\"[{table}]\" /></TableScan>");

    private static string Seek(string element, string column) =>
        $"<{element}><RangeColumns>{column}</RangeColumns></{element}>";

    private static string Spool(string seekKeys, string output, string child) =>
        RelOp(1, "Index Spool", "Eager Spool", output,
            $"<Spool><SeekPredicateNew><SeekKeys>{seekKeys}</SeekKeys></SeekPredicateNew>{child}</Spool>");

    private static PlanStatement Parse(string relOp, string queryPlanStart = "")
    {
        var xml = "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.5\">" +
            "<BatchSequence><Batch><Statements><StmtSimple StatementText=\"SELECT 1\">" +
            $"<QueryPlan>{queryPlanStart}{relOp}</QueryPlan>" +
            "</StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";
        var plan = ShowPlanParser.Parse(xml);
        PlanAnalyzer.Analyze(plan);
        return plan.Batches.Single().Statements.Single();
    }

    private static PlanNode Node(PlanStatement stmt, int nodeId) =>
        PlanTestHelper.FindNode(stmt.RootNode!, nodeId)!;

    private static string? Suggestion(string spool) => Node(Parse(spool), 1).SuggestedIndex;

    // ---------------------------------------------------------------
    // The suggested index
    // ---------------------------------------------------------------

    [Fact]
    public void RangeSeek_ListsTheKeyColumnOnce_AfterTheEqualityColumns()
    {
        var spool = Spool(
            Seek("Prefix", Col("b")) + Seek("StartRange", Col("a")) + Seek("EndRange", Col("a")),
            Col("a") + Col("b") + Col("c"),
            Scan(2));

        Assert.Equal("CREATE INDEX [b_a] ON [db].[dbo].[t] ([b], [a]) INCLUDE ([c]);", Suggestion(spool));
    }

    [Fact]
    public void EqualityColumnOfALaterSeekKey_StillComesFirst()
    {
        var spool = Spool(
            Seek("StartRange", Col("a")) + "</SeekKeys><SeekKeys>" + Seek("Prefix", Col("b")),
            "",
            Scan(2));

        Assert.Equal("CREATE INDEX [b_a] ON [db].[dbo].[t] ([b], [a]);", Suggestion(spool));
    }

    [Fact]
    public void EveryName_IsBracketed_WithClosingBracketsDoubled()
    {
        var spool = Spool(
            Seek("Prefix", Col("Order Date", "Order", "my schema")),
            Col("a]b", "Order", "my schema"),
            Scan(2, "Order", "my schema"));

        Assert.Equal(
            "CREATE INDEX [Order Date] ON [db].[my schema].[Order] ([Order Date]) INCLUDE ([a]]b]);",
            Suggestion(spool));
    }

    // Known gap: the columns that the expression is computed from are not in the spool's OutputList,
    // so they are not in INCLUDE and the suggested index may not cover the query.
    [Fact]
    public void ComputeScalarUnderTheSpool_ItsExpressionIsNotIncluded()
    {
        var spool = Spool(
            Seek("Prefix", Col("a")),
            Col("b") + Expr,
            RelOp(2, "Compute Scalar", "Compute Scalar", "", $"<ComputeScalar>{Scan(3)}</ComputeScalar>"));

        Assert.Equal("CREATE INDEX [a] ON [db].[dbo].[t] ([a]) INCLUDE ([b]);", Suggestion(spool));
    }

    [Fact]
    public void LookupOnTheSameTable_IsStillOneTable()
    {
        var seek = RelOp(3, "Index Seek", "Index Seek", "",
            "<IndexScan Ordered=\"1\"><Object Database=\"[db]\" Schema=\"[dbo]\" Table=\"[t]\" Index=\"[w]\" " +
            "IndexKind=\"NonClustered\" /></IndexScan>");
        var lookup = RelOp(4, "Clustered Index Seek", "Clustered Index Seek", "",
            "<IndexScan Lookup=\"1\" Ordered=\"1\"><Object Database=\"[db]\" Schema=\"[dbo]\" Table=\"[t]\" " +
            "Index=\"[pk]\" TableReferenceId=\"-1\" IndexKind=\"Clustered\" /></IndexScan>");
        var spool = Spool(
            Seek("Prefix", Col("a")),
            Col("b"),
            RelOp(2, "Nested Loops", "Inner Join", "", $"<NestedLoops Optimized=\"0\">{seek}{lookup}</NestedLoops>"));

        Assert.Equal("CREATE INDEX [a] ON [db].[dbo].[t] ([a]) INCLUDE ([b]);", Suggestion(spool));
    }

    [Fact]
    public void SpoolOverAJoin_SuggestsNothing()
    {
        var spool = Spool(
            Seek("Prefix", Col("a")),
            Col("b", "u"),
            RelOp(2, "Nested Loops", "Inner Join", "", $"<NestedLoops>{Scan(3)}{Scan(4, "u")}</NestedLoops>"));

        Assert.Null(Suggestion(spool));
    }

    [Fact]
    public void SpoolOverAJoinWithATableFunction_SuggestsNothing()
    {
        var function = RelOp(4, "Table-valued function", "Table-valued function", "",
            "<TableValuedFunction><Object Database=\"[db]\" Schema=\"[dbo]\" Table=\"[f]\" /></TableValuedFunction>");
        var spool = Spool(
            Seek("Prefix", Col("a")),
            "",
            RelOp(2, "Nested Loops", "Inner Join", "", $"<NestedLoops>{Scan(3)}{function}</NestedLoops>"));

        Assert.Null(Suggestion(spool));
    }

    [Theory]
    [InlineData("@t", "")]
    [InlineData("sysschobjs", "sys")]
    public void TableThatCannotTakeAnIndex_SuggestsNothing(string table, string schema)
    {
        var spool = Spool(Seek("Prefix", Col("a", table, schema)), "", Scan(2, table, schema));

        Assert.Null(Suggestion(spool));
    }

    [Fact]
    public void ATableWhoseNameStartsWithAtSign_IsSuggestedAnIndex()
    {
        var spool = Spool(Seek("Prefix", Col("a", "@t")), "", Scan(2, "@t"));

        Assert.Contains("[dbo].[@t]", Suggestion(spool));
    }

    [Fact]
    public void SeekOnAnExpression_SuggestsNothing()
    {
        var spool = Spool(Seek("Prefix", Expr), Col("a"), Scan(2));

        Assert.Null(Suggestion(spool));
    }

    // SQL Server ignores the schema name on a temp table, so this statement runs in the session that
    // owns the table, also in the same batch as its CREATE TABLE (checked on SQL Server 2016 and 2022).
    [Fact]
    public void TempTable_IsNamedAsTheQueryNamesIt()
    {
        var internalName = "#orders".PadRight(116, '_') + "000000000005";
        var spool = Spool(Seek("Prefix", Col("a", internalName)), "", Scan(2, internalName));

        Assert.Equal("CREATE INDEX [a] ON [dbo].[#orders] ([a]);", Suggestion(spool));
    }

    [Fact]
    public void CapturedEagerIndexSpool_SuggestsABracketedIndex()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("eager_index_spool_plan.sqlplan");
        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Eager Index Spool"));

        Assert.EndsWith("CREATE INDEX [UserId] ON [StackOverflow2013].[dbo].[Badges] ([UserId]) INCLUDE ([Name]);", warning.Message);
    }

    // ---------------------------------------------------------------
    // Sort direction
    // ---------------------------------------------------------------

    [Theory]
    [InlineData("0", "DESC")]
    [InlineData("false", "DESC")]
    [InlineData("False", "DESC")]
    [InlineData("1", "ASC")]
    [InlineData("true", "ASC")]
    public void SortColumn_ReadsEverySpellingOfTheBoolean(string ascending, string direction)
    {
        var sort = RelOp(1, "Sort", "Sort", "",
            $"<Sort><OrderBy><OrderByColumn Ascending=\"{ascending}\">{Col("a")}</OrderByColumn></OrderBy>{Scan(2)}</Sort>");

        Assert.Equal($"t.a {direction}", Node(Parse(sort), 1).OrderBy);
    }

    // ---------------------------------------------------------------
    // Adaptive join
    // ---------------------------------------------------------------

    private static string AdaptiveJoin(string threads) =>
        "<RelOp NodeId=\"1\" PhysicalOp=\"Adaptive Join\" LogicalOp=\"Inner Join\" IsAdaptive=\"1\">" +
        $"<OutputList /><RunTimeInformation>{threads}</RunTimeInformation>" +
        $"<AdaptiveJoin>{Scan(2)}{Scan(3, "u")}</AdaptiveJoin></RelOp>";

    private static string Thread(int thread, int executions, string joinType) =>
        $"<RunTimeCountersPerThread Thread=\"{thread}\" ActualRows=\"0\" ActualExecutions=\"{executions}\" ActualJoinType=\"{joinType}\" />";

    [Fact]
    public void ActualJoinType_ComesFromAThreadThatRan()
    {
        var join = AdaptiveJoin(Thread(0, 0, "Nested Loops") + Thread(1, 1, "Hash Match"));

        Assert.Equal("Hash Match", Node(Parse(join), 1).ActualJoinType);
    }

    [Theory]
    [InlineData("Hash Match", "Nested Loops")]
    [InlineData("Nested Loops", "Hash Match")]
    public void ActualJoinType_WhenThreadsThatRanDisagree_IsTheFirstThreads(string first, string second)
    {
        var join = AdaptiveJoin(Thread(1, 1, first) + Thread(2, 1, second));

        Assert.Equal(first, Node(Parse(join), 1).ActualJoinType);
    }

    [Fact]
    public void CapturedAdaptiveJoin_ReportsNestedLoops()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("adaptive_join_nested_loops_plan.sqlplan");
        var root = PlanTestHelper.FirstStatement(plan).RootNode!;

        Assert.Equal("Nested Loops", FindAdaptive(root)!.ActualJoinType);
    }

    private static PlanNode? FindAdaptive(PlanNode node) =>
        node.IsAdaptive ? node : node.Children.Select(FindAdaptive).FirstOrDefault(found => found != null);

    [Fact]
    public void MemoryGrantAdvice_SaysTheAdaptiveJoinRanAsNestedLoops()
    {
        var stmt = Parse(
            AdaptiveJoin(Thread(0, 1, "Nested Loops")),
            "<MemoryGrantInfo GrantedMemory=\"2097152\" MaxUsedMemory=\"0\" />");

        var warning = Assert.Single(stmt.PlanWarnings, w => w.WarningType == "Excessive Memory Grant");
        Assert.Contains("executed as a Nested Loop", warning.Message);
    }

    // ---------------------------------------------------------------
    // Global temp table names
    // ---------------------------------------------------------------

    [Theory]
    [InlineData("##orders_20240101")]
    [InlineData("##load_cafebabe")]
    public void GlobalTempTableName_IsNotCut(string name)
    {
        Assert.Equal(name, ShowPlanParser.CleanTempTableName(name));
        Assert.Equal($"dbo.{name}", Node(Parse(Scan(1, name)), 1).ObjectName);
    }
}
