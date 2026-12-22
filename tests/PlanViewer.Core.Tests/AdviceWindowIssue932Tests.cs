using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Fonts.Inter;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #932: a node link in the Advice window brings the plan's tab forward, or says that the plan
/// is closed, Escape closes that window, and a Recent Plans entry is measured in the font the
/// menu draws it in.
/// </summary>
[Collection("SettingsFileStore serial")]
public class AdviceWindowIssue932Tests
{
    private const string ClosedNote = "The plan for this advice is closed.";
    private const string Separator = "  \u2014  ";
    private const string WidePlan = "serially-parallel.sqlplan";
    private const string OtherPlan = "key_lookup_plan.sqlplan";

    // ── Node links ────────────────────────────────────────────────────────

    [Fact]
    public void ALinkBringsForwardThePlanTabOfAPlanThatWasNeverOnScreen()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            // No jobs run between the two, so the first plan has had no layout.
            window.LoadPlanFile(PlanPath(WidePlan));
            var planTab = SelectedTab(window);
            var viewer = ViewerIn(planTab);
            var advice = OpenFileAdvice(window, viewer);
            window.LoadPlanFile(PlanPath(OtherPlan));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, viewer.Bounds.Width);

            var nodeId = FollowFirstLink(advice);

            Assert.Same(planTab, window.MainTabControl.SelectedItem);
            AssertSelectedAndOnScreen(window, viewer, nodeId);
            Assert.False(SaysClosed(advice));
        }));
    }

    [Fact]
    public void AJumpToAFarOperatorInAHiddenTabScrollsToItAfterTheFirstLayout()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            var planTab = SelectedTab(window);
            var viewer = ViewerIn(planTab);
            Dispatcher.UIThread.RunJobs();
            window.LoadPlanFile(PlanPath(OtherPlan));
            Dispatcher.UIThread.RunJobs();
            var far = NodeBorders(viewer).Values.MaxBy(n => n.X)!;
            Assert.True(far.X > 1280, $"the plan should be wider than the window, and reaches {far.X}");

            viewer.NavigateToNode(far.NodeId);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(planTab, window.MainTabControl.SelectedItem);
            AssertSelectedAndOnScreen(window, viewer, far.NodeId);
            Assert.True(Scroller(viewer).Offset.X > 0, "the far operator needs a scroll");
        }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALinkBringsForwardTheSessionTabAndThePlanTabInsideIt(bool leftOnTheEditor)
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var session = NewSession(window);
            var sessionTab = SelectedTab(window);
            var planTab = AddSessionPlan(session, WidePlan);
            var viewer = (PlanViewerControl)planTab.Content!;
            var advice = OpenSessionAdvice(window, session);
            var strip = session.FindControl<TabControl>("SubTabControl")!;

            if (leftOnTheEditor)
                session.FindControl<RadioButton>("EditorViewSegment")!.IsChecked = true;
            else
                AddSessionPlan(session, OtherPlan);
            window.LoadPlanFile(PlanPath(OtherPlan));
            Dispatcher.UIThread.RunJobs();
            Assert.NotSame(planTab, strip.SelectedItem);

            var nodeId = FollowFirstLink(advice);

            Assert.Same(sessionTab, window.MainTabControl.SelectedItem);
            Assert.Same(planTab, strip.SelectedItem);
            Assert.True(session.FindControl<ContentControl>("DocumentHost")!.IsVisible);
            AssertSelectedAndOnScreen(window, viewer, nodeId);
            Assert.False(SaysClosed(advice));
        }));
    }

    [Fact]
    public void ALinkReachesAPlanDetachedAfterTheAdviceWasOpenedAndSaysWhenThatWindowIsClosed()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            var planTab = SelectedTab(window);
            var viewer = ViewerIn(planTab);
            var advice = OpenFileAdvice(window, viewer);
            var detached = window.DetachTabToWindow(planTab)!;
            try
            {
                Dispatcher.UIThread.RunJobs();

                var nodeId = FollowFirstLink(advice);

                AssertSelectedAndOnScreen(detached, viewer, nodeId);
                Assert.False(SaysClosed(advice));

                detached.Close();
                Dispatcher.UIThread.RunJobs();
                FollowFirstLink(advice);

                Assert.True(advice.IsVisible);
                Assert.True(SaysClosed(advice));
            }
            finally
            {
                if (detached.IsVisible)
                    detached.Close();
            }
        }));
    }

    [Fact]
    public void TheAdviceWindowSaysWhenItsFilePlanTabIsClosed()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            var planTab = SelectedTab(window);
            var advice = OpenFileAdvice(window, ViewerIn(planTab));
            window.LoadPlanFile(PlanPath(OtherPlan));
            Dispatcher.UIThread.RunJobs();
            Assert.False(SaysClosed(advice));

            Close(planTab);
            Assert.DoesNotContain(planTab, window.MainTabControl.Items.OfType<TabItem>());
            FollowFirstLink(advice);

            Assert.True(advice.IsVisible);
            Assert.True(SaysClosed(advice));
        }));
    }

    [Fact]
    public void TheAdviceWindowSaysWhenItsSessionPlanTabIsClosed()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var session = NewSession(window);
            var planTab = AddSessionPlan(session, WidePlan);
            var advice = OpenSessionAdvice(window, session);
            AddSessionPlan(session, OtherPlan);
            var strip = session.FindControl<TabControl>("SubTabControl")!;

            Close(planTab);
            Assert.DoesNotContain(planTab, strip.Items.OfType<TabItem>());
            FollowFirstLink(advice);

            Assert.True(SaysClosed(advice));
        }));
    }

    [Fact]
    public void ALinkRestoresTheMinimizedWindowThatHoldsThePlan()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            var planTab = SelectedTab(window);
            var viewer = ViewerIn(planTab);
            var advice = OpenFileAdvice(window, viewer);
            var detached = window.DetachTabToWindow(planTab)!;
            try
            {
                Dispatcher.UIThread.RunJobs();
                detached.WindowState = WindowState.Minimized;
                Dispatcher.UIThread.RunJobs();

                var nodeId = FollowFirstLink(advice);

                Assert.NotEqual(WindowState.Minimized, detached.WindowState);
                AssertSelectedAndOnScreen(detached, viewer, nodeId);
            }
            finally
            {
                detached.Close();
            }
        }));
    }

    [Fact]
    public void ALinkBringsForwardTheNewTabOfAPlanThatWasRedocked()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            var oldTab = SelectedTab(window);
            var viewer = ViewerIn(oldTab);
            var advice = OpenFileAdvice(window, viewer);
            var detached = window.DetachTabToWindow(oldTab)!;
            Dispatcher.UIThread.RunJobs();

            Redock(detached);
            var newTab = SelectedTab(window);
            Assert.NotSame(oldTab, newTab);
            Assert.Same(viewer, ViewerIn(newTab));
            window.LoadPlanFile(PlanPath(OtherPlan));
            Dispatcher.UIThread.RunJobs();
            Assert.NotSame(newTab, window.MainTabControl.SelectedItem);

            var nodeId = FollowFirstLink(advice);

            Assert.Same(newTab, window.MainTabControl.SelectedItem);
            AssertSelectedAndOnScreen(window, viewer, nodeId);
            Assert.False(SaysClosed(advice));
        }));
    }

    [Fact]
    public void ALinkSelectsThePlanTabInsideADetachedSession()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var session = NewSession(window);
            var sessionTab = SelectedTab(window);
            var planTab = AddSessionPlan(session, WidePlan);
            var viewer = (PlanViewerControl)planTab.Content!;
            var advice = OpenSessionAdvice(window, session);
            var strip = session.FindControl<TabControl>("SubTabControl")!;
            AddSessionPlan(session, OtherPlan);
            var detached = window.DetachTabToWindow(sessionTab)!;
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.NotSame(planTab, strip.SelectedItem);

                var nodeId = FollowFirstLink(advice);

                Assert.Same(planTab, strip.SelectedItem);
                AssertSelectedAndOnScreen(detached, viewer, nodeId);
                Assert.False(SaysClosed(advice));
            }
            finally
            {
                detached.Close();
            }
        }));
    }

    // ── Escape ────────────────────────────────────────────────────────────

    [Fact]
    public void EscapeClosesTheAdviceWindowAndEnterDoesNot()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));

            /* The main window is done with its own activation before the advice opens. Headless
               does not deactivate it then, as a real platform does. */
            Dispatcher.UIThread.RunJobs();

            var advice = OpenFileAdvice(window, ViewerIn(SelectedTab(window)));

            advice.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(advice.IsVisible, "Enter should leave the window open");

            advice.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(advice.IsVisible, "Escape should close the window");
        }));
    }

    // ── Recent Plans ──────────────────────────────────────────────────────

    /// <summary>
    /// The app draws in Inter, which headless does not register. Without it every text here is
    /// in one font, and a measurement in the wrong font cannot be told from one in the right one.
    /// </summary>
    [Fact]
    public void ALongRecentPlanEntryIsMeasuredInTheFontTheMenuDrawsIt()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var path = Path.Combine(root, "Users", "someone", "Documents",
            "a_last_folder_with_quite_a_long_name_of_its_own",
            "a_plan_file_name_that_is_about_sixty_characters_long_ok.sqlplan");

        HeadlessUi.Run(() =>
        {
            var inter = new InterFontCollection();
            FontManager.Current.AddFontCollection(inter);
            MainWindow? window = null;
            try
            {
                var settings = AppSettingsService.Load();
                settings.OpenTabs.Clear();
                settings.RecentPlans.Clear();
                settings.RecentPlans.Add(path);
                AppSettingsService.Save(settings);

                window = new MainWindow { Width = 1280, Height = 800, WindowState = WindowState.Normal };
                window.Show();

                var file = window.GetVisualDescendants().OfType<Menu>().First().Items.OfType<MenuItem>().First();
                file.IsSubMenuOpen = true;
                Dispatcher.UIThread.RunJobs();
                var recent = window.FindControl<MenuItem>("RecentPlansMenu")!;
                recent.IsSubMenuOpen = true;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                var text = recent.Items.OfType<MenuItem>().Single(i => i.Tag is string)
                    .GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Text?.Contains(Separator) == true);
                Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(text.FontFamily), out var face));
                Assert.Equal("Inter", face.FamilyName);

                var whole = new TextBlock { Text = text.Text, FontSize = text.FontSize, FontFamily = text.FontFamily };
                whole.Measure(Size.Infinity);
                var wanted = whole.DesiredSize.Width;

                Assert.True(wanted <= text.Bounds.Width + 0.5,
                    $"'{text.Text}' needs {wanted} and got {text.Bounds.Width}");

                /* The entry is far longer than the menu, so it is cut down to the room there is.
                   One measured in another font stops well short of it, or runs past it. */
                Assert.True(window.TryFindResource("FlyoutThemeMaxWidth", out var max));
                Assert.True(wanted > (double)max! - 48 - 30,
                    $"'{text.Text}' needs only {wanted} of the {(double)max! - 48} there is");
            }
            finally
            {
                if (window != null)
                    ChromeTestCleanup.PutAway(window);
                var settings = AppSettingsService.Load();
                settings.RecentPlans.Clear();
                AppSettingsService.Save(settings);
                FontManager.Current.RemoveFontCollection(inter.Key);
            }
        });
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static void WithWindow(Action<MainWindow> test)
    {
        var settings = AppSettingsService.Load();
        settings.OpenTabs.Clear();
        settings.OpenTabNames.Clear();
        AppSettingsService.Save(settings);

        var window = new MainWindow { Width = 1280, Height = 800, WindowState = WindowState.Normal };
        try
        {
            window.Show();
            test(window);
        }
        finally
        {
            ChromeTestCleanup.PutAway(window);
            settings = AppSettingsService.Load();
            settings.OpenTabs.Clear();
            settings.RecentPlans.Clear();
            AppSettingsService.Save(settings);
        }
    }

    private static string PlanPath(string name) => Path.Combine(AppContext.BaseDirectory, "Plans", name);

    private static TabItem SelectedTab(MainWindow window) => (TabItem)window.MainTabControl.SelectedItem!;

    private static PlanViewerControl ViewerIn(TabItem tab) =>
        ((Control)tab.Content!).GetLogicalDescendants().OfType<PlanViewerControl>().Single();

    private static QuerySessionControl NewSession(MainWindow window)
    {
        window.NewQuery_Click(window, new RoutedEventArgs());
        Dispatcher.UIThread.RunJobs();
        return (QuerySessionControl)SelectedTab(window).Content!;
    }

    private static TabItem AddSessionPlan(QuerySessionControl session, string fixture)
    {
        var add = typeof(QuerySessionControl).GetMethod("AddPlanTab", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var xml = File.ReadAllText(PlanPath(fixture));
        Assert.True((bool)add.Invoke(session, [xml, "SELECT 1", false, null, null, null, null])!);
        Dispatcher.UIThread.RunJobs();
        return (TabItem)session.FindControl<TabControl>("SubTabControl")!.SelectedItem!;
    }

    private static Window OpenFileAdvice(MainWindow window, PlanViewerControl viewer)
    {
        var button = ((Control)viewer.Parent!).GetLogicalDescendants().OfType<Button>()
            .First(b => b.Content is Control content
                && content.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "Human Advice"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return Assert.Single(window.OwnedWindows);
    }

    private static Window OpenSessionAdvice(MainWindow window, QuerySessionControl session)
    {
        session.FindControl<Button>("HumanAdviceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return Assert.Single(window.OwnedWindows);
    }

    /// <summary>Follows the first "Node N" link the way a click on it does. Returns N.</summary>
    private static int FollowFirstLink(Window advice)
    {
        foreach (var block in advice.GetLogicalDescendants().OfType<SelectableTextBlock>())
        {
            if (block.Inlines == null)
                continue;

            var text = block.Inlines.Text ?? "";
            var link = block.Inlines.OfType<Run>().FirstOrDefault(r => r.TextDecorations == TextDecorations.Underline);
            if (link?.Text == null)
                continue;

            Assert.True(AdviceContentBuilder.TryActivateNodeLink(block, text.IndexOf(link.Text, StringComparison.Ordinal)));
            Dispatcher.UIThread.RunJobs();
            return int.Parse(new string(link.Text.Where(char.IsDigit).ToArray()));
        }

        throw new InvalidOperationException("the advice has no node link");
    }

    private static void Close(TabItem tab)
    {
        ((StackPanel)tab.Header!).Children.OfType<Button>().First()
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Redock(Window detached)
    {
        detached.GetLogicalDescendants().OfType<Button>().Single(b => b.Content as string == "Re-dock")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static bool SaysClosed(Window advice) =>
        advice.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == ClosedNote && t.IsVisible);

    private static ScrollViewer Scroller(PlanViewerControl viewer) =>
        viewer.GetLogicalDescendants().OfType<ScrollViewer>().First(c => c.Name == "PlanScrollViewer");

    private static void AssertSelectedAndOnScreen(Window window, PlanViewerControl viewer, int nodeId)
    {
        Assert.Same(window, TopLevel.GetTopLevel(viewer));
        Assert.Equal($"Node ID: {nodeId}", viewer.GetLogicalDescendants().OfType<TextBlock>()
            .First(c => c.Name == "PropertiesSubHeader").Text);

        var border = NodeBorders(viewer).First(entry => entry.Value.NodeId == nodeId).Key;
        var scroller = Scroller(viewer);
        var centre = border.TranslatePoint(new Point(border.Bounds.Width / 2, border.Bounds.Height / 2), scroller);

        Assert.NotNull(centre);
        Assert.True(new Rect(scroller.Viewport).Contains(centre!.Value),
            $"node {nodeId} is at {centre} in a view of {scroller.Viewport}");
    }

    private static Dictionary<Border, PlanNode> NodeBorders(PlanViewerControl viewer) =>
        (Dictionary<Border, PlanNode>)typeof(PlanViewerControl)
            .GetField("_nodeBorderMap", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
}
