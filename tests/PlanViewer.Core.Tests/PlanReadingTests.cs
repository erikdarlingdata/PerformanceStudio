using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1006. The fixtures are under Plans/Parser and were captured on SQL Server 2022, except the two
/// forms it does not write (the 2005 SeekPredicate and StmtReceive), which are cut from its plans.
/// </summary>
public class PlanReadingTests
{
    [Fact]
    public void ATempTableNamedWithADateKeepsItsName()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("Parser/temp_table_dated_name_plan.sqlplan");
        var stmt = PlanTestHelper.FirstStatement(plan);
        var scan = PlanTestHelper.FindNode(stmt.RootNode!, 0)!;

        // The Object carries the name as typed, the statistic carries the 128-character internal one.
        Assert.Equal("dbo.#h2_orders_20240101", scan.ObjectName);
        Assert.Equal("#h2_orders_20240101", Assert.Single(stmt.StatsUsage).TableName);
    }

    [Theory]
    [InlineData("seek_is_not_null_plan", "h2_seek.col IS NOT NULL")]
    [InlineData("seek_equality_and_is_not_null_plan", "h2_seek.b = (5), h2_seek.col IS NOT NULL")]
    [InlineData("seek_predicate_2005_form_plan", "h2_seek.b = (5), h2_seek.col > (10), h2_seek.col <= (5000)")]
    public void ASeekShowsItsWholeSeekPredicate(string planName, string expected)
    {
        var plan = PlanTestHelper.LoadAndAnalyze($"Parser/{planName}.sqlplan");
        var seek = PlanTestHelper.FindNode(PlanTestHelper.FirstStatement(plan).RootNode!, 0)!;

        Assert.Equal(expected, seek.SeekPredicates);
    }

    [Fact]
    public void TheUnmatchedIndexWarningNamesTheFilteredIndex()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("Parser/unmatched_filtered_index_plan.sqlplan");

        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Unmatched Indexes"));
        Assert.Equal(
            "Indexes could not be matched due to parameterization: TestDb.dbo.h2_seek.h2_ix_seek_filtered",
            warning.Message);
    }

    [Fact]
    public void ASingleRowInsertCountsItsNonclusteredIndexes()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("Parser/insert_values_nc_indexes_plan.sqlplan");
        var insert = PlanTestHelper.FindNode(PlanTestHelper.FirstStatement(plan).RootNode!, 0)!;

        Assert.Equal(2, insert.NonClusteredIndexCount);
        Assert.Equal(["h2_ix_ins_a", "h2_ix_ins_b"], insert.NonClusteredIndexNames);
    }

    [Fact]
    public void AColumnstoreScanReadsItsSegmentCounts()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("Parser/columnstore_segments_plan.sqlplan");
        var scan = PlanTestHelper.FindNode(PlanTestHelper.FirstStatement(plan).RootNode!, 3)!;

        Assert.Equal(1, scan.ActualSegmentReads);
        Assert.Equal(2, scan.ActualSegmentSkips);
    }

    [Fact]
    public void ThePropertiesPanelShowsTheSegmentCounts() => HeadlessUi.Run(() =>
    {
        var xml = File.ReadAllText(PlanPath("columnstore_segments_plan.sqlplan"))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        var viewer = new PlanViewerControl();
        Assert.True(viewer.LoadPlan(xml, "plan"), viewer.LastLoadError);
        var window = new Window { Content = viewer, Width = 1400, Height = 900 };
        window.Show();
        try
        {
            viewer.NavigateToNode(3);
            for (var i = 0; i < 3; i++)
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }

            var texts = viewer.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();

            Assert.Contains("Segment Reads", texts);
            Assert.Contains("Segment Skips", texts);
            Assert.Equal("1", texts[texts.IndexOf("Segment Reads") + 1]);
            Assert.Equal("2", texts[texts.IndexOf("Segment Skips") + 1]);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void EveryOperationOfAReceiveIsReadWithItsOperatorsCostsAndWarnings()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("Parser/receive_plan.sqlplan");
        var statements = plan.Batches.SelectMany(b => b.Statements).ToList();

        Assert.Equal(2, statements.Count);
        Assert.All(statements, s =>
        {
            Assert.True(s.HasQueryPlan);
            Assert.Equal("RECEIVE TOP (1) * FROM dbo.h2_queue", s.StatementText);
            Assert.Equal("RECEIVE MSG", s.StatementType);
            Assert.Equal(1, s.StatementEstRows);
        });

        // Each operation's statement carries the whole RECEIVE's cost, as a cursor's operations do, so
        // the 8 and 92 percent below are shares of one total, and a sum of StatementSubTreeCost over
        // statements counts the RECEIVE twice.
        var select = statements[0].RootNode!.Children.Single();
        Assert.Equal("Clustered Index Seek", select.PhysicalOp);
        Assert.Equal(8, select.CostPercent);
        Assert.Contains(statements[0].PlanWarnings, w => w.Message.Contains("CONVERT_IMPLICIT", StringComparison.Ordinal));

        var update = statements[1].RootNode!.Children.Single();
        Assert.Equal("Clustered Index Delete", update.PhysicalOp);
        Assert.Equal(92, update.CostPercent);
        Assert.Equal("Clustered Index Seek", Assert.Single(update.Children).PhysicalOp);
        Assert.Contains(update.Warnings, w => w.WarningType == "No Join Predicate");
    }

    [Fact]
    public async Task ThePreflightCountsAReceiveOperationAsItCountsACursorOperation()
    {
        await using var stream = File.OpenRead(PlanPath("receive_plan.sqlplan"));

        var preflight = await PlanXmlPreflight.ValidateAsync(stream, TestContext.Current.CancellationToken);

        // The StmtReceive and its two operations.
        Assert.Equal(3, preflight.StatementCount);
    }

    [Fact]
    public void AFunctionCalledByAReceiveOperationKeepsItsStatements()
    {
        var doc = XDocument.Load(PlanPath("receive_plan.sqlplan"));
        var ns = doc.Root!.Name.Namespace;
        doc.Descendants(ns + "Operation").First().Add(
            new XElement(ns + "UDF",
                new XAttribute("ProcName", "dbo.h2_function"),
                new XElement(ns + "Statements",
                    new XElement(ns + "StmtSimple",
                        new XAttribute("StatementText", "RETURN (1)"),
                        new XAttribute("StatementType", "RETURN")))));

        var statements = ShowPlanParser.Parse(doc.ToString()).Batches.SelectMany(b => b.Statements).ToList();

        Assert.Equal(2, statements.Count);
        var function = Assert.Single(statements[0].UdfPlans);
        Assert.Equal("dbo.h2_function", function.ProcName);
        Assert.Equal("RETURN (1)", Assert.Single(function.Statements).StatementText);
        Assert.Empty(statements[1].UdfPlans);
    }

    [Theory]
    [InlineData("no ReceivePlan")]
    [InlineData("an empty ReceivePlan")]
    [InlineData("an operation with no QueryPlan")]
    [InlineData("a QueryPlan with no RelOp")]
    public void AReceiveWithNothingReadableStillShowsItsStatement(string form)
    {
        var doc = XDocument.Load(PlanPath("receive_plan.sqlplan"));
        var ns = doc.Root!.Name.Namespace;
        var receivePlan = doc.Descendants(ns + "ReceivePlan").Single();
        switch (form)
        {
            case "no ReceivePlan":
                receivePlan.Remove();
                break;
            case "an empty ReceivePlan":
                receivePlan.RemoveNodes();
                break;
            case "an operation with no QueryPlan":
                receivePlan.Elements(ns + "Operation").Elements(ns + "QueryPlan").Remove();
                break;
            default:
                receivePlan.Elements(ns + "Operation").Elements(ns + "QueryPlan").Elements(ns + "RelOp").Remove();
                break;
        }

        var plan = ShowPlanParser.Parse(doc.ToString());

        var statement = Assert.Single(plan.Batches.SelectMany(b => b.Statements));
        Assert.Equal("RECEIVE TOP (1) * FROM dbo.h2_queue", statement.StatementText);
        Assert.Equal("RECEIVE MSG", statement.StatementType);
        Assert.False(statement.HasQueryPlan);
        Assert.NotNull(statement.RootNode);
    }

    private static string PlanPath(string name) => Path.Combine(AppContext.BaseDirectory, "Plans", "Parser", name);
}
