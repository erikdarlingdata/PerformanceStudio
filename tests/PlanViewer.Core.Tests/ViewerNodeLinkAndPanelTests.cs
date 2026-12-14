using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.LogicalTree;
using Avalonia.Media;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using Xunit;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The plan viewer's statement switching, its "Node N" advice links, the warning badge and the
/// Operator Details section. Operator ids restart at 0 in every statement of a plan, so what a
/// link or a panel is allowed to assume about the statement on screen is the heart of it.
/// </summary>
public class ViewerNodeLinkAndPanelTests
{
    private const string MultiStatementPlan = "eager_table_spool_plan.sqlplan";

    [Fact]
    public void ANodeLinkForAnotherStatementSwitchesToItAndSelectsItsOperator()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(MultiStatementPlan));
            var statements = PlanStatements.EnumerateAll(viewer.CurrentPlan!).ToList();
            var third = statements.FindIndex(s => s.StatementId == 3);
            var fourth = statements.FindIndex(s => s.StatementId == 4);

            // Statements 3 (a WHILE condition) and 4 both have a Node 3, and they are different operators.
            SelectStatement(viewer, 3);
            Assert.Equal("Assert", NodeById(statements[third], 3).PhysicalOp);
            Assert.Equal("Compute Scalar", NodeById(statements[fourth], 3).PhysicalOp);

            viewer.NavigateToNode(fourth, 3);

            Assert.Equal(4, ShownStatementId(viewer));
            Assert.Equal("Node ID: 3", Named<TextBlock>(viewer, "PropertiesSubHeader").Text);
            Assert.StartsWith("Compute Scalar", Named<TextBlock>(viewer, "PropertiesHeader").Text);

            viewer.NavigateToNode(third, 3);

            Assert.Equal(3, ShownStatementId(viewer));
            Assert.Equal("Node ID: 3", Named<TextBlock>(viewer, "PropertiesSubHeader").Text);
            Assert.StartsWith("Assert", Named<TextBlock>(viewer, "PropertiesHeader").Text);
        });
    }

    [Fact]
    public void EveryNodeLinkOnACardNamesTheStatementOfThatCard()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(MultiStatementPlan));
            var analysis = ResultMapper.Map(viewer.CurrentPlan!, "test");
            var clicks = new List<AdviceNodeLink>();

            var panel = AdviceContentBuilder.Build("", analysis, clicks.Add);
            var window = new Window { Content = panel, Width = 1000, Height = 700 };
            window.Show();
            window.UpdateLayout();

            // Child 0 is the header strip; the cards follow in statement order.
            var cardsWithLinks = new HashSet<int>();
            for (var card = 0; card < analysis.Statements.Count; card++)
            {
                var before = clicks.Count;
                foreach (var block in panel.Children[card + 1].GetLogicalDescendants().OfType<SelectableTextBlock>())
                    ActivateEveryLink(block);

                var fromThisCard = clicks.Skip(before).ToList();
                Assert.All(fromThisCard, link => Assert.Equal(card, link.StatementIndex));
                if (fromThisCard.Count > 0)
                    cardsWithLinks.Add(card);
            }

            // One card's links would pass even with the old bare number; it takes two to tell the statements apart.
            Assert.True(cardsWithLinks.Count >= 2, "the fixture should link operators from at least two statements");
        });
    }

    [Fact]
    public void ALinkFromTheAdviceWindowReachesTheOperatorOfItsOwnStatement()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(MultiStatementPlan));
            var analysis = ResultMapper.Map(viewer.CurrentPlan!, "test");
            var statements = PlanStatements.EnumerateAll(viewer.CurrentPlan!).ToList();
            var panel = AdviceContentBuilder.Build("", analysis, link => viewer.NavigateToNode(link.StatementIndex, link.NodeId));
            var window = new Window { Content = panel, Width = 1000, Height = 700 };
            window.Show();
            window.UpdateLayout();

            // Statement 3 is on screen; click the links of the card for any other statement.
            SelectStatement(viewer, 3);
            var other = Enumerable.Range(0, analysis.Statements.Count)
                .First(i => statements[i].StatementId != 3 && statements[i].RootNode != null
                    && CardHasLink(panel.Children[i + 1]));
            foreach (var block in panel.Children[other + 1].GetLogicalDescendants().OfType<SelectableTextBlock>())
            {
                if (!ActivateEveryLink(block))
                    continue;

                Assert.Equal(statements[other].StatementId, ShownStatementId(viewer));
                return;
            }

            Assert.Fail("no link was followed");
        });
    }

    [Fact]
    public void SwitchingStatementsClosesThePropertiesPanel()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(MultiStatementPlan));
            var statements = PlanStatements.EnumerateAll(viewer.CurrentPlan!).ToList();
            var panel = Named<Border>(viewer, "PropertiesPanel");

            SelectStatement(viewer, 3);
            viewer.NavigateToNode(3);
            Assert.True(panel.IsVisible);

            var grid = Named<DataGrid>(viewer, "StatementsGrid");
            grid.SelectedItem = ((IEnumerable<StatementRow>)grid.ItemsSource!)
                .First(r => r.Statement.StatementId == 4);

            Assert.Equal(4, ShownStatementId(viewer));
            Assert.False(panel.IsVisible);
        });
    }

    [Fact]
    public void SuppressedWarningsDoNotDrawABadgeOrAppearInTheTooltips()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(MultiStatementPlan));
            var statement = PlanStatements.EnumerateAll(viewer.CurrentPlan!)
                .First(s => s.RootNode != null && AllNodes(s.RootNode).Any(n => n.Warnings.Count > 0));
            SelectStatement(viewer, statement.StatementId);
            var warned = AllNodes(statement.RootNode!).Where(n => n.Warnings.Count > 0).ToList();
            Assert.NotEmpty(warned);

            Assert.Equal(warned.Count, Badges(viewer));
            Assert.NotEmpty(TooltipWarningLines(viewer));

            // Suppress every warning of the statement (what a .planview.json rule does), then draw it again.
            foreach (var w in statement.PlanWarnings.Concat(warned.SelectMany(n => n.Warnings)))
                w.IsSuppressed = true;
            Redraw(viewer, statement);

            Assert.Equal(0, Badges(viewer));
            Assert.Empty(TooltipWarningLines(viewer));

            // One live warning on one operator brings back that operator's badge and nothing else.
            var live = warned[0].Warnings[0];
            live.IsSuppressed = false;
            Redraw(viewer, statement);

            Assert.Equal(1, Badges(viewer));
            Assert.Contains(TooltipWarningLines(viewer), l => l.Contains(live.WarningType, StringComparison.Ordinal));
        });
    }

    [Fact]
    public void OperatorDetailsShowsAFieldTheOldGateIgnored()
    {
        HeadlessUi.Run(() =>
        {
            // A table-valued function's parameters were the only thing this operator had to show, and no
            // field in the gate in front of the section was set.
            var viewer = Show(Load("tvf_plan.sqlplan"));
            viewer.NavigateToNode(1);

            var content = Named<StackPanel>(viewer, "PropertiesContent");
            var headers = SectionHeaders(content);
            Assert.Contains("Operator Details", headers);

            var labels = content.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("TVF Parameters", labels);
        });
    }

    [Fact]
    public void OperatorDetailsIsLeftOutWhenThereAreNoRowsForIt()
    {
        HeadlessUi.Run(() =>
        {
            // The Sequence at the root has nothing for this section.
            var viewer = Show(Load("tvf_plan.sqlplan"));
            viewer.NavigateToNode(0);

            var headers = SectionHeaders(Named<StackPanel>(viewer, "PropertiesContent"));
            Assert.Contains("General", headers);
            Assert.DoesNotContain("Operator Details", headers);
        });
    }

    // ---------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------

    private static PlanViewerControl Load(string fixture)
    {
        var path = Path.Combine("Plans", fixture);
        Assert.True(File.Exists(path), $"Test plan not found: {path}");
        var xml = File.ReadAllText(path).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        var viewer = new PlanViewerControl();
        Assert.True(viewer.LoadPlan(xml, fixture), $"Plan failed to load: {viewer.LastLoadError}");
        return viewer;
    }

    private static PlanViewerControl Show(PlanViewerControl viewer)
    {
        var window = new Window { Content = viewer, Width = 1400, Height = 900 };
        window.Show();
        window.UpdateLayout();
        return viewer;
    }

    private static T Named<T>(PlanViewerControl viewer, string name) where T : Control =>
        viewer.GetLogicalDescendants().OfType<T>().First(c => c.Name == name);

    private static int ShownStatementId(PlanViewerControl viewer) =>
        ((StatementRow)Named<DataGrid>(viewer, "StatementsGrid").SelectedItem!).Statement.StatementId;

    private static void SelectStatement(PlanViewerControl viewer, int statementId)
    {
        var grid = Named<DataGrid>(viewer, "StatementsGrid");
        grid.SelectedItem = ((IEnumerable<StatementRow>)grid.ItemsSource!).First(r => r.Statement.StatementId == statementId);
        Assert.Equal(statementId, ShownStatementId(viewer));
    }

    private static IEnumerable<PlanNode> AllNodes(PlanNode node) =>
        new[] { node }.Concat(node.Children.SelectMany(AllNodes));

    private static PlanNode NodeById(PlanStatement statement, int nodeId) =>
        AllNodes(statement.RootNode!).First(n => n.NodeId == nodeId);

    /// <summary>Draws the statement again: another statement, then back.</summary>
    private static void Redraw(PlanViewerControl viewer, PlanStatement statement)
    {
        var grid = Named<DataGrid>(viewer, "StatementsGrid");
        var rows = ((IEnumerable<StatementRow>)grid.ItemsSource!).ToList();
        grid.SelectedItem = rows.First(r => !ReferenceEquals(r.Statement, statement));
        grid.SelectedItem = rows.First(r => ReferenceEquals(r.Statement, statement));
    }

    /// <summary>The orange "!" triangles on the canvas.</summary>
    private static int Badges(PlanViewerControl viewer) =>
        Named<Canvas>(viewer, "PlanCanvas").GetLogicalDescendants().OfType<TextBlock>()
            .Count(t => t.Text == "!" && t.FontWeight == FontWeight.ExtraBold);

    /// <summary>Every warning line in every operator tooltip on the canvas.</summary>
    private static List<string> TooltipWarningLines(PlanViewerControl viewer) =>
        Named<Canvas>(viewer, "PlanCanvas").Children.OfType<Border>()
            .Select(ToolTip.GetTip).OfType<Control>()
            .SelectMany(tip => tip.GetLogicalDescendants().OfType<TextBlock>())
            .Select(t => t.Text ?? string.Empty)
            .Where(t => t.StartsWith("⚠", StringComparison.Ordinal))
            .ToList();

    private static List<string?> SectionHeaders(StackPanel content) =>
        content.Children.OfType<Expander>()
            .Select(e => (e.Header as TextBlock)?.Text)
            .ToList();

    private static bool CardHasLink(Control card) =>
        card.GetLogicalDescendants().OfType<SelectableTextBlock>()
            .Any(b => b.Inlines != null && b.Inlines.OfType<Run>().Any(r => r.TextDecorations == TextDecorations.Underline));

    /// <summary>Follows each link in the block the way a click on it does. True when there was one.</summary>
    private static bool ActivateEveryLink(SelectableTextBlock block)
    {
        if (block.Inlines == null)
            return false;

        var text = block.Inlines.Text ?? "";
        var cursor = 0;
        var any = false;
        foreach (var run in block.Inlines.OfType<Run>())
        {
            if (string.IsNullOrEmpty(run.Text))
                continue;

            var start = text.IndexOf(run.Text, cursor, StringComparison.Ordinal);
            if (start < 0)
                break;

            cursor = start + run.Text.Length;
            if (run.TextDecorations == TextDecorations.Underline && AdviceContentBuilder.TryActivateNodeLink(block, start))
                any = true;
        }

        return any;
    }
}
