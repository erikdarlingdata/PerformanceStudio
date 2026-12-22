using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using PlanViewer.App.Controls;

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
