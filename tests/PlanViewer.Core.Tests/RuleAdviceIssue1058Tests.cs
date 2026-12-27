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
    [InlineData("not_in_two_ranges")] // (NULL, 1) and (NULL, 2) on an index of two columns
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
        Assert.DoesNotContain("making it NOT NULL", message); // false when the outer column is nullable, or under an outer join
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
    [InlineData("CONVERT_IMPLICIT(int,[db].[dbo].[t].[a],0)=[@p]", "'01'")]
    [InlineData("CONVERT_IMPLICIT(decimal(9,2),[db].[dbo].[t].[a],0)=[@p]", "'01'")]
    [InlineData("CONVERT_IMPLICIT(datetime2(7),[db].[dbo].[t].[a],0)=[@p]", "'2024-01-01'")]
    [InlineData("CONVERT_IMPLICIT(nvarchar(20),[db].[dbo].[t].[a],0)=[@p]", null)]
    [InlineData("CONVERT_IMPLICIT(nvarchar(20),[db].[dbo].[t].[a],0)=[@p] AND [db].[dbo].[t].[b]=CONVERT_IMPLICIT(int,[@q],0)", null)]
    public void ConvertedColumn_ComparedAsANumberOrDate_WarnsAboutOtherSpellings(string predicate, string? spelling)
    {
        var finding = Finding(Scan(predicate), "Non-SARGable Predicate");

        Assert.NotNull(finding);
        AssertSpelling(spelling, finding.Message);

        // The same conversion as the plan's own warning (rule 29).
        var scan = Scan(null);
        scan.Warnings.Add(new PlanWarning { WarningType = "Implicit Conversion", Message = "Seek Plan: " + predicate });
        AssertSpelling(spelling, Finding(scan, "Implicit Conversion")!.Message);
    }

    [Theory]
    [InlineData("convert_text_and_other_column_estimated", null)]
    [InlineData("convert_text_to_date_estimated", "'2024-01-01'")]
    public void ConvertedColumn_InACapturedPlan_WarnsAboutItsOwnConversion(string fixture, string? spelling) =>
        AssertSpelling(spelling, Message(fixture, "Non-SARGable Predicate")!);

    private static void AssertSpelling(string? expected, string message)
    {
        Assert.Equal(expected == "'01'", message.Contains("'01'"));
        Assert.Equal(expected == "'2024-01-01'", message.Contains("'2024-01-01'"));
    }

    // ---- rule 24 ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("top_rare_match", "499,961")]
    [InlineData("top_no_match_estimated", "500,000")]
    [InlineData("top_twenty_of_fifty_estimated", "200,088")]
    [InlineData("top_twenty_of_fifty_estimated_2025", "200,166")]
    [InlineData("top_twenty_partitioned_estimated", "200,3")]
    [InlineData("top_twenty_partitioned_estimated_2025", "200,000")]
    public void Top_OverOrderedScanThatReadsFar_Warns(string fixture, string rowsRead) =>
        Assert.Contains(rowsRead, Message(fixture, TopScan));

    [Theory]
    [InlineData("top_common_match")]
    [InlineData("top_common_match_estimated")]
    public void Top_OverOrderedScanThatStopsEarly_DoesNotWarn(string fixture) =>
        Assert.Null(Message(fixture, TopScan));

    [Theory]
    [InlineData(500_000, 5, false)] // stops after 5 rows every time, however often it repeats
    [InlineData(0, 5, false)]       // a table variable records 0 rows before compatibility level 150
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

        var finding = Finding(top, TopScan, statementMs: 100);
        Assert.Equal(expected, finding != null);
        Assert.True(finding == null || finding.Message.Contains("in total"));
    }

    [Theory]
    [InlineData("[db].[dbo].[t].[a]=(1)", "[a]")]
    [InlineData("[@p]=[db].[dbo].[t].[a] as [x].[a] AND [db].[dbo].[t].[b] as [x].[b]=(2) AND [db].[dbo].[t].[c] as [x].[c]>(3)", "[a], [b]")]
    [InlineData("[db].[dbo].[t].[a]>(1)", null)]
    [InlineData("[db].[dbo].[t].[a]=(1) OR [db].[dbo].[t].[a]=(2)", null)]
    [InlineData("([db].[dbo].[t].[a]=(1) OR [db].[dbo].[t].[b]=(2)) AND [db].[dbo].[t].[c]=N'x AND [y]=1'", "[c]")]
    [InlineData("[db].[dbo].[t].[a]=[db].[dbo].[t].[b]", null)]
    [InlineData("[db].[dbo].[t].[a]%(10)=(1)", null)]
    [InlineData("[db].[dbo].[t].[a] like N'%x%'", null)]
    [InlineData("datepart(year,[db].[dbo].[t].[d])=(2024)", null)]
    [InlineData("[db].[dbo].[t].[a] IS NULL", "[a]")]
    [InlineData("abs([db].[dbo].[t].[a])=(1) AND [db].[dbo].[t].[b]=(2)", "[b]")]
    [InlineData("CASE WHEN [db].[dbo].[t].[a]=(1) AND [db].[dbo].[t].[b]=(2) AND [db].[dbo].[t].[c]=(3) THEN (1) ELSE (0) END=(1)", null)]
    public void Top_OverOrderedScan_NamesOnlyTheColumnsAnIndexCanSeekInOrder(string predicate, string? columns)
    {
        var message = TopOverScanMessage(predicate, ordered: true);

        Assert.Equal(columns != null, message.Contains("An index on"));
        if (columns != null)
            Assert.Contains($"An index on {columns}, followed", message);
    }

    [Theory]
    [InlineData("[db].[dbo].[t].[a]>(1)", true)]
    [InlineData("[db].[dbo].[t].[a]>=(1) AND [db].[dbo].[t].[a]<=(9)", true)]
    [InlineData("[db].[dbo].[t].[a] like N'a%'", true)]
    [InlineData("[db].[dbo].[t].[a] like [@p]", true)]
    [InlineData("[db].[dbo].[t].[a] IS NULL", true)]
    [InlineData("[db].[dbo].[t].[a]=(1) OR [db].[dbo].[t].[a]=(2)", true)] // IN (1, 2)
    [InlineData("([db].[dbo].[t].[a]=(1) OR [db].[dbo].[t].[b]=(2)) AND [db].[dbo].[t].[c]>(3)", true)]
    [InlineData("[db].[dbo].[t].[a]=[@p] OR [@p] IS NULL", false)]
    [InlineData("[db].[dbo].[t].[a]=(1) OR [db].[dbo].[t].[b]=(2)", false)]
    [InlineData("[db].[dbo].[t].[a]=(1) AND [db].[dbo].[t].[c]=(3) OR [db].[dbo].[t].[b]=(2)", false)]
    [InlineData("[db].[dbo].[t].[a]%(10)=(1)", false)]
    [InlineData("[db].[dbo].[t].[a]=[db].[dbo].[t].[b]", false)]
    [InlineData("[db].[dbo].[t].[a] like N'%x%'", false)]
    [InlineData("[db].[dbo].[t].[a] like N'_x%'", false)]
    public void Top_OverUnorderedScan_AsksForAnIndexOnlyWhenOneCanSeek(string predicate, bool expected) =>
        Assert.Equal(expected, TopOverScanMessage(predicate, ordered: false).Contains("An index on"));

    [Theory]
    [InlineData("[db].[dbo].[t].[a]>(1)", true)]
    [InlineData("abs([db].[dbo].[t].[a])=(1)", false)]
    [InlineData("CONVERT_IMPLICIT(int,[db].[dbo].[t].[a],0)=[@p]", false)]
    [InlineData("isnull([db].[dbo].[t].[a],(0))=(1)", false)]
    [InlineData("CASE WHEN [db].[dbo].[t].[a]=(1) AND [db].[dbo].[t].[b]=(2) AND [db].[dbo].[t].[c]=(3) THEN (1) ELSE (0) END=(1)", false)]
    [InlineData("[db].[dbo].[t].[a] like N'%x%'", false)]
    public void Top_OverColumnstoreScan_AsksForAnIndexOnlyWhenOneCanSeek(string predicate, bool expected) =>
        Assert.Equal(expected, TopOverScanMessage(predicate, ordered: false, columnstore: true).Contains("An index on"));

    [Fact]
    public void Top_OverAScanWithALongOrList_IsReadInOnePass()
    {
        var list = string.Join(" OR ", Enumerable.Range(0, 100_000).Select(i => $"[db].[dbo].[t].[a]=({i})"));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var message = TopOverScanMessage($"({list}) AND [db].[dbo].[t].[b]=(1)", ordered: true);

        Assert.Contains("An index on [b], followed", message);
        Assert.True(clock.Elapsed.TotalSeconds < 20, $"took {clock.Elapsed.TotalSeconds:F1} s");
    }

    [Theory]
    [InlineData(1_000, null)] // the whole index is under the rows floor, whatever the table holds
    [InlineData(50_000, "about 50,000 rows")]
    public void Top_OverAFilteredIndex_IsJudgedOnTheRowsOfTheIndex(double indexRows, string? rowsRead)
    {
        var scan = Scan("[db].[dbo].[t].[Code]=(7)");
        scan.PhysicalOp = scan.LogicalOp = "Index Scan";
        scan.Ordered = scan.FilteredIndex = scan.HasTableCardinality = true;
        scan.TableCardinality = 10_000_000;
        scan.EstimatedRowsRead = indexRows;
        scan.EstimateRows = 1;
        scan.EstimateIO = indexRows / 200 * 0.00074;
        scan.EstimateCPU = 0.0001581 + indexRows * 0.0000011;
        scan.EstimatedTotalSubtreeCost = scan.EstimateIO + scan.EstimateCPU;
        var top = new PlanNode { NodeId = 0, PhysicalOp = "Top", LogicalOp = "Top", Children = { scan } };
        scan.Parent = top;

        var finding = Finding(top, TopScan);
        Assert.Equal(rowsRead != null, finding != null);
        if (rowsRead != null)
            Assert.Contains(rowsRead, finding!.Message);
    }

    private static string TopOverScanMessage(string predicate, bool ordered, bool columnstore = false)
    {
        var scan = Scan(predicate);
        if (columnstore)
            scan.StorageType = "ColumnStore";
        scan.ObjectAlias = predicate.Contains("[x].") ? "x" : null;
        scan.Ordered = ordered;
        scan.HasActualStats = scan.HasActualRowsRead = true;
        scan.ActualExecutions = 1;
        scan.ActualRows = 1;
        scan.ActualRowsRead = 500_000;
        scan.ActualElapsedMs = 100;
        var top = new PlanNode { NodeId = 0, PhysicalOp = "Top", LogicalOp = "Top", Children = { scan } };
        scan.Parent = top;

        var finding = Finding(top, TopScan, statementMs: 100);
        Assert.NotNull(finding);
        return finding.Message;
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

    [Fact]
    public void BareScan_OfATableVariableWithoutACardinality_SaysTheRowsItRead()
    {
        // SELECT TOP (10000) Id FROM @t, a million rows, at compatibility level 140.
        var scan = Load("bare_top_table_variable").Batches.SelectMany(b => b.Statements).Last().RootNode!;
        while (scan.Children.Count > 0)
            scan = scan.Children[0];
        Assert.True(scan is { HasTableCardinality: true, TableCardinality: 0, ActualRowsRead: >= 10_000 and < 1_000_000 });

        var message = BareScanOf(tableRows: 0, rowsRead: 10_000);
        Assert.Contains("10,000 rows", message);
        Assert.DoesNotContain("full table", message);
    }

    [Theory]
    [InlineData(20_000, "20,000 of")]
    [InlineData(500_000, "reads the full table")]
    public void BareScan_WithACappedCost_IsJudgedOnTheRowsItReturns(double estimateRows, string expected)
    {
        var scan = Scan(null);
        scan.OutputColumns = "t.a";
        scan.CostCapped = true;
        scan.HasTableCardinality = true;
        scan.TableCardinality = 500_000;
        scan.EstimatedRowsRead = 500_000;
        scan.EstimateRows = estimateRows;

        Assert.Contains(expected, Finding(scan, BareScan)!.Message);
    }

    [Theory]
    [InlineData(20_000, "20,000 of")]
    [InlineData(100, null)]
    public void BareScan_WithACappedCostAndARowGoalInItsRowsRead_IsAPartialRead(double rows, string? expected)
    {
        // SQL Server 2025 writes the row goal into EstimatedRowsRead.
        var scan = Scan(null);
        scan.OutputColumns = "t.a";
        scan.CostCapped = scan.HasTableCardinality = true;
        scan.TableCardinality = 500_000;
        scan.EstimateRows = scan.EstimatedRowsRead = rows;

        var finding = Finding(scan, BareScan);
        Assert.Equal(expected != null, finding != null);
        if (expected != null)
            Assert.Contains(expected, finding!.Message);
    }

    [Theory]
    [InlineData(480_000, true)] // the cardinality is from compile time, and a little stale
    [InlineData(300_000, false)]
    public void BareScan_AllowsForAStaleCardinality(long rowsRead, bool full)
        => Assert.Equal(full, BareScanOf(500_000, rowsRead).Contains("full table"));

    private static string BareScanOf(double tableRows, long rowsRead)
    {
        var scan = Scan(null);
        scan.OutputColumns = "t.a";
        scan.HasActualStats = true;
        scan.HasActualRowsRead = true;
        scan.HasTableCardinality = true;
        scan.TableCardinality = tableRows;
        scan.ActualExecutions = 1;
        scan.ActualRows = scan.ActualRowsRead = rowsRead;
        scan.ActualElapsedMs = 100;
        var finding = Finding(scan, BareScan, statementMs: 100);

        Assert.NotNull(finding);
        return finding.Message;
    }
}
