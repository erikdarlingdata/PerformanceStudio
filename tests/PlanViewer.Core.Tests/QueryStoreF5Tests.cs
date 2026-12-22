using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// F5 in the three Query Store views reads the view on screen again, and never runs the script in
/// the editor that the view has covered (#967).
/// </summary>
public class QueryStoreF5Tests
{
    public enum View { Grid, History, Overview }

    [Theory]
    [InlineData(View.Grid)]
    [InlineData(View.History)]
    [InlineData(View.Overview)]
    public void F5RefreshesTheViewOnScreenAndDoesNotRunTheEditor(View view)
    {
        WithView(view, (session, shown) =>
        {
            foreach (var target in shown.Targets)
            {
                var before = shown.Fetches();
                Press(target, Key.F5);

                Assert.Equal(before + 1, shown.Fetches());
                Assert.Equal(shown.Documents, SessionHarness.Documents(session).Count);
            }
        });
    }

    [Theory]
    [InlineData(View.Grid)]
    [InlineData(View.History)]
    [InlineData(View.Overview)]
    public void F5DoesNothingWhileTheViewIsFetching(View view)
    {
        WithView(view, (session, shown) =>
        {
            shown.Hold();
            var before = shown.Fetches();
            Press(shown.Targets[0], Key.F5);
            Press(shown.Targets[0], Key.F5);

            Assert.Equal(before + 1, shown.Fetches());
            Assert.Equal(shown.Documents, SessionHarness.Documents(session).Count);
        });
    }

    [Theory]
    [InlineData(View.Grid)]
    [InlineData(View.History)]
    [InlineData(View.Overview)]
    public void F5WithAModifierNeitherRefreshesNorRuns(View view)
    {
        WithView(view, (session, shown) =>
        {
            var before = shown.Fetches();
            Press(shown.Targets[0], Key.F5, KeyModifiers.Shift);
            Press(shown.Targets[0], Key.F5, KeyModifiers.Control);

            Assert.Equal(before, shown.Fetches());
            Assert.Equal(shown.Documents, SessionHarness.Documents(session).Count);
        });
    }

    [Fact]
    public void F5InTheEditorStillRuns()
    {
        WithView(View.Grid, (session, shown) =>
        {
            SessionHarness.EditorSegment(session).IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            var before = shown.Fetches();

            Press(session.QueryEditor.TextArea, Key.F5);

            Assert.Equal(before, shown.Fetches());
            Assert.Equal(shown.Documents + 1, SessionHarness.Documents(session).Count);
        });
    }

    [Fact]
    public void F5RefreshesAHistoryDetachedToItsOwnWindow()
    {
        WithView(View.History, (session, shown) =>
        {
            var window = session.DetachHistorySubTabToWindow(SessionHarness.Documents(session).Single())!;
            try
            {
                Dispatcher.UIThread.RunJobs();
                var before = shown.Fetches();

                Press(window, PhysicalKey.F5);

                Assert.Equal(before + 1, shown.Fetches());
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    /// <summary>The session gives the focus to what it shows next, which is in the other window.</summary>
    [Fact]
    public void F5RefreshesAHistoryThatHadTheFocusWhenItWasDetached()
    {
        WithView(View.History, (session, shown) =>
        {
            Assert.True(shown.Targets[0].Focus());
            var window = session.DetachHistorySubTabToWindow(SessionHarness.Documents(session).Single())!;
            try
            {
                for (var i = 0; i < 5; i++)
                    Dispatcher.UIThread.RunJobs();
                Assert.True(((Control)shown.Targets[0]).FindAncestorOfType<QueryStoreHistoryControl>()!.IsKeyboardFocusWithin);
                var before = shown.Fetches();

                Press(window, PhysicalKey.F5);

                Assert.Equal(before + 1, shown.Fetches());
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void F5RefreshesTheHistoryWindowWhenTheFocusWasInTheWindowItWasOpenedFrom()
    {
        WithView(View.Grid, (session, shown) =>
        {
            var fetches = 0;
            Assert.True(shown.Targets[0].Focus());
            var window = new QueryStoreHistoryWindow("", "0xABC", "select 1;", "master", new ServerUtcOffset());
            window.HistoryControlInstance!.HistoryFetcher = _ =>
            {
                fetches++;
                return Task.FromResult(new List<QueryStoreHistoryRow>());
            };
            window.Show();
            // The menu the window is opened from gives the focus back to the grid as it closes.
            shown.Targets[0].Focus();
            try
            {
                for (var i = 0; i < 5; i++)
                    Dispatcher.UIThread.RunJobs();
                Assert.True(window.HistoryControlInstance!.IsKeyboardFocusWithin);
                var before = fetches;

                Press(window, PhysicalKey.F5);

                Assert.Equal(before + 1, fetches);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void F5RefreshesTheHistoryWindow()
    {
        HeadlessUi.Run(() =>
        {
            var fetches = 0;
            var window = new QueryStoreHistoryWindow("", "0xABC", "select 1;", "master", new ServerUtcOffset());
            window.HistoryControlInstance!.HistoryFetcher = _ =>
            {
                fetches++;
                return Task.FromResult(new List<QueryStoreHistoryRow>());
            };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var before = fetches;

                Press(window, PhysicalKey.F5);

                Assert.Equal(before + 1, fetches);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    /// <summary>A view on screen: how often it has read, where to press, and how to make it hang.</summary>
    private sealed class Shown
    {
        private bool _held;
        private int _fetches;

        public int Documents;
        public List<InputElement> Targets = [];

        public int Fetches() => _fetches;
        public void Hold() => _held = true;

        public Task<T> Answer<T>(T value)
        {
            _fetches++;
            return _held ? new TaskCompletionSource<T>().Task : Task.FromResult(value);
        }
    }

    private static void WithView(View view, Action<QuerySessionControl, Shown> body) =>
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            var shown = new Shown();
            try
            {
                SessionHarness.PretendConnected(session);
                session.QueryEditor.Text = "select 1;";
                // A connect enables these; without it F5 could not run anything and would prove nothing.
                session.FindControl<Button>("ExecuteButton")!.IsEnabled = true;
                var toolbar = session.FindControl<Button>("ConnectButton")!;

                if (view == View.Grid)
                {
                    var grid = session.NewQueryStoreGrid("master", ["master"], supportsWaitStats: false);
                    grid.TimeSliceFetcher = (_, _) => shown.Answer(new List<QueryStoreTimeSlice>());
                    grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan>());
                    session.AddQueryStoreDocument(grid, "master");
                    Settle(window);
                    var tab = SessionHarness.Documents(session).Single();
                    shown.Targets = [grid.FindControl<DataGrid>("ResultsGrid")!, (InputElement)tab.Header!, tab, toolbar];
                }
                else if (view == View.History)
                {
                    var history = SessionHarness.NewHistory();
                    history.HistoryFetcher = _ => shown.Answer(new List<QueryStoreHistoryRow>());
                    session.AddHistorySubTab("History: 0xABC", history);
                    Settle(window);
                    var tab = SessionHarness.Documents(session).Single();
                    shown.Targets = [history.FindControl<DataGrid>("HistoryDataGrid")!, (InputElement)tab.Header!, tab, toolbar];
                }
                else
                {
                    SessionHarness.PressKey(session.QueryEditor.TextArea, Key.D2, KeyModifiers.Control);
                    var overview = SessionHarness.OverviewView(session)!;
                    SessionHarness.StopOverviewLoad(overview);
                    overview.FetchStates = _ => shown.Answer(new List<DatabaseQueryStoreState>());
                    Settle(window);
                    shown.Targets = [overview, SessionHarness.OverviewSegment(session), toolbar];
                }

                shown.Documents = SessionHarness.Documents(session).Count;
                body(session, shown);
            }
            finally
            {
                SessionHarness.CancelExecution(session);
                SessionHarness.StopOverviewLoad(SessionHarness.OverviewView(session));
                ChromeTestCleanup.PutAway(window);
            }
        });

    private static void Settle(MainWindow window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Press(InputElement target, Key key, KeyModifiers modifiers = KeyModifiers.None)
    {
        SessionHarness.PressKey(target, key, modifiers);
        for (var i = 0; i < 5; i++)
            Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
        for (var i = 0; i < 5; i++)
            Dispatcher.UIThread.RunJobs();
    }
}
