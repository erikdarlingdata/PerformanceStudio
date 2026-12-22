using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Tests;

/// <summary>A screen reader is told a tab's header for its name, not the text of the first button
/// in what the tab holds.</summary>
public class TabNameTests
{
    [Fact]
    public void AWindowTabIsNamedByItsHeaderThroughARenameAndASave()
    {
        WithSession((window, session) =>
        {
            var tab = (TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!;
            var was = Label(tab).Text!;
            Assert.StartsWith("Query ", was);
            Assert.Equal(was, NameOf(tab));

            session.QueryEditor.Text = "select 1;";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal($"{was}, unsaved", NameOf(tab));

            Rename(tab, "My query");
            Assert.Equal("My query, unsaved", NameOf(tab));

            var directory = Directory.CreateTempSubdirectory("tabname");
            try
            {
                var path = Path.Combine(directory.FullName, "saved.sql");
                var save = window.SaveQueryAskingAsync(tab, session, path);
                Assert.True(save.IsCompleted, "a question is open");
                Assert.True(save.GetAwaiter().GetResult());
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(Label(tab).Text, NameOf(tab));
                Assert.Equal("saved.sql", NameOf(tab));
            }
            finally
            {
                File.Delete(Path.Combine(directory.FullName, "saved.sql"));
                directory.Delete();
            }
        });
    }

    [Fact]
    public void APlanFileTabIsNamedByItsHeader()
    {
        WithSession((window, session) =>
        {
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var path = Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan");
            window.OpenFileByExtension(path);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("row_goal_plan.sqlplan", NameOf((TabItem)tabs.SelectedItem!));
        });
    }

    [Fact]
    public void AResultTabIsNamedByItsHeader()
    {
        WithSession((window, session) =>
        {
            var plan = SessionHarness.OpenPlanDocuments(session).Single();
            session.AddSchemaTab("Indexes on dbo.t", "select 1;", isSql: true);
            Dispatcher.UIThread.RunJobs();
            SessionHarness.PretendConnected(session);
            var grid = session.NewQueryStoreGrid("master", ["master"], supportsWaitStats: false);
            grid.TimeSliceFetcher = (_, _) => Task.FromResult(new List<QueryStoreTimeSlice>());
            grid.TopPlansFetcher = (_, _) => Task.FromResult(new List<QueryStorePlan>());
            session.AddQueryStoreDocument(grid, "master");
            session.AddHistorySubTab("History: 0xABC", SessionHarness.NewHistory());
            Dispatcher.UIThread.RunJobs();
            var documents = SessionHarness.Documents(session);

            Assert.Equal(Label(plan).Text, NameOf(plan));
            Assert.Equal("Indexes on dbo.t", NameOf(documents[1]));
            Assert.Equal("Query Store \u2014 master", NameOf(documents[2]));
            Assert.Equal("History: 0xABC", NameOf(documents[3]));

            Rename(plan, "Slow one");
            Assert.Equal("Slow one", NameOf(plan));
        });
    }

    [Fact]
    public void TheCloseButtonAndTheRenameBoxOfATabSayWhatTheyAre()
    {
        WithSession((window, session) =>
        {
            SessionHarness.OpenPlanDocuments(session);
            session.AddSchemaTab("Indexes on dbo.t", "select 1;", isSql: true);
            session.AddHistorySubTab("History: 0xABC", SessionHarness.NewHistory());
            Dispatcher.UIThread.RunJobs();
            var windowTab = (TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!;
            var documents = SessionHarness.Documents(session);

            foreach (var tab in documents.Prepend(windowTab))
            {
                var close = ((StackPanel)tab.Header!).Children.OfType<Button>().Last();
                Assert.Equal("Close tab", ControlAutomationPeer.CreatePeerForElement(close).GetName());
            }

            foreach (var tab in new[] { windowTab, documents[0] })
                Assert.Equal("Tab name", ControlAutomationPeer.CreatePeerForElement(OpenRename(tab)).GetName());
        });
    }

    private static TextBlock Label(TabItem tab) =>
        ((StackPanel)tab.Header!).Children.OfType<TextBlock>().First();

    private static string NameOf(TabItem tab) => ControlAutomationPeer.CreatePeerForElement(tab).GetName();

    /// <summary>Renames a tab the way its menu does: the box takes the text, and Enter keeps it.</summary>
    private static void Rename(TabItem tab, string name)
    {
        var box = OpenRename(tab);
        box.Text = name;
        box.RaiseEvent(new Avalonia.Input.KeyEventArgs
        {
            RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
            Key = Avalonia.Input.Key.Enter,
        });
        Dispatcher.UIThread.RunJobs();
    }

    private static TextBox OpenRename(TabItem tab)
    {
        var header = (StackPanel)tab.Header!;
        header.ContextMenu!.Items.OfType<MenuItem>().Single(item => item.Header as string == "Rename Tab")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        return header.Children.OfType<TextBox>().Single();
    }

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
                ChromeTestCleanup.PutAway(window);
            }
        });
}
