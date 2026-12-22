using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The editor marks every Escape handled, so the session never heard the one that was meant to
/// cancel the running query, and the editor showed no sign that one was running.
/// </summary>
public class EditorRunEscapeTests
{
    /// <summary>
    /// A session with a run that does not end until <paramref name="answer"/> does, looking at the
    /// editor again.
    /// </summary>
    private static (MainWindow Window, QuerySessionControl Session) RunningSession(
        out TaskCompletionSource<string?> answer)
    {
        var (window, session) = SessionHarness.NewSession();
        SessionHarness.PretendConnected(session);

        var held = new TaskCompletionSource<string?>();
        session.CapturePlan = delegate { return held.Task; };
        answer = held;

        session.QueryEditor.Text = "select 1;";
        StartRun(session);
        ShowEditor(window, session);
        return (window, session);
    }

    private static void StartRun(QuerySessionControl session)
    {
        var button = session.FindControl<Button>("ExecuteButton")!;
        // A connect enables it; the pretend one sets only the connection.
        button.IsEnabled = true;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void ShowEditor(MainWindow window, QuerySessionControl session)
    {
        SessionHarness.PressKey(SessionHarness.Strip(session), Key.D1, KeyModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static CancellationToken RunToken(QuerySessionControl session) =>
        ((CancellationTokenSource)typeof(QuerySessionControl)
            .GetField("_executionCts", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!).Token;

    private static void PressEscape(QuerySessionControl session)
    {
        SessionHarness.PressKey(session.QueryEditor.TextArea, Key.Escape, KeyModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static Border RunBar(QuerySessionControl session) =>
        session.FindControl<Border>("RunBar")!;

    private static void End(TaskCompletionSource<string?> answer)
    {
        answer.TrySetCanceled();
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void EscapeInTheEditorCancelsTheRunningRun()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var answer);
            var token = RunToken(session);

            PressEscape(session);

            Assert.True(token.IsCancellationRequested);
            End(answer);
            window.Close();
        });
    }

    [Fact]
    public void EscapeWithTheKeywordListOpenOnlyClosesTheList()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var answer);
            var token = RunToken(session);
            session.QueryEditor.Text = "sel";
            session.QueryEditor.CaretOffset = 3;
            session.OnTextEntered(session, new TextInputEventArgs { Text = "l" });
            Assert.True(session.IsCompletionOpen);

            PressEscape(session);

            Assert.False(token.IsCancellationRequested);
            Assert.False(session.IsCompletionOpen);
            End(answer);
            window.Close();
        });
    }

    [Fact]
    public void EscapeWithTheFindBoxOpenDoesNotCancelTheRun()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var answer);
            var token = RunToken(session);
            session.QueryEditor.SearchPanel.Open();
            Dispatcher.UIThread.RunJobs();

            PressEscape(session);

            Assert.False(token.IsCancellationRequested);
            End(answer);
            window.Close();
        });
    }

    [Fact]
    public void TheEditorShowsTheRunAndItsCancelButtonCancelsIt()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var answer);
            var token = RunToken(session);
            var bar = RunBar(session);
            Assert.True(bar.IsEffectivelyVisible);

            bar.GetVisualDescendants().OfType<Button>().Single()
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(token.IsCancellationRequested);

            End(answer);
            Assert.False(bar.IsVisible);
            Assert.True(SessionHarness.EditorView(session).IsEffectivelyVisible);
            window.Close();
        });
    }

    [Fact]
    public void ARunThatEndsAfterANewerOneStartedLeavesTheNewerOneShownAndCancellable()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var first);
            var second = new TaskCompletionSource<string?>();
            session.CapturePlan = delegate { return second.Task; };
            StartRun(session);
            ShowEditor(window, session);
            var token = RunToken(session);

            End(first);

            Assert.True(RunBar(session).IsVisible);
            PressEscape(session);
            Assert.True(token.IsCancellationRequested);
            End(second);
            Assert.False(RunBar(session).IsVisible);
            window.Close();
        });
    }
}
