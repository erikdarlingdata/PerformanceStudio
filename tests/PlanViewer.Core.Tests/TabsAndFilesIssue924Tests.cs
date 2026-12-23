using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #924: a renamed tab keeps its name at the next start, Recent Plans shortens a long folder in
/// the middle, the save and format error boxes have an OK button, UTF-16 files with no byte order
/// mark open as text, and the tab strip's scrollbar has a row of its own.
///
/// <para>Shares the settings collection because the secondary-instance test sets a process-wide
/// flag that changes what every settings save writes.</para>
/// </summary>
[Collection("SettingsFileStore serial")]
public class TabsAndFilesIssue924Tests
{
    // Another class's leftover scratch buffer would come back as a tab in a window built here.
    public TabsAndFilesIssue924Tests() => HeadlessUi.Run(ScratchBufferPersistenceTests.ResetScratchState);

    private const string ModifiedGlyph = "\u25CF";
    private const string Separator = "  \u2014  ";

    /// <summary>An entry's two texts in one string, to count and compare them.</summary>
    private static string Whole(MainWindow.RecentPlanText text) => text.Name + Separator + text.Folder;

    // ── 1. Renamed tabs ───────────────────────────────────────────────────

    [Fact]
    public void RenamedQueryAndFileTabsGetTheirNamesBackAtTheNextStart()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1 AS renamed_file;");
            MainWindow? window = null;
            MainWindow? next = null;
            try
            {
                Forget();
                window = new MainWindow();
                window.LoadSqlFile(path);
                var scratch = NewQuery(window, "SELECT 2 AS renamed_scratch;");

                Rename(FileTab(window, path), "Nightly load");
                Rename(TabOf(window, scratch), "Scratch pad");
                window.FlushPendingScratchPersistForTests();

                Assert.Equal(["Nightly load", "Scratch pad"], PersistedNames().Order());
                // The list stays a list of strings, which an older build reads.
                Assert.Contains(path, PersistedOpenTabs());

                AppSettingsService.Invalidate();
                next = new MainWindow();

                Assert.Equal("Nightly load", Label(FileTab(next, path)));
                var restored = TabWithText(next, "SELECT 2 AS renamed_scratch;");
                Assert.Equal("Scratch pad", Label(restored));
                // The unsaved marker is on the close button and survives the restored name.
                Assert.Equal(ModifiedGlyph, CloseButton(restored).Content);

                // And the start after that.
                next.FlushPendingScratchPersistForTests();
                Assert.Equal(["Nightly load", "Scratch pad"], PersistedNames().Order());
            }
            finally
            {
                PutAwayMain(window);
                PutAwayMain(next);
                Forget();
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void ARenameAloneIsWrittenAndClosingTheTabTakesTheNameOut()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1 AS rename_only;");
            MainWindow? window = null;
            try
            {
                Forget();
                window = new MainWindow();
                window.LoadSqlFile(path);
                window.FlushPendingSessionPersistForTests();
                Assert.Empty(PersistedNames());

                Rename(FileTab(window, path), "Only the name changed");
                window.FlushPendingSessionPersistForTests();
                Assert.Equal(["Only the name changed"], PersistedNames());

                CloseButton(FileTab(window, path)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                window.FlushPendingSessionPersistForTests();
                Assert.Empty(PersistedNames());
            }
            finally
            {
                PutAwayMain(window);
                Forget();
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void ARenamedQuerySavedToAFileTakesTheFileNameAndLosesTheOldName()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("-- replaced by the save");
            MainWindow? window = null;
            try
            {
                Forget();
                window = new MainWindow();
                var session = NewQuery(window, "SELECT 3 AS saved_later;");
                Rename(TabOf(window, session), "Before the save");
                window.FlushPendingScratchPersistForTests();
                Assert.Equal(["Before the save"], PersistedNames());

                Assert.True(window.SaveQueryToPath(TabOf(window, session), session, path));
                window.FlushPendingSessionPersistForTests();

                Assert.Equal(Path.GetFileName(path), Label(TabOf(window, session)));
                Assert.Empty(PersistedNames());
            }
            finally
            {
                PutAwayMain(window);
                Forget();
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void ARenamedFileTabKeepsItsNameWhenSavedToTheSameFileAndLosesItToAnother()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1 AS saved_in_place;");
            var other = TempSql("-- replaced by the save");
            MainWindow? window = null;
            try
            {
                Forget();
                window = new MainWindow();
                window.LoadSqlFile(path);
                var tab = FileTab(window, path);
                var session = (QuerySessionControl)tab.Content!;
                Rename(tab, "Nightly load");

                Assert.True(window.SaveQueryToPath(tab, session, path));
                window.FlushPendingSessionPersistForTests();
                Assert.Equal("Nightly load", Label(tab));
                Assert.Equal(["Nightly load"], PersistedNames());

                Assert.True(window.SaveQueryToPath(tab, session, other));
                window.FlushPendingSessionPersistForTests();
                Assert.Equal(Path.GetFileName(other), Label(tab));
                Assert.Empty(PersistedNames());
            }
            finally
            {
                PutAwayMain(window);
                Forget();
                File.Delete(path);
                File.Delete(other);
            }
        });
    }

    [Fact]
    public void ARenamedQueryKeepsItsNameThroughDetachAndRedock()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1 AS detached_name;");
            Window? detached = null;
            MainWindow? window = null;
            try
            {
                Forget();
                window = new MainWindow();
                window.LoadSqlFile(path);
                Rename(FileTab(window, path), "Floating");

                detached = window.DetachTabToWindow(FileTab(window, path))!;
                window.FlushPendingSessionPersistForTests();
                Assert.Equal(["Floating"], PersistedNames());

                Redock(detached);
                window.FlushPendingSessionPersistForTests();

                Assert.Equal("Floating", Label(FileTab(window, path)));
                Assert.Equal(["Floating"], PersistedNames());
            }
            finally
            {
                PutAwayMain(window);
                PutAwayDetached(detached);
                Forget();
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void AQuerySavedWhileDetachedRedocksUnderItsFileName()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("-- replaced by the save");
            Window? detached = null;
            MainWindow? window = null;
            try
            {
                Forget();
                window = new MainWindow();
                var session = NewQuery(window, "SELECT 4 AS saved_detached;");
                Rename(TabOf(window, session), "Old name");
                detached = window.DetachTabToWindow(TabOf(window, session))!;

                Assert.True(window.SaveQueryToPath(null, session, path));
                Redock(detached);
                window.FlushPendingSessionPersistForTests();

                Assert.Equal(Path.GetFileName(path), Label(TabOf(window, session)));
                Assert.Empty(PersistedNames());
            }
            finally
            {
                PutAwayMain(window);
                PutAwayDetached(detached);
                Forget();
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void ASecondaryInstanceKeepsTheNamesOnDisk()
    {
        var file = AppSettingsService.SettingsFilePath;
        try
        {
            AppSettingsService.Invalidate();
            File.WriteAllText(file,
                """{"open_tabs":["C:\\owner.sql"],"open_tab_names":{"C:\\owner.sql":"Owner name"}}""");

            SingleInstance.IsSecondaryInstance = true;
            AppSettingsService.Save(new AppSettings());

            Assert.Equal(["Owner name"], PersistedNames());
        }
        finally
        {
            SingleInstance.IsSecondaryInstance = false;
            File.Delete(file);
            AppSettingsService.Invalidate();
        }
    }

    [Fact]
    public void SavingTheSettingsWindowKeepsANameGivenWhileItWasOpen()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1 AS settings_open;");
            MainWindow? window = null;
            try
            {
                Forget();
                window = new MainWindow();
                window.LoadSqlFile(path);
                window.FlushPendingSessionPersistForTests();

                var settings = new SettingsWindow(AppSettingsService.Load());
                settings.Show();
                Dispatcher.UIThread.RunJobs();

                Rename(FileTab(window, path), "Named behind the dialog");
                window.FlushPendingSessionPersistForTests();

                settings.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(["Named behind the dialog"], PersistedNames());
            }
            finally
            {
                PutAwayMain(window);
                Forget();
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void ARenamedPlanFileTabGetsItsNameBackAtTheNextStart()
    {
        HeadlessUi.Run(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sqlplan");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"), path);
            MainWindow? window = null;
            MainWindow? next = null;
            try
            {
                Forget();
                window = new MainWindow();
                window.LoadPlanFile(path);
                Rename((TabItem)window.MainTabControl.SelectedItem!, "The slow one");
                window.FlushPendingSessionPersistForTests();
                Assert.Equal(["The slow one"], PersistedNames());

                AppSettingsService.Invalidate();
                next = new MainWindow();

                Assert.Equal("The slow one", Label((TabItem)next.MainTabControl.SelectedItem!));
                Assert.Contains(path, next.CollectOpenTabEntries());
            }
            finally
            {
                PutAwayMain(window);
                PutAwayMain(next);
                Forget();
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void AnEmptyQueryTabNamedBeforeItHasTextKeepsTheName()
    {
        HeadlessUi.Run(() =>
        {
            MainWindow? window = null;
            MainWindow? next = null;
            try
            {
                Forget();
                window = new MainWindow();
                var session = NewQuery(window, "");
                Rename(TabOf(window, session), "Named while empty");
                window.FlushPendingScratchPersistForTests();
                Assert.Null(session.ScratchBufferId);
                Assert.Empty(PersistedNames());

                session.QueryEditor.Text = "SELECT 5 AS typed_after_the_name;";
                window.FlushPendingScratchPersistForTests();
                Assert.Equal(["Named while empty"], PersistedNames());

                AppSettingsService.Invalidate();
                next = new MainWindow();

                Assert.Equal("Named while empty", Label(TabWithText(next, "SELECT 5 AS typed_after_the_name;")));
            }
            finally
            {
                PutAwayMain(window);
                PutAwayMain(next);
                Forget();
            }
        });
    }

    // ── 2. Recent Plans ───────────────────────────────────────────────────

    [Fact]
    public void RecentPlansShowTheLastFoldersAndWholePathsInTooltips()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        string Recent(params string[] parts) => Path.Combine([root, .. parts]);

        // Two that differ only above an identical tail, one with underscores, and one very long folder name.
        var clientA = Recent("Users", "someone", "Documents", "clientA", "p", "s", "q.xml");
        var clientB = Recent("Users", "someone", "Documents", "clientB", "p", "s", "q.xml");
        var underscores = Recent("Users", "someone", "Documents", "Projects", "a_b_c", "q.xml");
        var longName = Recent("Users", new string('n', 120), "q.xml");
        var paths = new[] { clientA, clientB, underscores, longName };

        HeadlessUi.Run(() =>
        {
            MainWindow? window = null;
            try
            {
                Forget();
                var settings = AppSettingsService.Load();
                settings.RecentPlans.Clear();
                settings.RecentPlans.AddRange(paths);
                AppSettingsService.Save(settings);

                window = new MainWindow { Width = 1280, Height = 800, WindowState = WindowState.Normal };
                window.Show();

                var file = window.GetVisualDescendants().OfType<Menu>().First().Items.OfType<MenuItem>().First();
                file.IsSubMenuOpen = true;
                Dispatcher.UIThread.RunJobs();
                var recent = window.FindControl<MenuItem>("RecentPlansMenu")!;
                recent.IsSubMenuOpen = true;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                var items = recent.Items.OfType<MenuItem>().Where(i => i.Tag is string).ToList();
                Assert.Equal(paths.Length, items.Count);

                var shown = new Dictionary<string, string>();
                foreach (var item in items)
                {
                    var path = (string)item.Tag!;
                    Assert.Equal(path, ToolTip.GetTip(item));

                    // The name and the folder are two texts, with no character joining them.
                    var texts = item.GetVisualDescendants().OfType<TextBlock>().Where(t => !string.IsNullOrEmpty(t.Text)).ToList();
                    Assert.Equal(2, texts.Count);
                    Assert.Equal("q.xml", texts[0].Text);
                    foreach (var text in texts)
                    {
                        // An access-key text block would eat the first underscore.
                        Assert.IsNotType<AccessText>(text);

                        var whole = new TextBlock { Text = text.Text, FontSize = text.FontSize, FontFamily = text.FontFamily };
                        whole.Measure(Size.Infinity);
                        Assert.True(whole.DesiredSize.Width <= text.Bounds.Width + 0.5,
                            $"'{text.Text}' needs {whole.DesiredSize.Width} and got {text.Bounds.Width} (item {item.Bounds.Width})");
                    }

                    Assert.Equal($"q.xml in {Path.GetDirectoryName(path)}", AutomationProperties.GetName(item));
                    shown[path] = texts[0].Text + Separator + texts[1].Text;
                }

                /* The room the shortening counts on: FlyoutThemeMaxWidth less 48 for the item's own
                   padding and columns. A header far too long gets all the room there is. */
                var header = (StackPanel)items[0].Header!;
                var longest = header.Children.OfType<TextBlock>().Last();
                longest.Text += new string('x', 300);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.TryFindResource("FlyoutThemeMaxWidth", out var max));
                Assert.True(header.Bounds.Width >= (double)max! - 48,
                    $"a header gets {header.Bounds.Width} of {max}");

                var sep = Path.DirectorySeparatorChar;
                Assert.StartsWith("q.xml" + Separator + root.TrimEnd(sep), shown[clientA]);
                Assert.Contains("\u2026", shown[clientA]);
                Assert.Contains("clientA", shown[clientA]);
                Assert.Contains("clientB", shown[clientB]);
                Assert.EndsWith($"{sep}s", shown[clientA]);
                Assert.EndsWith($"{sep}a_b_c", shown[underscores]);
                Assert.Contains("\u2026", shown[longName]);
                Assert.Equal(paths.Length, shown.Values.Distinct().Count());
            }
            finally
            {
                if (window != null)
                    ChromeTestCleanup.PutAway(window);
                var settings = AppSettingsService.Load();
                settings.RecentPlans.Clear();
                AppSettingsService.Save(settings);
            }
        });
    }

    [Fact]
    public void ThreePathsThatDifferInOneFolderAtTwoPlacesAllReadDifferently()
    {
        // Two places, with the same text after each, so that a cut showing only one looks alike.
        var filler = new string('a', 40);
        string Recent(char first, char second) => Path.Combine(
            Path.GetPathRoot(Path.GetTempPath())!, "Users", filler + first + filler + second + filler, "q.xml");
        var paths = new[] { Recent('1', '1'), Recent('2', '1'), Recent('1', '2') };

        var texts = MainWindow.RecentPlanTexts(paths, text => Whole(text).Length <= 60)
            .Select(Whole).ToList();

        Assert.Equal(3, texts.Distinct().Count());
        Assert.All(texts, text => Assert.True(text.Length <= 60, text));

        // All three show both places, the second entry too, which differs from the others at one.
        Assert.Equal(["11", "21", "12"], texts.Select(text => new string(text.Where(c => c is '1' or '2').ToArray())));
    }

    [Fact]
    public void AShortenedNameIsNotCutInsideASurrogatePair()
    {
        // Two-unit characters, on both odd and even places. The third pair differs in one of them.
        string Faces(int count) => string.Concat(Enumerable.Repeat("\U0001F600", count));
        var top = Path.GetPathRoot(Path.GetTempPath())!;
        string[][] groups =
        [
            [Path.Combine(top, Faces(60), "q.xml")],
            [Path.Combine(top, "x" + Faces(60), "x" + Faces(40) + ".xml")],
            [Path.Combine(top, "x" + Faces(20) + "\U0001F600" + Faces(20), "q.xml"),
             Path.Combine(top, "x" + Faces(20) + "\U0001F601" + Faces(20), "q.xml")],
        ];

        foreach (var paths in groups)
        {
            for (var room = 30; room <= 70; room++)
            {
                var texts = MainWindow.RecentPlanTexts(paths, text => Whole(text).Length <= room)
                    .Select(Whole).ToList();

                // A lone half of a pair enumerates as U+FFFD.
                Assert.All(texts, text => Assert.DoesNotContain(System.Text.Rune.ReplacementChar, text.EnumerateRunes()));
                Assert.Equal(paths.Length, texts.Distinct().Count());
            }
        }
    }

    [Fact]
    public void AVeryLongFolderNameIsShortenedInAHandfulOfMeasures()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var path = Path.Combine(root, new string('n', 5000), "q.xml");
        var measures = 0;

        var text = Whole(Assert.Single(MainWindow.RecentPlanTexts([path], candidate =>
        {
            measures++;
            return Whole(candidate).Length <= 60;
        })));

        // As long as fits, and found by halving rather than a character at a time.
        Assert.Equal(60, text.Length);
        Assert.InRange(measures, 1, 30);
    }

    // ── 3. Message boxes ──────────────────────────────────────────────────

    [Theory]
    [InlineData(PhysicalKey.Escape)]
    [InlineData(PhysicalKey.Enter)]
    public void TheSaveErrorBoxHasAFocusedOkButtonThatEnterAndEscapePress(PhysicalKey key)
    {
        HeadlessUi.Run(() =>
        {
            var folder = Directory.CreateTempSubdirectory("ps924-save").FullName;
            var window = new MainWindow();
            try
            {
                Forget();
                window.Show();
                var session = NewQuery(window, "");

                // A folder cannot be written as a file.
                Assert.False(window.SaveQueryToPath(TabOf(window, session), session, folder));
                Dispatcher.UIThread.RunJobs();

                AssertOkBoxClosesOn(Assert.Single(window.OwnedWindows), "Error Saving File", key);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
                Directory.Delete(folder);
                File.Delete(folder + ".tmp");
            }
        });
    }

    [Theory]
    [InlineData(PhysicalKey.Escape)]
    [InlineData(PhysicalKey.Enter)]
    public void TheFormatErrorBoxHasAFocusedOkButtonThatEnterAndEscapePress(PhysicalKey key)
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            QuerySessionControl? session = null;
            try
            {
                Forget();
                window.Show();
                session = NewQuery(window, "SELECT FROM WHERE (((;");
                Dispatcher.UIThread.RunJobs();

                _ = session.FormatErrorBox([new ParseError(0, 0, 1, 8, "Incorrect syntax near FROM.")])
                    .ShowDialog(window);
                Dispatcher.UIThread.RunJobs();

                AssertOkBoxClosesOn(Assert.Single(window.OwnedWindows), "SQL Format Error", key);
            }
            finally
            {
                if (session != null)
                    session.QueryEditor.Text = "";
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    /// <summary>
    /// A bad plan file from a second launch or from Finder. The main window used to come forward after
    /// the message, so Enter went to the editor behind it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AMessageAboutAFileFromOutsideStaysInFront(bool secondLaunch)
    {
        HeadlessUi.Run(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sqlplan");
            File.WriteAllText(path, "<Nonsense><Inner/></Nonsense>");
            var window = new MainWindow();
            try
            {
                Forget();
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var inFront = new List<Window>();
                window.Activated += (_, _) => inFront.Add(window);
                if (secondLaunch)
                    window.DispatchPipeMessage(SingleInstance.PipeMessage.OpenFile, path);
                else
                    window.OpenFiles([path]);
                var box = Assert.Single(window.OwnedWindows);
                box.Activated += (_, _) => inFront.Add(box);
                Dispatcher.UIThread.RunJobs();

                Assert.Contains(window, inFront);
                Assert.Same(box, inFront.LastOrDefault());
                AssertOkBoxClosesOn(box, "Performance Studio", PhysicalKey.Enter);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
                File.Delete(path);
            }
        });
    }

    /* A script refused for its size has no parse error, and its first line says nothing */
    [Fact]
    public void TheFormatErrorBoxSaysWhatToDoAboutAScriptThatIsTooLong()
    {
        const string message = SqlFormattingService.TooLongMessage;
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                Forget();
                window.Show();
                var session = NewQuery(window, "");

                string[] Texts(params ParseError[] errors) => ((Control)session.FormatErrorBox(errors).Content!)
                    .GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();

                var one = Texts(new ParseError(0, 0, 1, 1, message));
                Assert.Contains("Could not format", one);
                Assert.Contains(message, one);
                var batches = Texts(new ParseError(0, 0, 1, 8, "bad"), new ParseError(0, 9, 40, 1, message));
                Assert.Contains("Could not format: 1 parse error", batches);
                Assert.Contains($"Line 1: bad\nFrom line 40: {message}", batches);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    /* The status line counts what the box counts: a refusal for size is not an error */
    [Theory]
    [InlineData("", "Format failed")]
    [InlineData("select from\nGO\n", "Format failed: 1 error")]
    public void TheStatusAfterAFormatRefusalCountsOnlyParseErrors(string batchBefore, string expected)
    {
        var tooLong = "select *\n" + string.Concat(Enumerable.Repeat(new string(' ', 99) + "\n", 10_000)) + "from dbo.t";
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            QuerySessionControl? session = null;
            try
            {
                Forget();
                window.Show();
                session = NewQuery(window, batchBefore + tooLong);
                Dispatcher.UIThread.RunJobs();

                session.FindControl<Button>("FormatButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var waited = System.Diagnostics.Stopwatch.StartNew();
                while (window.OwnedWindows.Count == 0)
                {
                    Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "no format error box opened");
                    Dispatcher.UIThread.RunJobs();
                    System.Threading.Thread.Yield();
                }

                Assert.Single(window.OwnedWindows).Close();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(expected, session.FindControl<TextBlock>("StatusText")!.Text);
            }
            finally
            {
                if (session != null)
                    session.QueryEditor.Text = "";
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    private static void AssertOkBoxClosesOn(Window box, string title, PhysicalKey key)
    {
        Assert.Equal(title, box.Title);
        box.UpdateLayout();
        var ok = box.GetVisualDescendants().OfType<Button>().Single(b => (b.Content as string) == "OK");
        Assert.True(ok.IsFocused, "OK should have the focus");
        Assert.True(ok.Bounds.Height > 0 && box.IsVisible);

        box.KeyPressQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        Assert.False(box.IsVisible, $"{key} should close the box");
    }

    // ── 4. UTF-16 with no byte order mark ─────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnmarkedUtf16PlanOpens(bool bigEndian)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sqlplan");
        var xml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"));
        File.WriteAllBytes(path, new UnicodeEncoding(bigEndian, byteOrderMark: false).GetBytes(xml));
        try
        {
            Assert.Equal(xml, PlanXml.ReadFile(path));
            Assert.Equal(xml, PlanXml.ReadFileAsync(path).GetAwaiter().GetResult());
            using (var stream = File.OpenRead(path))
                Assert.Equal(xml, PlanXml.ReadStreamAsync(stream).GetAwaiter().GetResult());

            HeadlessUi.Run(() =>
            {
                MainWindow? window = null;
                try
                {
                    Forget();
                    window = new MainWindow();
                    window.LoadPlanFile(path);

                    Assert.Contains(path, window.CollectOpenTabEntries());
                }
                finally
                {
                    PutAwayMain(window);
                    Forget();
                }
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnmarkedUtf16QueryOpensAsTextAndSavesAsItCame(bool bigEndian)
    {
        const string sql = "-- caf\u00e9\r\nSELECT 1 AS unmarked;\r\n";
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: false);
        var bytes = encoding.GetBytes(sql);
        var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
        File.WriteAllBytes(path, bytes);
        try
        {
            // The command line reads a .sql file by the same rules.
            Assert.Equal(sql, SqlFileText.Decode(bytes, 1252).Text);

            HeadlessUi.Run(() =>
            {
                MainWindow? window = null;
                try
                {
                    Forget();
                    window = new MainWindow();
                    window.LoadSqlFile(path);
                    var session = (QuerySessionControl)FileTab(window, path).Content!;

                    Assert.Equal(sql, session.QueryEditor.Text);
                    Assert.False(session.IsDirty);

                    session.QueryEditor.Text = sql + "SELECT 2;\r\n";
                    Assert.True(window.SaveQueryToPath(FileTab(window, path), session, path));

                    Assert.Equal(encoding.GetBytes(sql + "SELECT 2;\r\n"), File.ReadAllBytes(path));
                }
                finally
                {
                    PutAwayMain(window);
                    Forget();
                }
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, 200)]
    [InlineData(true, 200)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    public void ACutOffUtf16CopyReadsTheSameAsAQueryAndAsAPlan(bool bigEndian, int more)
    {
        var sql = "SELECT 1 AS cut_off; --" + new string('x', more);
        byte[] bytes = [.. new UnicodeEncoding(bigEndian, byteOrderMark: false).GetBytes(sql), 0x41];
        var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
        File.WriteAllBytes(path, bytes);
        try
        {
            var asQuery = SqlFileText.Decode(bytes, 1252).Text;

            Assert.Equal(sql, asQuery);
            Assert.Equal(PlanXml.ReadFile(path), asQuery);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TheOddLastByteOfAUtf16FileIsLeftOut(bool bigEndian, bool marked)
    {
        const string plan = "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" />";
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: marked);
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(plan), 0x41];
        var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
        File.WriteAllBytes(path, bytes);
        try
        {
            Assert.Equal(plan, SqlFileText.Decode(bytes, 1252).Text);
            Assert.Equal(plan, MainWindow.ReadSqlText(path, out _));
            Assert.Equal(plan, PlanXml.ReadFile(path));
            Assert.Equal(plan, await PlanXml.ReadFileAsync(path, TestContext.Current.CancellationToken));
            using var stream = new MemoryStream(bytes);
            Assert.Equal(plan, await PlanXml.ReadStreamAsync(stream, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A U+FFFD the text holds is not the odd last byte, also when a read stops right after it. Here every
    /// read is short, as a share or a pipe can answer (#1005).
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AReplacementCharacterBeforeAShortReadIsNotTheOddByte(bool bigEndian, bool marked)
    {
        // The first 256 bytes are ASCII, which is what says an unmarked file is UTF-16.
        var text = "<a b=\"" + new string('x', 200) + "\">\uFFFD x\uFFFD\uFFFDy</a>\uFFFD";
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: marked);
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(text), 0x41];
        using var input = new MemoryStream(bytes);
        using var through = new TwoBytesAtATime(bytes);
        using var reader = PlanXml.PlanReader(input, through);

        Assert.Equal(text, reader.ReadToEnd());
    }

    private sealed class TwoBytesAtATime(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 2));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 2)]);
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x41 })]
    [InlineData(new byte[] { 0x41, 0x42, 0x43, 0x44 })]
    [InlineData(new byte[] { 0x41, 0x00, 0x00, 0x00 })]
    public void BytesThatAreNotUtf16TextAreReadAsBefore(byte[] bytes)
    {
        Assert.Equal(Encoding.UTF8.GetString(bytes), SqlFileText.Decode(bytes, 1252).Text);
    }

    // ── 5. The tab strip ──────────────────────────────────────────────────

    [Fact]
    public void TheTabStripMakesRoomForItsScrollbarOnlyWhenThereIsOne()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow { Width = 1280, Height = 800, WindowState = WindowState.Normal };
            try
            {
                Forget();
                window.Show();
                window.UpdateLayout();

                var strip = window.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "TabStripScroll");
                var tabs = window.FindControl<TabControl>("MainTabControl")!;
                // Few tabs: no more height than the headers take.
                var headers = strip.GetVisualDescendants().OfType<ItemsPresenter>().First();
                Assert.Equal(headers.DesiredSize.Height, strip.Bounds.Height);

                while (tabs.Items.Count < 16)
                    window.NewQuery_Click(window, new RoutedEventArgs());
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                Assert.True(strip.Extent.Width > strip.Viewport.Width, "16 tabs should overflow the strip");

                var bar = strip.GetVisualDescendants().OfType<ScrollBar>()
                    .Single(b => b.Name == "PART_HorizontalScrollBar");
                var selected = (TabItem)tabs.SelectedItem!;
                var barTop = bar.TranslatePoint(default, window)!.Value.Y;
                var tabBottom = selected.TranslatePoint(new Point(0, selected.Bounds.Height), window)!.Value.Y;

                Assert.True(bar.IsEffectivelyVisible);
                Assert.True(tabBottom <= barTop + 0.5, $"the tab ends at {tabBottom} and the scrollbar starts at {barTop}");
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    /// <summary>Empties the saved session, so a window restores nothing from another test.</summary>
    private static void Forget()
    {
        var settings = AppSettingsService.Load();
        settings.OpenTabs.Clear();
        settings.OpenTabNames.Clear();
        AppSettingsService.Save(settings);
    }

    /// <summary>
    /// Closes a window and what it owns. Text nobody saved is emptied first, or the close would
    /// stop to ask about it.
    /// </summary>
    private static void PutAwayMain(MainWindow? window)
    {
        if (window == null)
            return;

        foreach (var tab in window.MainTabControl.Items.OfType<TabItem>().ToList())
        {
            if (tab.Content is QuerySessionControl { IsDirty: true } session)
                session.QueryEditor.Text = "";
        }

        ChromeTestCleanup.PutAway(window);
    }

    private static QuerySessionControl NewQuery(MainWindow window, string text)
    {
        window.NewQuery_Click(window, new RoutedEventArgs());
        var session = window.MainTabControl.Items.OfType<TabItem>()
            .Select(t => t.Content).OfType<QuerySessionControl>().Last();
        session.QueryEditor.Text = text;
        return session;
    }

    private static TabItem TabOf(MainWindow window, QuerySessionControl session) =>
        window.MainTabControl.Items.OfType<TabItem>().Single(t => ReferenceEquals(t.Content, session));

    private static TabItem FileTab(MainWindow window, string path) =>
        window.MainTabControl.Items.OfType<TabItem>()
            .Single(t => (t.Content as QuerySessionControl)?.SourceFilePath == path);

    private static TabItem TabWithText(MainWindow window, string text) =>
        window.MainTabControl.Items.OfType<TabItem>()
            .Single(t => (t.Content as QuerySessionControl)?.QueryEditor.Text == text);

    private static string? Label(TabItem tab) =>
        ((StackPanel)tab.Header!).Children.OfType<TextBlock>().First().Text;

    private static Button CloseButton(TabItem tab) =>
        ((StackPanel)tab.Header!).Children.OfType<Button>().First();

    /// <summary>Renames a tab the way a user does: the menu item, the new text, Enter.</summary>
    private static void Rename(TabItem tab, string name)
    {
        var header = (StackPanel)tab.Header!;
        header.ContextMenu!.Items.OfType<MenuItem>()
            .Single(i => (i.Header as string) == "Rename Tab")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        var box = header.Children.OfType<TextBox>().Single();
        box.Text = name;
        box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
    }

    private static void Redock(Window detached)
    {
        ((DockPanel)detached.Content!).Children.OfType<StackPanel>().Single()
            .Children.OfType<Button>().Single()
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void PutAwayDetached(Window? detached)
    {
        if (detached?.IsVisible == true)
        {
            detached.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static JsonElement PersistedSettings()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(AppSettingsService.SettingsFilePath));
        return document.RootElement.Clone();
    }

    private static List<string> PersistedOpenTabs() =>
        PersistedSettings().TryGetProperty("open_tabs", out var tabs)
            ? tabs.EnumerateArray().Select(e => e.GetString()!).ToList()
            : [];

    private static List<string> PersistedNames() =>
        PersistedSettings().TryGetProperty("open_tab_names", out var names)
            ? names.EnumerateObject().Select(p => p.Value.GetString()!).ToList()
            : [];

    private static string TempSql(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
        File.WriteAllText(path, text);
        return path;
    }
}
