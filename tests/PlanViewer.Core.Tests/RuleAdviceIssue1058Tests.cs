using System.Linq;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Rules 12, 24, 28 and 34 on plans captured from SQL Server 2022 (#1058). dbo.OuterRows and
/// dbo.InnerRows have 50,000 rows, and dbo.Orders has 500,000, clustered on OrderId.
/// </summary>
public class RuleAdviceIssue1058Tests
{
    private const string NotIn = "NOT IN with Nullable Column";
    private const string TopScan = "Top Above Scan";
    private const string BareScan = "Bare Scan";

    private static ParsedPlan Load(string name) => PlanTestHelper.LoadAndAnalyze($"Issue1058/{name}.sqlplan");

    private static string? Message(string name, string type) =>
        PlanTestHelper.WarningsOfType(Load(name), type).SingleOrDefault()?.Message;

    private static PlanWarning? Finding(PlanNode root, string type, long statementMs = 0)
    {
        var stmt = new PlanStatement { RootNode = root };
        if (statementMs > 0)
            stmt.QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = statementMs };
        var plan = new ParsedPlan { Batches = [new PlanBatch { Statements = [stmt] }] };
        PlanAnalyzer.Analyze(plan);
        return PlanTestHelper.WarningsOfType(plan, type).SingleOrDefault();
    }

    // ---- rule 28 ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("not_in_not_null_outer")]
    [InlineData("not_in_seek_to_null")]
    [InlineData("not_in_expression")]
    [InlineData("not_in_with_filter")]
    [InlineData("not_in_parallel")]
    [InlineData("not_in_left_join")]
    [InlineData("not_in_table_variable")]
    public void NotIn_WithNotNullOuterKey_IsFoundByTheNullTestBelowTheSpool(string fixture) =>
        Assert.NotNull(Message(fixture, NotIn));

    [Theory]
    [InlineData("not_exists")]
    // NOT IN (1, 2, 3) AND NOT EXISTS (... WHERE i.KeyNull IS NULL)
    [InlineData("not_exists_is_null_filter")]
    // NOT IN (SELECT i.KeyNN + 25000 ...) AND NOT EXISTS (... WHERE i.KeyNull IS NULL)
    [InlineData("not_in_and_not_exists_on_other_column")]
    public void NotExists_IsNotReportedAsNotIn(string fixture) => Assert.Null(Message(fixture, NotIn));

    [Fact]
    public void NotIn_SaysThatTheRewritesCanChangeTheResult()
    {
        var message = Message("not_in_not_null_outer", NotIn);

        Assert.NotNull(message);
        Assert.Contains("49,999", message);
        Assert.Contains("NOT EXISTS", message);
        Assert.Contains("IS NOT NULL", message);
        Assert.Contains("can change the result", message);
    }

    // ---- rule 12 ---------------------------------------------------------------------------------

    private static PlanNode Scan(string? predicate) => new()
    {
        NodeId = 1, PhysicalOp = "Clustered Index Scan", LogicalOp = "Clustered Index Scan",
        SchemaName = "dbo", ObjectName = "dbo.t", Predicate = predicate
    };

    [Fact]
    public void FunctionOnColumn_AdviceKeepsTheSameRows()
    {
        var finding = Finding(Scan("abs([db].[dbo].[t].[a])=[@p]"), "Non-SARGable Predicate");

        Assert.NotNull(finding);
        Assert.DoesNotContain("to the parameter instead", finding.Message);
        Assert.Contains("same rows", finding.Message);
        Assert.Contains("computed column", finding.Message);
    }

    [Theory]
    [InlineData("CONVERT_IMPLICIT(int,[db].[dbo].[t].[a],0)=[@p]", true)]
    [InlineData("CONVERT_IMPLICIT(nvarchar(20),[db].[dbo].[t].[a],0)=[@p]", false)]
    public void ConvertedColumn_ComparedAsANumber_WarnsAboutOtherSpellings(string predicate, bool expected)
    {
        var finding = Finding(Scan(predicate), "Non-SARGable Predicate");

        Assert.NotNull(finding);
        Assert.Equal(expected, finding.Message.Contains("'01'"));
    }

    // ---- rule 24 ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("top_rare_match", "499,961")]
    [InlineData("top_no_match_estimated", "500,000")]
    [InlineData("top_twenty_of_fifty_estimated", "200,088")]
    public void Top_OverOrderedScanThatReadsFar_Warns(string fixture, string rowsRead) =>
        Assert.Contains(rowsRead, Message(fixture, TopScan));

    [Theory]
    [InlineData("top_common_match")]
    [InlineData("top_common_match_estimated")]
    public void Top_OverOrderedScanThatStopsEarly_DoesNotWarn(string fixture) =>
        Assert.Null(Message(fixture, TopScan));

    [Theory]
    [InlineData(500_000, 5, false)] // stops after 5 rows every time, however often it repeats
    [InlineData(10, 10, true)]      // reads the whole small table every time
    public void Top_OnARepeatedOrderedScan_IsJudgedPerExecution(long tableRows, long readPerExecution, bool expected)
    {
        const long executions = 10_000;
        var scan = Scan("[db].[dbo].[t].[a]=(1)");
        scan.Ordered = true;
        scan.HasActualStats = true;
        scan.HasActualRowsRead = true;
        scan.HasTableCardinality = true;
        scan.TableCardinality = tableRows;
        scan.ActualExecutions = executions;
        scan.ActualRows = executions;
        scan.ActualRowsRead = readPerExecution * executions;
        scan.ActualElapsedMs = 100;
        var top = new PlanNode { NodeId = 0, PhysicalOp = "Top", LogicalOp = "Top", Children = { scan } };
        scan.Parent = top;

        Assert.Equal(expected, Finding(top, TopScan, statementMs: 100) != null);
    }

    // ---- rule 34 ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("bare_full")]
    [InlineData("bare_full_parallel")]
    public void BareScan_ThatReadsEveryRow_SaysTheFullTable(string fixture) =>
        Assert.Contains("full table", Message(fixture, BareScan));

    [Theory]
    [InlineData("bare_top", "10,000 of")]
    [InlineData("bare_top_estimated", "10,000 of")]
    [InlineData("bare_top_most_of_table_estimated", "400,000 of")]
    [InlineData("bare_top_repeated", "20,000 of")]
    [InlineData("bare_one_partition", "100,000 of")]
    [InlineData("bare_one_partition_estimated", "125,001 of")]
    public void BareScan_ThatReadsPartOfTheTable_SaysHowMuch(string fixture, string rowsRead)
    {
        var message = Message(fixture, BareScan);

        Assert.NotNull(message);
        Assert.Contains(rowsRead, message);
        Assert.Contains("500,000", message);
        Assert.DoesNotContain("full table", message);
    }

    [Theory]
    [InlineData(480_000, true)] // the cardinality is from compile time, and a little stale
    [InlineData(300_000, false)]
    public void BareScan_AllowsForAStaleCardinality(long rowsRead, bool full)
    {
        var scan = Scan(null);
        scan.OutputColumns = "t.a";
        scan.HasActualStats = true;
        scan.HasActualRowsRead = true;
        scan.HasTableCardinality = true;
        scan.TableCardinality = 500_000;
        scan.ActualExecutions = 1;
        scan.ActualRows = scan.ActualRowsRead = rowsRead;
        scan.ActualElapsedMs = 100;
        var finding = Finding(scan, BareScan, statementMs: 100);

        Assert.NotNull(finding);
        Assert.Equal(full, finding.Message.Contains("full table"));
    }
}
