using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using PlanViewer.Web;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The web viewer faults of #882 that can be reached from here: the helpers in PlanViewFormat (the
/// Blazor pages only call them) and the "up to 0.0% benefit" tag on every surface that prints it.
/// </summary>
public class WebViewerIssue882Tests
{
    private static ParsedPlan Parse(string fileName)
    {
        var plan = ShowPlanParser.Parse(File.ReadAllText(Path.Combine("Plans", fileName)));
        Assert.Null(plan.ParseError);
        PlanAnalyzer.Analyze(plan);
        BenefitScorer.Score(plan);
        return plan;
    }

    private static IEnumerable<PlanNode> Walk(PlanNode node) =>
        new[] { node }.Concat(node.Children.SelectMany(Walk));

    private static T Invariant<T>(Func<T> run)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return run();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Tooltip_PutsTheEstimateForAllExecutionsBesideTheTotalRows()
    {
        var statement = PlanStatements.EnumerateAll(Parse("slow-multi-seek.sqlplan")).First();
        var seek = Walk(statement.RootNode!).First(n => n.PhysicalOp == "Index Seek");

        var lines = Invariant(() => PlanViewFormat.BuildTooltip(seek)).Split('\n');

        Assert.Contains("Actual rows: 28,425,793", lines);
        Assert.Contains("Estimated rows: 36,946,171", lines);
        Assert.Contains($"Estimated rows per execution: {Invariant(() => MetricFormatter.FormatEstimatedRows(seek.EstimateRows))}", lines);
        // The same two figures the operator box prints
        Assert.StartsWith("28,425,793 of 36,946,171",
            Invariant(() => PlanRowAccuracy.FormatActualOfExpected(seek.ActualRows, RowEstimateHelper.GetExpectedRows(seek))));
    }

    [Fact]
    public void Tooltip_GivesOneEstimateForAnOperatorThatRunsOnce()
    {
        var statement = PlanStatements.EnumerateAll(Parse("slow-multi-seek.sqlplan")).First();
        var top = statement.RootNode!.Children[0];
        Assert.True(top.HasActualStats);
        Assert.Equal(1, top.ActualExecutions);

        var lines = Invariant(() => PlanViewFormat.BuildTooltip(top)).Split('\n');
        var box = Invariant(() => PlanRowAccuracy.FormatActualOfExpected(top.ActualRows, RowEstimateHelper.GetExpectedRows(top)));

        Assert.DoesNotContain(lines, line => line.Contains("per execution"));
        var estimate = Assert.Single(lines, line => line.StartsWith("Estimated rows"));
        // The box reads "actual of estimated (percent)"
        Assert.Equal($"Estimated rows: {box.Split(' ')[2]}", estimate);
    }

    [Fact]
    public void TheStatementBoxHasNoNodeId()
    {
        var statement = PlanStatements.EnumerateAll(Parse("spill_plan.sqlplan")).First();
        var root = statement.RootNode!;
        var child = root.Children[0];

        Assert.Equal(root.PhysicalOp, PlanViewFormat.BuildTooltip(root).Split('\n')[0]);
        Assert.StartsWith("Cost: ", PlanViewFormat.PanelSubtitle(root));
        Assert.False(PlanViewFormat.HasPlanNodeId(root));

        Assert.Equal($"{child.PhysicalOp} (Node {child.NodeId})", PlanViewFormat.BuildTooltip(child).Split('\n')[0]);
        Assert.StartsWith($"Node {child.NodeId} \u00b7 Cost: ", PlanViewFormat.PanelSubtitle(child));
    }

    [Fact]
    public void APrimaryNodeIdOrRollupLevelsAloneOpenTheOperatorDetails()
    {
        Assert.False(PlanViewFormat.HasOperatorDetails(new PlanNode()));
        Assert.True(PlanViewFormat.HasOperatorDetails(new PlanNode { PrimaryNodeId = 3 }));
        Assert.True(PlanViewFormat.HasOperatorDetails(new PlanNode { RollupLevels = { 1 } }));
    }

    [Fact]
    public void MemoryGrantInfoIsHiddenWhenEveryValueIsZero()
    {
        var statement = PlanStatements.EnumerateAll(Parse("row_goal_plan.sqlplan")).First();

        Assert.NotNull(statement.MemoryGrant);
        Assert.False(PlanViewFormat.HasMemoryGrantRows(statement.MemoryGrant!));
        Assert.True(PlanViewFormat.HasMemoryGrantRows(new MemoryGrantInfo { GrantedMemoryKB = 1024 }));
        Assert.True(PlanViewFormat.HasMemoryGrantRows(new MemoryGrantInfo { GrantWaitTimeMs = 5 }));
        Assert.True(PlanViewFormat.HasMemoryGrantRows(new MemoryGrantInfo { IsMemoryGrantFeedbackAdjusted = "No: First Execution" }));
    }

    [Theory]
    [InlineData("this is not a plan")]
    [InlineData("{\"plan\": 1}")]
    [InlineData("<html><body><p>hello</body></html>")]
    [InlineData("")]
    public void TextThatIsNotAShowplanSaysSo(string input)
    {
        var plan = ShowPlanParser.Parse(input);
        Assert.NotNull(plan.ParseError);

        var message = PlanViewFormat.PlanParseErrorMessage(input, plan.ParseError!);

        Assert.Equal($"This is not a SQL Server execution plan. {plan.ParseError}", message);
    }

    [Fact]
    public void ACutOffPlanSaysSo()
    {
        var whole = File.ReadAllText(Path.Combine("Plans", "spill_plan.sqlplan"));
        var cut = whole[..(whole.Length / 2)];
        var plan = ShowPlanParser.Parse(cut);
        Assert.NotNull(plan.ParseError);

        Assert.StartsWith("The plan XML is cut off. ", PlanViewFormat.PlanParseErrorMessage(cut, plan.ParseError!));
        // A whole showplan the parser refuses is neither cut off nor some other kind of text
        Assert.StartsWith("The plan XML could not be read. ", PlanViewFormat.PlanParseErrorMessage(whole, "detail"));
    }

    [Fact]
    public void APrefixedRootIsReadTheSameWay()
    {
        const string start = "<p:ShowPlanXML xmlns:p=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\">";

        Assert.StartsWith("The plan XML is cut off. ", PlanViewFormat.PlanParseErrorMessage(start + "<p:BatchSequence>", "d"));
        Assert.StartsWith("The plan XML could not be read. ",
            PlanViewFormat.PlanParseErrorMessage(start + "</p:ShowPlanXML>", "d"));
        Assert.Equal("no statements",
            PlanViewFormat.NoStatementsErrorMessage(start + "</p:ShowPlanXML>", "no statements"));
    }

    [Fact]
    public void XmlWithNoStatementsSaysWhetherItIsAShowplan()
    {
        const string empty = "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"></ShowPlanXML>";

        Assert.Equal("no statements", PlanViewFormat.NoStatementsErrorMessage(empty, "no statements"));
        Assert.Equal("This is not a SQL Server execution plan.",
            PlanViewFormat.NoStatementsErrorMessage("<root><child/></root>", "no statements"));
    }

    [Fact]
    public void TheFirstTabIsTheCostliestStatement_NotTheFirstInTheFile()
    {
        var result = ResultMapper.Map(Parse("exec_stored_procedure_plan.sqlplan"), "test");

        var order = PlanViewFormat.StatementTabOrder(result.Statements).ToList();

        Assert.Equal(result.Statements.Count, order.Count);
        // The fixture's costliest statement; it is an estimated plan, so cost decides
        Assert.Equal(1, order[0]);
        Assert.Equal(1, PlanViewFormat.FirstTab(result.Statements));
    }

    private static AnalysisResult WithBenefit(double benefit)
    {
        var statement = new StatementResult { StatementText = "SELECT 1", StatementType = "SELECT" };
        statement.Warnings.Add(new WarningResult
        {
            Type = "Row Estimate Mismatch", Severity = "Warning", Message = "statement level", MaxBenefitPercent = benefit
        });
        statement.OperatorTree = new OperatorResult { PhysicalOp = "Sort", LogicalOp = "Sort", NodeId = 1 };
        foreach (var message in new[] { "first", "second" })
        {
            // Two with one explanation and one alone: the text report prints those two ways
            statement.OperatorTree.Warnings.Add(new WarningResult
            {
                Type = "Scan", Severity = "Warning", Operator = "Sort (Node 1)",
                Message = $"{message}. Same explanation", MaxBenefitPercent = benefit
            });
        }
        statement.OperatorTree.Warnings.Add(new WarningResult
        {
            Type = "Sort Spill", Severity = "Critical", Operator = "Sort (Node 1)", Message = "alone", MaxBenefitPercent = benefit
        });
        statement.WaitStats.Add(new WaitStatResult { WaitType = "CXPACKET", WaitTimeMs = 10, WaitCount = 1 });
        statement.WaitBenefits.Add(new WaitBenefitResult { WaitType = "CXPACKET", MaxBenefitPercent = benefit });
        return new AnalysisResult { Statements = { statement } };
    }

    [Theory]
    [InlineData(0.0, false)]
    [InlineData(0.04, false)]
    [InlineData(0.1, true)]
    public void TextAndHtmlLeaveOutABenefitThatRoundsToZero(double benefit, bool shown)
    {
        var result = WithBenefit(benefit);

        var text = Invariant(() => TextFormatter.Format(result));
        var html = Invariant(() => HtmlExporter.Export(result, "report"));

        Assert.Equal(shown, text.Contains("% benefit", StringComparison.Ordinal));
        Assert.Equal(shown, html.Contains("<span class=\"warn-benefit\">", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0.0, false)]
    [InlineData(0.1, true)]
    public void TheDesktopAdviceCardsLeaveOutABenefitThatRoundsToZero(double benefit, bool shown)
    {
        var result = WithBenefit(benefit);
        var texts = new List<string>();

        HeadlessUi.Run(() =>
        {
            var panel = AdviceContentBuilder.Build("", result);
            var window = new Window { Content = panel, Width = 1000, Height = 700 };
            window.Show();
            window.UpdateLayout();
            texts.AddRange(Texts(panel));
        });

        Assert.Equal(shown, texts.Any(t => t.Contains("% benefit", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(0.0, false)]
    [InlineData(12.5, true)]
    public void TheDesktopPropertiesPanelLeavesOutABenefitThatRoundsToZero(double benefit, bool shown)
    {
        var node = new PlanNode { NodeId = 1, PhysicalOp = "Sort", LogicalOp = "Sort" };
        node.Warnings.Add(new PlanWarning
        {
            WarningType = "Sort Spill", Message = "spilled", Severity = PlanWarningSeverity.Warning, MaxBenefitPercent = benefit
        });
        var texts = new List<string>();

        HeadlessUi.Run(() =>
        {
            var control = new PlanViewerControl();
            var show = typeof(PlanViewerControl).GetMethod("ShowPropertiesPanel", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.True(show is not null, "PlanViewerControl.ShowPropertiesPanel no longer exists under that name.");
            show!.Invoke(control, new object[] { node });
            texts.AddRange(Texts(control));
        });

        // The warning itself is always there; only its benefit figure goes
        Assert.Contains(texts, t => t.Contains("Sort Spill", StringComparison.Ordinal));
        Assert.Equal(shown, texts.Any(t => t.Contains("% benefit", StringComparison.Ordinal)));
    }

    private static IEnumerable<string> Texts(Control root) =>
        root.GetLogicalDescendants().OfType<TextBlock>()
            .Select(t => t.Text ?? string.Concat(t.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text) ?? Array.Empty<string?>()));
}
