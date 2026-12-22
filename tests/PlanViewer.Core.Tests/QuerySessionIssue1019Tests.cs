using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.SqlClient;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Tests;

/// <summary>Query tabs, saving, restore and connecting (#1019).</summary>
public class QuerySessionIssue1019Tests
{
    // ── The session list ──────────────────────────────────────────────────

    [Theory]
    [InlineData("query.txt")]
    [InlineData("proc.prc")]
    public void AQueryOnAFileNotNamedSqlComesBackAsAQueryWithItsName(string fileName) => WithFolder(folder =>
    {
        var path = Path.Combine(folder, fileName);
        File.WriteAllText(path, "SELECT 1;");

        var window = new MainWindow();
        window.LoadSqlFile(path);
        window.FlushPendingSessionPersistForTests();

        // Not the bare path: an older version finds no file by this entry and leaves it alone.
        var entry = Assert.Single(window.CollectOpenTabEntries());
        Assert.Equal(MainWindow.QueryEntryPrefix + path, entry);
        Assert.False(File.Exists(entry));

        var again = new MainWindow();

        var session = Assert.Single(Sessions(again));
        Assert.Equal(path, session.SourceFilePath);
        Assert.Equal("SELECT 1;", session.QueryEditor.Text);
        Assert.Equal(new[] { entry }, again.CollectOpenTabEntries());
    });

    [Fact]
    public void AQueryOnASqlFileIsStillListedByItsPath() => WithFolder(folder =>
    {
        var path = Path.Combine(folder, "report.SQL");
        File.WriteAllText(path, "SELECT 1;");
        var window = new MainWindow();

        window.LoadSqlFile(path);

        Assert.Equal(new[] { path }, window.CollectOpenTabEntries());
    });

    // ── Keys in a window of its own ───────────────────────────────────────

    [Fact]
    public void CtrlSInADetachedQueryWindowWritesTheFile() => WithFolder(folder =>
    {
        var path = Path.Combine(folder, "report.sql");
        File.WriteAllText(path, "SELECT 1;");
        var window = new MainWindow();
        window.Show();
        window.LoadSqlFile(path);
        var session = Sessions(window).Single();
        var detached = window.DetachTabToWindow((TabItem)window.MainTabControl.SelectedItem!)!;
        try
        {
            session.QueryEditor.Text = "SELECT 2;";

            Press(session, Key.S, KeyModifiers.Control);
            HeadlessUi.WaitUntil(() => !session.IsDirty, "Ctrl+S did not save");

            Assert.Equal("SELECT 2;", File.ReadAllText(path));
        }
        finally
        {
            Close(window, detached, session);
        }
    });

    [Theory]
    [InlineData(KeyModifiers.Control)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Shift)]
    public void SaveAsFromADetachedWindowPicksOnThatWindowAndRetitlesIt(KeyModifiers modifiers) =>
        WithFolder(folder =>
    {
        var path = Path.Combine(folder, "picked.sql");
        var window = new MainWindow();
        window.Show();
        window.NewQuery_Click(window, new RoutedEventArgs());
        var session = Sessions(window).Last();
        session.QueryEditor.Text = "SELECT 3;";
        var detached = window.DetachTabToWindow((TabItem)window.MainTabControl.SelectedItem!)!;
        try
        {
            object? picker = null;
            window.PickSavePath = (storage, _) =>
            {
                picker = storage;
                return Task.FromResult<string?>(path);
            };

            Press(session, Key.S, modifiers);
            HeadlessUi.WaitUntil(() => File.Exists(path), "the query was not saved");

            Assert.Same(detached.StorageProvider, picker);
            Assert.Equal("SELECT 3;", File.ReadAllText(path));
            Assert.Equal("picked.sql", detached.Title);
        }
        finally
        {
            Close(window, detached, session);
        }
    });

    [Fact]
    public void CtrlWClosesADetachedQueryWindowAndAsksAboutUnsavedText() => WithFolder(_ =>
    {
        var window = new MainWindow();
        window.Show();
        window.NewQuery_Click(window, new RoutedEventArgs());
        var session = Sessions(window).Last();
        session.QueryEditor.Text = "SELECT 4;";
        var detached = window.DetachTabToWindow((TabItem)window.MainTabControl.SelectedItem!)!;
        try
        {
            Press(session, Key.W, KeyModifiers.Control);
            Dispatcher.UIThread.RunJobs();

            Assert.True(detached.IsVisible);
            Assert.Single(detached.OwnedWindows).Close();
            Dispatcher.UIThread.RunJobs();

            session.MarkClean();
            Press(session, Key.W, KeyModifiers.Control);
            Dispatcher.UIThread.RunJobs();

            Assert.False(detached.IsVisible);
        }
        finally
        {
            Close(window, detached, session);
        }
    });

    // ── Open in Query Editor ──────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStatementNeverLandsInASessionThatHoldsAFile(bool detach) => WithFolder(folder =>
    {
        var path = Path.Combine(folder, "report.sql");
        File.WriteAllText(path, "SELECT 1;");
        var window = new MainWindow();
        window.Show();
        window.LoadSqlFile(path);
        var session = Sessions(window).Single();
        session.QueryEditor.Text = "SELECT 2; -- not saved";
        var detached = detach
            ? window.DetachTabToWindow((TabItem)window.MainTabControl.SelectedItem!)
            : null;
        try
        {
            session.OnOpenInEditorRequested(null, "SELECT 99 AS from_plan;");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("SELECT 2; -- not saved", session.QueryEditor.Text);
            Assert.Equal(path, session.SourceFilePath);
            var opened = Sessions(window).Last();
            Assert.NotSame(session, opened);
            Assert.Equal("SELECT 99 AS from_plan;", opened.QueryEditor.Text);
            Assert.Null(opened.SourceFilePath);
            Assert.Same(opened, ((TabItem)window.MainTabControl.SelectedItem!).Content);
            opened.MarkClean();
        }
        finally
        {
            Close(window, detached, session);
        }
    });

    [Fact]
    public void TheNewSessionIsConnectedAsTheOneTheStatementLeft() => WithFolder(folder =>
    {
        var path = Path.Combine(folder, "report.sql");
        File.WriteAllText(path, "SELECT 1;");
        var window = new MainWindow();
        window.Show();
        window.LoadSqlFile(path);
        var session = Sessions(window).Single();
        Offline(session, () => Task.FromResult(new ServerMetadata()));
        HeadlessUi.WaitFor(session.UseConnectionAsync(Server("tcp:127.0.0.1,1"), "Other", ["master", "Other"]));

        session.OnOpenInEditorRequested(null, "SELECT 99;");
        Dispatcher.UIThread.RunJobs();

        var opened = Sessions(window).Last();
        var connection = new SqlConnectionStringBuilder(opened.ConnectionString);
        Assert.Equal("tcp:127.0.0.1,1", connection.DataSource);
        Assert.Equal("Other", connection.InitialCatalog);
        Assert.Equal("Other", opened.FindControl<ComboBox>("DatabaseBox")!.SelectedItem);
        opened.MarkClean();
        window.Close();
    });

    // ── Connecting ────────────────────────────────────────────────────────

    [Fact]
    public void AnOverviewAskedForWhileConnectingOpensOnceTheFactsAreRead() => WithSession((window, session) =>
    {
        var facts = new TaskCompletionSource<ServerMetadata>();
        Offline(session, () => facts.Task);
        var connect = session.UseConnectionAsync(Server("tcp:127.0.0.1,1"), "master", ["master"]);

        SessionHarness.OverviewSegment(session).IsChecked = true;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(QuerySessionControl.SessionSurface.Overview, session.SelectedView);
        Assert.Null(SessionHarness.OverviewView(session));
        // F5 has nothing to read yet, and must not run the script under the view.
        session.FindControl<Button>("ExecuteButton")!.IsEnabled = true;
        Press(SessionHarness.OverviewSegment(session), Key.F5, KeyModifiers.None);
        Assert.Empty(SessionHarness.Documents(session));

        facts.SetResult(new ServerMetadata());
        HeadlessUi.WaitFor(connect);
        HeadlessUi.WaitUntil(() => SessionHarness.OverviewView(session) != null, "the Overview did not open");

        Assert.Equal(QuerySessionControl.SessionSurface.Overview, session.SelectedView);
        SessionHarness.StopOverviewLoad(SessionHarness.OverviewView(session));
    });

    [Fact]
    public void AUserWhoLeavesTheWaitingOverviewIsNotTakenBackToIt() => WithSession((window, session) =>
    {
        var facts = new TaskCompletionSource<ServerMetadata>();
        Offline(session, () => facts.Task);
        var connect = session.UseConnectionAsync(Server("tcp:127.0.0.1,1"), "master", ["master"]);
        SessionHarness.OverviewSegment(session).IsChecked = true;
        SessionHarness.EditorSegment(session).IsChecked = true;

        facts.SetResult(new ServerMetadata());
        HeadlessUi.WaitFor(connect);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(QuerySessionControl.SessionSurface.Editor, session.SelectedView);
        Assert.Null(SessionHarness.OverviewView(session));
    });

    [Fact]
    public void TheOldServersOverviewGoesAsSoonAsTheSessionReconnects() => WithSession((window, session) =>
    {
        SessionHarness.PretendConnected(session);
        SessionHarness.OverviewSegment(session).IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        var old = SessionHarness.OverviewView(session)!;
        SessionHarness.StopOverviewLoad(old);

        var facts = new TaskCompletionSource<ServerMetadata>();
        Offline(session, () => facts.Task);
        var connect = session.UseConnectionAsync(Server("tcp:127.0.0.1,2"), "master", ["master"]);

        Assert.Null(SessionHarness.OverviewView(session));
        Assert.Null(SessionHarness.OverviewHost(session).Content);
        facts.SetResult(new ServerMetadata());
        HeadlessUi.WaitFor(connect);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AQueryStoreTabOpensOnTheDatabaseThatWasChecked(bool reconnect) => WithSession((window, session) =>
    {
        Offline(session, () => Task.FromResult(new ServerMetadata()));
        HeadlessUi.WaitFor(session.UseConnectionAsync(Server("tcp:127.0.0.1,1"), "A", ["A", "B"]));
        var check = new TaskCompletionSource<(bool, string?, bool)>();
        session.QueryStoreEnabledFetcher = _ => check.Task;

        session.TriggerQueryStore();
        if (reconnect)
            HeadlessUi.WaitFor(session.UseConnectionAsync(Server("tcp:127.0.0.1,2"), "B", ["B"]));
        else
            session.FindControl<ComboBox>("DatabaseBox")!.SelectedItem = "B";
        check.SetResult((true, "READ_WRITE", false));
        HeadlessUi.WaitUntil(() => SessionHarness.Documents(session).Count == 1, "no Query Store tab opened");

        var grid = (QueryStoreGridControl)SessionHarness.Documents(session)[0].Content!;
        Assert.Equal("A", grid.Database);
        Assert.Equal("tcp:127.0.0.1,1", grid.Origin!.Connection.ServerName);
    });

    [Fact]
    public void ADrillDownKeepsItsServerThroughAReconnect() => WithSession((window, session) =>
    {
        Offline(session, () => Task.FromResult(new ServerMetadata()));
        HeadlessUi.WaitFor(session.UseConnectionAsync(Server("tcp:127.0.0.1,1"), "A", ["A", "B"]));
        var check = new TaskCompletionSource<(bool, string?, bool)>();
        session.QueryStoreEnabledFetcher = _ => check.Task;

        var opening = session.OpenQueryStoreForDatabaseAsync("A");
        HeadlessUi.WaitFor(session.UseConnectionAsync(Server("tcp:127.0.0.1,2"), "B", ["B"]));
        check.SetResult((true, "READ_WRITE", false));
        HeadlessUi.WaitFor(opening);

        var grid = (QueryStoreGridControl)SessionHarness.Documents(session).Single().Content!;
        Assert.Equal("tcp:127.0.0.1,1", grid.Origin!.Connection.ServerName);
    });

    // ── The menu bar ──────────────────────────────────────────────────────

    [Fact]
    public void ArrowingFromAnOpenMenuOntoSettingsDrawsNoPopup() => WithFolder(_ =>
    {
        var window = new MainWindow();
        window.Show();
        window.UpdateLayout();
        var menu = window.FindControl<Menu>("MainMenu")!;
        var items = menu.Items.OfType<MenuItem>().ToList();
        try
        {
            menu.Open();
            Dispatcher.UIThread.RunJobs();
            Press(items[0], Key.Down, KeyModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(items[0].IsSubMenuOpen);

            // The arrow comes from the item the keyboard is on, inside the open File menu.
            Press(items[0].SelectedItem as MenuItem ?? items[0], Key.Right, KeyModifiers.None);
            Dispatcher.UIThread.RunJobs();

            // Avalonia opens it, whatever it holds. Nothing in it is drawn.
            Assert.Same(items[1], menu.SelectedItem);
            Assert.True(items[1].IsSubMenuOpen);
            var popup = items[1].GetVisualDescendants().OfType<Popup>().Single();
            Assert.False(popup.Child!.IsVisible);

            // The menus beside it still draw theirs, and still open as the arrow reaches them.
            Press(items[1], Key.Right, KeyModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(items[2].IsSubMenuOpen);
            Assert.True(items[2].GetVisualDescendants().OfType<Popup>().First().Child!.IsVisible);
        }
        finally
        {
            menu.Close();
            window.Close();
        }
    });

    // ── Helpers ───────────────────────────────────────────────────────────

    private static void Press(InputElement target, Key key, KeyModifiers modifiers) =>
        SessionHarness.PressKey(target, key, modifiers);

    private static ServerConnection Server(string name) => new() { Id = name, ServerName = name, DisplayName = name };

    /// <summary>Replaces everything a connect asks a server, so nothing opens a connection.</summary>
    private static void Offline(QuerySessionControl session, Func<Task<ServerMetadata>> facts)
    {
        session.ServerMetadataFetcher = (_, _) => facts();
        session.ServerUtcOffsetFetcher = (_, _) => Task.CompletedTask;
        session.DatabaseMetadataFetcher = (_, _, _) => Task.FromResult(new DatabaseMetadata());
    }

    private static IEnumerable<QuerySessionControl> Sessions(MainWindow window) =>
        window.MainTabControl.Items.OfType<TabItem>().Select(t => t.Content).OfType<QuerySessionControl>();

    private static void Close(MainWindow window, Window? detached, QuerySessionControl session)
    {
        if (detached != null)
        {
            foreach (var prompt in detached.OwnedWindows.ToList())
                prompt.Close();
        }

        session.MarkClean();
        detached?.Close();
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static void WithSession(Action<MainWindow, QuerySessionControl> test) => WithFolder(_ =>
    {
        var (window, session) = SessionHarness.NewSession();
        try
        {
            test(window, session);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    private static void WithFolder(Action<string> test)
    {
        HeadlessUi.Run(() =>
        {
            var folder = Directory.CreateTempSubdirectory("issue-1019-").FullName;
            try
            {
                ScratchBufferPersistenceTests.ResetScratchState();
                test(folder);
            }
            finally
            {
                ScratchBufferPersistenceTests.ResetScratchState();
                Directory.Delete(folder, recursive: true);
            }
        });
    }
}
