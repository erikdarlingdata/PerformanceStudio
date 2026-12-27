using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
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
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #932: a node link in the Advice window brings the plan's tab forward, or says that the plan
/// is closed, Escape closes that window, and a Recent Plans entry is measured in the font the
/// menu draws it in. #938: the window says so as soon as the plan closes, and lets go of it.
/// </summary>
[Collection("SettingsFileStore serial")]
public class AdviceWindowIssue932Tests
{
    private const string ClosedNote = "The plan for this advice is closed.";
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
            var linkColour = LinkColour(advice);
            var detached = window.DetachTabToWindow(planTab)!;
            try
            {
                Dispatcher.UIThread.RunJobs();

                var nodeId = FollowFirstLink(advice);

                AssertSelectedAndOnScreen(detached, viewer, nodeId);
                Assert.False(SaysClosed(advice));

                detached.Close();
                Dispatcher.UIThread.RunJobs();

                Assert.True(advice.IsVisible);
                AssertSaysClosedWithNoLiveLinks(advice, linkColour);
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
            var linkColour = LinkColour(advice);
            window.LoadPlanFile(PlanPath(OtherPlan));
            Dispatcher.UIThread.RunJobs();
            Assert.False(SaysClosed(advice));

            Assert.NotEmpty(Links(advice));

            Close(planTab);
            Assert.DoesNotContain(planTab, window.MainTabControl.Items.OfType<TabItem>());

            Assert.True(advice.IsVisible);
            AssertSaysClosedWithNoLiveLinks(advice, linkColour);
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
            var linkColour = LinkColour(advice);
            AddSessionPlan(session, OtherPlan);
            var strip = session.FindControl<TabControl>("SubTabControl")!;

            Close(planTab);
            Assert.DoesNotContain(planTab, strip.Items.OfType<TabItem>());

            AssertSaysClosedWithNoLiveLinks(advice, linkColour);
        }));
    }

    [Fact]
    public void TheAdviceWindowSaysWhenTheSessionThatHoldsItsPlanIsClosed()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var session = NewSession(window);
            var sessionTab = SelectedTab(window);
            AddSessionPlan(session, WidePlan);
            var advice = OpenSessionAdvice(window, session);
            var linkColour = LinkColour(advice);

            Close(sessionTab);
            Assert.DoesNotContain(sessionTab, window.MainTabControl.Items.OfType<TabItem>());

            AssertSaysClosedWithNoLiveLinks(advice, linkColour);
        }));
    }

    /// <summary>#1059: the viewer keeps its tab and gets another plan, so the old links must not reach it.</summary>
    [Fact]
    public void TheAdviceWindowSaysWhenItsFileWasReloadedAndItsLinksStop()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ps-1059-{Guid.NewGuid():N}.sqlplan");
        File.Copy(PlanPath(WidePlan), path);
        try
        {
            HeadlessUi.Run(() => WithWindow(window =>
            {
                window.LoadPlanFile(path);
                var viewer = ViewerIn(SelectedTab(window));
                var advice = OpenFileAdvice(window, viewer);
                var block = advice.GetLogicalDescendants().OfType<SelectableTextBlock>()
                    .First(b => b.Inlines?.OfType<Run>().Any(r => r.TextDecorations == TextDecorations.Underline) == true);
                var link = block.Inlines!.OfType<Run>().First(r => r.TextDecorations == TextDecorations.Underline).Text!;

                // The same content again is no reload.
                window.LoadPlanFile(path);
                Dispatcher.UIThread.RunJobs();
                Assert.NotEmpty(Links(advice));
                Assert.False(SaysReloaded(advice));

                File.Copy(PlanPath(OtherPlan), path, overwrite: true);
                window.LoadPlanFile(path);
                Dispatcher.UIThread.RunJobs();

                Assert.Same(viewer, ViewerIn(SelectedTab(window)));
                Assert.True(advice.IsVisible);
                Assert.True(SaysReloaded(advice));
                Assert.False(SaysClosed(advice));
                Assert.Empty(Links(advice));
                Assert.False(AdviceContentBuilder.TryActivateNodeLink(
                    block, block.Inlines!.Text!.IndexOf(link, StringComparison.Ordinal)));

                // Advice opened now is for the plan on screen, and its links work.
                advice.Close();
                var nodeId = FollowFirstLink(OpenFileAdvice(window, viewer));
                AssertSelectedAndOnScreen(window, viewer, nodeId);
            }));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>#1059: a plan in a window of its own reloads there, and its advice hears of it too.</summary>
    [Fact]
    public void TheAdviceOfADetachedPlanSaysWhenItsFileWasReloaded()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ps-1059-{Guid.NewGuid():N}.sqlplan");
        File.Copy(PlanPath(WidePlan), path);
        try
        {
            HeadlessUi.Run(() => WithWindow(window =>
            {
                window.LoadPlanFile(path);
                var tab = SelectedTab(window);
                var viewer = ViewerIn(tab);
                var advice = OpenFileAdvice(window, viewer);
                var detached = window.DetachTabToWindow(tab)!;
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    Assert.NotEmpty(Links(advice));

                    File.Copy(PlanPath(OtherPlan), path, overwrite: true);
                    window.LoadPlanFile(path);
                    Dispatcher.UIThread.RunJobs();

                    Assert.True(advice.IsVisible);
                    Assert.True(SaysReloaded(advice));
                    Assert.Empty(Links(advice));
                }
                finally
                {
                    detached.Close();
                }
            }));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>#1059: a plan that replaces the old one retires the links also when it has nothing to show.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.564\" Build=\"16.0\"><BatchSequence /></ShowPlanXML>")]
    public void AReloadThatTurnsOutEmptyRetiresTheLinks(string xml)
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (viewer, advice) = ShowAdviceForAPlanInNoWindow(window);
            Assert.NotEmpty(Links(advice));

            viewer.Clear();
            Assert.False(viewer.LoadPlan(xml, "plan"));
            Dispatcher.UIThread.RunJobs();

            Assert.True(SaysReloaded(advice));
            Assert.Empty(Links(advice));
        }));
    }

    /// <summary>#1059: two windows on one plan each hear of the reload, and a closed one is let go.</summary>
    [Fact]
    public void EachAdviceWindowOfAPlanHearsOfTheReloadUntilItIsClosed()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (viewer, first) = ShowAdviceForAPlanInNoWindow(window);
            var analysis = ResultMapper.Map(viewer.CurrentPlan!, "file");
            var others = new List<Window>();
            for (var i = 0; i < 2; i++)
            {
                AdviceWindowHelper.Show(window, "Human Advice", "text", analysis, viewer);
                others.Add(window.OwnedWindows.Single(w => w != first && !others.Contains(w)));
            }
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, ReloadListeners(viewer));

            first.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, ReloadListeners(viewer));

            Assert.True(viewer.LoadPlan(File.ReadAllText(PlanPath(OtherPlan)), "plan"));
            Dispatcher.UIThread.RunJobs();

            Assert.False(SaysReloaded(first));
            Assert.All(others, advice =>
            {
                Assert.True(SaysReloaded(advice));
                Assert.Empty(Links(advice));
                advice.Close();
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, ReloadListeners(viewer));
        }));
    }

    private static int ReloadListeners(PlanViewerControl viewer) =>
        ((Delegate?)typeof(PlanViewerControl)
            .GetField("PlanLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(viewer))?.GetInvocationList().Length ?? 0;

    // ── A closed plan's viewer (#938) ─────────────────────────────────────

    /* The viewers of these two are in no window. One that has been in a window can still be reached
       from another test's viewer, through what Avalonia shares between grids, so whether it is
       collected would turn on the tests that ran before. */

    [Fact]
    public void AnOpenAdviceWindowDoesNotKeepAClosedPlansViewerInMemory()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (viewer, linkColour) = ShowAdviceThenCloseItsPlan(window);
            var advice = Assert.Single(window.OwnedWindows);
            AssertSaysClosedWithNoLiveLinks(advice, linkColour);

            CollectGarbage();

            Assert.False(viewer.IsAlive, "the Advice window holds the closed plan's viewer");
            Assert.True(advice.IsVisible);
        }));
    }

    /// <summary>A viewer that is collected without ever having said that its plan closed.</summary>
    [Fact]
    public void ALinkToACollectedViewerSaysThatThePlanIsClosed()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            var analysis = ResultMapper.Map(ViewerIn(SelectedTab(window)).CurrentPlan!, "file");

            var viewer = ShowAdviceForAViewerNothingElseHolds(window, analysis);
            CollectGarbage();

            Assert.False(viewer.IsAlive, "the Advice window holds its viewer");
            var advice = Assert.Single(window.OwnedWindows);
            Assert.False(SaysClosed(advice));
            var linkColour = LinkColour(advice);

            FollowFirstLink(advice);

            AssertSaysClosedWithNoLiveLinks(advice, linkColour);
        }));
    }

    [Fact]
    public void AClosedAdviceWindowNoLongerListensToItsPlan()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            var planTab = SelectedTab(window);
            var advice = OpenFileAdvice(window, ViewerIn(planTab));
            advice.Close();
            Dispatcher.UIThread.RunJobs();

            Close(planTab);

            // Had the plan still held it, the closed window would have been told.
            Assert.False(SaysClosed(advice));
        }));
    }

    // ── Detached sessions (#938) ──────────────────────────────────────────

    [Fact]
    public void AnAdviceWindowOpenedFromADetachedSessionStaysOpenThroughARedock()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var session = NewSession(window);
            var sessionTab = SelectedTab(window);
            var planTab = AddSessionPlan(session, WidePlan);
            var viewer = (PlanViewerControl)planTab.Content!;
            var detached = window.DetachTabToWindow(sessionTab)!;
            Dispatcher.UIThread.RunJobs();
            var advice = OpenSessionAdvice(detached, session);
            var linkColour = LinkColour(advice);

            Redock(detached);

            Assert.True(advice.IsVisible, "the re-dock closed the Advice window");
            Assert.Same(advice, Assert.Single(window.OwnedWindows));
            Assert.False(SaysClosed(advice));

            var nodeId = FollowFirstLink(advice);
            AssertSelectedAndOnScreen(window, viewer, nodeId);

            Close(SelectedTab(window));
            AssertSaysClosedWithNoLiveLinks(advice, linkColour);
        }));
    }

    // ── The closed note (#938) ────────────────────────────────────────────

    [Fact]
    public void TheClosedNoteLeavesTheButtonsWhereTheyAreAtTheMinimumWidth()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            var planTab = SelectedTab(window);
            var advice = OpenFileAdvice(window, ViewerIn(planTab));
            advice.Width = advice.MinWidth;
            Dispatcher.UIThread.RunJobs();
            advice.UpdateLayout();
            Assert.Equal(advice.MinWidth, advice.ClientSize.Width);
            var before = ButtonBounds(advice);

            Close(planTab);
            advice.UpdateLayout();

            Assert.Equal(before, ButtonBounds(advice));
            var note = advice.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == ClosedNote);
            Assert.True(note.IsEffectivelyVisible);
            var corner = note.TranslatePoint(new Point(note.Bounds.Width, note.Bounds.Height), advice)!.Value;
            Assert.True(corner.X <= advice.ClientSize.Width, $"the note ends at {corner.X}");
            Assert.All(before, button => Assert.True(corner.Y <= button.Top, $"the note reaches {corner.Y}"));
        }));
    }

    [Fact]
    public void TheClosedNoteTakesTheWindowsFontSizeAndHasAnAccessibleName()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            var advice = OpenFileAdvice(window, ViewerIn(SelectedTab(window)));
            var note = advice.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == ClosedNote);

            Assert.Equal(advice.FontSize, note.FontSize);
            advice.FontSize = 21;
            Assert.Equal(21, note.FontSize);
            Assert.Equal(ClosedNote, AutomationProperties.GetName(note));
        }));
    }

    [Fact]
    public void TheClosedNoteIsALiveRegionThatReportsItsNameWhenItShows()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            var planTab = SelectedTab(window);
            var advice = OpenFileAdvice(window, ViewerIn(planTab));
            var note = ClosedNoteOf(advice);
            var said = NamesSaidBy(note);
            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(note));
            Assert.Empty(said);

            Close(planTab);

            Assert.Equal(ClosedNote, Assert.Single(said));
        }));
    }

    [Fact]
    public void AClosedPlanIsSaidOnceForALinkAndThenTheClose()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            // A plan in no window: a link followed on it says it is closed before its close does.
            var (viewer, advice) = ShowAdviceForAPlanInNoWindow(window);
            var said = NamesSaidBy(ClosedNoteOf(advice));
            FollowFirstLink(advice);

            viewer.ReleaseOnClose();

            Assert.Equal(ClosedNote, Assert.Single(said));
        }));
    }

    [Fact]
    public void AThrowWhileTheNoteIsSaidDoesNotStopTheCloseOrLeaveALink()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (viewer, advice) = ShowAdviceForAPlanInNoWindow(window);
            var linkColour = LinkColour(advice);
            ControlAutomationPeer.CreatePeerForElement(ClosedNoteOf(advice)).PropertyChanged +=
                (_, _) => throw new InvalidOperationException("the screen reader would not listen");

            viewer.ReleaseOnClose();

            AssertSaysClosedWithNoLiveLinks(advice, linkColour);
        }));
    }

    [Fact]
    public void ARetiredLinkWithNoColourOfItsOwnLosesTheLinkLook()
    {
        HeadlessUi.Run(() =>
        {
            var block = new SelectableTextBlock { Text = "Node 4 scans", Foreground = null };
            var panel = new StackPanel { Children = { block } };
            AdviceContentBuilder.MakeNodeRefsClickable(panel, 0, _ => { });
            var link = block.Inlines!.OfType<Run>().First();
            Assert.Equal(TextDecorations.Underline, link.TextDecorations);
            var linked = link.Foreground;

            AdviceContentBuilder.RetireNodeLinks(panel);

            Assert.Null(link.TextDecorations);
            Assert.NotSame(linked, link.Foreground);
        });
    }

    [Fact]
    public void ARetiredLinksBlockGetsItsOwnCursorBack()
    {
        HeadlessUi.Run(() =>
        {
            // A background, as the window gives its blocks, so that the pointer finds it.
            var block = new SelectableTextBlock { Text = "Node 4 scans", Background = Brushes.Transparent };
            var panel = new StackPanel { Children = { block } };
            var window = new Window { Width = 400, Height = 200, Content = panel };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var own = block.Cursor;
                AdviceContentBuilder.MakeNodeRefsClickable(panel, 0, _ => { });
                Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame();
                var onLink = block.TranslatePoint(new Point(3, block.Bounds.Height / 2), window)!.Value;
                window.MouseMove(onLink);
                Assert.NotSame(own, block.Cursor);

                AdviceContentBuilder.RetireNodeLinks(panel);
                Assert.Same(own, block.Cursor);

                window.MouseMove(onLink + new Point(1, 0));
                Assert.Same(own, block.Cursor);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ── A re-dock that something goes wrong in (#938) ─────────────────────

    [Fact]
    public void ARedockFinishesWhenWhatHasToLeaveTheWindowFirstThrows()
    {
        HeadlessUi.Run(() =>
        {
            var content = new Border();
            Control? sentHome = null;
            var detached = DetachedWindowHelper.ShowDetached(content, "Detached", icon: null, backgroundBrush: null,
                onRedock: home => sentHome = home,
                onRedocking: _ => throw new InvalidOperationException("the Advice window would not move"));
            var open = true;
            detached.Closed += (_, _) => open = false;
            try
            {
                Dispatcher.UIThread.RunJobs();

                Redock(detached);

                Assert.Same(content, sentHome);
                Assert.Null(content.Parent);
                Assert.False(open, "the detached window is still open");
                Assert.StartsWith(HeadlessUi.SettingsRedirectRoot, CrashLogger.LogPath);
                Assert.Contains("the Advice window would not move", File.ReadAllText(CrashLogger.LogPath));
            }
            finally
            {
                if (open)
                    detached.Close();
            }
        });
    }

    [Fact]
    public void AnAdviceWindowThatCannotMoveIsClosedAndTheNextOneStillMoves()
    {
        HeadlessUi.Run(() =>
        {
            var from = new Window();
            var to = new Window();
            try
            {
                from.Show();
                to.Show();
                AdviceWindowHelper.Show(from, "Human Advice", "text");
                AdviceWindowHelper.Show(from, "Robot Advice", "text");
                var advice = from.OwnedWindows.ToList();
                Assert.Equal(2, advice.Count);
                var closed = false;
                advice[0].Closed += (_, _) => closed = true;
                advice[0].Opened += (_, _) => throw new InvalidOperationException("the window would not move");

                AdviceWindowHelper.MoveAdviceWindows(from, to);

                Assert.True(closed, "the window that could not move is still there");
                Assert.Same(advice[1], Assert.Single(to.OwnedWindows));
                Assert.True(advice[1].IsVisible);
                Assert.Empty(from.OwnedWindows);
            }
            finally
            {
                from.Close();
                to.Close();
            }
        });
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

    [Fact]
    public void EscapeWithAContextMenuOpenClosesTheMenuAndNotTheWindow()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(WidePlan));
            Dispatcher.UIThread.RunJobs();
            var advice = OpenFileAdvice(window, ViewerIn(SelectedTab(window)));
            Dispatcher.UIThread.RunJobs();
            var block = advice.GetVisualDescendants().OfType<SelectableTextBlock>()
                .First(b => b.IsEffectivelyVisible && b.ContextFlyout != null);

            var at = block.TranslatePoint(new Point(3, 3), advice)!.Value;
            advice.MouseDown(at, MouseButton.Right);
            advice.MouseUp(at, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.True(block.ContextFlyout!.IsOpen, "the right-click opened no menu");

            advice.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(advice.IsVisible, "Escape closed the window from under its menu");
            Assert.False(block.ContextFlyout.IsOpen, "Escape left the menu open");

            advice.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(advice.IsVisible, "a second Escape should close the window");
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
                settings.OpenTabNames.Clear();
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

                var header = (StackPanel)recent.Items.OfType<MenuItem>().Single(i => i.Tag is string).Header!;
                var texts = header.Children.OfType<TextBlock>().ToList();
                Assert.Equal(2, texts.Count);
                foreach (var text in texts)
                {
                    Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(text.FontFamily), out var face));
                    Assert.Equal("Inter", face.FamilyName);

                    var whole = new TextBlock { Text = text.Text, FontSize = text.FontSize, FontFamily = text.FontFamily };
                    whole.Measure(Size.Infinity);
                    Assert.True(whole.DesiredSize.Width <= text.Bounds.Width + 0.5,
                        $"'{text.Text}' needs {whole.DesiredSize.Width} and got {text.Bounds.Width}");
                }

                var wanted = header.Bounds.Width;
                var shown = string.Join(" | ", texts.Select(t => t.Text));

                /* The entry is far longer than the menu, so it is cut down to the room there is.
                   One measured in another font stops well short of it, or runs past it. */
                Assert.True(window.TryFindResource("FlyoutThemeMaxWidth", out var max));
                Assert.True(wanted > (double)max! - 48 - 30,
                    $"'{shown}' needs only {wanted} of the {(double)max! - 48} there is");
            }
            finally
            {
                if (window != null)
                    ChromeTestCleanup.PutAway(window);
                var settings = AppSettingsService.Load();
                settings.OpenTabNames.Clear();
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
            settings.OpenTabNames.Clear();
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
        var xml = File.ReadAllText(PlanPath(fixture));
        Assert.True(session.AddPlanTab(xml, "SELECT 1", estimated: false, labelOverride: null,
            sourceDatabase: null, origin: null, out var failure), failure);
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

    private static Window OpenSessionAdvice(Window window, QuerySessionControl session)
    {
        session.FindControl<Button>("HumanAdviceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return Assert.Single(window.OwnedWindows);
    }

    private static (PlanViewerControl Viewer, Window Advice) ShowAdviceForAPlanInNoWindow(MainWindow window)
    {
        var viewer = new PlanViewerControl();
        Assert.True(viewer.LoadPlan(File.ReadAllText(PlanPath(WidePlan)), "plan", "SELECT 1"), viewer.LastLoadError);
        var analysis = ResultMapper.Map(viewer.CurrentPlan!, "file");
        AdviceWindowHelper.Show(window, "Human Advice", "text", analysis, viewer);
        Dispatcher.UIThread.RunJobs();
        return (viewer, Assert.Single(window.OwnedWindows));
    }

    private static TextBlock ClosedNoteOf(Window advice) =>
        advice.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == ClosedNote);

    /// <summary>The names a screen reader is told of from here on, by <paramref name="note"/>.</summary>
    private static List<object?> NamesSaidBy(TextBlock note)
    {
        var said = new List<object?>();
        ControlAutomationPeer.CreatePeerForElement(note).PropertyChanged += (_, e) =>
        {
            if (e.Property == AutomationElementIdentifiers.NameProperty)
                said.Add(e.NewValue);
        };
        return said;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Viewer, Color LinkColour) ShowAdviceThenCloseItsPlan(MainWindow window)
    {
        var (viewer, advice) = ShowAdviceForAPlanInNoWindow(window);
        var linkColour = LinkColour(advice);

        viewer.ReleaseOnClose();
        return (new WeakReference(viewer), linkColour);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ShowAdviceForAViewerNothingElseHolds(MainWindow window, AnalysisResult analysis)
    {
        var viewer = new PlanViewerControl();
        AdviceWindowHelper.Show(window, "Human Advice", "text", analysis, viewer);
        return new WeakReference(viewer);
    }

    private static void CollectGarbage()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Dispatcher.UIThread.RunJobs();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        GC.Collect();
    }

    private static List<Run> Links(Window advice) =>
        advice.GetLogicalDescendants().OfType<SelectableTextBlock>()
            .SelectMany(block => block.Inlines?.OfType<Run>() ?? [])
            .Where(run => run.TextDecorations == TextDecorations.Underline)
            .ToList();

    /// <summary>The colour the links are drawn in, read from one while the plan is open.</summary>
    private static Color LinkColour(Window advice) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(Links(advice)[0].Foreground).Color;

    private static void AssertSaysClosedWithNoLiveLinks(Window advice, Color linkColour)
    {
        Assert.True(SaysClosed(advice), "the window does not say that the plan is closed");
        Assert.Empty(Links(advice));
        Assert.DoesNotContain(
            advice.GetLogicalDescendants().OfType<SelectableTextBlock>()
                .SelectMany(block => block.Inlines?.OfType<Run>() ?? []),
            run => run.Foreground is ISolidColorBrush brush && brush.Color == linkColour);
    }

    private static List<Rect> ButtonBounds(Window advice) =>
        advice.GetVisualDescendants().OfType<Button>()
            .Where(button => button.Content is "Close" or "Copy to Clipboard")
            .Select(button => new Rect(button.TranslatePoint(default, advice)!.Value, button.Bounds.Size))
            .ToList();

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

    private static bool SaysReloaded(Window advice) =>
        advice.GetLogicalDescendants().OfType<TextBlock>()
            .Any(t => t.IsVisible && t.Text?.Contains("reloaded", StringComparison.Ordinal) == true);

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

    private static IReadOnlyDictionary<Border, PlanNode> NodeBorders(PlanViewerControl viewer) =>
        viewer.NodeBorders;
}
