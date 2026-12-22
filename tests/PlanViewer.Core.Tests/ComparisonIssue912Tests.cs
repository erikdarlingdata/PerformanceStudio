using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Output;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #912: what Compare Plans says about statements it paired by position, numbers above its limit,
/// DOP without a run, changes too small to print, the copied report and the two plan pickers.
/// </summary>
public class ComparisonIssue912Tests
{
    private const string TextA = "select a from dbo.t;";
    private const string TextB = "select b from dbo.u;";
    private const string PositionNote = "The statements differ and were paired by their position.";

    // --- Pairing -------------------------------------------------------------------------------

    [Fact]
    public void APositionPairShowsBothTextsUnderTheirLettersAndSaysHowTheyWerePaired()
    {
        var report = Report(
            Plan(Statement("0xAA", TextA)),
            Plan(Statement("0xBB", TextB)));

        Assert.Contains($"Plan A: {TextA}", report);
        Assert.Contains($"Plan B: {TextB}", report);
        Assert.Contains(PositionNote, report);
    }

    [Fact]
    public void AHashPairWithDifferentLiteralsShowsBothTextsAndNoPositionLine()
    {
        var report = Report(
            Plan(Statement("0xAA", "select a from dbo.t where b = 1;")),
            Plan(Statement("0xAA", "select a from dbo.t where b = 2;")));

        Assert.Contains("Plan A: select a from dbo.t where b = 1;", report);
        Assert.Contains("Plan B: select a from dbo.t where b = 2;", report);
        Assert.DoesNotContain("position", report);
    }

    [Fact]
    public void APairWithOneTextPrintsItOnce()
    {
        var report = Report(
            Plan(Statement("0xAA", TextA)),
            Plan(Statement("0xAA", "select a\r\n    from dbo.t;")));

        Assert.Single(report.Split('\n'), line => line.TrimEnd() == TextA);
        Assert.DoesNotContain($"Plan B: select", report);
    }

    [Fact]
    public void TheHeadlineCallsPairedStatementsPairedAndNotShared()
    {
        var verdict = ComparisonFormatter.Build(
            Plan(Statement("0xAA", TextA, elapsedMs: 100), Statement("0xCC", "update dbo.t set a = 1;", kind: "UPDATE", elapsedMs: 1)),
            Plan(Statement("0xBB", TextB, elapsedMs: 150)),
            "A", "B").Verdict;

        Assert.NotNull(verdict);
        Assert.Equal("Plan B is 50.0% slower across the 1 statement paired by position", verdict.Text);
    }

    [Theory]
    [InlineData(1, 150, "Plan B is 50.0% slower across the 1 statement paired by position")]
    [InlineData(2, 150, "Plan B is 50.0% slower across the 2 statements paired by position")]
    [InlineData(1, 100, "Plan A and Plan B are effectively the same across the 1 statement paired by position")]
    [InlineData(2, 100, "Plan A and Plan B are effectively the same across the 2 statements paired by position")]
    public void TheHeadlineSaysWhenEveryPairWasMatchedByPosition(int pairs, long elapsedB, string expected)
    {
        var verdict = ComparisonFormatter.Build(
            Plan(Enumerable.Range(0, pairs)
                .Select(i => Statement($"0xA{i}", $"select a{i} from dbo.t;", elapsedMs: 100)).ToArray()),
            Plan(Enumerable.Range(0, pairs)
                .Select(i => Statement($"0xB{i}", $"select b{i} from dbo.u;", elapsedMs: elapsedB)).ToArray()),
            "A", "B").Verdict;

        Assert.NotNull(verdict);
        Assert.Equal(expected, verdict.Text);
    }

    [Theory]
    [InlineData(150, false, "Plan B is 25.0% slower overall, 1 of the 2 statements paired by position")]
    [InlineData(100, false, "Plan A and Plan B are effectively the same overall, 1 of the 2 statements paired by position")]
    [InlineData(150, true, "Plan B is 25.0% slower across the 2 paired statements, 1 of them paired by position")]
    [InlineData(100, true, "Plan A and Plan B are effectively the same across the 2 paired statements, 1 of them paired by position")]
    public void TheHeadlineCountsThePairsMatchedByPositionAmongTheOthers(
        long elapsedB, bool leftOver, string expected)
    {
        var planA = new List<StatementResult>
        {
            Statement("0xAA", TextA, elapsedMs: 100),
            Statement("0xCC", "select c from dbo.v;", elapsedMs: 100)
        };
        if (leftOver)
            planA.Add(Statement("0xDD", "update dbo.t set a = 1;", kind: "UPDATE", elapsedMs: 1));

        var verdict = ComparisonFormatter.Build(
            Plan(planA.ToArray()),
            Plan(
                Statement("0xAA", TextA, elapsedMs: 100),
                Statement("0xBB", TextB, elapsedMs: elapsedB)),
            "A", "B").Verdict;

        Assert.NotNull(verdict);
        Assert.Equal(expected, verdict.Text);
    }

    /// <summary>The basis goes with the figure it qualifies, so it comes before the count.</summary>
    [Fact]
    public void TheHeadlineNamesItsBasisBeforeThePairsMatchedByPosition()
    {
        var verdict = ComparisonFormatter.Build(
            Plan(Statement("0xAA", TextA, cost: 1), Statement("0xCC", "select c from dbo.v;", cost: 1)),
            Plan(Statement("0xAA", TextA, cost: 1), Statement("0xBB", TextB, cost: 2)),
            "A", "B").Verdict;

        Assert.NotNull(verdict);
        Assert.Equal(
            "Plan B is 50.0% costlier overall (estimated cost), 1 of the 2 statements paired by position",
            verdict.Text);
    }

    // --- Texts that part after the cut ---------------------------------------------------------

    [Fact]
    public void TextsThatPartAfterTheCutAreShownFromJustBeforeTheDifference()
    {
        var common = "select " + string.Concat(Enumerable.Range(0, 200).Select(i => $"c{i}, "));
        var statement = Pair(common + "first_table_column;", common + "second_table_column;");

        AssertExcerpt(statement.StatementText, common, "first_table_column;");
        AssertExcerpt(statement.StatementTextB!, common, "second_table_column;");
    }

    [Fact]
    public void ATextThatGoesOnWhereTheOtherEndsAtTheCutIsShownFromThere()
    {
        var common = new string('x', 500);
        var statement = Pair(common, common + " and more");

        AssertExcerpt(statement.StatementText, common, "");
        AssertExcerpt(statement.StatementTextB!, common, " and more");
    }

    /// <summary>The window collapses white space, so texts that are spaced differently and part
    /// later than either shows would read the same there.</summary>
    [Fact]
    public void TextsSpacedDifferentlyThatPartAfterTheCutShowTheDifference()
    {
        var words = Enumerable.Range(0, 200).Select(i => $"c{i},").ToList();
        var statement = Pair(
            string.Join("  ", words) + " first_one;",
            string.Join(" ", words) + " second_one;");

        Assert.EndsWith("first_one;", statement.StatementText);
        Assert.EndsWith("second_one;", statement.StatementTextB);
    }

    [Fact]
    public void TextsThatPartInsideTheCutAreShownFromTheirStart()
    {
        var tail = new string('x', 600);
        var statement = Pair("select a, " + tail, "select b, " + tail);

        Assert.Equal(("select a, " + tail)[..500] + "...", statement.StatementText);
        Assert.Equal(("select b, " + tail)[..500] + "...", statement.StatementTextB);
    }

    [Theory]
    [InlineData("")]
    [InlineData("x")]
    public void NeitherCutSplitsASurrogatePair(string pad)
    {
        var pairs = string.Concat(Enumerable.Repeat("\U0001F600", 400));

        // Parts after the cut: both ends of the excerpt fall among the pairs.
        var late = Pair(pairs + pad + "a" + pairs, pairs + pad + "b" + pairs);
        // Parts at once: the cut at 500 falls among them.
        var early = Pair("a" + pad + pairs, "b" + pad + pairs);

        foreach (var text in new[] { late.StatementText, late.StatementTextB!, early.StatementText, early.StatementTextB! })
        {
            // A lone surrogate does not survive the round trip.
            Assert.Equal(text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text)));
        }

        Assert.StartsWith("...", late.StatementText);
        Assert.NotEqual(late.StatementText, late.StatementTextB);
    }

    private static ComparisonStatement Pair(string textA, string textB) =>
        ComparisonFormatter.Build(
            Plan(Statement("0xAA", textA)),
            Plan(Statement("0xAA", textB)),
            "A", "B").Statements.Single();

    private static void AssertExcerpt(string shown, string common, string rest)
    {
        Assert.StartsWith("...", shown);
        Assert.True(shown.Length <= 500, $"{shown.Length} characters");
        // About 60 characters of what the two share, then the side's own.
        Assert.Equal("..." + common[^60..] + rest, shown);
    }

    [Fact]
    public void TheWindowShowsBothTextsOfAPositionPair()
    {
        WithWindow(
            Plan(Statement("0xAA", TextA)),
            Plan(Statement("0xBB", TextB)),
            (_, comparison) =>
            {
                var texts = AllText(comparison);

                Assert.Contains(TextA, texts);
                Assert.Contains(TextB, texts);
                Assert.Contains(PositionNote, texts);
            });
    }

    // --- The limit -----------------------------------------------------------------------------

    [Fact]
    public void ANumberAboveTheLimitSaysSoOnEveryLineThatHasOne()
    {
        var report = Report(
            Plan(Statement("0xAA", TextA, cost: 25.8, elapsedMs: 1, waits: [("CXPACKET", 1)])),
            Plan(Statement("0xAA", TextA, cost: 3530, elapsedMs: 600_000, waits: [("CXPACKET", 500)])));

        Assert.Contains("(more than 9,999% costlier)", report);
        Assert.Contains("(more than 9,999% slower)", report);
        Assert.Contains("Plan B is more than 9,999% slower overall", report);

        var wait = ComparisonFormatter.Build(
            Plan(Statement("0xAA", TextA, elapsedMs: 1, waits: [("CXPACKET", 1)])),
            Plan(Statement("0xAA", TextA, elapsedMs: 1, waits: [("CXPACKET", 500)])),
            "A", "B").Statements.Single().Waits.Single();

        Assert.Equal("more than 9,999% more", wait.DeltaLabel);
    }

    [Fact]
    public void ANumberAtTheLimitIsStillPrintedExactly()
    {
        var report = Report(
            Plan(Statement("0xAA", TextA, elapsedMs: 100)),
            Plan(Statement("0xAA", TextA, elapsedMs: 10_099)));

        Assert.Contains("(9,999% slower)", report);
        Assert.DoesNotContain("more than", report);
    }

    // --- DOP -----------------------------------------------------------------------------------

    [Fact]
    public void DopIsNotApplicableForAPlanThatDidNotRun()
    {
        var actual = Plan(Statement("0xAA", TextA, elapsedMs: 100, dop: 4, runtime: true));
        var estimated = Plan(Statement("0xAA", TextA));

        var metric = ComparisonFormatter.Build(actual, estimated, "A", "B")
            .Statements.Single().Metrics.Single(m => m.Label == "DOP");

        Assert.Equal("4", metric.DisplayA);
        Assert.Equal("N/A", metric.DisplayB);
        Assert.Null(metric.ValueB);
    }

    /// <summary>#916: an actual plan whose statement has a run time and no operator figures.</summary>
    [Fact]
    public void ARunTimeOnTheStatementIsARunForDop()
    {
        var timed = Plan(Statement("0xAA", TextA, elapsedMs: 100, dop: 4));
        var estimated = Plan(Statement("0xAA", TextA, dop: 8));

        var metric = ComparisonFormatter.Build(timed, estimated, "A", "B")
            .Statements.Single().Metrics.Single(m => m.Label == "DOP");

        Assert.Equal("4", metric.DisplayA);
        Assert.Equal("N/A", metric.DisplayB);
    }

    [Fact]
    public void TwoPlansThatDidNotRunHaveNoDopRow()
    {
        var statement = ComparisonFormatter.Build(
            Plan(Statement("0xAA", TextA, dop: 8)),
            Plan(Statement("0xAA", TextA)),
            "A", "B").Statements.Single();

        Assert.DoesNotContain(statement.Metrics, m => m.Label == "DOP");
    }

    // --- Changes too small to print ------------------------------------------------------------

    [Fact]
    public void AChangeTooSmallToPrintIsUnchangedEverywhereOnTheCard()
    {
        var planA = Plan(Statement("0xAA", TextA, cost: 100));
        var planB = Plan(Statement("0xAA", TextA, cost: 100.01));

        var statement = ComparisonFormatter.Build(planA, planB, "A", "B").Statements.Single();

        Assert.Equal(ComparisonDirection.Neutral, statement.NetDirection);
        Assert.Equal(
            ComparisonDirection.Neutral,
            statement.Metrics.Single(m => m.Label == "Estimated cost").Direction);

        WithWindow(planA, planB, (_, comparison) =>
        {
            var texts = AllText(comparison);

            Assert.Contains("Plan A and Plan B are effectively the same overall (estimated cost)", texts);
            Assert.Contains("unchanged on estimated cost", texts);
            Assert.Contains("no change", texts);
            Assert.DoesNotContain(texts, text => text.Contains("costlier"));
        });
    }

    [Fact]
    public void ARowTooSmallToPrintSaysNoChangeInTheModelAndTheReport()
    {
        var planA = Plan(Statement("0xAA", TextA, cost: 100, elapsedMs: 100_000, waits: [("CXPACKET", 10_000)]));
        var planB = Plan(Statement("0xAA", TextA, cost: 100.01, elapsedMs: 100_010, waits: [("CXPACKET", 10_001)]));

        var statement = ComparisonFormatter.Build(planA, planB, "A", "B").Statements.Single();

        Assert.Equal("no change", statement.Metrics.Single(m => m.Label == "Estimated cost").DeltaLabel);
        Assert.Equal("no change", statement.Metrics.Single(m => m.Label == "Estimated rows").DeltaLabel);
        Assert.Equal("no change", statement.Metrics.Single(m => m.Label == "Runtime").DeltaLabel);
        Assert.Equal("no change", statement.Waits.Single().DeltaLabel);

        var report = Report(planA, planB);
        Assert.Contains("(no change)", report);
        Assert.DoesNotContain("0.0%", report);
    }

    [Fact]
    public void AWaitTooSmallToPrintSaysNoChangeInTheWindow()
    {
        WithWindow(
            Plan(Statement("0xAA", TextA, cost: 1, elapsedMs: 100, waits: [("CXPACKET", 10_000)])),
            Plan(Statement("0xAA", TextA, cost: 2, elapsedMs: 200, waits: [("CXPACKET", 10_001)])),
            (_, comparison) =>
            {
                var texts = AllText(comparison);

                // Cost and runtime moved and the rows did not, so the two are the rows and the wait.
                Assert.Equal(2, texts.Count(text => text == "no change"));
                Assert.DoesNotContain(texts, text => text.Contains("0.0%"));
            });
    }

    // --- The copied report ---------------------------------------------------------------------

    [Fact]
    public void TheReportCarriesTheHeadline()
    {
        var planA = Plan(Statement("0xAA", TextA, elapsedMs: 100));
        var planB = Plan(Statement("0xAA", TextA, elapsedMs: 150));

        var verdict = ComparisonFormatter.Build(planA, planB, "A", "B").Verdict;

        Assert.NotNull(verdict);
        Assert.Contains(verdict.Text, Report(planA, planB));
    }

    [Fact]
    public void CopyReportSaysCopiedAndTheClipboardHoldsTheHeadline()
    {
        WithWindow(
            Plan(Statement("0xAA", TextA, elapsedMs: 100)),
            Plan(Statement("0xAA", TextA, elapsedMs: 150)),
            (_, comparison) =>
            {
                var copy = comparison.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Content as string == "Copy report");

                // Every caption the button takes, because a timer puts the first one back.
                var captions = new List<object?>();
                copy.PropertyChanged += (_, e) =>
                {
                    if (e.Property == ContentControl.ContentProperty)
                        captions.Add(e.NewValue);
                };

                var said = ScreenReaderTests.Heard(copy);

                copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.Contains("Copied!", captions);
                Assert.Contains("Copied!", said);
                Assert.Contains(
                    "Plan B is 50.0% slower overall",
                    Pump(ClipboardHelper.TryGetTextAsync(comparison)));

                // Waited for, so that no timer of this test is left to run in another.
                HeadlessUi.WaitUntil(() => copy.Content as string == "Copy report", "the caption did not come back");
                Assert.Null(AutomationProperties.GetName(copy));
                Assert.Equal(AutomationLiveSetting.Off, AutomationProperties.GetLiveSetting(copy));
            });
    }

    // --- The plan pickers ----------------------------------------------------------------------

    [Fact]
    public void ThePlanTabPickerShowsAsMuchOfTheNameAsFitsAndTheRestInATooltip()
    {
        HeadlessUi.Run(() =>
        {
            var folder = Directory.CreateTempSubdirectory("ps912_");
            MainWindow? owner = null;
            try
            {
                var longName = new string('a', 90) + ".sqlplan";
                var first = Path.Combine(folder.FullName, "first-" + longName);
                var second = Path.Combine(folder.FullName, "second-" + longName);
                File.Copy(PlanPath("row_goal_plan.sqlplan"), first);
                File.Copy(PlanPath("key_lookup_plan.sqlplan"), second);

                owner = new MainWindow();
                owner.Show();
                owner.LoadPlanFile(first);
                owner.LoadPlanFile(second);
                Dispatcher.UIThread.RunJobs();

                var compare = owner.FindControl<TabControl>("MainTabControl")!.Items
                    .OfType<TabItem>()
                    .Select(tab => tab.Content)
                    .OfType<DockPanel>()
                    .Select(dock => PlanViewer.App.MainWindow.PlanToolbarRow(dock)!)
                    .SelectMany(toolbar => toolbar.Children.OfType<Button>())
                    .First(button => button.Name == "ComparePlansButton");

                compare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                AssertPicker(
                    Assert.Single(owner.OwnedWindows),
                    Path.GetFileName(first), Path.GetFileName(second));
            }
            finally
            {
                PutAway(owner);
                folder.Delete(recursive: true);
            }
        });
    }

    /// <summary>A query session inside the main window hands Compare to the window's picker. Its
    /// own picker is the one outside it, so the session is moved to a plain window here.</summary>
    [Fact]
    public void TheQuerySessionPickerShowsAsMuchOfTheNameAsFitsAndTheRestInATooltip()
    {
        HeadlessUi.Run(() =>
        {
            MainWindow? owner = null;
            Window? host = null;
            try
            {
                owner = new MainWindow();
                owner.NewQuery_Click(owner, new RoutedEventArgs());

                var queryTab = owner.FindControl<TabControl>("MainTabControl")!.Items
                    .OfType<TabItem>()
                    .Last(tab => tab.Content is QuerySessionControl);
                var session = (QuerySessionControl)queryTab.Content!;
                queryTab.Content = null;

                host = new Window { Content = session, Width = 900, Height = 600 };
                host.Show();

                var first = "first " + new string('a', 90);
                var second = "second " + new string('b', 90);
                Capture(session, "row_goal_plan.sqlplan", first);
                Capture(session, "key_lookup_plan.sqlplan", second);
                Dispatcher.UIThread.RunJobs();

                session.FindControl<Button>("ComparePlansButton")!
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                // The plan on screen, the last one captured, is picked as Plan A (#970).
                AssertPicker(Assert.Single(host.OwnedWindows), second, first);
            }
            finally
            {
                if (host != null)
                {
                    foreach (var owned in host.OwnedWindows.ToList())
                        owned.Close();
                    host.Close();
                }

                PutAway(owner);
            }
        });
    }

    private static void AssertPicker(Window dialog, string labelA, string labelB)
    {
        dialog.UpdateLayout();

        var boxes = dialog.GetVisualDescendants().OfType<ComboBox>().ToList();
        Assert.Equal(2, boxes.Count);

        var widths = boxes.Select(box => box.Bounds.Width).ToList();
        var margin = ((Control)dialog.Content!).Margin.Right;

        foreach (var (box, label) in boxes.Zip([labelA, labelB]))
        {
            // Inside the dialog, and as wide as the row leaves room for.
            var right = box.TranslatePoint(new Point(box.Bounds.Width, 0), dialog)!.Value.X;
            Assert.True(right <= dialog.ClientSize.Width, $"the box ends at {right}, outside the dialog");
            Assert.True(right >= dialog.ClientSize.Width - margin - 1,
                $"the box ends at {right}, short of the {margin} margin at the dialog's edge of {dialog.ClientSize.Width}");

            var shown = box.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == label);
            Assert.Equal(TextTrimming.CharacterEllipsis, shown.TextTrimming);
            Assert.True(shown.Bounds.Width <= box.Bounds.Width);
            Assert.Equal(label, ToolTip.GetTip(box));

            /* #916: the drop-down list keeps within the dialog, and cuts its names short too. It is
               held to the box's width. A real popup is a window of its own, which the dialog does
               not bound the way it bounds a headless one. */
            box.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            var item = (ComboBoxItem)box.ContainerFromIndex(box.SelectedIndex)!;
            var list = box.GetVisualDescendants().OfType<Popup>().Single().Child!;
            Assert.True(list.Bounds.Width > 0, "the list did not open");
            Assert.True(list.Bounds.Width <= box.Bounds.Width + 0.5,
                $"the list is {list.Bounds.Width} wide under a box of {box.Bounds.Width}");
            var listed = item.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == label);
            Assert.Equal(TextTrimming.CharacterEllipsis, listed.TextTrimming);
            Assert.True(listed.Bounds.Width > 0 && listed.Bounds.Width <= list.Bounds.Width,
                $"the name is {listed.Bounds.Width} wide in a list of {list.Bounds.Width}");
            box.IsDropDownOpen = false;
            Dispatcher.UIThread.RunJobs();
        }

        dialog.Width += 200;
        Dispatcher.UIThread.RunJobs();
        dialog.UpdateLayout();

        Assert.All(boxes.Zip(widths), pair =>
            Assert.True(pair.First.Bounds.Width > pair.Second, "the box did not widen with the dialog"));
    }

    private static void Capture(QuerySessionControl session, string planFile, string label)
    {
        var subTabs = session.FindControl<TabControl>("SubTabControl")!;
        var spinnerTab = new TabItem { Header = label, Content = new Grid() };
        subTabs.Items.Add(spinnerTab);
        subTabs.SelectedItem = spinnerTab;

        var xml = File.ReadAllText(PlanPath(planFile)).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        session.ShowCapturedPlan(spinnerTab, xml, label, "select 1;");
    }

    // --- Driving -------------------------------------------------------------------------------

    private static void WithWindow(
        AnalysisResult planA, AnalysisResult planB, Action<MainWindow, Window> assert)
    {
        HeadlessUi.Run(() =>
        {
            var previous = CultureInfo.CurrentCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            MainWindow? owner = null;
            try
            {
                owner = new MainWindow();
                owner.Show();
                ComparisonWindow.Show(owner, planA, planB, "before", "after");
                Dispatcher.UIThread.RunJobs();

                assert(owner, Assert.Single(owner.OwnedWindows));
            }
            finally
            {
                PutAway(owner);
                Thread.CurrentThread.CurrentCulture = previous;
            }
        });
    }

    private static void PutAway(MainWindow? owner)
    {
        if (owner == null) return;

        foreach (var owned in owner.OwnedWindows.ToList())
            owned.Close();

        owner.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static List<string> AllText(Window window) =>
        window.GetVisualDescendants()
            .OfType<TextBlock>()
            .Select(block => block.Text ?? "")
            .ToList();

    private static T Pump<T>(Task<T> task)
    {
        for (var i = 0; i < 100 && !task.IsCompleted; i++)
            Dispatcher.UIThread.RunJobs();

        Assert.True(task.IsCompleted, "the clipboard call never completed");
        return task.GetAwaiter().GetResult();
    }

    private static string PlanPath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Plans", name);

    // --- Construction --------------------------------------------------------------------------

    private static string Report(AnalysisResult planA, AnalysisResult planB) =>
        ComparisonFormatter.Compare(planA, planB, "before", "after");

    private static AnalysisResult Plan(params StatementResult[] statements) =>
        new()
        {
            PlanSource = "test",
            Statements = statements.ToList(),
            Summary = new AnalysisSummary
            {
                TotalStatements = statements.Length,
                HasActualStats = statements.Any(statement => statement.QueryTime != null)
            }
        };

    private static StatementResult Statement(
        string hash,
        string text,
        double cost = 1,
        long? elapsedMs = null,
        int dop = 0,
        string kind = "SELECT",
        (string Type, long Ms)[]? waits = null,
        bool runtime = false)
    {
        var statement = new StatementResult
        {
            StatementText = text,
            StatementType = kind,
            QueryHash = hash,
            EstimatedCost = cost,
            EstimatedRows = 10,
            DegreeOfParallelism = dop
        };

        if (elapsedMs.HasValue)
            statement.QueryTime = new QueryTimeResult { ElapsedTimeMs = elapsedMs.Value, CpuTimeMs = elapsedMs.Value };

        foreach (var (type, ms) in waits ?? [])
            statement.WaitStats.Add(new WaitStatResult { WaitType = type, WaitTimeMs = ms });

        if (runtime)
            statement.OperatorTree = new OperatorResult { PhysicalOp = "Clustered Index Scan", ActualRows = 10 };

        return statement;
    }
}
