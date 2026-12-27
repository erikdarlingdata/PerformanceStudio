using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Controls;

namespace PlanViewer.Core.Tests;

/// <summary>A minimized window comes back when a command opens a tab or a question in it.</summary>
public class MinimizedMainWindowTests
{
    [Theory]
    [InlineData("editor")]
    [InlineData("run")]
    [InlineData("store")]
    [InlineData("compare")]
    public void ACommandOfADetachedPlanBringsTheMainWindowBack(string command) => HeadlessUi.Run(() =>
    {
        var window = new MainWindow { Width = 1400, Height = 800 };
        Window? detached = null;
        window.Show();
        try
        {
            // Compare needs two plans beside the detached one.
            window.LoadPlanFile(Plan("key_lookup_plan.sqlplan"));
            window.LoadPlanFile(Plan("lazy_spool_plan.sqlplan"));
            window.LoadPlanFile(Plan("row_goal_plan.sqlplan"));
            var tab = (TabItem)window.MainTabControl.SelectedItem!;
            var viewer = ((DockPanel)tab.Content!).Children.OfType<PlanViewerControl>().Single();
            detached = window.DetachTabToWindow(tab)!;
            Dispatcher.UIThread.RunJobs();
            window.WindowState = WindowState.Minimized;
            var tabs = window.MainTabControl.Items.Count;

            switch (command)
            {
                case "editor": viewer.RequestOpenInEditor("SELECT 1;"); break;
                case "compare": window.ShowCompareDialog(viewer); break;
                case "run": Press(detached, "Run Repro"); break;
                default: Press(detached, "Query Store"); break;
            }
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(WindowState.Normal, window.WindowState);
            if (command == "editor")
            {
                Assert.Equal(tabs + 1, window.MainTabControl.Items.Count);
                var opened = (QuerySessionControl)((TabItem)window.MainTabControl.SelectedItem!).Content!;
                Assert.True(opened.QueryEditor.TextArea.IsFocused);
            }
            else
                Assert.Single(window.OwnedWindows);
        }
        finally
        {
            PutAway(detached);
            PutAway(window);
        }
    });

    [Fact]
    public void AStatementFromADetachedQueryBringsTheMainWindowBack() => WithQuery((window, session) =>
    {
        var detached = window.DetachTabToWindow((TabItem)window.MainTabControl.SelectedItem!)!;
        try
        {
            window.WindowState = WindowState.Minimized;
            session.OnOpenInEditorRequested(null, "SELECT 99;");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(WindowState.Normal, window.WindowState);
        }
        finally
        {
            session.MarkClean();
            PutAway(detached);
        }
    });

    /// <summary>The taskbar closes a window that is minimized, and the question is over that window.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AQuestionAboutAnUnsavedQueryBringsItsWindowBack(bool detach) => WithQuery((window, session) =>
    {
        session.QueryEditor.Text = "SELECT 2; -- not saved";
        Window asks = detach
            ? window.DetachTabToWindow((TabItem)window.MainTabControl.SelectedItem!)!
            : window;
        try
        {
            asks.WindowState = WindowState.Minimized;
            asks.Close();
            Dispatcher.UIThread.RunJobs();

            Assert.Single(asks.OwnedWindows);
            Assert.Equal(WindowState.Normal, asks.WindowState);
        }
        finally
        {
            // Closing the question is Cancel, and the window stays until the text counts as saved.
            foreach (var question in asks.OwnedWindows.ToList())
                question.Close();
            Dispatcher.UIThread.RunJobs();
            session.MarkClean();
            if (detach)
                PutAway(asks);
        }
    });

    private static void WithQuery(Action<MainWindow, QuerySessionControl> body) => HeadlessUi.Run(() =>
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".sql");
        File.WriteAllText(path, "SELECT 1;");
        var window = new MainWindow();
        window.Show();
        try
        {
            window.LoadSqlFile(path);
            body(window, (QuerySessionControl)((TabItem)window.MainTabControl.SelectedItem!).Content!);
        }
        finally
        {
            foreach (var tab in window.MainTabControl.Items.OfType<TabItem>())
                (tab.Content as QuerySessionControl)?.MarkClean();
            PutAway(window);
            File.Delete(path);
        }
    });

    /// <summary>Presses a button of the plan's toolbar, found by its label.</summary>
    private static void Press(Window window, string label) =>
        window.GetLogicalDescendants().OfType<Button>()
            .First(b => b.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == label))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void PutAway(Window? window)
    {
        if (window == null) return;
        foreach (var owned in window.OwnedWindows.ToList())
            owned.Close();
        // A main window saves its open tabs as it closes, and the next test's window would open them.
        (window as MainWindow)?.MainTabControl.Items.Clear();
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static string Plan(string name) => Path.Combine(AppContext.BaseDirectory, "Plans", name);
}
