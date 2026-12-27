using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The keys are heard where the focus is, so a menu or a dialog that goes away has to leave the
/// focus where it found it (#952). Every key and click here goes through the window, the way a
/// real one does.
///
/// <para>Raising what the platform raises reads private Avalonia members by name: PlatformImpl and
/// its Activated and Deactivated. Written against Avalonia 12.2.2. An upgrade can rename them with
/// no compile error, and these tests then fail on a null.</para>
/// </summary>
public class FocusReturnTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ClosingSettingsGivesTheFocusBack(bool onAPlan, bool byItsButton)
    {
        WithSession((window, session) =>
        {
            var viewer = onAPlan ? OpenPlan(session) : null;
            if (viewer == null)
                session.QueryEditor.TextArea.Focus();
            else
                viewer.Focusable = true;
            viewer?.Focus();
            Dispatcher.UIThread.RunJobs();
            var before = Focused(window);

            Click(window, MenuBarItem(window, "_Settings"));
            var dialog = Assert.IsType<SettingsWindow>(Assert.Single(window.OwnedWindows));

            CloseAsWindowsDoes(window, dialog, () =>
            {
                if (byItsButton)
                    Click(dialog, dialog.FindControl<Button>("CancelButton")!);
                else
                    Press(dialog, PhysicalKey.Escape);
            });

            Assert.Empty(window.OwnedWindows);
            Assert.Same(before, Focused(window));

            if (onAPlan)
            {
                Press(window, PhysicalKey.F4, RawInputModifiers.Control);
                Assert.Empty(SessionHarness.Documents(session));
            }
            else
            {
                window.KeyTextInput("x");
                Assert.Equal("x", session.QueryEditor.Text);
            }
        });
    }

    [Fact]
    public void ADialogThatOutlivesWhatHadTheFocusLeavesItOnTheFrontTab()
    {
        WithSession((window, session) =>
        {
            session.QueryEditor.TextArea.Focus();
            Click(window, MenuBarItem(window, "_Settings"));
            var dialog = Assert.Single(window.OwnedWindows);

            var viewer = OpenPlanTab(window);

            CloseAsWindowsDoes(window, dialog, () => Press(dialog, PhysicalKey.Escape));

            AssertFocusWithin(window, viewer);
        });
    }

    /// <summary>The advice, comparison and schema windows are owned too, and stay open beside it.</summary>
    [Fact]
    public void AnOpenWindowThatIsNoDialogDoesNotKeepTheFocusAway()
    {
        WithSession((window, session) =>
        {
            var advice = new Window();
            advice.Show(window);
            Dispatcher.UIThread.RunJobs();
            window.Activate();
            session.QueryEditor.TextArea.Focus();

            Click(window, MenuBarItem(window, "_Settings"));
            var dialog = window.OwnedWindows.OfType<SettingsWindow>().Single();

            CloseAsWindowsDoes(window, dialog, () => Press(dialog, PhysicalKey.Escape));

            Assert.True(advice.IsVisible);
            Assert.Same(session.QueryEditor.TextArea, Focused(window));
        });
    }

    [Fact]
    public void ADetachedQueryWindowGetsItsFocusBackToo()
    {
        WithSession((window, session) =>
        {
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var detached = window.DetachTabToWindow((TabItem)tabs.SelectedItem!)!;
            try
            {
                Dispatcher.UIThread.RunJobs();
                session.QueryEditor.TextArea.Focus();

                var cancel = new Button { IsCancel = true };
                var dialog = new Window { Content = cancel };
                cancel.Click += (_, _) => dialog.Close();
                _ = dialog.ShowDialog(detached);
                Dispatcher.UIThread.RunJobs();

                CloseAsWindowsDoes(detached, dialog, () => Press(dialog, PhysicalKey.Escape));

                AssertFocusWithin(detached, session.QueryEditor);
            }
            finally
            {
                detached.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void EscapeOutOfTheFileMenuGoesBackToTheEditor()
    {
        WithSession((window, session) =>
        {
            session.QueryEditor.TextArea.Focus();

            Click(window, MenuBarItem(window, "_File"));
            Assert.True(MainMenu(window).IsOpen);

            Press(window, PhysicalKey.Escape);

            Assert.False(MainMenu(window).IsOpen);
            Assert.Same(session.QueryEditor.TextArea, Focused(window));
        });
    }

    /// <summary>
    /// Another window has the keyboard by then. The focus is the app's, so taking it back here
    /// would send that window's keys to the editor.
    /// </summary>
    [Fact]
    public void AWindowThatIsNotActiveTakesTheFocusBackOnlyWhenItIsAgain()
    {
        WithSession((window, session) =>
        {
            session.QueryEditor.TextArea.Focus();
            Click(window, MenuBarItem(window, "_File"));
            Assert.True(MainMenu(window).IsOpen);

            // It closes its open menu too. Headless never raises it for a window that stays open.
            Raise(window, "Deactivated");
            Dispatcher.UIThread.RunJobs();

            Assert.False(MainMenu(window).IsOpen);
            Assert.NotSame(session.QueryEditor.TextArea, Focused(window));

            Raise(window, "Activated");
            Dispatcher.UIThread.RunJobs();

            Assert.Same(session.QueryEditor.TextArea, Focused(window));
        });
    }

    [Theory]
    [InlineData(PhysicalKey.Escape)]
    [InlineData(PhysicalKey.F10)]
    public void F10OpensTheMenuBarAsAltDoes(PhysicalKey leave)
    {
        WithSession((window, session) =>
        {
            session.QueryEditor.TextArea.Focus();

            Press(window, PhysicalKey.F10);
            Assert.True(MainMenu(window).IsOpen);
            Assert.Same(MenuBarItem(window, "_File"), Focused(window));

            Press(window, leave);

            Assert.False(MainMenu(window).IsOpen);
            Assert.Same(session.QueryEditor.TextArea, Focused(window));
        });
    }

    [Fact]
    public void AltThenEscapeGoesBackToTheEditor()
    {
        WithSession((window, session) =>
        {
            session.QueryEditor.TextArea.Focus();

            PressAlt(window);
            Assert.Same(MenuBarItem(window, "_File"), Focused(window));

            Press(window, PhysicalKey.Escape);

            Assert.Same(session.QueryEditor.TextArea, Focused(window));
        });
    }

    [Fact]
    public void TheMenuStillWorksByKeyboardAndTheSecondEscapeLeavesIt()
    {
        WithSession((window, session) =>
        {
            session.QueryEditor.TextArea.Focus();
            var file = MenuBarItem(window, "_File");

            PressAlt(window);
            Press(window, PhysicalKey.ArrowDown);
            Assert.True(file.IsSubMenuOpen);
            Assert.Same(file.Items.OfType<MenuItem>().First(), Focused(window));

            // Out of the submenu, to the bar.
            Press(window, PhysicalKey.Escape);
            Assert.True(MainMenu(window).IsOpen);
            Assert.Same(file, Focused(window));

            Press(window, PhysicalKey.ArrowRight);
            Assert.Same(MenuBarItem(window, "_Settings"), Focused(window));

            Press(window, PhysicalKey.Escape);
            Assert.Same(session.QueryEditor.TextArea, Focused(window));
        });
    }

    [Fact]
    public void AMenuCommandThatMovesTheFocusKeepsItsResult()
    {
        WithSession((window, session) =>
        {
            session.QueryEditor.TextArea.Focus();

            PressAlt(window);
            Press(window, PhysicalKey.ArrowDown);
            Press(window, PhysicalKey.Enter); // New Query

            var opened = SessionToolbarLayoutTests.Session(window);
            Assert.NotSame(session, opened);
            Assert.Same(opened.QueryEditor.TextArea, Focused(window));
        });
    }

    [Fact]
    public void EscapeOutOfTheMenuOverAPlanFileGivesThePlanTheFocus()
    {
        WithSession((window, _) =>
        {
            var viewer = OpenPlanTab(window);

            PressAlt(window);
            Press(window, PhysicalKey.Escape);

            AssertFocusWithin(window, viewer);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AClickOnTheEmptyPartOfAPlanGivesItTheFocus(bool inAFileTab)
    {
        WithSession((window, session) =>
        {
            var viewer = inAFileTab ? OpenPlanTab(window) : OpenPlan(session);
            MenuBarItem(window, "_Help").Focus();
            Dispatcher.UIThread.RunJobs();
            var canvas = viewer.FindControl<ScrollViewer>("PlanScrollViewer")!;
            window.CaptureRenderedFrame();

            /* Clear of the nodes, which start at the top left, and of the minimap toggle and the
               scroll bars at the far edges. */
            var at = canvas.TranslatePoint(
                new Point(canvas.Bounds.Width * 0.75, canvas.Bounds.Height * 0.75), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            // The press reached the branch that pans.
            Assert.True(viewer.IsPanning);
            window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.False(viewer.IsPanning);
            Assert.Same(viewer, Focused(window));
            Assert.DoesNotContain(":focus-visible", viewer.Classes);
        });
    }

    /// <summary>A tab can open in the main window while the user is in another one (#954).</summary>
    [Fact]
    public void ATabThatOpensBehindAnotherWindowDoesNotTakeTheKeyboard()
    {
        WithSession((window, _) =>
        {
            var viewer = OpenPlanTab(window);
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var detached = window.DetachTabToWindow((TabItem)tabs.SelectedItem!)!;
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), System.IO.Path.GetRandomFileName() + ".sql");
            System.IO.File.WriteAllText(path, "select 1;");
            try
            {
                Dispatcher.UIThread.RunJobs();
                // Headless never tells the first window that the second took over.
                Raise(window, "Deactivated");
                viewer.Focus();
                Dispatcher.UIThread.RunJobs();

                window.LoadSqlFile(path);
                Dispatcher.UIThread.RunJobs();

                var opened = SessionToolbarLayoutTests.Session(window);
                Assert.Equal("select 1;", opened.QueryEditor.Text);
                Assert.Same(viewer, Focused(detached));

                Raise(window, "Activated");
                Dispatcher.UIThread.RunJobs();

                Assert.Same(opened.QueryEditor.TextArea, Focused(window));
            }
            finally
            {
                detached.Close();
                tabs.Items.Remove(tabs.SelectedItem);
                System.IO.File.Delete(path);
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void AClickOnAWindowTabHeaderPutsTheFocusInTheTab()
    {
        WithSession((window, session) =>
        {
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var query = (TabItem)tabs.SelectedItem!;
            var viewer = OpenPlanTab(window);
            var plan = (TabItem)tabs.SelectedItem!;

            Click(window, HeaderLabel(query));
            AssertFocusWithin(window, session.QueryEditor);

            Click(window, HeaderLabel(plan));
            AssertFocusWithin(window, viewer);

            // The tab already in front.
            Click(window, HeaderLabel(plan));
            AssertFocusWithin(window, viewer);
        });
    }

    [Fact]
    public void CtrlTabAndClosingATabPutTheFocusInTheFrontTab()
    {
        WithSession((window, session) =>
        {
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var viewer = OpenPlanTab(window);
            var plan = (TabItem)tabs.SelectedItem!;

            Press(window, PhysicalKey.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
            AssertFocusWithin(window, session.QueryEditor);

            Press(window, PhysicalKey.Tab, RawInputModifiers.Control);
            AssertFocusWithin(window, viewer);

            Press(window, PhysicalKey.W, RawInputModifiers.Control);
            Assert.DoesNotContain(plan, tabs.Items.OfType<TabItem>());
            AssertFocusWithin(window, ((QuerySessionControl)((TabItem)tabs.SelectedItem!).Content!).QueryEditor);
        });
    }

    [Fact]
    public void ArrowKeysStillWalkTheWindowTabHeaders()
    {
        WithSession((window, _) =>
        {
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var query = (TabItem)tabs.SelectedItem!;
            OpenPlanTab(window);
            var plan = (TabItem)tabs.SelectedItem!;

            plan.Focus(NavigationMethod.Tab);
            Press(window, PhysicalKey.ArrowLeft);
            Assert.Same(query, tabs.SelectedItem);
            Assert.Same(query, Focused(window));

            Press(window, PhysicalKey.ArrowRight);
            Assert.Same(plan, tabs.SelectedItem);
            Assert.Same(plan, Focused(window));
        });
    }

    [Fact]
    public void AClickOnTheStripOutsideEveryHeaderLeavesAWalkedHeaderTheFocus()
    {
        WithSession((window, _) =>
        {
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var query = (TabItem)tabs.SelectedItem!;
            OpenPlanTab(window);
            var plan = (TabItem)tabs.SelectedItem!;

            plan.Focus(NavigationMethod.Tab);
            Press(window, PhysicalKey.ArrowLeft);
            Assert.Same(query, Focused(window));

            window.CaptureRenderedFrame();
            var at = plan.TranslatePoint(new Point(plan.Bounds.Width + 100, plan.Bounds.Height / 2), window)!.Value;
            var under = ((Visual)window.InputHitTest(at)!).GetSelfAndVisualAncestors().ToList();
            Assert.Contains(tabs, under);
            Assert.Empty(under.OfType<TabItem>());

            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(query, Focused(window));
        });
    }

    /// <summary>
    /// A plan sent to a running app opens in a new tab and activates the window, with a dialog up
    /// or not. Headless keeps the first window active, so this is that case.
    /// </summary>
    [Theory]
    [InlineData(".sqlplan")]
    [InlineData(".sql")]
    public void AFileSentWhileADialogIsUpLeavesTheKeyboardOnTheDialog(string kind)
    {
        WithSession((window, session) =>
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan");
            if (kind == ".sql")
            {
                path = Path.Combine(HeadlessUi.SettingsRedirectRoot, $"sent-{Guid.NewGuid():N}.sql");
                File.WriteAllText(path, "select 1;");
            }

            var button = new Button();
            var dialog = new Window { Content = button };
            try
            {
                _ = dialog.ShowDialog(window);
                Dispatcher.UIThread.RunJobs();
                button.Focus();
                Assert.Same(button, Focused(window));
                var tabs = window.FindControl<TabControl>("MainTabControl")!;
                var before = tabs.ItemCount;

                window.DispatchPipeMessage(SingleInstance.PipeMessage.OpenFile, path);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(before + 1, tabs.ItemCount);
                Assert.Same(button, Focused(window));
            }
            finally
            {
                dialog.Close();
                if (kind == ".sql")
                    File.Delete(path);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelAfterTheCloseButtonLeavesTheKeyboardInTheTab(bool behindAnotherTab)
    {
        WithSession((window, session) =>
        {
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var query = (TabItem)tabs.SelectedItem!;
            session.QueryEditor.TextArea.Focus();
            window.KeyTextInput("x");
            Dispatcher.UIThread.RunJobs();
            Assert.True(session.IsDirty);
            if (behindAnotherTab)
                OpenPlanTab(window);

            Click(window, ((Panel)query.Header!).Children.OfType<Button>().Single());
            var dialog = Assert.Single(window.OwnedWindows);

            CloseAsWindowsDoes(window, dialog, () => Press(dialog, PhysicalKey.Escape));

            Assert.Same(query, tabs.SelectedItem);
            Assert.Same(session.QueryEditor.TextArea, Focused(window));
        });
    }

    [Theory]
    [InlineData(PhysicalKey.Enter, "renamed")]
    [InlineData(PhysicalKey.Escape, null)]
    public void ARenameTypedOrGivenUpLeavesTheKeyboardInTheTab(PhysicalKey key, string? expected)
    {
        WithSession((window, session) =>
        {
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var query = (TabItem)tabs.SelectedItem!;
            session.QueryEditor.TextArea.Focus();
            var header = (StackPanel)query.Header!;
            var label = header.Children.OfType<TextBlock>().Single();
            var was = label.Text;

            header.ContextMenu!.Items.OfType<MenuItem>().Single(item => item.Header as string == "Rename Tab")
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<TextBox>(Focused(window));
            window.KeyTextInput("renamed");

            Press(window, key);

            Assert.Same(session.QueryEditor.TextArea, Focused(window));
            Assert.Equal(expected ?? was, label.Text);
        });
    }

    [Theory]
    [InlineData(PhysicalKey.Enter)]
    [InlineData(PhysicalKey.Escape)]
    public void ARenameOfAResultTabLeavesTheKeyboardInWhatIsShown(PhysicalKey key)
    {
        WithSession((window, session) =>
        {
            var tab = SessionHarness.OpenPlanDocuments(session).Single();
            Dispatcher.UIThread.RunJobs();
            StartRenameOfAResultTab(tab);
            Assert.IsType<TextBox>(Focused(window));
            window.KeyTextInput("renamed");

            Press(window, key);

            Assert.Same(tab.Content, Focused(window));
        });
    }

    [Fact]
    public void AClickElsewhereEndsAResultTabRenameAndKeepsTheFocusThere()
    {
        WithSession((window, session) =>
        {
            var documents = SessionHarness.OpenPlanDocuments(session, 2);
            Dispatcher.UIThread.RunJobs();
            StartRenameOfAResultTab(documents[1]);
            window.KeyTextInput("renamed");
            var button = session.FindControl<Button>("ConnectButton")!;
            button.Focus();
            Dispatcher.UIThread.RunJobs();

            Assert.Same(button, Focused(window));
            Assert.Equal("renamed",
                ((StackPanel)documents[1].Header!).Children.OfType<TextBlock>().First().Text);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheMenuBarIsNotLeftHighlightedOnceTheFocusHasGoneFromIt(bool byClick)
    {
        WithSession((window, _) =>
        {
            var viewer = OpenPlanTab(window);
            var menu = MainMenu(window);
            var file = MenuBarItem(window, "_File");
            ((TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!)
                .Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();

            for (var i = 0; i < 300 && !ReferenceEquals(Focused(window), file); i++)
                Press(window, PhysicalKey.Tab);
            Assert.Same(file, Focused(window));
            Assert.True(file.IsSelected);

            if (byClick)
            {
                window.CaptureRenderedFrame();
                ClickAt(window, viewer, new Point(viewer.Bounds.Width / 2, viewer.Bounds.Height / 2));
            }
            else
            {
                for (var i = 0; i < 20 && Focused(window) is MenuItem; i++)
                    Press(window, PhysicalKey.Tab);
            }

            Assert.False(Focused(window) is MenuItem, "the focus never left the bar");
            Assert.False(file.IsSelected, "File is still highlighted");
            Assert.Equal(-1, menu.SelectedIndex);
        });
    }

    [Fact]
    public void TheArrowKeysStillWalkABarThatTabReached()
    {
        WithSession((window, _) =>
        {
            var file = MenuBarItem(window, "_File");
            file.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();

            Press(window, PhysicalKey.ArrowRight);

            var next = Assert.IsType<MenuItem>(Focused(window));
            Assert.Same(MenuBarItem(window, "_Settings"), next);
            Assert.True(next.IsSelected, "the header the arrow reached is not selected");
            Assert.False(file.IsSelected);

            Press(window, PhysicalKey.ArrowRight);
            var help = MenuBarItem(window, "_Help");
            Assert.Same(help, Focused(window));
            Press(window, PhysicalKey.Enter);
            Press(window, PhysicalKey.ArrowDown);

            var item = Assert.IsType<MenuItem>(Focused(window));
            Assert.Same(help, item.Parent);
            Assert.True(help.IsSelected, "the open header is not selected");
        });
    }

    /// <summary>A screen reader that walks the tree meets these before anything has focused
    /// them.</summary>
    [Fact]
    public void WhatTakesTheFocusAsAWholeIsNamedWhereItIsBuilt()
    {
        WithSession((window, _) =>
        {
            var server = new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" };

            Assert.Equal("Query plan", NameOf(new PlanViewerControl()));
            Assert.Equal("Query Store", NameOf(new QueryStoreGridControl(
                server, new NoCredentials(), new ServerUtcOffset(), "master", ["master"])));
            Assert.Equal("Query Store history", NameOf(new QueryStoreHistoryControl()));
            Assert.Equal("Query Store overview", NameOf(new QueryStoreOverviewControl(
                server, new NoCredentials(), new ServerUtcOffset())));
            Assert.Equal("Plan capture",
                NameOf(new CaptureProgressPanel(window, "Capturing...", new CancellationTokenSource()).Root));
        });
    }

    [Fact]
    public void AnEditorsTextAreaHoldsTheFocusAndHasTheName()
    {
        WithSession((window, session) =>
        {
            var query = session.QueryEditor.TextArea;
            query.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(query, Focused(window));
            Assert.Equal("Query editor", NameOf(query));

            session.AddSchemaTab("Indexes on dbo.t", "select 1;", isSql: true);
            Dispatcher.UIThread.RunJobs();

            var strip = SessionHarness.Strip(session);
            var schema = (TextEditor)((TabItem)strip.SelectedItem!).Content!;
            Assert.Same(schema.TextArea, Focused(window));
            Assert.Equal("Indexes on dbo.t", NameOf(schema.TextArea));
        });
    }

    [Fact]
    public void ThePlansSchemaWindowNamesItsTextAreaByItsTitle()
    {
        WithSession((window, _) =>
        {
            var viewer = OpenPlanTab(window);

            viewer.ShowSchemaResult("Indexes on dbo.t", "select 1;");
            Dispatcher.UIThread.RunJobs();

            var schema = (TextEditor)window.OwnedWindows.Single().Content!;
            Assert.Equal("Indexes on dbo.t", NameOf(schema.TextArea));
        });
    }

    /// <summary>
    /// The menu closes as it is used, so the words go to the plan, which the keyboard goes back
    /// to. The button was never touched.
    /// </summary>
    [Fact]
    public void CopyReproFromThePlansMenuIsSaidOnThePlan()
    {
        WithSession((window, _) =>
        {
            var viewer = OpenPlanTab(window);
            var shown = new TaskCompletionSource();
            window.CopiedShown = () => shown.Task;
            var tab = (TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!;
            var button = MainWindow.PlanToolbarRow((DockPanel)tab.Content!)!.Children.OfType<Button>()
                .Single(candidate => candidate.Content is StackPanel content
                    && content.Children.OfType<TextBlock>().Any(label => label.Text == "Copy Repro"));
            var onPlan = ScreenReaderTests.Heard(viewer);
            var onButton = ScreenReaderTests.Heard(button);

            // The button first: its word is still up when the menu's takes over its timer.
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessUi.WaitUntil(() => onButton.Count > 0, "the button did not say so");

            ChooseFromPlanMenu(window, viewer, "Copy Repro Script");
            HeadlessUi.WaitUntil(() => onPlan.Count > 0, "the plan did not say so");

            Assert.Same(viewer, Focused(window));
            Assert.Equal(["Copied!"], onPlan);
            Assert.Equal(["Copied!"], onButton);

            shown.SetResult();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("Query plan", NameOf(viewer));
            Assert.Equal(AutomationLiveSetting.Off, AutomationProperties.GetLiveSetting(viewer));
            Assert.Null(AutomationProperties.GetName(button));
            Assert.Equal(AutomationLiveSetting.Off, AutomationProperties.GetLiveSetting(button));
        });
    }

    /* A plan tab that Run Repro made has no session: it keeps the server it ran on, and its
       script has no USE for an Azure SQL Database, which refuses one. */
    [Theory]
    [InlineData(null, true)]
    [InlineData("sql2022", true)]
    [InlineData("made-up.database.usgovcloudapi.net", false)]
    // The server's answer beats its name, both ways.
    [InlineData("sql.contoso.example", false, 5)]
    [InlineData("made-up.database.windows.net", true, 8)]
    public void CopyReproOnAPlanTabFollowsTheServerItRanOn(string? runServer, bool writesUse, int? edition = null)
    {
        WithSession((window, _) =>
        {
            var viewer = OpenPlanTab(window);
            viewer.RunServer = runServer;
            if (edition != null)
                viewer.Metadata = new ServerMetadata { EngineEdition = edition };
            var tab = (TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!;
            var button = MainWindow.PlanToolbarRow((DockPanel)tab.Content!)!.Children.OfType<Button>()
                .Single(candidate => candidate.Content is StackPanel content
                    && content.Children.OfType<TextBlock>().Any(label => label.Text == "Copy Repro"));
            HeadlessUi.WaitFor(window.Clipboard!.ClearAsync());

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            string? copied = null;
            HeadlessUi.WaitUntil(() => (copied = Pasted(window)) != null, "no repro script was copied");
            Assert.Equal(writesUse, copied!.Contains("USE ["));
        });
    }

    [Fact]
    public void ThePlanMenuInAQuerySessionRunsWhatItSays()
    {
        WithSession((window, session) =>
        {
            var viewer = OpenPlan(session);

            ChooseFromPlanMenu(window, viewer, "Copy Repro Script");
            string? copied = null;
            HeadlessUi.WaitUntil(() => (copied = Pasted(window)) != null && copied.Contains("select 1;"),
                "no repro script was copied");

            ChooseFromPlanMenu(window, viewer, "Human Advice");
            var advice = window.OwnedWindows.Single();
            Assert.Contains("Human Advice", advice.Title);
            advice.Close();

            ChooseFromPlanMenu(window, viewer, "Robot Advice");
            Assert.Contains("Robot Advice", window.OwnedWindows.Single().Title);
        });
    }

    private static string NameOf(Control control) =>
        ControlAutomationPeer.CreatePeerForElement(control).GetName();

    private static string? Pasted(Window window)
    {
        var read = ClipboardHelper.TryGetTextAsync(window);
        HeadlessUi.WaitFor(read);
        return read.Result;
    }

    /// <summary>Right-clicks the empty part of a plan and chooses a command, as a mouse does.</summary>
    private static void ChooseFromPlanMenu(Window window, PlanViewerControl viewer, string header)
    {
        var scroll = viewer.FindControl<ScrollViewer>("PlanScrollViewer")!;
        window.CaptureRenderedFrame();
        var at = scroll.TranslatePoint(new Point(scroll.Bounds.Width * 0.75, scroll.Bounds.Height * 0.75), window)!.Value;
        var menu = scroll.ContextMenu!;

        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        window.MouseDown(at, MouseButton.Right);
        window.MouseUp(at, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();
        Assert.True(menu.IsOpen, "the plan's menu did not open");

        menu.Items.OfType<MenuItem>().Single(item => item.Header as string == header)
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EscapeOutOfAContextMenuGivesTheFocusBack(bool overAPlan)
    {
        WithSession((window, session) =>
        {
            Control under, at;
            if (overAPlan)
            {
                var viewer = OpenPlanTab(window);
                viewer.Focus();
                under = viewer;
                at = viewer.FindControl<ScrollViewer>("PlanScrollViewer")!;
            }
            else
            {
                under = at = session.QueryEditor.TextArea;
                session.QueryEditor.Text = "select 1;";
                under.Focus();
            }

            Dispatcher.UIThread.RunJobs();
            var before = Focused(window);
            window.CaptureRenderedFrame();
            var point = at.TranslatePoint(new Point(at.Bounds.Width * 0.75, at.Bounds.Height * 0.75), window)!.Value;
            var menu = at.ContextMenu!;

            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.True(menu.IsOpen);
            Assert.NotSame(before, Focused(window));

            Press(window, PhysicalKey.Escape);

            Assert.False(menu.IsOpen);
            Assert.Same(before, Focused(window));
        });
    }

    private static Control HeaderLabel(TabItem tab) => (Control)((Panel)tab.Header!).Children[0];

    private static void WithSession(Action<MainWindow, QuerySessionControl> body) =>
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                Dispatcher.UIThread.RunJobs();
                body(window, session);
            }
            finally
            {
                foreach (var dialog in window.OwnedWindows.ToArray())
                    dialog.Close();
                ChromeTestCleanup.PutAway(window);
            }
        });

    private static PlanViewerControl OpenPlan(QuerySessionControl session)
    {
        var document = SessionHarness.OpenPlanDocuments(session).Single();
        Dispatcher.UIThread.RunJobs();
        return (PlanViewerControl)document.Content!;
    }

    /// <summary>Opens a plan file in a tab of the window's own, the way a dropped file does.</summary>
    private static PlanViewerControl OpenPlanTab(MainWindow window)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan");
        window.OpenFileByExtension(path);
        Dispatcher.UIThread.RunJobs();

        var tab = (TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!;
        return ((DockPanel)tab.Content!).Children.OfType<PlanViewerControl>().Single();
    }

    /// <summary>
    /// Windows activates the owner while a dialog is still being destroyed, before Avalonia hears
    /// that the dialog closed, and does not activate it again. Headless activates it only after.
    /// </summary>
    private static void CloseAsWindowsDoes(Window owner, Window dialog, Action close)
    {
        var platform = typeof(TopLevel)
            .GetProperty("PlatformImpl", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .GetValue(owner)!;
        var activated = platform.GetType().GetProperty("Activated")!;
        var handler = (Action)activated.GetValue(platform)!;

        dialog.Closing += (_, _) =>
        {
            handler();
            activated.SetValue(platform, null);
        };

        try
        {
            close();
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            activated.SetValue(platform, handler);
        }
    }

    /// <summary>Raises what the platform tells a window: Activated or Deactivated.</summary>
    private static void Raise(Window window, string platformEvent)
    {
        var platform = typeof(TopLevel)
            .GetProperty("PlatformImpl", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .GetValue(window)!;
        ((Action)platform.GetType().GetProperty(platformEvent)!.GetValue(platform)!)();
    }

    private static void StartRenameOfAResultTab(TabItem tab)
    {
        ((StackPanel)tab.Header!).ContextMenu!.Items.OfType<MenuItem>()
            .Single(item => item.Header as string == "Rename Tab")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static Menu MainMenu(Window window) =>
        window.GetVisualDescendants().OfType<Menu>().First();

    private static MenuItem MenuBarItem(Window window, string header) =>
        MainMenu(window).Items.OfType<MenuItem>().Single(item => item.Header as string == header);

    private static void Click(Window window, Control control)
    {
        window.CaptureRenderedFrame();
        ClickAt(window, control, new Point(control.Bounds.Width / 2, control.Bounds.Height / 2));
    }

    private static void ClickAt(Window window, Control control, Point point)
    {
        var at = control.TranslatePoint(point, window)!.Value;
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Window window, PhysicalKey key,
        RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        // A dialog the press closed has no window left to hear the release.
        if (window.IsVisible)
            window.KeyReleaseQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static void PressAlt(Window window)
    {
        window.KeyPressQwerty(PhysicalKey.AltLeft, RawInputModifiers.Alt);
        window.KeyReleaseQwerty(PhysicalKey.AltLeft, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static object? Focused(Window window) => window.FocusManager!.GetFocusedElement();

    private static void AssertFocusWithin(Window window, Control part) =>
        Assert.True(part.IsKeyboardFocusWithin, $"the focus is on {Focused(window)?.GetType().Name ?? "nothing"}");
}
