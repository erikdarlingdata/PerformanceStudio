using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Helpers;
using PlanViewer.App.Mcp;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1055: the memory grant wait in the headline, one SELECT in two procedures, a wait that fell out of
/// the top ten, read counters the plan does not have, and plans whose tabs have one name.
/// </summary>
[Collection("SettingsFileStore serial")]
public class ComparisonIssue1055Tests
{
    // --- Grant wait ----------------------------------------------------------------------------

    [Fact]
    public void TheHeadlineCountsTheWaitForAMemoryGrant()
    {
        var result = Compare(Query(Timed(4000) + Grant(0)), Query(Timed(3000) + Grant(10000)));
        var statement = result.Statements.Single();

        // 4 seconds against 13.
        Assert.Contains("225% slower", result.Verdict!.Text);
        Assert.Equal(ComparisonDirection.Worse, result.Verdict.Direction);
        Assert.Contains("grant wait", result.Verdict.Basis);
        Assert.Equal(ComparisonDirection.Worse, statement.NetDirection);
        Assert.Equal(result.Verdict.Basis, statement.NetBasis);

        var wait = Metric(result, "Grant wait")!;
        Assert.Equal((0d, 10000d), (wait.ValueA, wait.ValueB));
        Assert.Equal(ComparisonDirection.Worse, wait.Direction);
        Assert.Equal(ComparisonDirection.Better, Metric(result, "Runtime")!.Direction);
    }

    [Fact]
    public void WithoutAGrantWaitTheHeadlineStaysOnElapsedTime()
    {
        var result = Compare(Query(Timed(4000) + Grant(0)), Query(Timed(3000) + Grant(0)));

        Assert.Equal("Plan B is 25.0% faster overall", result.Verdict!.Text);
        Assert.Equal("elapsed time", result.Verdict.Basis);
        Assert.Null(Metric(result, "Grant wait"));
    }

    [Fact]
    public void AGrantWithNoRecordedWaitIsNotAWaitOfZero()
    {
        // The last known actual plan of a query has the grant and not the wait.
        var result = Compare(Query(Timed(4000) + Grant(10000)), Query(Timed(3000) + Grant(null)));

        var wait = Metric(result, "Grant wait")!;
        Assert.Null(wait.ValueB);
        Assert.Null(wait.DeltaLabel);
        Assert.Equal("not recorded", wait.DisplayB);
        Assert.Equal("elapsed time", result.Verdict!.Basis);
        Assert.Contains("not included", result.Verdict.Text);
    }

    /// <summary>The plan's own wait for the grant counts, as it does in the benefit percents.</summary>
    [Fact]
    public void AGrantWaitThatOnlyTheWaitStatsHaveCounts()
    {
        var result = Compare(
            Query(Timed(4000) + Grant(0)),
            Query(Waits(("RESOURCE_SEMAPHORE", 10000)) + Timed(3000) + Grant(null)));

        var wait = Metric(result, "Grant wait")!;
        Assert.Equal((0d, 10000d), (wait.ValueA, wait.ValueB));
        Assert.Contains("grant wait", result.Verdict!.Basis);
    }

    /// <summary>Most grants wait 0 ms, so a 0 in one plan must not hide that the other is unknown.</summary>
    [Fact]
    public void AGrantWaitThatIsNotRecordedIsSaidAgainstAWaitOfZero()
    {
        var zero = Query(Timed(4000) + Grant(0));
        var unknown = Query(Timed(3000) + Grant(null));

        var forward = Compare(zero, unknown);
        var wait = Metric(forward, "Grant wait")!;
        Assert.Equal(("0ms", "not recorded"), (wait.DisplayA, wait.DisplayB));
        Assert.Null(wait.DeltaLabel);
        Assert.Contains("not included", forward.Verdict!.Text);

        var back = Compare(unknown, zero);
        wait = Metric(back, "Grant wait")!;
        Assert.Equal(("not recorded", "0ms"), (wait.DisplayA, wait.DisplayB));
        Assert.Contains("not included", back.Verdict!.Text);

        var neither = Compare(unknown, unknown);
        Assert.Null(Metric(neither, "Grant wait"));
        Assert.Contains("not included", neither.Verdict!.Text);
    }

    /// <summary>A plan writes GrantedMemory="0" and no wait for a statement that asked for no grant.</summary>
    [Fact]
    public void AStatementWithNoGrantDidNotWaitForOne()
    {
        const string noGrant =
            "<MemoryGrantInfo SerialRequiredMemory=\"0\" SerialDesiredMemory=\"0\" GrantedMemory=\"0\" MaxUsedMemory=\"0\" />";
        var small = Query(Timed(3000) + noGrant);

        foreach (var other in new[] { small, Query(Timed(4000) + Grant(0)), Query(Timed(4000)) })
        {
            var result = Compare(other, small);
            Assert.Null(Metric(result, "Grant wait"));
            Assert.DoesNotContain("grant wait", result.Verdict!.Text);
        }
    }

    // --- One SELECT in two procedures ----------------------------------------------------------

    /// <summary>
    /// An actual plan has each statement of a procedure on its own, with no procedure around it. In a
    /// database with Query Store on, the statement has the procedure's object id, and 0 is the batch.
    /// </summary>
    [Fact]
    public void OneSelectInTwoProceduresPairsByObjectIdInActualPlans()
    {
        var result = Compare(
            Plan(Ran(5, 1), Ran(6, 100), Ran(0, 10000)),
            Plan(Ran(0, 10000), Ran(6, 100), Ran(5, 1)));

        Assert.Equal(3, result.Statements.Count);
        Assert.All(result.Statements, s => Assert.Equal(ComparisonDirection.Neutral, s.NetDirection));
    }

    [Theory]
    [InlineData(15, 16)]
    [InlineData(6, 7)] // Another database can give the id of p2 to its p1.
    [InlineData(6, 0)]
    [InlineData(null, null)] // Query Store is off there.
    public void ObjectIdsThatSayNothingLeaveTheOrder(int? first, int? second)
    {
        var ids = Plan(Ran(5, 1), Ran(6, 100));
        var other = Plan(Ran(first, 1), Ran(second, 100));

        foreach (var result in new[] { Compare(ids, other), Compare(other, ids) })
        {
            Assert.Equal(2, result.Statements.Count);
            Assert.All(result.Statements, s => Assert.Equal(ComparisonDirection.Neutral, s.NetDirection));
        }
    }

    /// <summary>
    /// The ids are the same two, on the SELECTs in the other order. In one database that is what they
    /// say. In two databases the ids are equal by chance, and the order of the statements decides.
    /// </summary>
    [Theory]
    [InlineData("dev", "dev", "DEV", "dev", true)]
    [InlineData("dev", "dev", null, null, true)]
    [InlineData("dev", "dev", "dev", "shared", true)]
    [InlineData("dev", "dev", "tempdb", "tempdb", true)]
    [InlineData("dev", "dev", "prod", "prod", false)]
    [InlineData("dev", "shared", "prod", "shared", false)]
    public void EqualObjectIdsCountOnlyWhenThePlansDoNotNameTwoDatabases(
        string? a1, string? a2, string? b1, string? b2, bool idsCount)
    {
        var a = Plan(Ran(5, 1, a1), Ran(6, 100, a2));
        var b = Plan(Ran(6, 1, b1), Ran(5, 100, b2));

        AssertPairedByIds(idsCount, Compare(a, b));
        AssertPairedByIds(idsCount, Compare(b, a));
    }

    [Theory]
    [InlineData("s1", "dev", "S1", "dev", true)]
    [InlineData("s1", "dev", "s1", null, true)]
    [InlineData("s1", "dev", null, null, true)]
    [InlineData("s1", "dev", "s2", "dev", false)]
    [InlineData("s1", "dev", "s1", "prod", false)]
    [InlineData("s1", "Sales", "s1", "sales", false)] // A case-sensitive server can hold both.
    public void EqualObjectIdsCountOnlyWhenTheServerFactsDoNotNameTwoDatabases(
        string? serverA, string? databaseA, string? serverB, string? databaseB, bool idsCount)
    {
        var a = ResultMapper.Map(ShowPlanParser.Parse(Xml(Ran(5, 1), Ran(6, 100))), "test", Facts(serverA, databaseA));
        var b = ResultMapper.Map(ShowPlanParser.Parse(Xml(Ran(6, 1), Ran(5, 100))), "test", Facts(serverB, databaseB));

        AssertPairedByIds(idsCount, Compare(a, b));
        AssertPairedByIds(idsCount, Compare(b, a));
    }

    /// <summary>The window's own Compare Plans passes on what each tab knows about its server.</summary>
    [Theory]
    [InlineData("s1", true)]
    [InlineData("s2", false)]
    public void TheWindowComparesWithTheServerFactsOfTheTabs(string serverB, bool idsCount)
    {
        HeadlessUi.Run(() =>
        {
            var folder = Directory.CreateTempSubdirectory("ps1055");
            var window = new MainWindow { Width = 1280, Height = 800 };
            try
            {
                window.Show();
                window.MainTabControl.Items.Clear();
                foreach (var (name, xml) in new[]
                         {
                             ("a.sqlplan", Xml(Ran(5, 1, "dev"), Ran(6, 100, "dev"))),
                             ("b.sqlplan", Xml(Ran(6, 1, "dev"), Ran(5, 100, "dev")))
                         })
                {
                    var path = Path.Combine(folder.FullName, name);
                    System.IO.File.WriteAllText(path, xml);
                    window.LoadPlanFile(path);
                }
                var plans = window.CollectAllPlanTabs();
                plans[0].viewer.Metadata = Facts("s1", null);
                plans[1].viewer.Metadata = Facts(serverB, null);

                window.ShowCompareDialog(plans[0].viewer);
                Dispatcher.UIThread.RunJobs();
                Assert.Single(window.OwnedWindows).GetLogicalDescendants().OfType<Button>()
                    .Single(button => Equals(button.Content, "Compare Plans"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var comparison = Assert.Single(window.OwnedWindows);
                var changes = comparison.GetLogicalDescendants().OfType<TextBlock>()
                    .Count(block => block.Text?.Contains('%') == true);
                comparison.Close();
                Dispatcher.UIThread.RunJobs();

                // Paired by id, each SELECT has a cost that changed. Paired in order, none has.
                Assert.Equal(idsCount, changes > 0);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
                folder.Delete(true);
            }
        });
    }

    /// <summary>Paired by id, one SELECT got better and one worse. Paired in order, neither changed.</summary>
    private static void AssertPairedByIds(bool byIds, ComparisonResult result) =>
        Assert.Equal(
            byIds ? [ComparisonDirection.Better, ComparisonDirection.Worse]
                : [ComparisonDirection.Neutral, ComparisonDirection.Neutral],
            result.Statements.Select(s => s.NetDirection).OrderBy(d => d.ToString()).ToArray());

    private static ServerMetadata? Facts(string? server, string? database) => server == null ? null : new ServerMetadata
    {
        ServerName = server,
        Database = database == null ? null : new DatabaseMetadata { Name = database }
    };

    /// <summary>
    /// Only the estimated plan names the procedure. A statement without one is of the batch there and
    /// of nobody knows what in the actual plan, so the two say nothing about each other.
    /// </summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData(5, 0)]
    public void ProcedureNamesInOnePlanOnlyLeaveTheOrder(int? inProcedure, int? inBatch)
    {
        var estimated = Plan(Exec("dbo.p", 1), Select("", 100));
        var actual = Plan(Ran(inProcedure, 1), Ran(inBatch, 100));

        foreach (var result in new[] { Compare(actual, estimated), Compare(estimated, actual) })
        {
            var pairs = result.Statements.Where(s => s.Presence == StatementPresence.Both).ToList();
            Assert.Equal(2, pairs.Count);
            Assert.All(pairs, s => Assert.Equal(ComparisonDirection.Neutral, s.NetDirection));
        }
    }

    [Fact]
    public void TwoProceduresWithOneNamePairWithinTheirSchema()
    {
        var result = Compare(
            Plan(Exec("dbo.p", 1), Exec("sales.p", 100)),
            Plan(Exec("db.[sales].p", 100), Exec("db.dbo.p", 1)));

        Assert.All(result.Statements.Where(s => s.StatementText.StartsWith("SELECT", StringComparison.Ordinal)),
            s => Assert.Equal(ComparisonDirection.Neutral, s.NetDirection));
    }

    [Theory]
    [InlineData("dbo.p1", "dbo.p2")]
    // A plan has the name as the caller typed it.
    [InlineData("p1", "tempdb.dbo.[p2]")]
    public void OneSelectInTwoProceduresPairsWithinItsProcedure(string first, string second)
    {
        var result = Compare(
            Plan(Exec("dbo.p1", 1), Exec("dbo.p2", 100)),
            Plan(Exec(second, 100), Exec(first, 1)));

        var selects = result.Statements.Where(s => s.StatementText.StartsWith("SELECT", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, selects.Count);
        Assert.All(selects, s => Assert.Equal(ComparisonDirection.Neutral, s.NetDirection));
    }

    [Fact]
    public void OneProcedureWithTwoCallersPairsWithinItsCaller()
    {
        string Outer(string name, double cost) => Exec(name, 5, Exec("dbo.shared", cost));

        var result = Compare(
            Plan(Outer("dbo.a", 1), Outer("dbo.b", 100)),
            Plan(Outer("dbo.b", 100), Outer("dbo.a", 1)));

        Assert.All(result.Statements, s => Assert.Equal(
            (StatementPresence.Both, ComparisonDirection.Neutral), (s.Presence, s.NetDirection)));
    }

    [Fact]
    public void ARenamedProcedureStillCompares()
    {
        // p2 is in both plans. p1 was renamed, and takes what p2 leaves.
        var result = Compare(
            Plan(Exec("dbo.p1", 1), Exec("dbo.p2", 100)),
            Plan(Exec("dbo.p2", 100), Exec("dbo.renamed", 1)));

        Assert.All(result.Statements, s => Assert.Equal(StatementPresence.Both, s.Presence));
        Assert.All(result.Statements.Where(s => s.StatementText.StartsWith("SELECT", StringComparison.Ordinal)),
            s => Assert.Equal(ComparisonDirection.Neutral, s.NetDirection));
    }

    [Fact]
    public void RewrittenStatementsPairByPositionWithinTheirProcedure()
    {
        var result = Compare(
            Plan(Exec("dbo.p1", 1, hash: "0x01"), Exec("dbo.p2", 100, hash: "0x02")),
            Plan(Exec("dbo.p2", 100, hash: "0x03", text: "SELECT 2"), Exec("dbo.p1", 1, hash: "0x04", text: "SELECT 1")));

        var selects = result.Statements.Where(s => s.MatchedBy == StatementMatchBasis.Position).ToList();
        Assert.Equal(2, selects.Count);
        Assert.All(selects, s => Assert.Equal(ComparisonDirection.Neutral, s.NetDirection));
    }

    [Fact]
    public void TheNewFactsStayOutOfTheJson()
    {
        var analysis = Plan(Exec("dbo.p1", 1));
        Assert.Contains(analysis.Statements, s => s.ModulePath == "dbo.p1");

        var json = JsonSerializer.Serialize(analysis);
        Assert.DoesNotContain("ModulePath", json);
        Assert.DoesNotContain("NotRecorded", json);

        var ran = Plan(Ran(5, 1));
        Assert.Equal(5, ran.Statements.Single().ParentObjectId);
        Assert.DoesNotContain("ParentObjectId", JsonSerializer.Serialize(ran));
    }

    // --- Top ten waits -------------------------------------------------------------------------

    [Fact]
    public void AWaitMissingFromAFullListIsNeitherEliminatedNorNew()
    {
        var some = Query(Timed(100) + Waits(("LCK_M_S", 40)));
        var full = Query(Timed(100) + Waits(
            Enumerable.Range(1, 10).Select(i => ($"WAIT_{i}", 50 + i)).ToArray()));

        var forward = Compare(some, full);
        var lost = forward.Statements.Single().Waits.Single(w => w.WaitType == "LCK_M_S");
        Assert.Null(lost.DeltaLabel);
        Assert.Equal(ComparisonDirection.Neutral, lost.Direction);
        Assert.Null(lost.WaitTimeMsB);
        Assert.Contains("top 10", lost.DisplayB);
        Assert.Contains("51ms", lost.DisplayB);
        Assert.Contains("at most 51ms", ComparisonFormatter.Compare(forward));

        var back = Compare(full, some);
        var gained = back.Statements.Single().Waits.Single(w => w.WaitType == "LCK_M_S");
        Assert.Null(gained.DeltaLabel);
        Assert.Contains("51ms", gained.DisplayA);

        // The short list holds every wait there was.
        Assert.Equal("eliminated", back.Statements.Single().Waits.Single(w => w.WaitType == "WAIT_1").DeltaLabel);
    }

    [Fact]
    public void AWaitMissingFromAListOfNineIsEliminated()
    {
        var nine = Query(Timed(100) + Waits(Enumerable.Range(1, 9).Select(i => ($"WAIT_{i}", 50 + i)).ToArray()));

        var result = Compare(Query(Timed(100) + Waits(("LCK_M_S", 40))), nine);

        Assert.Equal("eliminated", result.Statements.Single().Waits.Single(w => w.WaitType == "LCK_M_S").DeltaLabel);
        Assert.DoesNotContain("at most", ComparisonFormatter.Compare(result));
    }

    // --- Read counters -------------------------------------------------------------------------

    private const string AllReads =
        "ActualLogicalReads=\"900\" ActualPhysicalReads=\"30\" ActualReadAheads=\"20\" "
        + "ActualLobLogicalReads=\"10\" ActualLobPhysicalReads=\"5\" ActualLobReadAheads=\"4\"";

    [Fact]
    public void ReadsThePlanDoesNotHaveAreNotAnImprovement()
    {
        var with = Query(Timed(100) + Scan(AllReads));
        var without = Query(Timed(100) + Scan(""));

        foreach (var label in new[]
                 {
                     "Logical reads", "Physical reads", "Read-ahead reads",
                     "LOB logical reads", "LOB physical reads", "LOB read-ahead reads"
                 })
        {
            var forward = Metric(Compare(with, without), label)!;
            Assert.Equal("not recorded", forward.DisplayB);
            Assert.Null(forward.DeltaLabel);
            Assert.Equal(ComparisonDirection.Neutral, forward.Direction);

            var back = Metric(Compare(without, with), label)!;
            Assert.Equal("not recorded", back.DisplayA);
            Assert.Null(back.DeltaLabel);
        }
    }

    [Fact]
    public void ACounterOfZeroIsStillAnImprovement()
    {
        var zero = Query(Timed(100) + Scan("ActualLogicalReads=\"0\""));

        Assert.Equal("eliminated",
            Metric(Compare(Query(Timed(100) + Scan(AllReads)), zero), "Logical reads")!.DeltaLabel);
    }

    [Fact]
    public void AnOperatorThatReadsNoDataNeedsNoCounter()
    {
        // A constant scan has no read counters in any plan. A join does not always have them.
        var constant = Query(Timed(100) + Scan("", "Constant Scan"));

        Assert.Equal("eliminated",
            Metric(Compare(Query(Timed(100) + Scan(AllReads)), constant), "Logical reads")!.DeltaLabel);
    }

    /// <summary>
    /// A user's function has read counters in an actual plan and none in a last known one. A system
    /// function, such as a DMV, has them in neither.
    /// </summary>
    [Theory]
    [InlineData("Database=\"[db]\" Schema=\"[dbo]\" Table=\"[f]\"", "not recorded", null)]
    [InlineData("Table=\"[SYSREQUESTS]\"", "0", "eliminated")]
    public void AFunctionWithoutItsCountersIsNotRecordedOnlyWhenItShouldHaveThem(
        string function, string shown, string? delta)
    {
        var last = Query(Timed(100) + Scan("", "Table-valued function",
            $"<TableValuedFunction><Object {function} /></TableValuedFunction>"));

        var reads = Metric(Compare(Query(Timed(100) + Scan(AllReads)), last), "Logical reads")!;

        Assert.Equal((shown, delta), (reads.DisplayB, reads.DeltaLabel));
    }

    [Fact]
    public void WaitsAreNotEliminatedByAPlanThatLeavesOutItsCounters()
    {
        // The last known actual plan of a query has its times and neither its reads nor its waits.
        var result = Compare(
            Query(Waits(("LCK_M_S", 40)) + Timed(100) + Scan(AllReads)), Query(Timed(100) + Scan("")));

        var wait = result.Statements.Single().Waits.Single();
        Assert.Equal("not recorded", wait.DisplayB);
        Assert.Null(wait.DeltaLabel);
    }

    // --- Tab names -----------------------------------------------------------------------------

    [Fact]
    public void FilesWithOneNameShowTheShortestFolderThatDiffers()
    {
        Assert.Equal(
            ["x.sqlplan (one)", "x.sqlplan (two)", "y.sqlplan"],
            Labels(File("x.sqlplan", @"C:\a\one\x.sqlplan"), File("x.sqlplan", @"C:\a\two\x.sqlplan"),
                File("y.sqlplan", @"C:\a\two\y.sqlplan")));

        var sep = Path.DirectorySeparatorChar;
        Assert.Equal(
            [$"x.sqlplan (a{sep}same)", $"x.sqlplan (b{sep}same)", "x.sqlplan (other)"],
            Labels(File("x.sqlplan", "/a/same/x.sqlplan"), File("x.sqlplan", "/b/same/x.sqlplan"),
                File("x.sqlplan", "/b/other/x.sqlplan")));
    }

    [Fact]
    public void FoldersThatDifferInCaseAreTwoWhereTheFileSystemSaysSo() =>
        Assert.Equal(
            OperatingSystem.IsWindows()
                ? ["x.sqlplan (One, 1)", "x.sqlplan (One, 2)"]
                : ["x.sqlplan (One)", "x.sqlplan (one)"],
            Labels(File("x.sqlplan", "/a/One/x.sqlplan"), File("x.sqlplan", "/a/one/x.sqlplan")));

    [Fact]
    public void TwoFilesRenamedToOneNameShowTheirFileNames() =>
        Assert.Equal(["Slow (x.sqlplan)", "Slow (y.sqlplan)"],
            Labels(File("Slow", "/a/x.sqlplan"), File("Slow", "/a/y.sqlplan")));

    [Fact]
    public void CapturedPlansWithOneNameShowWhatDiffers()
    {
        var time = new DateTime(2026, 1, 2, 10, 20, 30);
        PlanPickerLabels.Source Run(string server, string database, int second) =>
            new("Actual Plan", Server: server, Database: database, Time: time.AddSeconds(second));

        Assert.Equal(["Actual Plan (s1)", "Actual Plan (s2)"], Labels(Run("s1", "d", 0), Run("s2", "d", 1)));
        Assert.Equal(["Actual Plan (d1)", "Actual Plan (d2)"], Labels(Run("s", "d1", 0), Run("s", "d2", 1)));

        Assert.Equal(
            [$"Actual Plan ({time:T})", $"Actual Plan ({time.AddSeconds(5):T})"],
            Labels(Run("s", "d", 0), Run("s", "d", 5)));
    }

    [Fact]
    public void WhatCannotBeToldApartGetsANumberThatNoOtherTabHas() =>
        Assert.Equal(["Pasted Plan (1)", "Pasted Plan (3)", "Pasted Plan (2)"],
            Labels(new("Pasted Plan"), new("Pasted Plan"), new("Pasted Plan (2)")));

    [Fact]
    public void BothPickersListAndCompareTheSameDistinctNames()
    {
        HeadlessUi.Run(() =>
        {
            var folder = Directory.CreateTempSubdirectory("ps1055");
            var window = new MainWindow { Width = 1280, Height = 800 };
            try
            {
                window.Show();
                // A plan that an earlier test left open is restored here.
                window.MainTabControl.Items.Clear();
                foreach (var name in new[] { "one", "two" })
                {
                    var path = Path.Combine(folder.CreateSubdirectory(name).FullName, "before.sqlplan");
                    System.IO.File.Copy(Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"), path);
                    window.LoadPlanFile(path);
                }
                var plans = window.CollectAllPlanTabs();
                Assert.Equal(["before.sqlplan", "before.sqlplan"], plans.Select(p => p.label));

                window.ShowCompareDialog(plans[0].viewer);
                AssertPicker(window);

                window.NewQuery_Click(window, new RoutedEventArgs());
                var session = ((TabItem)window.MainTabControl.SelectedItem!).Content!;
                session.GetType().GetMethod("ShowComparePickerDialog",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(session, [plans]);
                AssertPicker(window);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
                folder.Delete(true);
            }
        });
    }

    private static void AssertPicker(MainWindow window)
    {
        string[] expected = ["before.sqlplan (one)", "before.sqlplan (two)"];
        Dispatcher.UIThread.RunJobs();
        var dialog = Assert.Single(window.OwnedWindows);
        Assert.All(dialog.GetLogicalDescendants().OfType<ComboBox>(),
            box => Assert.Equal(expected, box.ItemsSource!.Cast<string>()));

        dialog.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, "Compare Plans"))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        var comparison = Assert.Single(window.OwnedWindows);
        var texts = comparison.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.All(expected, label => Assert.Contains(texts, text => text?.Contains(label) == true));
        comparison.Close();
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void TheMcpComparisonOfTwoPlansWithOneNameShowsTheirSessionIds()
    {
        var manager = new PlanSessionManager();
        foreach (var id in new[] { "id-one", "id-two" })
            manager.Register(new PlanSession
            {
                SessionId = id, Label = "Same", Source = "file",
                Plan = ShowPlanParser.Parse(Xml(Select("", 1)))
            });

        var text = McpPlanTools.ComparePlans(manager, "id-one", "id-two");

        Assert.Contains("Plan A: Same (id-one)", text);
        Assert.Contains("Plan B: Same (id-two)", text);
    }

    // --- Construction --------------------------------------------------------------------------

    private static PlanPickerLabels.Source File(string label, string path) => new(label, Path: path);

    private static System.Collections.Generic.IReadOnlyList<string> Labels(params PlanPickerLabels.Source[] sources) =>
        PlanPickerLabels.Distinguish(sources);

    private static ComparisonResult Compare(AnalysisResult a, AnalysisResult b) =>
        ComparisonFormatter.Build(a, b, "A", "B");

    private static ComparisonMetric? Metric(ComparisonResult result, string label) =>
        result.Statements.Single().Metrics.SingleOrDefault(m => m.Label == label);

    private static AnalysisResult Query(string inQueryPlan) => Plan(Select(inQueryPlan, 1));

    private static AnalysisResult Plan(params string[] statements)
    {
        var plan = ShowPlanParser.Parse(Xml(statements));
        Assert.Null(plan.ParseError);
        return ResultMapper.Map(plan, "test");
    }

    private static string Xml(params string[] statements) =>
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.564\" Build=\"16.0.4210.1\">"
        + $"<BatchSequence><Batch><Statements>{string.Concat(statements)}</Statements></Batch></BatchSequence></ShowPlanXML>";

    private static string Select(string inQueryPlan, double cost, string hash = "0xAA", string text = "SELECT x FROM t",
        string attributes = "") =>
        FormattableString.Invariant(
            $"<StmtSimple {attributes} StatementText=\"{text}\" StatementType=\"SELECT\" QueryHash=\"{hash}\" StatementSubTreeCost=\"{cost}\"><QueryPlan>{inQueryPlan}</QueryPlan></StmtSimple>");

    /// <summary>The SELECT as an actual plan has it, with the id of its procedure when there is one.</summary>
    private static string Ran(int? parent, double cost, string? database = null) =>
        Select(database == null ? "" : Scan("", inner:
                $"<IndexScan><Object Database=\"[{database}]\" Schema=\"[dbo]\" Table=\"[t]\" /></IndexScan>"),
            cost, attributes: parent is { } id ? $"ParentObjectId=\"{id}\"" : "");

    /// <summary>A call of a procedure that runs one SELECT, and <paramref name="inner"/> after it.</summary>
    private static string Exec(string name, double cost, string inner = "", string hash = "0xAA", string text = "SELECT x FROM t") =>
        $"<StmtSimple StatementText=\"EXEC {name}\" StatementType=\"EXECUTE PROC\"><StoredProc ProcName=\"{name}\">"
        + $"<Statements>{Select("", cost, hash, text)}{inner}</Statements></StoredProc></StmtSimple>";

    private static string Timed(long elapsedMs) => $"<QueryTimeStats CpuTime=\"1\" ElapsedTime=\"{elapsedMs}\" />";

    private static string Grant(long? waitMs) =>
        "<MemoryGrantInfo SerialRequiredMemory=\"512\" SerialDesiredMemory=\"1024\" GrantedMemory=\"1024\" MaxUsedMemory=\"512\""
        + (waitMs is { } ms ? $" GrantWaitTime=\"{ms}\"" : "") + " />";

    private static string Waits(params (string Type, int Ms)[] waits) =>
        "<WaitStats>"
        + string.Concat(waits.Select(w => $"<Wait WaitType=\"{w.Type}\" WaitTimeMs=\"{w.Ms}\" WaitCount=\"1\" />"))
        + "</WaitStats>";

    private static string Scan(string reads, string op = "Clustered Index Scan", string inner = "") =>
        $"<RelOp NodeId=\"0\" PhysicalOp=\"{op}\" LogicalOp=\"{op}\" EstimateRows=\"1\" EstimatedTotalSubtreeCost=\"1\">"
        + $"<RunTimeInformation><RunTimeCountersPerThread Thread=\"0\" ActualRows=\"1\" ActualExecutions=\"1\" {reads} />"
        + $"</RunTimeInformation>{inner}</RelOp>";
}
