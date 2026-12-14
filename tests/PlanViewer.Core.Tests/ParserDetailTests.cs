using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using PlanViewer.Web;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Small display details of the parsed plan: an operator's memory grant figures across its threads,
/// which warning types count as a spill in the viewers, and node positions in the plan diagram.
/// (The Wait warning's unit is pinned in MemoryGrantWaitUnitTests, beside the capture it comes from.)
/// </summary>
public class ParserDetailTests
{
    // ---------------------------------------------------------------
    // Operator memory grant: the sum across threads
    // ---------------------------------------------------------------

    private static PlanNode FindNode(string fixture, int nodeId)
    {
        var plan = PlanTestHelper.LoadAndAnalyze(fixture);
        foreach (var stmt in PlanStatements.EnumerateAll(plan))
        {
            var found = Find(stmt.RootNode, nodeId);
            if (found != null) return found;
        }
        throw new InvalidOperationException($"{fixture} has no node {nodeId}");
    }

    private static PlanNode? Find(PlanNode? node, int nodeId)
    {
        if (node == null) return null;
        if (node.NodeId == nodeId) return node;
        foreach (var child in node.Children)
        {
            var found = Find(child, nodeId);
            if (found != null) return found;
        }
        return null;
    }

    /// <summary>
    /// Every worker thread of a parallel operator reports its own share (thread 0 reports none), and
    /// the shares add up to the operator's figure. For the sort below the three sums are the
    /// grant, input and used figures in the sort's own SortSpillDetails (10,815,552 granted and
    /// 10,220,984 used), where the largest single thread would be about a ninth of each.
    /// </summary>
    [Fact]
    public void ParallelOperator_MemoryGrantFigures_SumAcrossThreads()
    {
        var node = FindNode("memory_grant_wait_plan.sqlplan", 11);

        Assert.Equal(10_815_552, node.InputMemoryGrantKB);
        Assert.Equal(10_247_040, node.OutputMemoryGrantKB);
        Assert.Equal(10_220_984, node.UsedMemoryGrantKB);
    }

    [Fact]
    public void ParallelOperator_MemoryGrantFigures_SumAcrossThreads_SecondPlan()
    {
        // DOP 8, 592 KB of input on each of the 8 worker threads.
        var node = FindNode("eager_index_spool_plan.sqlplan", 2);

        Assert.Equal(4_736, node.InputMemoryGrantKB);
        Assert.Equal(1_664, node.OutputMemoryGrantKB);
        Assert.Equal(128, node.UsedMemoryGrantKB);
    }

    // ---------------------------------------------------------------
    // Spill detection in the viewers
    // ---------------------------------------------------------------

    /// <summary>
    /// The warning types the parser emits for a spill. Only the three with a trailing " Spill" were
    /// found by the viewers; "Spill to TempDb" and "Spill Occurred" were not, while the HTML export
    /// found all five.
    /// </summary>
    [Theory]
    [InlineData("Sort Spill")]
    [InlineData("Hash Spill")]
    [InlineData("Exchange Spill")]
    [InlineData("Spill to TempDb")]
    [InlineData("Spill Occurred")]
    public void WebViewer_SeesEverySpillWarningType(string warningType)
    {
        var root = new OperatorResult();
        var child = new OperatorResult();
        child.Warnings.Add(new WarningResult { Type = warningType });
        root.Children.Add(child);

        Assert.True(PlanViewFormat.HasSpillInTree(root));
    }

    [Fact]
    public void WebViewer_OtherWarningsAreNotASpill()
    {
        var root = new OperatorResult();
        root.Warnings.Add(new WarningResult { Type = "Memory Grant" });
        root.Warnings.Add(new WarningResult { Type = "Missing Index" });

        Assert.False(PlanViewFormat.HasSpillInTree(root));
        Assert.False(PlanViewFormat.HasSpillInTree(null));
    }

    [Theory]
    [InlineData("Sort Spill")]
    [InlineData("Hash Spill")]
    [InlineData("Exchange Spill")]
    [InlineData("Spill to TempDb")]
    [InlineData("Spill Occurred")]
    public void DesktopViewer_SeesEverySpillWarningType(string warningType)
    {
        // The desktop control's helper is private; it has no headless entry point of its own.
        var method = typeof(PlanViewer.App.Controls.PlanViewerControl).GetMethod(
            "HasSpillInPlanTree", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var root = new PlanNode();
        var child = new PlanNode();
        child.Warnings.Add(new PlanWarning { WarningType = warningType });
        root.Children.Add(child);

        Assert.True((bool)method!.Invoke(null, new object[] { root })!);
    }

    // ---------------------------------------------------------------
    // Plan diagram layout
    // ---------------------------------------------------------------

    private static PlanNode ActualNode(int id, string physicalOp, string? objectName = null, string? fullName = null) =>
        new()
        {
            NodeId = id,
            PhysicalOp = physicalOp,
            HasActualStats = true,
            ObjectName = objectName,
            FullObjectName = fullName
        };

    private static List<PlanNode> Flatten(PlanNode root)
    {
        var all = new List<PlanNode>();
        void Walk(PlanNode n)
        {
            all.Add(n);
            foreach (var c in n.Children) Walk(c);
        }
        Walk(root);
        return all;
    }

    private static List<string> Overlaps(PlanNode root)
    {
        var nodes = Flatten(root);
        var found = new List<string>();
        for (var i = 0; i < nodes.Count; i++)
        {
            for (var j = i + 1; j < nodes.Count; j++)
            {
                var a = nodes[i];
                var b = nodes[j];
                var apartX = a.X + PlanLayoutEngine.NodeWidth <= b.X || b.X + PlanLayoutEngine.NodeWidth <= a.X;
                var apartY = a.Y + PlanLayoutEngine.GetNodeHeight(a) <= b.Y || b.Y + PlanLayoutEngine.GetNodeHeight(b) <= a.Y;
                if (!apartX && !apartY)
                    found.Add($"node {a.NodeId} (y {a.Y}) and node {b.NodeId} (y {b.Y})");
            }
        }
        return found;
    }

    /// <summary>
    /// INSERT ... VALUES into a table with a foreign key, as an actual plan: a Left Semi Join whose
    /// first input is the insert over a Constant Scan and whose second is a seek on the parent
    /// table. The insert is taller than the one leaf below it (its object name wraps to two lines),
    /// and it shares a column with the seek, which used to start 6 pixels inside it.
    /// </summary>
    [Fact]
    public void Layout_InsertWithForeignKeyCheck_NodesDoNotOverlap()
    {
        var insert = ActualNode(1, "Clustered Index Insert", "PK_OrderLines", "SalesDb.dbo.OrderLines.PK_OrderLines");
        insert.Children.Add(ActualNode(2, "Constant Scan"));
        var seek = ActualNode(3, "Clustered Index Seek", "PK_Orders", "SalesDb.dbo.Orders.PK_Orders");
        var join = ActualNode(0, "Nested Loops");
        join.Children.Add(insert);
        join.Children.Add(seek);

        PlanLayoutEngine.Layout(new PlanStatement { RootNode = join });

        Assert.Empty(Overlaps(join));
        // The seek starts below the insert's bottom edge plus the usual gap.
        Assert.True(seek.Y >= insert.Y + PlanLayoutEngine.GetNodeHeight(insert) + PlanLayoutEngine.VerticalSpacing);
    }

    [Fact]
    public void Layout_TallerParentWithLongerName_NodesDoNotOverlap()
    {
        // A 53 character name wraps to three lines: the case that overlapped by 21 pixels.
        var insert = ActualNode(1, "Clustered Index Insert", "PK_OrderLines",
            "SalesDb.dbo.OrderLinesArchiveHistory.PK_OrderLinesArc");
        insert.Children.Add(ActualNode(2, "Constant Scan"));
        var seek = ActualNode(3, "Clustered Index Seek", "PK_Orders", "SalesDb.dbo.Orders.PK_Orders");
        var join = ActualNode(0, "Nested Loops");
        join.Children.Add(insert);
        join.Children.Add(seek);

        PlanLayoutEngine.Layout(new PlanStatement { RootNode = join });

        Assert.Empty(Overlaps(join));
    }

    /// <summary>
    /// The fix moves a node only where a parent is taller than the leaves beside its first child.
    /// Every checked-in plan lays out without any two nodes overlapping.
    /// </summary>
    [Fact]
    public void Layout_EveryFixturePlan_HasNoOverlappingNodes()
    {
        var plansDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Plans");
        var problems = new List<string>();
        foreach (var file in System.IO.Directory.GetFiles(plansDir, "*.sqlplan"))
        {
            var name = System.IO.Path.GetFileName(file);
            var plan = PlanTestHelper.LoadAndAnalyze(name);
            foreach (var stmt in PlanStatements.EnumerateAll(plan))
            {
                if (stmt.RootNode == null) continue;
                PlanLayoutEngine.Layout(stmt);
                problems.AddRange(Overlaps(stmt.RootNode).Select(o => $"{name}: {o}"));
            }
        }

        Assert.Empty(problems);
    }
}
