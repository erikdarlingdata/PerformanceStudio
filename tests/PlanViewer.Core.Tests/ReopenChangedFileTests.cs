using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Controls;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #813: opening a file that is already open showed the copy loaded earlier, and saving that copy
/// wrote over a change made outside the app without a word. What the app shows and saves is now
/// checked against the disk, by content.
/// </summary>
public class ReopenChangedFileTests
{
    [Fact]
    public void AQueryReopenedAfterAnOutsideChangeShowsWhatIsOnDisk()
    {
        WithQuery("SELECT 1 AS loaded;", (window, tab, session, path) =>
        {
            File.WriteAllText(path, "SELECT 2 AS changed_outside;");

            window.LoadSqlFile(path);

            Assert.Single(QueryTabs(window), t => t == tab);
            Assert.Same(tab, window.MainTabControl.SelectedItem);
            Assert.Equal("SELECT 2 AS changed_outside;", session.QueryEditor.Text);
            Assert.False(session.IsDirty);
        });
    }

    [Fact]
    public void AQueryWithUnsavedEditsKeepsThemAndAsksBeforeSavingOverTheChange()
    {
        WithQuery("SELECT 1;", (window, tab, session, path) =>
        {
            session.QueryEditor.Text = "SELECT 2 AS mine;";
            File.WriteAllText(path, "SELECT 3 AS theirs;");

            window.LoadSqlFile(path);

            Assert.Equal("SELECT 2 AS mine;", session.QueryEditor.Text);
            Assert.Contains("changed on disk", session.FindControl<TextBlock>("StatusText")!.Text);

            var cancelled = window.SaveQueryAskingAsync(tab, session, path);
            Answer(window, "Cancel");
            Assert.False(Result(cancelled));
            Assert.True(session.IsDirty);
            Assert.Equal("SELECT 3 AS theirs;", File.ReadAllText(path));

            var overwritten = window.SaveQueryAskingAsync(tab, session, path);
            // Overwriting loses the changes made outside, so no button here is the filled one.
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(
                Assert.Single(window.OwnedWindows).GetLogicalDescendants().OfType<Button>(),
                b => ReferenceEquals(b.Theme, Application.Current!.FindResource("AppPrimaryButton")));
            Answer(window, "Overwrite");
            Assert.True(Result(overwritten));
            Assert.False(session.IsDirty);
            Assert.Equal("SELECT 2 AS mine;", File.ReadAllText(path));
        });
    }

    [Fact]
    public void AQueryWhoseFileWasDeletedIsSelectedWithItsTextKept()
    {
        WithQuery("SELECT 1;", (window, tab, session, path) =>
        {
            session.QueryEditor.Text = "SELECT 2 AS mine;";
            File.Delete(path);

            window.LoadSqlFile(path);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(tab, window.MainTabControl.SelectedItem);
            Assert.Equal("SELECT 2 AS mine;", session.QueryEditor.Text);
            Assert.True(session.IsDirty);
            Assert.Contains("no longer on disk", session.FindControl<TextBlock>("StatusText")!.Text);
            Assert.Empty(window.OwnedWindows); // no error dialog
        });
    }

    [Fact]
    public void ATouchedOrDeletedFileAndAnotherPathAreSavedWithoutAQuestion()
    {
        WithQuery("SELECT 1;", (window, tab, session, path) =>
        {
            var other = path + ".other.sql";
            try
            {
                // The same bytes with a new time.
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1));
                session.QueryEditor.Text = "SELECT 2;";
                Assert.True(Result(window.SaveQueryAskingAsync(tab, session, path)));

                // What this session just wrote is what it knows, so a second save asks nothing.
                session.QueryEditor.Text = "SELECT 3;";
                Assert.True(Result(window.SaveQueryAskingAsync(tab, session, path)));

                File.Delete(path);
                Assert.True(Result(window.SaveQueryAskingAsync(tab, session, path)));
                Assert.Equal("SELECT 3;", File.ReadAllText(path));

                // Save As to another path: the file picker's own overwrite question is the only one.
                File.WriteAllText(path, "SELECT 4 AS changed_outside;");
                File.WriteAllText(other, "something else");
                Assert.True(Result(window.SaveQueryAskingAsync(tab, session, other)));
                Assert.Equal("SELECT 3;", File.ReadAllText(other));
                Assert.Empty(window.OwnedWindows);
            }
            finally
            {
                File.Delete(other);
            }
        });
    }

    /// <summary>
    /// A save that had to leave the file's ANSI code page writes UTF-8 with a mark. What the
    /// session remembers has to be those bytes, or the next save asks about a change nobody made.
    /// </summary>
    [Fact]
    public void ASaveThatChangedTheEncodingAsksNothingTheNextTime()
    {
        WithQuery("SELECT 1;", (window, tab, session, path) =>
        {
            // A code page that refuses what it cannot hold, as one opened from a file does.
            session.SourceFileEncoding = System.Text.Encoding.GetEncoding(
                28591, System.Text.EncoderFallback.ExceptionFallback, System.Text.DecoderFallback.ExceptionFallback);
            session.QueryEditor.Text = "SELECT N'\u6F22';";
            Assert.True(Result(window.SaveQueryAskingAsync(tab, session, path)));
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(path)[..3]);

            session.QueryEditor.Text = "SELECT 2;";
            Assert.True(Result(window.SaveQueryAskingAsync(tab, session, path)));
            Assert.Empty(window.OwnedWindows);
        });
    }

    [Fact]
    public void CancelAtTheOverwriteQuestionStopsTheCloseWalk()
    {
        WithQuery("SELECT 1;", (window, _, session, path) =>
        {
            session.QueryEditor.Text = "SELECT 2 AS mine;";
            File.WriteAllText(path, "SELECT 3 AS theirs;");

            var walk = window.ConfirmAllUnsavedWorkAsync();
            Answer(window, "Save");
            Answer(window, "Cancel");

            Assert.False(Result(walk));
            Assert.True(session.IsDirty);
            Assert.Equal("SELECT 3 AS theirs;", File.ReadAllText(path));
        });
    }

    [Fact]
    public void APlanReopenedAfterItChangedIsReloadedInTheSameTab()
    {
        HeadlessUi.Run(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sqlplan");
            try
            {
                File.Copy(Path.Combine("Plans", "convert_implicit_plan.sqlplan"), path);
                var window = new MainWindow();
                window.LoadPlanFile(path);
                var tab = (TabItem)window.MainTabControl.SelectedItem!;
                var viewer = ((DockPanel)tab.Content!).Children.OfType<PlanViewerControl>().Single();
                var loaded = viewer.CurrentPlan;
                var count = window.MainTabControl.Items.Count;

                // Unchanged: the tab is selected and the plan is not read into the viewer again.
                window.LoadPlanFile(path);
                Assert.Same(loaded, viewer.CurrentPlan);

                File.Copy(Path.Combine("Plans", "eager_table_spool_plan.sqlplan"), path, overwrite: true);
                window.LoadPlanFile(path);

                Assert.Equal(count, window.MainTabControl.Items.Count);
                Assert.Same(tab, window.MainTabControl.SelectedItem);
                Assert.Same(viewer, ((DockPanel)tab.Content!).Children.OfType<PlanViewerControl>().Single());
                Assert.NotSame(loaded, viewer.CurrentPlan);
                Assert.Equal(
                    File.ReadAllText(path).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\""),
                    viewer.RawXml);

                // The toolbar built for the first plan answers for the one in the viewer now.
                window.Show(); // the advice window's owner has to be visible
                try
                {
                    var toolbar = MainWindow.PlanToolbarRow((DockPanel)tab.Content!)!;
                    toolbar.Children.OfType<Button>().First() // Human Advice
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();

                    var advice = Assert.Single(window.OwnedWindows);
                    var shown = string.Join("\n", advice.GetLogicalDescendants().OfType<TextBlock>().Select(TextOf));
                    Assert.Contains("dm_db_index_physical_stats", shown);
                    Assert.DoesNotContain("UsersBad", shown);
                }
                finally
                {
                    foreach (var opened in window.OwnedWindows.ToList())
                        opened.Close();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void APlanThatCannotBeReadAgainKeepsTheLoadedPlanAndSaysSo()
    {
        HeadlessUi.Run(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sqlplan");
            MainWindow? window = null;
            try
            {
                File.Copy(Path.Combine("Plans", "convert_implicit_plan.sqlplan"), path);
                window = new MainWindow();
                window.Show(); // an error dialog would be one of its owned windows
                window.LoadPlanFile(path);
                var tab = (TabItem)window.MainTabControl.SelectedItem!;
                var viewer = ((DockPanel)tab.Content!).Children.OfType<PlanViewerControl>().Single();
                var loaded = viewer.CurrentPlan;
                Dispatcher.UIThread.RunJobs();

                // Another tab in front, as when a file is opened a second time from elsewhere.
                window.NewQuery_Click(window, new RoutedEventArgs());
                Dispatcher.UIThread.RunJobs();

                // Over the plan size limit, which is refused on the length before anything is read.
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
                    file.SetLength(64 * 1024 * 1024);
                window.LoadPlanFile(path);
                Dispatcher.UIThread.RunJobs();

                Assert.Empty(window.OwnedWindows);
                Assert.Same(tab, window.MainTabControl.SelectedItem);
                Assert.Same(loaded, viewer.CurrentPlan);
                Assert.Contains("could not be read again", viewer.FindControl<TextBlock>("CostText")!.Text);

                // A lock stops a read on Windows only.
                if (OperatingSystem.IsWindows())
                {
                    viewer.FindControl<TextBlock>("CostText")!.Text = "";
                    File.Copy(Path.Combine("Plans", "eager_table_spool_plan.sqlplan"), path, overwrite: true);
                    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                        window.LoadPlanFile(path);
                    Dispatcher.UIThread.RunJobs();

                    Assert.Empty(window.OwnedWindows);
                    Assert.Same(loaded, viewer.CurrentPlan);
                    Assert.Contains("could not be read again", viewer.FindControl<TextBlock>("CostText")!.Text);
                }
            }
            finally
            {
                if (window != null)
                {
                    foreach (var dialog in window.OwnedWindows.ToList())
                        dialog.Close();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }

                File.Delete(path);
            }
        });
    }

    /// <summary>
    /// A file whose window is minimized comes back on screen, and a message about the file opens
    /// over that window.
    /// </summary>
    [Theory]
    [InlineData(".sql")]
    [InlineData(".sqlplan")]
    public void AMinimizedDetachedFileReopenedIsRestored(string extension)
    {
        HeadlessUi.Run(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + extension);
            MainWindow? window = null;
            Window? detached = null;
            try
            {
                var isPlan = extension == ".sqlplan";
                if (isPlan)
                    File.Copy(Path.Combine("Plans", "convert_implicit_plan.sqlplan"), path);
                else
                    File.WriteAllText(path, "SELECT 1;");
                window = new MainWindow();
                window.Show();
                window.OpenFileByExtension(path);
                detached = window.DetachTabToWindow((TabItem)window.MainTabControl.SelectedItem!)!;
                Dispatcher.UIThread.RunJobs();
                detached.WindowState = WindowState.Minimized;

                window.OpenFileByExtension(path);
                Assert.Equal(WindowState.Normal, detached.WindowState);

                if (isPlan)
                {
                    foreach (var bad in new[] { "not xml", "<a />" })
                    {
                        File.WriteAllText(path, bad);
                        window.OpenFileByExtension(path);
                        Dispatcher.UIThread.RunJobs();
                        Assert.Empty(window.OwnedWindows);
                        Assert.Single(detached.OwnedWindows).Close();
                        Dispatcher.UIThread.RunJobs();
                    }
                }
            }
            finally
            {
                foreach (var message in (window?.OwnedWindows ?? []).Concat(detached?.OwnedWindows ?? []).ToList())
                    message.Close();
                detached?.Close();
                window?.Close();
                Dispatcher.UIThread.RunJobs();
                File.Delete(path);
            }
        });
    }

    /// <summary>#1056: a plan in a window of its own is reloaded there, with no second copy.</summary>
    [Fact]
    public void ADetachedPlanReopenedAfterItChangedIsReloadedInItsOwnWindow()
    {
        HeadlessUi.Run(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sqlplan");
            MainWindow? window = null;
            Window? detached = null;
            try
            {
                File.Copy(Path.Combine("Plans", "convert_implicit_plan.sqlplan"), path);
                window = new MainWindow();
                window.Show();
                window.LoadPlanFile(path);
                var tab = (TabItem)window.MainTabControl.SelectedItem!;
                var viewer = ((DockPanel)tab.Content!).Children.OfType<PlanViewerControl>().Single();
                detached = window.DetachTabToWindow(tab)!;
                Dispatcher.UIThread.RunJobs();
                detached.WindowState = WindowState.Minimized;
                var tabs = window.MainTabControl.Items.Count;
                var loaded = viewer.CurrentPlan;

                window.LoadPlanFile(path);
                Assert.Equal(tabs, window.MainTabControl.Items.Count);
                Assert.Same(loaded, viewer.CurrentPlan);
                Assert.Equal(WindowState.Normal, detached.WindowState);

                File.Copy(Path.Combine("Plans", "eager_table_spool_plan.sqlplan"), path, overwrite: true);
                var activated = false;
                detached.Activated += (_, _) => activated = true;
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                activated = false;
                window.LoadPlanFile(path);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(tabs, window.MainTabControl.Items.Count);
                Assert.NotSame(loaded, viewer.CurrentPlan);
                Assert.True(activated, "the plan's window was not brought forward");
            }
            finally
            {
                detached?.Close();
                window?.Close();
                Dispatcher.UIThread.RunJobs();
                File.Delete(path);
            }
        });
    }

    /// <summary>A shown window with one query file open, put away again however the test ends.</summary>
    private static void WithQuery(string text, Action<MainWindow, TabItem, QuerySessionControl, string> body)
    {
        HeadlessUi.Run(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
            MainWindow? window = null;
            QuerySessionControl? session = null;
            try
            {
                File.WriteAllText(path, text);
                window = new MainWindow();
                window.Show(); // the question's ShowDialog needs a visible owner
                window.LoadSqlFile(path);
                var tab = QueryTabs(window).Last();
                session = (QuerySessionControl)tab.Content!;

                body(window, tab, session, path);
            }
            finally
            {
                if (window != null)
                {
                    foreach (var prompt in window.OwnedWindows.ToList())
                        prompt.Close();
                    session?.MarkClean();
                    Dispatcher.UIThread.RunJobs();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }

                File.Delete(path);
            }
        });
    }

    private static string? TextOf(TextBlock block) =>
        block.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Run>().Select(run => run.Text))
            : block.Text;

    private static System.Collections.Generic.IEnumerable<TabItem> QueryTabs(MainWindow window) =>
        window.MainTabControl.Items.OfType<TabItem>().Where(t => t.Content is QuerySessionControl);

    private static bool Result(Task<bool> task)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.True(task.IsCompleted, "a question is still open");
        return task.GetAwaiter().GetResult();
    }

    /// <summary>Clicks a button of the one open question: content panel, button row, caption.</summary>
    private static void Answer(MainWindow window, string caption)
    {
        Dispatcher.UIThread.RunJobs();
        var prompt = Assert.Single(window.OwnedWindows);
        ((StackPanel)prompt.Content!).Children.OfType<StackPanel>().Single()
            .Children.OfType<Button>().Single(b => (string?)b.Content == caption)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
}
