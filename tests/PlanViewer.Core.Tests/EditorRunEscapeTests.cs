using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Helpers;

namespace PlanViewer.Core.Tests;

/// <summary>
/// While a query runs, the editor shows a run bar with a Cancel button, and Escape in the text
/// cancels the run. Once a cancel is requested the bar says it is pending, until the run ends.
/// </summary>
public class EditorRunEscapeTests
{
    /// <summary>
    /// A run that reaches no server: it goes on until <see cref="End"/>, and keeps the token it
    /// was started with.
    /// </summary>
    private sealed class HeldRun
    {
        private readonly TaskCompletionSource<string?> _answer = new();

        public CancellationToken Token { get; private set; }

        public HeldRun(QuerySessionControl session) =>
            session.CapturePlan = (_, _, _, _, _, _, _, token) =>
            {
                Token = token;
                return _answer.Task;
            };

        public void End()
        {
            _answer.TrySetCanceled();
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>A session with a held run, looking at the editor again.</summary>
    private static (MainWindow Window, QuerySessionControl Session) RunningSession(out HeldRun run)
    {
        var (window, session) = SessionHarness.NewSession();
        SessionHarness.PretendConnected(session);
        run = new HeldRun(session);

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

    private static void PressEscape(QuerySessionControl session)
    {
        SessionHarness.PressKey(session.QueryEditor.TextArea, Key.Escape, KeyModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static Border RunBar(QuerySessionControl session) =>
        session.FindControl<Border>("RunBar")!;

    private static Button RunBarCancel(QuerySessionControl session) =>
        session.FindControl<Button>("RunCancelButton")!;

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void EscapeInTheEditorCancelsTheRunningRun()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var run);

            PressEscape(session);

            Assert.True(run.Token.IsCancellationRequested);
            run.End();
            window.Close();
        });
    }

    [Fact]
    public void EscapeWithTheKeywordListOpenOnlyClosesTheList()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var run);
            session.QueryEditor.Text = "sel";
            session.QueryEditor.CaretOffset = 3;
            session.OnTextEntered(session, new TextInputEventArgs { Text = "l" });
            Assert.True(session.IsCompletionOpen);

            PressEscape(session);

            Assert.False(run.Token.IsCancellationRequested);
            Assert.False(session.IsCompletionOpen);
            run.End();
            window.Close();
        });
    }

    [Fact]
    public void EscapeWithTheFindBoxOpenDoesNotCancelTheRun()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var run);
            session.QueryEditor.SearchPanel.Open();
            Dispatcher.UIThread.RunJobs();

            PressEscape(session);

            Assert.False(run.Token.IsCancellationRequested);
            run.End();
            window.Close();
        });
    }

    [Fact]
    public void TheEditorShowsTheRunAndItsCancelButtonCancelsIt()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var run);
            var bar = RunBar(session);
            Assert.True(bar.IsEffectivelyVisible);

            Click(bar.GetVisualDescendants().OfType<Button>().Single());
            Assert.True(run.Token.IsCancellationRequested);

            run.End();
            Assert.False(bar.IsVisible);
            Assert.True(SessionHarness.EditorView(session).IsEffectivelyVisible);
            window.Close();
        });
    }

    [Theory]
    [InlineData("Escape in the editor")]
    [InlineData("the run bar's button")]
    [InlineData("the loading tab's button")]
    public void ARequestedCancelShowsAsPendingUntilTheRunEnds(string way)
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var run);
            var bar = RunBar(session);
            var status = session.FindControl<TextBlock>("RunStatusText")!;
            var progress = session.FindControl<ProgressBar>("RunProgressBar")!;
            var cancel = RunBarCancel(session);
            var running = status.Text;
            Assert.True(progress.IsIndeterminate);
            Assert.True(cancel.IsEnabled);

            if (way == "Escape in the editor")
                PressEscape(session);
            else if (way == "the run bar's button")
                Click(cancel);
            else
                Click(CaptureProgressPanel.From((Control?)SessionHarness.Documents(session).Single().Content)!
                    .CancelButton);

            Assert.True(run.Token.IsCancellationRequested);
            Assert.True(bar.IsVisible);
            Assert.Equal("Cancelling...", status.Text);
            Assert.False(progress.IsIndeterminate);
            Assert.False(cancel.IsEnabled);

            run.End();
            Assert.False(bar.IsVisible);

            // The next run starts with a live bar again.
            var next = new HeldRun(session);
            StartRun(session);
            Assert.Equal(running, status.Text);
            Assert.True(progress.IsIndeterminate);
            Assert.True(cancel.IsEnabled);
            next.End();
            window.Close();
        });
    }

    [Fact]
    public void ARunThatEndsAfterANewerOneStartedLeavesTheNewerOneShownAndCancellable()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = RunningSession(out var first);
            var second = new HeldRun(session);
            StartRun(session);
            ShowEditor(window, session);

            first.End();

            Assert.True(RunBar(session).IsVisible);
            Assert.True(RunBarCancel(session).IsEnabled);
            PressEscape(session);
            Assert.True(second.Token.IsCancellationRequested);
            second.End();
            Assert.False(RunBar(session).IsVisible);
            window.Close();
        });
    }
}
