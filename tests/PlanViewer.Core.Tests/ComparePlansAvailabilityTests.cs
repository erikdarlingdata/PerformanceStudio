using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #447: Compare Plans stayed disabled when the two plans lived in two different query sessions,
/// which is the ordinary case — run a query, rewrite it, run it again in a second tab. The button's
/// enablement counted only the session's OWN plan tabs, while the picker behind it had always been
/// able to see across sessions. The reporter had to save a plan and reopen it to get at a comparison
/// the app could already do.
///
/// <para><b>The first version of this file is why the issue was reopened.</b> It built its scenario
/// out of plan FILES on purpose, reasoning that getting a plan into a session needed a live SQL
/// Server and that the defect did not require one. The second half of that was true and the first
/// half was the bug: a plan file opens a window-level tab, which is the one path that was already
/// recomputing. Every test passed against a build in which running two queries — the thing being
/// reported — still left both buttons dead.</para>
///
/// <para>So the tests below drive the paths a plan actually arrives by. What still needs a server is
/// the round trip that produces plan XML, and only that: the landing step each path performs with
/// the XML in hand is reachable directly, and is where the whole defect lived.</para>
/// </summary>
public class ComparePlansAvailabilityTests
{
    /// <summary>
    /// The report, verbatim: a query run in one tab, another query run in a second tab, Compare
    /// disabled in both. Driven through the same <c>ShowCapturedPlan</c> both execution paths use
    /// once the server has answered.
    /// </summary>
    [Fact]
    public void RunningAQueryInEachOfTwoSessionsOffersCompareInBoth()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();

            var first = NewSession(window);
            var second = NewSession(window);

            RunQuery(first, "row_goal_plan.sqlplan", "Plan 1");

            Assert.All(new[] { first, second }, session => Assert.False(
                CompareButton(session).IsEnabled,
                "one plan cannot be compared against anything"));

            RunQuery(second, "key_lookup_plan.sqlplan", "Plan 1");

            Assert.All(new[] { first, second }, session => Assert.True(
                CompareButton(session).IsEnabled,
                "a query has now run in each session, which is the whole of the report"));
        });
    }

    /// <summary>
    /// Two queries run in the SAME session, which is the case the pre-#449 arithmetic did handle.
    /// Here because that arithmetic no longer exists — the count comes from the window now, and a
    /// window-wide count has its own way of getting a single session wrong.
    /// </summary>
    [Fact]
    public void RunningTwoQueriesInOneSessionOffersCompareThere()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            var session = NewSession(window);

            RunQuery(session, "row_goal_plan.sqlplan", "Plan 1");
            RunQuery(session, "key_lookup_plan.sqlplan", "Plan 2");

            Assert.True(CompareButton(session).IsEnabled);
        });
    }

    /// <summary>
    /// The Query Store path, which opens its plans by adding tabs rather than filling one in, and a
    /// plan tab being closed again. Both used to say so with a call written out at the site; they
    /// now go through the same watcher as everything else, so they need pinning where they did not
    /// before.
    /// </summary>
    [Fact]
    public void QueryStorePlansOfferCompare_AndClosingOneTakesItAway()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            var session = NewSession(window);

            session.OnQueryStorePlansSelected(null, new List<QueryStorePlan>
            {
                QueryStorePlanFrom(11, "row_goal_plan.sqlplan"),
                QueryStorePlanFrom(22, "key_lookup_plan.sqlplan")
            });

            Assert.True(CompareButton(session).IsEnabled,
                "two Query Store plans are open in this session");

            ClosePlanTab(session);

            Assert.False(CompareButton(session).IsEnabled,
                "one of the two was closed, so there is nothing left to compare against");
        });
    }

    /// <summary>
    /// Run Repro on a window-level plan tab, which produces its plan the same way an executed
    /// query does — into a tab that has been showing a spinner since the query was sent, and so is
    /// not an addition to anything.
    /// </summary>
    [Fact]
    public void AnActualPlanArrivingInAnExistingWindowTabIsNoticed()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();

            window.LoadPlanFile(PlanPath("row_goal_plan.sqlplan"));
            var session = NewSession(window);

            Assert.False(CompareButton(session).IsEnabled);

            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var spinnerTab = new TabItem { Header = "Actual Plan", Content = new Grid() };
            tabs.Items.Add(spinnerTab);

            var viewer = new PlanViewerControl();
            Assert.True(viewer.LoadPlan(PlanXml("key_lookup_plan.sqlplan"), "Actual Plan"));
            spinnerTab.Content = window.CreatePlanTabContent(viewer);

            Assert.True(CompareButton(session).IsEnabled,
                "the window gained a second plan without gaining a tab");
        });
    }

    [Fact]
    public void ASessionOffersCompareWhenThePlansAreElsewhereInTheWindow()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();

            window.LoadPlanFile(PlanPath("row_goal_plan.sqlplan"));
            window.LoadPlanFile(PlanPath("key_lookup_plan.sqlplan"));
            window.NewQuery_Click(window, new RoutedEventArgs());

            /* None of these sessions hold plans of their own — precisely the state that used to
               disable the button, and precisely the state the reporter was in. Asserted across every
               session rather than one, because the fix has to reach all of them. */
            var sessions = Sessions(window).ToList();
            Assert.NotEmpty(sessions);
            Assert.All(sessions, session => Assert.Empty(session.GetPlanTabs()));
            Assert.All(sessions, session => Assert.True(
                CompareButton(session).IsEnabled,
                "two plans are open in this window, so every session should offer to compare them"));
        });
    }

    [Fact]
    public void ASingleOpenPlanIsStillNotEnoughToCompare()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();

            window.LoadPlanFile(PlanPath("row_goal_plan.sqlplan"));
            window.NewQuery_Click(window, new RoutedEventArgs());

            Assert.All(Sessions(window), session => Assert.False(
                CompareButton(session).IsEnabled,
                "one plan cannot be compared against anything"));
        });
    }

    /// <summary>
    /// The part that needed a window-wide refresh rather than a per-session one: a plan opening in
    /// one place has to light the button up everywhere else, including in sessions that existed
    /// before it arrived.
    /// </summary>
    [Fact]
    public void OpeningASecondPlanEnablesCompareInASessionThatAlreadyExisted()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();

            window.NewQuery_Click(window, new RoutedEventArgs());
            window.LoadPlanFile(PlanPath("row_goal_plan.sqlplan"));

            var sessions = Sessions(window).ToList();
            Assert.NotEmpty(sessions);
            Assert.All(sessions, session => Assert.False(CompareButton(session).IsEnabled));

            window.LoadPlanFile(PlanPath("key_lookup_plan.sqlplan"));

            Assert.All(sessions, session => Assert.True(CompareButton(session).IsEnabled,
                "the session existed before the second plan did, and must still notice it"));
        });
    }

    /// <summary>
    /// A session that leaves for its own window leaves the window-wide count behind: detached,
    /// it can only ever compare its own plans, and the sub-tab watcher that keeps the button
    /// honest fires on sub-tab changes — of which a detach makes none. The button used to keep
    /// its pre-detach answer until the next plan landed, offering a comparison whose second
    /// plan was in a window it could no longer reach.
    /// </summary>
    [Fact]
    public void DetachingASessionRecomputesCompareFromItsOwnPlans()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();

            window.LoadPlanFile(PlanPath("row_goal_plan.sqlplan"));
            var session = NewSession(window);
            RunQuery(session, "key_lookup_plan.sqlplan", "Plan 1");

            Assert.True(CompareButton(session).IsEnabled,
                "docked, the window's plan and the session's own make a pair");

            var tab = window.FindControl<TabControl>("MainTabControl")!.Items
                .OfType<TabItem>().First(t => t.Content == session);
            var detached = window.DetachTabToWindow(tab)!;

            Assert.False(CompareButton(session).IsEnabled,
                "detached, the session holds one plan and the window's other one is out of reach");

            /* And coming back is noticed without any hand-written call: re-docking adds a tab,
               which is exactly what the window's collection watcher listens for. */
            RedockButton(detached).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.True(CompareButton(session).IsEnabled, "docked again, the pair is back");
        });
    }

    /// <summary>
    /// The other direction of the same recompute: a session that owns a pair keeps its button
    /// through a detach, because the honest own-plans answer is still yes.
    /// </summary>
    [Fact]
    public void ADetachedSessionWithTwoOwnPlansKeepsCompare()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            var session = NewSession(window);
            RunQuery(session, "row_goal_plan.sqlplan", "Plan 1");
            RunQuery(session, "key_lookup_plan.sqlplan", "Plan 2");

            var tab = window.FindControl<TabControl>("MainTabControl")!.Items
                .OfType<TabItem>().First(t => t.Content == session);
            var detached = window.DetachTabToWindow(tab)!;
            try
            {
                Assert.True(CompareButton(session).IsEnabled,
                    "both plans travelled with the session, so there is still a pair to offer");
            }
            finally
            {
                // Nothing dirty, so the close takes the silent first-pass path.
                detached.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    /// <summary>
    /// The plan tab's OWN Compare button, which the #447 refresh never touched. It was built
    /// enabled and stayed enabled, so with a single plan open clicking it ran
    /// <c>ShowCompareDialog</c>'s early return: no dialog, no message, nothing at all. Both
    /// toolbars now answer from the same window-wide count, and the disabled one says what would
    /// fix it.
    /// </summary>
    [Fact]
    public void ThePlanTabToolbarOffersCompareOnlyWhenTheWindowHasAPair()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();

            window.LoadPlanFile(PlanPath("row_goal_plan.sqlplan"));

            var onlyPlan = Assert.Single(PlanTabCompareButtons(window));
            Assert.False(onlyPlan.IsEnabled, "there is nothing to compare this plan against");
            Assert.Equal("Open a second plan to compare", ToolTip.GetTip(onlyPlan));

            window.LoadPlanFile(PlanPath("key_lookup_plan.sqlplan"));

            var withAPair = PlanTabCompareButtons(window).ToList();
            Assert.Equal(2, withAPair.Count);
            Assert.All(withAPair, button =>
            {
                Assert.True(button.IsEnabled, "two plans are open in this window");
                Assert.Equal("Compare any two plans open in this window", ToolTip.GetTip(button));
            });

            /* And the session toolbar's button, which has always been refreshed, still agrees —
               the two are driven from one count so they cannot drift apart. */
            Assert.All(Sessions(window), session => Assert.True(CompareButton(session).IsEnabled));

            CloseFirstPlanTab(window);

            Assert.All(PlanTabCompareButtons(window), button => Assert.False(
                button.IsEnabled, "one of the pair was closed, so there is nothing left to pick"));
        });
    }

    /// <summary>A plan that did not load is not compared, so a reload of its file can make or
    /// break the pair with no tab opened or closed (#1056).</summary>
    [Fact]
    public void AReloadThatFixesOrBreaksAPlanIsNoticed()
    {
        HeadlessUi.Run(() =>
        {
            var file = Path.Combine(Path.GetTempPath(), $"reload-{System.Guid.NewGuid():N}.sqlplan");
            try
            {
                File.WriteAllText(file, NoStatements);
                var window = new MainWindow();
                window.LoadPlanFile(file);
                window.LoadPlanFile(PlanPath("key_lookup_plan.sqlplan"));
                var session = NewSession(window);
                Assert.Single(window.CollectAllPlanTabs());
                Assert.All(PlanTabCompareButtons(window), button => Assert.False(button.IsEnabled));

                File.WriteAllText(file, PlanXml("row_goal_plan.sqlplan"));
                window.LoadPlanFile(file);

                Assert.Equal(2, PlanTabCompareButtons(window).Count());
                Assert.All(PlanTabCompareButtons(window), button => Assert.True(button.IsEnabled));
                Assert.True(CompareButton(session).IsEnabled);

                File.WriteAllText(file, NoStatements);
                window.LoadPlanFile(file);

                Assert.All(PlanTabCompareButtons(window), button => Assert.False(button.IsEnabled));
                Assert.False(CompareButton(session).IsEnabled);
            }
            finally
            {
                File.Delete(file);
            }
        });
    }

    /// <summary>A plan file with nothing to show says why, and its advice buttons do too (#1056).</summary>
    [Theory]
    [InlineData("Human Advice")]
    [InlineData("Robot Advice")]
    public void APlanFileThatDidNotLoadGivesItsReasonAndNoAdvice(string advice)
    {
        HeadlessUi.Run(() =>
        {
            var file = Path.Combine(Path.GetTempPath(), $"advice-{System.Guid.NewGuid():N}.sqlplan");
            var window = new MainWindow();
            try
            {
                File.WriteAllText(file, NoStatements);
                window.Show();
                window.LoadPlanFile(file);
                Dispatcher.UIThread.RunJobs();

                var content = (DockPanel)((TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!).Content!;
                var viewer = content.Children.OfType<PlanViewerControl>().Single();
                Assert.NotNull(viewer.LastLoadError);
                var reason = viewer.FindControl<TextBlock>("EmptyStateError")!;
                Assert.True(reason.IsVisible);
                Assert.Equal(viewer.LastLoadError, reason.Text);

                content.GetLogicalDescendants().OfType<Button>()
                    .First(b => b.Content is Control inner
                        && inner.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == advice))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var message = Assert.Single(window.OwnedWindows);
                Assert.NotEqual(advice, message.Title);
                Assert.Contains(message.GetLogicalDescendants().OfType<TextBlock>(),
                    t => t.Text?.Contains("could not be loaded") == true);
                message.Close();
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                File.Delete(file);
            }
        });
    }

    private const string NoStatements =
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.5\" Build=\"16.0\"><BatchSequence /></ShowPlanXML>";

    /// <summary>
    /// Closes the window's first plan tab through its own close button, the way a user does.
    /// Plan tabs hold nothing unsaved, so the close walk completes without a prompt.
    /// </summary>
    private static void CloseFirstPlanTab(MainWindow window)
    {
        var tab = window.FindControl<TabControl>("MainTabControl")!.Items
            .OfType<TabItem>()
            .First(t => t.Content is DockPanel);

        var closeButton = ((StackPanel)tab.Header!).Children.OfType<Button>().Last();
        closeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Every Compare button in the window's plan-tab toolbars. Found by name rather than by
    /// position, which is also how the window itself finds them to refresh.
    /// </summary>
    private static IEnumerable<Button> PlanTabCompareButtons(MainWindow window) =>
        window.FindControl<TabControl>("MainTabControl")!.Items
            .OfType<TabItem>()
            .Select(tab => tab.Content)
            .OfType<DockPanel>()
            .Select(dock => PlanViewer.App.MainWindow.PlanToolbarRow(dock)!)
            .SelectMany(toolbar => toolbar.Children.OfType<Button>())
            .Where(button => button.Name == "ComparePlansButton");

    private static Button RedockButton(Window detached) =>
        ((DockPanel)detached.Content!).Children.OfType<StackPanel>().Single()
            .Children.OfType<Button>().Single();

    /// <summary>
    /// Runs a query in a session as far as a test without a SQL Server can.
    ///
    /// <para>The tab holding the progress spinner is opened first, exactly as the execution paths
    /// open it, and the session is then handed plan XML from a fixture in place of what the server
    /// would have returned. Everything after that — building the viewer, loading the plan into it,
    /// and assigning it over the spinner — is the session's own code, and the assignment is the
    /// statement #447 was about.</para>
    /// </summary>
    private static void RunQuery(QuerySessionControl session, string planFileName, string tabLabel)
    {
        var subTabs = SubTabs(session);
        var spinnerTab = new TabItem { Header = tabLabel, Content = new Grid() };
        subTabs.Items.Add(spinnerTab);
        subTabs.SelectedItem = spinnerTab;

        session.ShowCapturedPlan(spinnerTab, PlanXml(planFileName), tabLabel, "select 1;");
    }

    /// <summary>
    /// Closes the session's first plan tab through its own close button, rather than reaching into
    /// the collection — the removal paths are production code too, and they lost their hand-written
    /// refresh along with the paths that add.
    /// </summary>
    private static void ClosePlanTab(QuerySessionControl session)
    {
        var tab = SubTabs(session).Items
            .OfType<TabItem>()
            .First(t => t.Content is PlanViewerControl);

        var closeButton = ((StackPanel)tab.Header!).Children.OfType<Button>().Last();
        closeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static QueryStorePlan QueryStorePlanFrom(long id, string planFileName) =>
        new()
        {
            QueryId = id,
            PlanId = id,
            QueryText = "select 1;",
            PlanXml = PlanXml(planFileName)
        };

    private static QuerySessionControl NewSession(MainWindow window)
    {
        window.NewQuery_Click(window, new RoutedEventArgs());
        return Sessions(window).Last();
    }

    private static string PlanPath(string name) =>
        Path.Combine(System.AppContext.BaseDirectory, "Plans", name);

    /// <summary>SSMS writes plan files as UTF-16 and declares it; the parser wants the declaration
    /// to match what it is handed. Same substitution the other plan-loading tests make.</summary>
    private static string PlanXml(string name) =>
        File.ReadAllText(PlanPath(name)).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");

    private static IEnumerable<QuerySessionControl> Sessions(MainWindow window) =>
        window.FindControl<TabControl>("MainTabControl")!.Items
            .OfType<TabItem>()
            .Select(tab => tab.Content)
            .OfType<QuerySessionControl>();

    private static TabControl SubTabs(QuerySessionControl session) =>
        session.FindControl<TabControl>("SubTabControl")!;

    private static Button CompareButton(QuerySessionControl session) =>
        session.FindControl<Button>("ComparePlansButton")!;
}
