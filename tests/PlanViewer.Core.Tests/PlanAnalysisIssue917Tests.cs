using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #917: five faults in what the plan analysis and the Advice window say. A serial operator raised
/// a parallel skew warning; IO_COMPLETION from a spill read as 100% benefit on a parallel plan; the
/// Advice window worked out its own parallel efficiency; its header counted info findings as
/// warnings; and it stripped the indentation from the query text.
/// </summary>
public class PlanAnalysisIssue917Tests
{
    // 1. Parallel skew

    [Fact]
    public void ASerialOperatorInAParallelPlan_HasNoSkewWarning()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("excellent-parallel-spill.sqlplan");
        var top = PlanTestHelper.FindNode(PlanTestHelper.FirstStatement(plan).RootNode!, 5)!;

        // What makes this a case: serial, one worker thread, and all of the rows on it.
        Assert.False(top.Parallel);
        Assert.Equal("Top", top.PhysicalOp);
        Assert.True(top.PerThreadStats.Count > 1);

        Assert.DoesNotContain(top.Warnings, w => w.WarningType == "Parallel Skew");
    }

    /// <summary>The Gather Streams under that Top is parallel, and puts all its rows out on one thread
    /// as every gather does.</summary>
    [Fact]
    public void AGatherStreamsThatFeedsASerialZone_HasNoSkewWarning()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("excellent-parallel-spill.sqlplan");
        var gather = PlanTestHelper.FindNode(PlanTestHelper.FirstStatement(plan).RootNode!, 6)!;

        Assert.True(gather.Parallel);
        Assert.Single(gather.PerThreadStats, t => t.ThreadId > 0);
        Assert.True(gather.PerThreadStats.Count > 1);

        Assert.DoesNotContain(gather.Warnings, w => w.WarningType == "Parallel Skew");
    }

    // 2. IO_COMPLETION from a spill

    /// <summary>The Sort at node 11 is the only operator that spills, and none read a page from disk.
    /// Less the scan below it and its CPU, its longest thread waited 18,577 ms of 146,060 ms over all threads, so of
    /// the 27,534 ms of the wait 3,502 ms is on the clock: 13.1 percent of 26,819 ms elapsed.</summary>
    [Theory]
    [InlineData("IO_COMPLETION")]
    [InlineData("ASYNC_IO_COMPLETION")]
    public void AnIoCompletionWaitFromASpill_IsScoredPerThread(string waitType)
    {
        var stmt = SpillStatement(waitType);

        var benefit = Assert.Single(stmt.WaitBenefits, b => b.WaitType == waitType);
        Assert.Equal(13.1, benefit.MaxBenefitPercent);

        var warning = Assert.Single(stmt.PlanWarnings, w => w.WarningType == "Wait: " + waitType);
        Assert.Equal(PlanWarningSeverity.Warning, warning.Severity);
    }

    /// <summary>PAGEIOLATCH is a read from a table, and no operator here read one: the Sort's read-ahead
    /// pages are its spill's. So the wait is split over every operator that is not an exchange, on
    /// their worker threads, and 873 ms of it is 0.4 percent of 26,819 ms (#1003).</summary>
    [Fact]
    public void APageIoLatchWait_IsStillNotMatchedToASpill()
    {
        var stmt = SpillStatement("IO_COMPLETION");

        var benefit = Assert.Single(stmt.WaitBenefits, b => b.WaitType == "PAGEIOLATCH_EX");
        Assert.Equal(0.4, benefit.MaxBenefitPercent);
    }

    // 3. One parallel efficiency

    [Theory]
    [InlineData(1000, 0, 1000, 1, null)]    // serial
    [InlineData(1000, 0, 1000, 0, null)]    // no DOP
    [InlineData(1000, 0, 0, 4, null)]       // no elapsed time
    [InlineData(0, 0, 1000, 4, null)]       // no CPU time
    [InlineData(2500, 0, 1000, 4, 50.0)]
    [InlineData(3500, 1000, 1000, 4, 50.0)] // external waits are not work
    [InlineData(500, 0, 1000, 4, 0.0)]      // less than one thread's work
    [InlineData(500, 900, 1000, 4, 0.0)]    // external waits above the CPU time
    [InlineData(9000, 0, 1000, 4, 100.0)]   // more than the DOP can do
    public void ParallelEfficiencyIsTheSpeedupAboveOneThread(
        long cpuMs, long externalWaitMs, long elapsedMs, int dop, double? expected)
    {
        Assert.Equal(expected, BenefitScorer.ParallelEfficiencyPercent(cpuMs, externalWaitMs, elapsedMs, dop));
    }

    /// <summary>CPU 76,230 ms over 26,819 ms elapsed at DOP 8 is 26 percent with the memory
    /// allocation waits counted as work, and 23 percent with them taken out.</summary>
    [Fact]
    public void TheReportTheAdviceWindowAndThePlanInsightsGiveTheSameEfficiency()
    {
        var result = Analyze("spill_plan.sqlplan");

        Assert.Contains("DOP: 8 (23% efficient)", TextFormatter.Format(result));

        HeadlessUi.Run(() =>
        {
            var advice = AllText(Show(AdviceContentBuilder.Build("", result)));
            // Below the threshold, so it has the warning sign. The DOP is on the header's chip.
            Assert.Contains("\u26A0 23% parallel efficiency", advice);
            Assert.Contains("DOP 8", advice);
            Assert.DoesNotContain("(DOP 8)", advice);

            var viewer = new PlanViewerControl();
            var xml = File.ReadAllText(Path.Combine("Plans", "spill_plan.sqlplan"))
                .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
            Assert.True(viewer.LoadPlan(xml, "spill_plan.sqlplan"), $"Plan failed to load: {viewer.LastLoadError}");
            var window = new Window { Content = viewer, Width = 1400, Height = 900 };
            window.Show();
            window.UpdateLayout();

            Assert.Equal("8 (23% efficient)", SummaryValue(viewer, "DOP"));
        });
    }

    // 4. Warnings and info findings in the Advice header

    /// <summary>With one statement the counts are in its own header, not in the strip.</summary>
    [Fact]
    public void TheHeaderCountsInfoFindingsApartFromWarnings()
    {
        var result = Analyze("excellent-parallel-spill.sqlplan");

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("", result));
            var card = Texts((Control)panel.Children[1]);

            Assert.Single(card, t => Regex.IsMatch(t, "^\\d+ warnings?$"));
            Assert.Single(card, t => Regex.IsMatch(t, "^\\d+ info$"));
            Assert.DoesNotContain(Texts((Control)panel.Children[0]), t => Regex.IsMatch(t, "^\\d+ (warnings?|info)$"));
        });
    }

    /// <summary>Three statements with statement and operator findings of every severity, a suppressed
    /// one, and SQL Server's Excessive Grant warning beside our finding on the same grant, which the cards show once.</summary>
    [Fact]
    public void TheHeaderCountsAddUpToTheStatementCards()
    {
        static WarningResult Finding(string severity, string type, bool suppressed = false) =>
            new() { Severity = severity, Type = type, Message = "something", IsSuppressed = suppressed };

        var first = new StatementResult { StatementText = "SELECT 1;" };
        first.Warnings.Add(Finding("Critical", "A"));
        first.Warnings.Add(Finding("Warning", "B"));
        first.Warnings.Add(Finding("Info", "C"));
        first.Warnings.Add(Finding("Warning", "Excessive Memory Grant"));
        first.Warnings.Add(new WarningResult
        {
            Severity = "Warning", Type = "Memory Grant", Message = "Excessive Grant: Granted 2,048 MB, Used 10 MB"
        });

        var second = new StatementResult { StatementText = "SELECT 2;", OperatorTree = new OperatorResult { PhysicalOp = "Sort" } };
        second.OperatorTree.Warnings.Add(Finding("Info", "D"));
        second.OperatorTree.Warnings.Add(Finding("Warning", "E"));
        second.OperatorTree.Warnings.Add(Finding("Critical", "F", suppressed: true));

        var third = new StatementResult { StatementText = "SELECT 3;" };
        third.Warnings.Add(Finding("Info", "G"));
        third.Warnings.Add(Finding("Info", "H", suppressed: true));

        var result = new AnalysisResult
        {
            Summary = new AnalysisSummary { TotalStatements = 3, TotalWarnings = 8, CriticalWarnings = 1 }
        };
        result.Statements.AddRange(new[] { first, second, third });

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("", result));
            var header = Texts((Control)panel.Children[0]);
            var cards = panel.Children.Skip(1).Cast<Control>().Select(Texts).ToList();
            var cardText = cards.SelectMany(c => c).ToList();

            var critical = CardChips(panel, "^(\\d+) critical$");
            var warning = CardChips(panel, "^(\\d+) warnings?$");
            var suppressed = new[] { first, second, third }
                .SelectMany(s => s.Warnings.Concat(s.OperatorTree?.Warnings ?? new List<WarningResult>()))
                .Count(w => w.IsSuppressed);
            /* One title to each finding row, so the rows that are neither critical, warning nor suppressed. */
            var rows = cardText.Count(t => Regex.IsMatch(t, "^([A-H]|Excessive Memory Grant|Memory Grant)$"));
            var info = rows - critical - warning - suppressed;

            Assert.Contains("1 critical", header);
            Assert.Contains("3 warnings", header);
            Assert.Contains("3 info", header);
            Assert.Equal(Sum(header, "^(\\d+) critical$"), critical);
            Assert.Equal(Sum(header, "^(\\d+) warnings?$"), warning);
            Assert.Equal(Sum(header, "^(\\d+) info$"), info);
        });
    }

    // 5. The query text's indentation

    [Fact]
    public void TheAdviceWindowKeepsTheQueryTextAsThePlanHasIt()
    {
        var result = Analyze("spill_plan.sqlplan");
        var expected = result.Statements[0].StatementText.Replace("\r\n", "\n");
        Assert.Contains("\n    u.DisplayName", expected);

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("", result));
            var card = Assert.Single(panel.GetLogicalDescendants().OfType<Expander>());
            var sql = ((Control)card.Content!).GetLogicalDescendants().OfType<SelectableTextBlock>().First();

            sql.SelectAll();
            Assert.Equal(expected, sql.SelectedText.Replace("\r\n", "\n"));
        });
    }

    /// <summary>The line-by-line view keeps the query's line starts and still drops the report's own
    /// indentation from the sections under it.</summary>
    [Fact]
    public void TheLineByLineViewKeepsTheQueryIndentationAndDropsTheReports()
    {
        const string report = "=== Statement 1 ===\nSELECT\n    p.Id\nFROM dbo.Posts AS p;\n\nServer context:\n        Hardware: 16 CPUs\n";

        HeadlessUi.Run(() =>
        {
            var text = AllText(Show(AdviceContentBuilder.Build(report)));

            // The leading space is the pane's own margin on a SQL line.
            Assert.Contains(" SELECT\n     p.Id\n", text.Replace("\r\n", "\n"));
            Assert.Contains("Hardware: 16 CPUs", text);
            Assert.DoesNotContain("    Hardware", text);
        });
    }

    private static AnalysisResult Analyze(string planFile) =>
        ResultMapper.Map(PlanTestHelper.LoadAndAnalyze(planFile), planFile);

    /// <summary>spill_plan.sqlplan with its IO_COMPLETION wait renamed to <paramref name="waitType"/>.</summary>
    private static PlanStatement SpillStatement(string waitType)
    {
        var xml = File.ReadAllText(Path.Combine("Plans", "spill_plan.sqlplan"))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        Assert.Contains("WaitType=\"IO_COMPLETION\"", xml);
        xml = xml.Replace("WaitType=\"IO_COMPLETION\"", $"WaitType=\"{waitType}\"");

        var plan = ShowPlanParser.Parse(xml);
        PlanAnalyzer.Analyze(plan);
        BenefitScorer.Score(plan);
        return PlanTestHelper.FirstStatement(plan);
    }

    private static string SummaryValue(PlanViewerControl viewer, string label)
    {
        var panel = viewer.GetLogicalDescendants().OfType<StackPanel>().First(p => p.Name == "RuntimeSummaryContent");
        var grid = (Grid)panel.Children.Single();
        var row = Grid.GetRow(grid.Children.OfType<TextBlock>()
            .First(t => Grid.GetColumn(t) == 0 && t.Text == label));
        return grid.Children.OfType<TextBlock>()
            .First(t => Grid.GetColumn(t) == 1 && Grid.GetRow(t) == row).Text ?? "";
    }

    /// <summary>The counts on the chips in the statement cards' own headers.</summary>
    private static int CardChips(StackPanel panel, string pattern) =>
        panel.GetLogicalDescendants().OfType<Expander>()
            .Sum(e => Sum(Texts((Control)e.Header!), pattern));

    private static int Sum(IEnumerable<string> texts, string pattern) =>
        texts.Select(t => Regex.Match(t, pattern))
            .Where(m => m.Success)
            .Sum(m => int.Parse(m.Groups[1].Value));

    private static List<string> Texts(Control root) =>
        root.GetLogicalDescendants().OfType<SelectableTextBlock>()
            .Select(b => b.Inlines?.Text ?? b.Text ?? "")
            .ToList();

    private static string AllText(StackPanel panel) => string.Join("\n", Texts(panel));

    private static StackPanel Show(StackPanel panel)
    {
        var window = new Window { Content = panel, Width = 1000, Height = 700 };
        window.Show();
        window.UpdateLayout();
        return panel;
    }
}
