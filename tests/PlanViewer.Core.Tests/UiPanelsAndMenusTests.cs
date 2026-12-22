using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The Properties panel has a row only where there is something to say, and the menus, the operator
/// tooltip and the window titles say it once and in plain words.
/// </summary>
public class UiPanelsAndMenusTests
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    private const string Xml =
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.564\" Build=\"16.0.4000.1\"><BatchSequence><Batch><Statements>"
        + "<StmtSimple StatementText=\"SELECT 1 FROM dbo.t\" StatementId=\"1\" StatementCompId=\"1\" StatementType=\"SELECT\" StatementSubTreeCost=\"0.0032\" StatementEstRows=\"1\">"
        + "<QueryPlan CachedPlanSize=\"16\"><RelOp NodeId=\"0\" PhysicalOp=\"Table Scan\" LogicalOp=\"Table Scan\" EstimateRows=\"1\" EstimateIO=\"0.003\" EstimateCPU=\"0.0001\" AvgRowSize=\"9\" EstimatedTotalSubtreeCost=\"0.0032\" Parallel=\"0\" EstimateRebinds=\"0\" EstimateRewinds=\"0\">"
        + "<OutputList/><TableScan Ordered=\"0\" ForcedIndex=\"0\" ForceScan=\"0\" NoExpandHint=\"0\" Storage=\"RowStore\"><DefinedValues/><Object Database=\"[db]\" Schema=\"[dbo]\" Table=\"[t]\" IndexKind=\"Heap\" Storage=\"RowStore\"/></TableScan></RelOp>"
        + "</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";

    /// <summary>The root operator's panel as "Copy All Properties" writes it. The caller closes
    /// the window.</summary>
    private static string Properties(System.Action<PlanStatement, PlanNode> change, out PlanViewerControl viewer, out Window window)
    {
        viewer = new PlanViewerControl();
        Assert.True(viewer.LoadPlan(Xml, "plan.sqlplan"), viewer.LastLoadError);
        // The statement is selected once the viewer is in a window
        window = new Window { Content = viewer, Width = 1280, Height = 800 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var statement = (PlanStatement)typeof(PlanViewerControl).GetField("_currentStatement", Hidden)!.GetValue(viewer)!;
        var node = statement.RootNode!;
        // The root is the SELECT operator: the statement's rows, and the scan's own set on it
        node.ObjectName = node.FullObjectName = "dbo.t";
        change(statement, node);
        typeof(PlanViewerControl).GetMethod("ShowPropertiesPanel", Hidden)!.Invoke(viewer, [node]);
        return (string)typeof(PlanViewerControl).GetMethod("BuildPropertiesText", Hidden)!.Invoke(viewer, null)!;
    }

    [Fact]
    public void APropertyThatSaysNothingHasNoRow()
    {
        HeadlessUi.Run(() =>
        {
            var text = Properties((_, _) => { }, out _, out var window);
            try
            {
                foreach (var label in new[]
                {
                    "Forced Index", "ForceScan", "ForceSeek", "NoExpandHint", "Est. Rebinds", "Est. Rewinds",
                    "Security Policy", "DB Settings Id", "Parent Object Id", "  Node ID:"
                })
                    Assert.DoesNotContain(label, text);

                // False is an answer here
                Assert.Contains("Ordered: False", text);
                Assert.Contains("Parallel: False", text);
                Assert.Contains("Physical Operation:", text);
                Assert.Contains("Logical Operation:", text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void APropertyWithSomethingToSayKeepsItsRow()
    {
        HeadlessUi.Run(() =>
        {
            var text = Properties((statement, node) =>
            {
                node.ForcedIndex = node.ForceScan = node.ForceSeek = node.NoExpandHint = true;
                node.EstimateRebinds = 3;
                node.HasActualStats = true;
                node.ActualRewinds = 2;
                statement.SecurityPolicyApplied = true;
                statement.DatabaseContextSettingsId = 7;
                statement.ParentObjectId = 8;
            }, out _, out var window);
            try
            {
                foreach (var row in new[]
                {
                    "Forced Index: True", "ForceScan: True", "ForceSeek: True", "NoExpandHint: True",
                    "Est. Rebinds: 3", "Est. Rewinds: 0", "Actual Rebinds: 0", "Actual Rewinds: 2",
                    "Security Policy: True", "DB Settings Id: 7", "Parent Object Id: 8"
                })
                    Assert.Contains(row, text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ThePlanMenusUseTitleCaseAndTheToolbarsNameForFit()
    {
        HeadlessUi.Run(() =>
        {
            Properties((_, _) => { }, out var viewer, out var window);
            try
            {
                var row = viewer.FindControl<StackPanel>("PropertiesContent")!
                    .GetLogicalDescendants().OfType<TextBlock>().First(t => t.ContextMenu != null);
                Assert.Equal(["Copy Value", "Copy Name and Value", "Copy All Properties"],
                    row.ContextMenu!.Items.OfType<MenuItem>().Select(i => (string)i.Header!));

                var canvas = (ContextMenu)typeof(PlanViewerControl)
                    .GetMethod("BuildCanvasContextMenu", Hidden)!.Invoke(viewer, null)!;
                Assert.Contains("Zoom to Fit", canvas.Items.OfType<MenuItem>().Select(i => (string)i.Header!));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TheRunReproBoxOfAPlanFileTabNamesItsActionOnItsTitleAndButton()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            window.Show();
            try
            {
                var answer = window.AskBeforeRunRepro("server", "SELECT 1;");
                Dispatcher.UIThread.RunJobs();

                var dialog = window.OwnedWindows.Single();
                Assert.Equal("Run Repro", dialog.Title);
                Assert.Equal(["Run Query", "Cancel"], dialog.GetVisualDescendants().OfType<Button>()
                    .Select(button => button.Content as string));
                dialog.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.True(answer.IsCompleted);
                Assert.False(answer.Result);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TheOperatorTooltipHasNoInstructionFooter()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = new PlanViewerControl();
            var tip = (Control)typeof(PlanViewerControl).GetMethod("BuildNodeTooltipContent", Hidden)!
                .Invoke(viewer, [new PlanNode { PhysicalOp = "Table Scan", LogicalOp = "Table Scan" }, null])!;

            var texts = tip.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("Table Scan", texts);
            Assert.DoesNotContain("Click to view full properties", texts);
        });
    }

    [Fact]
    public void WindowTitlesCarryNothingExtra()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            var viewer = new PlanViewerControl();
            var host = new Window { Content = viewer };
            try
            {
                Assert.Equal("Performance Studio", window.Title);

                host.Show();
                viewer.ShowSchemaResult("Indexes for dbo.t", "select 1;");
                Dispatcher.UIThread.RunJobs();
                var schema = host.OwnedWindows.Single();
                Assert.Equal("Indexes for dbo.t", schema.Title);
                schema.Close();

                AdviceWindowHelper.Show(host, "Human Advice", "text");
                Dispatcher.UIThread.RunJobs();
                var advice = host.OwnedWindows.Single();
                Assert.Equal("Human Advice", advice.Title);
                advice.Close();
            }
            finally
            {
                host.Close();
                window.Close();
            }
        });
    }
}
