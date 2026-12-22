using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The session's keys are heard on the session, so the focus has to stay inside it when a run or a
/// close takes away what held it (#944). Every key here is pressed on the window and routed to
/// whatever has the focus, the way a real one is.
/// </summary>
public partial class SessionPlanOriginTests
{
    [Fact]
    public void TheKeysStillWorkAfterARunShowsItsPlan()
    {
        WithSession(session =>
        {
            var answer = StartRunFromTheEditor(session);
            Land(answer);

            var viewer = SelectedViewer(session);
            AssertFocusWithin(session, viewer);
            Assert.DoesNotContain(":focus-visible", viewer.Classes);

            Press(session, PhysicalKey.L, RawInputModifiers.Control);
            Assert.Equal(2, SessionHarness.Documents(session).Count);
            AssertFocusWithin(session, SelectedViewer(session));

            Press(session, PhysicalKey.F4, RawInputModifiers.Control);
            Assert.Single(SessionHarness.Documents(session));
            AssertFocusWithin(session, viewer);

            // The last one closes onto the editor.
            Press(session, PhysicalKey.F4, RawInputModifiers.Control);
            Assert.Empty(SessionHarness.Documents(session));
            AssertEditorFocused(session);
        });
    }

    [Fact]
    public void EscapeCancelsARunStartedFromTheEditor()
    {
        WithSession(session =>
        {
            var answer = StartRunFromTheEditor(session);
            AssertFocusWithin(session, LoadingPanel(session));

            Press(session, PhysicalKey.Escape);
            answer.SetCanceled();
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(SessionHarness.Documents(session));
            AssertEditorFocused(session);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheKeysStillWorkAfterARunEndsWithNoPlan(bool error)
    {
        WithSession(session =>
        {
            var answer = StartRunFromTheEditor(session);
            var cancel = LoadingPanel(session).GetVisualDescendants().OfType<Button>().Single();
            cancel.Focus();

            if (error)
                answer.SetException(new InvalidOperationException("Invalid object name."));
            else
                answer.SetResult(null);
            Dispatcher.UIThread.RunJobs();

            Press(session, PhysicalKey.F4, RawInputModifiers.Control);

            Assert.Empty(SessionHarness.Documents(session));
            AssertEditorFocused(session);
        });
    }

    [Fact]
    public void TheCancelButtonLeavesTheFocusOnTheEditor()
    {
        WithSession(session =>
        {
            var answer = StartRunFromTheEditor(session);
            var cancel = LoadingPanel(session).GetVisualDescendants().OfType<Button>().Single();
            cancel.Focus();

            Press(session, PhysicalKey.Space);
            answer.SetCanceled();
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(SessionHarness.Documents(session));
            AssertEditorFocused(session);
        });
    }

    [Fact]
    public void ClosingARunningTabByItsButtonLeavesTheFocusOnTheEditor()
    {
        WithSession(session =>
        {
            StartRunFromTheEditor(session);
            var close = ((Control)SessionHarness.Documents(session).Single().Header!)
                .GetVisualDescendants().OfType<Button>().Single();
            close.Focus();

            close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(SessionHarness.Documents(session));
            AssertEditorFocused(session);
        });
    }

    [Fact]
    public void TheKeysStillWorkAfterGetActualPlan()
    {
        WithSession(session =>
        {
            var answer = StartRunFromTheEditor(session);
            Land(answer);
            session.ConfirmRun = (_, _) => Task.FromResult(true);

            Click(session, "GetActualPlanButton");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, SessionHarness.Documents(session).Count);
            AssertFocusWithin(session, SelectedViewer(session));
            Press(session, PhysicalKey.F4, RawInputModifiers.Control);
            Assert.Single(SessionHarness.Documents(session));
        });
    }

    [Fact]
    public void AResultLeavesTheFocusInTheEditorTheUserWentBackTo()
    {
        WithSession(session =>
        {
            var answer = StartRunFromTheEditor(session);
            SessionHarness.EditorSegment(session).IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            session.FindControl<TextEditor>("QueryEditor")!.TextArea.Focus();

            Land(answer);

            AssertEditorFocused(session);
        });
    }

    [Fact]
    public void AResultLeavesTheFocusOnAnotherPlanTheUserWentTo()
    {
        WithSession(session =>
        {
            var first = SessionHarness.OpenPlanDocuments(session).Single();
            SessionHarness.EditorSegment(session).IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            var answer = StartRunFromTheEditor(session);
            SessionHarness.Strip(session).SelectedItem = first;
            Dispatcher.UIThread.RunJobs();
            first.Focus();

            Land(answer);

            Assert.Same(first, Focused(session));
        });
    }

    [Fact]
    public void ACapturePanelHasANameWhenItTakesTheFocus()
    {
        WithSession(session =>
        {
            var answer = StartRunFromTheEditor(session);

            var panel = LoadingPanel(session);
            Assert.Same(panel, Focused(session));
            Assert.Equal("Plan capture", ControlAutomationPeer.CreatePeerForElement(panel).GetName());

            Land(answer);
        });
    }

    /// <summary>Headless keeps the first window active with a dialog up, as a file sent to a
    /// running app can on a desktop.</summary>
    [Fact]
    public void AResultThatLandsBehindADialogLeavesTheKeyboardOnTheDialog()
    {
        WithSession(session =>
        {
            var answer = StartRunFromTheEditor(session);
            var window = (Window)TopLevel.GetTopLevel(session)!;
            var button = new Button();
            var dialog = new Window { Content = button };
            _ = dialog.ShowDialog(window);
            Dispatcher.UIThread.RunJobs();
            button.Focus();
            try
            {
                Land(answer);

                Assert.Same(button, window.FocusManager!.GetFocusedElement());
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void AResultLeavesTheFocusOnAnotherTabOfTheWindow()
    {
        WithSession(session =>
        {
            var answer = StartRunFromTheEditor(session);
            var window = (PlanViewer.App.MainWindow)TopLevel.GetTopLevel(session)!;
            window.NewQuery_Click(window, new RoutedEventArgs());
            Dispatcher.UIThread.RunJobs();
            var elsewhere = window.FocusManager!.GetFocusedElement();
            Assert.NotNull(elsewhere);

            Land(answer);

            Assert.Same(elsewhere, window.FocusManager!.GetFocusedElement());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheKeysWorkOnAPlanAfterAVisitToAnotherTabOfTheWindow(bool landsWhileAway)
    {
        WithSession(session =>
        {
            var answer = StartRunFromTheEditor(session);
            var window = (PlanViewer.App.MainWindow)TopLevel.GetTopLevel(session)!;
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var home = tabs.SelectedItem;
            if (!landsWhileAway)
                Land(answer);

            window.NewQuery_Click(window, new RoutedEventArgs());
            Dispatcher.UIThread.RunJobs();
            Assert.NotSame(home, tabs.SelectedItem);
            if (landsWhileAway)
                Land(answer);

            tabs.SelectedItem = home;
            Dispatcher.UIThread.RunJobs();

            AssertFocusWithin(session, SelectedViewer(session));
            Press(session, PhysicalKey.F4, RawInputModifiers.Control);
            Assert.Empty(SessionHarness.Documents(session));
            AssertEditorFocused(session);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheKeysWorkOnAPlanOpenedFromAQueryStoreGrid(bool fromTheRowMenu)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            session.AddQueryStoreDocument(grid, "Sales");
            Dispatcher.UIThread.RunJobs();
            var results = grid.FindControl<DataGrid>("ResultsGrid")!;
            var row = new QueryStoreRow(SamplePlan(), new ServerUtcOffset());
            results.ItemsSource = new[] { row };
            results.SelectedItem = row;
            Dispatcher.UIThread.RunJobs();
            results.Focus();
            AssertFocusWithin(session, grid);

            if (fromTheRowMenu)
            {
                var menu = results.ContextMenu!;
                menu.Open(results);
                Dispatcher.UIThread.RunJobs();
                menu.Items.OfType<MenuItem>().Single(item => item.Header as string == "Load Plan").Focus();
                Press(session, PhysicalKey.Enter);
                Assert.False(menu.IsOpen);
            }
            else
            {
                session.OnQueryStorePlansSelected(grid, [SamplePlan()]);
                Dispatcher.UIThread.RunJobs();
            }

            AssertFocusWithin(session, SelectedViewer(session));
            Press(session, PhysicalKey.F4, RawInputModifiers.Control);
            Assert.Single(SessionHarness.Documents(session));
        });
    }

    [Fact]
    public void TheKeysStillWorkAfterGoingFromAPlanToTheOverview()
    {
        WithSession(session =>
        {
            Land(StartRunFromTheEditor(session));

            Press(session, PhysicalKey.Digit2, RawInputModifiers.Control);
            var overview = SessionHarness.OverviewView(session);
            SessionHarness.StopOverviewLoad(overview);
            Dispatcher.UIThread.RunJobs();

            AssertFocusWithin(session, overview!);
            Assert.Equal("Query Store overview", ControlAutomationPeer.CreatePeerForElement(overview!).GetName());
            Press(session, PhysicalKey.Digit1, RawInputModifiers.Control);
            AssertEditorFocused(session);
        });
    }

    [Fact]
    public void TheDocumentStripsHeadersKeepTheFocusWhileTheUserMovesAlongThem()
    {
        WithSession(session =>
        {
            var tabs = SessionHarness.OpenPlanDocuments(session, 2);
            Dispatcher.UIThread.RunJobs();
            var window = (Window)TopLevel.GetTopLevel(session)!;
            window.CaptureRenderedFrame();
            var header = (Control)tabs[0].Header!;
            var at = header.TranslatePoint(new Point(3, header.Bounds.Height / 2), window)!.Value;

            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(tabs[0], SessionHarness.Strip(session).SelectedItem);
            Assert.Same(tabs[0], Focused(session));

            Press(session, PhysicalKey.ArrowRight);

            Assert.Same(tabs[1], SessionHarness.Strip(session).SelectedItem);
            Assert.Same(tabs[1], Focused(session));
        });
    }

    [Fact]
    public void ClosingADocumentThatIsNotShownByItsButtonKeepsTheKeys()
    {
        WithSession(session =>
        {
            var tabs = SessionHarness.OpenPlanDocuments(session, 2);
            Dispatcher.UIThread.RunJobs();
            var close = ((Control)tabs[0].Header!).GetVisualDescendants().OfType<Button>().Single();
            close.Focus();

            close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.Single(SessionHarness.Documents(session));
            AssertFocusWithin(session, SelectedViewer(session));
        });
    }

    [Fact]
    public void EstPlanFromTheOverflowMenuRunsAndTheFocusLandsInTheResult()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var answer = HoldCapture(session, out var ran);
            var held = session.CapturePlan;
            var estimates = new System.Collections.Generic.List<bool>();
            session.CapturePlan = (connection, database, query, plan, estimated, azure, connected, token) =>
            {
                estimates.Add(estimated);
                return held(connection, database, query, plan, estimated, azure, connected, token);
            };
            session.FindControl<TextEditor>("QueryEditor")!.Text = "select 1;";
            var window = (Window)TopLevel.GetTopLevel(session)!;
            window.Width = 640; // the window's own MinWidth
            for (var round = 0; round < 12; round++)
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }

            Assert.False(session.FindControl<Button>("ExecuteEstButton")!.IsVisible);
            var chevron = session.FindControl<Button>("ToolbarOverflowButton")!;
            var menu = (MenuFlyout)chevron.Flyout!;
            chevron.Focus();
            Press(session, PhysicalKey.Enter);
            Assert.True(menu.IsOpen);

            menu.Items.OfType<MenuItem>().Single(item => item.Header as string == "Est Plan").Focus();
            Press(session, PhysicalKey.Enter);

            Assert.False(menu.IsOpen);
            Assert.Single(ran);
            Assert.True(Assert.Single(estimates), "the run was not the estimated one");
            AssertFocusWithin(session, LoadingPanel(session));

            Land(answer);

            AssertFocusWithin(session, SelectedViewer(session));
            Press(session, PhysicalKey.F4, RawInputModifiers.Control);
            Assert.Empty(SessionHarness.Documents(session));
            AssertEditorFocused(session);
        });
    }

    /// <summary>Connects, puts the caret in the editor and presses Ctrl+L with the answer held.</summary>
    private static TaskCompletionSource<string?> StartRunFromTheEditor(QuerySessionControl session)
    {
        Connect(session, ServerA, "loginA");
        var answer = HoldCapture(session, out _);
        var editor = session.FindControl<TextEditor>("QueryEditor")!;
        editor.Text = "select 1;";
        editor.TextArea.Focus();
        Dispatcher.UIThread.RunJobs();

        Press(session, PhysicalKey.L, RawInputModifiers.Control);
        return answer;
    }

    private static void Press(QuerySessionControl session, PhysicalKey key,
        RawInputModifiers modifiers = RawInputModifiers.None)
    {
        var window = (Window)TopLevel.GetTopLevel(session)!;
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static Control LoadingPanel(QuerySessionControl session) =>
        (Control)((TabItem)SessionHarness.Strip(session).SelectedItem!).Content!;

    private static object? Focused(QuerySessionControl session) =>
        TopLevel.GetTopLevel(session)!.FocusManager!.GetFocusedElement();

    private static void AssertFocusWithin(QuerySessionControl session, Control part) =>
        Assert.True(part.IsKeyboardFocusWithin, $"the focus is on {Focused(session)?.GetType().Name ?? "nothing"}");

    private static void AssertEditorFocused(QuerySessionControl session) =>
        AssertFocusWithin(session, session.FindControl<TextEditor>("QueryEditor")!);
}
