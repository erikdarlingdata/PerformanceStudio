using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Controls;
using PlanViewer.App;
using PlanViewer.App.Controls;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #458: a user asked for File > Open Query, not knowing the app already opened .sql files —
/// the menu item was labelled "Open .sqlplan..." and said nothing about queries. The feature
/// that shipped is the pair of menu items, and what has to keep working underneath is that a
/// .sql file lands in a query session and can be written back out again.
///
/// These drive LoadSqlFile and SaveQueryToPath rather than the Click handlers, because the
/// handlers exist to raise a file picker and a picker cannot be answered headlessly. The
/// picker chooses a path; everything after that choice is what these cover.
/// </summary>
public class OpenSaveQueryTests
{
    [Fact]
    public void OpeningASqlFileFillsAQuerySessionAndRemembersWhereItCameFrom()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1 AS opened;");
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(path);

                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;

                Assert.Equal("SELECT 1 AS opened;", session.QueryEditor.Text);
                Assert.Equal(path, session.SourceFilePath);
                Assert.Equal(Path.GetFileName(path), TabLabel(tab));
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void SavingWritesTheEditorTextAndRetitlesTheTab()
    {
        HeadlessUi.Run(() =>
        {
            var opened = TempSql("SELECT 1;");
            var savedAs = Path.Combine(Path.GetTempPath(), $"renamed_{Path.GetFileName(opened)}");
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(opened);

                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;
                session.QueryEditor.Text = "SELECT 2 AS edited;";

                Assert.True(window.SaveQueryToPath(tab, session, savedAs));

                Assert.Equal("SELECT 2 AS edited;", File.ReadAllText(savedAs));
                /* Save-as retargets the session: a second save has to land on the new file,
                   not silently keep overwriting the one it was opened from. */
                Assert.Equal(savedAs, session.SourceFilePath);
                Assert.Equal(Path.GetFileName(savedAs), TabLabel(tab));
                Assert.Equal("SELECT 1;", File.ReadAllText(opened));
            }
            finally
            {
                File.Delete(opened);
                if (File.Exists(savedAs))
                    File.Delete(savedAs);
            }
        });
    }

    [Fact]
    public void ANewQuerySessionHasNoFileUntilItIsSaved()
    {
        HeadlessUi.Run(() =>
        {
            var savedAs = Path.Combine(Path.GetTempPath(), $"fresh_{Path.GetRandomFileName()}.sql");
            try
            {
                var window = new MainWindow();
                window.NewQuery_Click(window, new Avalonia.Interactivity.RoutedEventArgs());

                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;

                /* Nothing to default the Save picker to, which is why it suggests Query.sql. */
                Assert.Null(session.SourceFilePath);

                session.QueryEditor.Text = "SELECT 3;";
                Assert.True(window.SaveQueryToPath(tab, session, savedAs));
                Assert.Equal(savedAs, session.SourceFilePath);
            }
            finally
            {
                if (File.Exists(savedAs))
                    File.Delete(savedAs);
            }
        });
    }

    [Fact]
    public void SavingInPlaceRoundTripsAndLeavesNoStagingFileBehind()
    {
        HeadlessUi.Run(() =>
        {
            var opened = TempSql("SELECT 1;");
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(opened);

                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;
                session.QueryEditor.Text = "SELECT 2 AS edited;";

                /* Save-in-place — same path in, same path out — is the route the unsaved-
                   changes prompt takes for a file-backed tab, and the one where a botched
                   write costs the user their only copy. A file of the user's own named
                   <query>.tmp beside it is not part of the save (#1047). */
                File.WriteAllText(opened + ".tmp", "my backup");
                Assert.True(window.SaveQueryToPath(tab, session, opened));

                Assert.Equal("SELECT 2 AS edited;", File.ReadAllText(opened));
                Assert.False(session.IsDirty);
                Assert.Equal(opened, session.SourceFilePath);
                Assert.Equal("my backup", File.ReadAllText(opened + ".tmp"));
            }
            finally
            {
                File.Delete(opened + ".tmp");
                File.Delete(opened);
            }
        });
    }

    [Fact]
    public void ASaveThatFailsLeavesTheOriginalFileAlone()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.UserName == "root", "root can write any file");

        HeadlessUi.Run(() =>
        {
            // The file can be written in each case, so a write in place would go through.
            var folder = Directory.CreateTempSubdirectory("failedsavetest-").FullName;
            var opened = Path.Combine(folder, "query.sql");
            File.WriteAllText(opened, "SELECT 1;");
            FileStream? reader = null;
            if (OperatingSystem.IsWindows())
                reader = new FileStream(opened, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); // no Delete
            else
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(opened);

                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;
                session.QueryEditor.Text = "SELECT 2 AS edited;";

                Assert.False(window.SaveQueryToPath(tab, session, opened));

                Assert.Equal("SELECT 1;", File.ReadAllText(opened));
                Assert.True(session.IsDirty, "a save that threw has not saved anything");
            }
            finally
            {
                reader?.Dispose();
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Directory.Delete(folder, recursive: true);
            }
        });
    }

    /// <summary>
    /// A UTF-16 file with no mark stays without one only while the next open still knows it for
    /// UTF-16 (#1047). Later saves keep the mark.
    /// </summary>
    [Theory]
    [InlineData(false, "-- \u6f22\r\nSELECT 1;", true)]
    [InlineData(true, "-- \u6f22\r\nSELECT 1;", true)]
    [InlineData(false, "\u4100\u4200", true)]
    [InlineData(false, "-- caf\u00e9\r\nSELECT 1;", false)]
    [InlineData(true, "-- caf\u00e9\r\nSELECT 1;", false)]
    public void AnUnmarkedUtf16FileGetsAMarkWhenItsTextNeedsOne(bool bigEndian, string edited, bool marked)
    {
        HeadlessUi.Run(() =>
        {
            var opened = TempSqlBytes(new UnicodeEncoding(bigEndian, byteOrderMark: false).GetBytes("SELECT 1;"));
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(opened);
                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;
                session.QueryEditor.Text = edited;

                for (var save = 0; save < 2; save++)
                {
                    Assert.True(window.SaveQueryToPath(tab, session, opened));

                    var expected = new UnicodeEncoding(bigEndian, byteOrderMark: marked);
                    Assert.Equal(Concat(expected.GetPreamble(), expected.GetBytes(edited)), File.ReadAllBytes(opened));
                    Assert.Equal(edited, MainWindow.ReadSqlText(opened, out _));
                }
            }
            finally
            {
                File.Delete(opened);
            }
        });
    }

    [Fact]
    public void AFailedSaveLeavesTheSessionPointingAtItsOriginalFile()
    {
        HeadlessUi.Run(() =>
        {
            var opened = TempSql("SELECT 1;");
            /* A directory that does not exist: File.WriteAllText throws, and the session must not
               come away believing it now lives somewhere it was never written. */
            var unwritable = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "nope.sql");
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(opened);

                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;

                Assert.False(window.SaveQueryToPath(tab, session, unwritable));
                Assert.Equal(opened, session.SourceFilePath);
                Assert.Equal(Path.GetFileName(opened), TabLabel(tab));
            }
            finally
            {
                File.Delete(opened);
            }
        });
    }

    /// <summary>
    /// The cold-start argv route, exactly as the constructor takes it. This was the one path
    /// still hard-wired to LoadPlanFile — the pipe from a second instance, drag-and-drop, and
    /// session restore all routed by extension — so "PerformanceStudio.exe query.sql" (a shell
    /// open, a double-clicked association) greeted the user with "The XML is not valid" where
    /// their query should have been.
    /// </summary>
    [Fact]
    public void ACommandLineSqlFileLandsInAQuerySessionNotThePlanLoader()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1 AS from_argv;");
            try
            {
                var window = new MainWindow();
                var queryTabsBefore = QueryTabs(window).Count();

                window.OpenFromStartupArgs(new[] { "PerformanceStudio.exe", path });

                Assert.Equal(queryTabsBefore + 1, QueryTabs(window).Count());

                var session = (QuerySessionControl)QueryTabs(window).Last().Content!;
                Assert.Equal("SELECT 1 AS from_argv;", session.QueryEditor.Text);
                Assert.Equal(path, session.SourceFilePath);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    /// <summary>
    /// The route the constructor was hard-wired for still works through the extension router:
    /// a plan on the command line is still a plan tab.
    /// </summary>
    [Fact]
    public void ACommandLinePlanFileStillOpensAsAPlan()
    {
        HeadlessUi.Run(() =>
        {
            var planPath = Path.Combine(System.AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan");

            var window = new MainWindow();
            var planTabsBefore = PlanTabs(window).Count();

            window.OpenFromStartupArgs(new[] { "PerformanceStudio.exe", planPath });

            Assert.Equal(planTabsBefore + 1, PlanTabs(window).Count());
        });
    }

    /// <summary>
    /// SSMS writes .sql files as UTF-16 LE with a BOM. Opening one always read correctly —
    /// File.ReadAllText honors the mark — but SaveQueryToPath wrote UTF-8 without one, so the
    /// first save-in-place silently transcoded the user's file: every byte changed, the mark
    /// gone, nothing asked. The encoding captured at open now rides the session to the save.
    /// </summary>
    [Fact]
    public void AUtf16FileIsStillUtf16AfterASaveInPlace()
    {
        HeadlessUi.Run(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
            File.WriteAllText(path, "SELECT 1;", Encoding.Unicode);
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(path);

                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;
                session.QueryEditor.Text = "SELECT 2 AS edited;";

                Assert.True(window.SaveQueryToPath(tab, session, path));

                var bytes = File.ReadAllBytes(path);
                Assert.Equal(new byte[] { 0xFF, 0xFE }, bytes.Take(2).ToArray());
                Assert.Equal("SELECT 2 AS edited;", File.ReadAllText(path));
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    /// <summary>
    /// The preservation must not cut the other way: a BOM-less file stays BOM-less, and a
    /// scratch query saves as the UTF-8-without-BOM every save always wrote. Stamping marks
    /// onto files that never had one would be the same silent-alteration bug in reverse.
    /// </summary>
    [Fact]
    public void BomlessFilesAndScratchQueriesStillSaveWithoutABom()
    {
        HeadlessUi.Run(() =>
        {
            var bomless = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
            File.WriteAllText(bomless, "SELECT 1;", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var scratch = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
            try
            {
                var window = new MainWindow();

                window.LoadSqlFile(bomless);
                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;
                session.QueryEditor.Text = "SELECT 2 AS edited;";
                Assert.True(window.SaveQueryToPath(tab, session, bomless));
                Assert.NotEqual(0xEF, File.ReadAllBytes(bomless)[0]);

                window.NewQuery_Click(window, new Avalonia.Interactivity.RoutedEventArgs());
                var scratchTab = QueryTabs(window).Last();
                var scratchSession = (QuerySessionControl)scratchTab.Content!;
                scratchSession.QueryEditor.Text = "SELECT 3;";
                Assert.True(window.SaveQueryToPath(scratchTab, scratchSession, scratch));
                Assert.NotEqual(0xEF, File.ReadAllBytes(scratch)[0]);
            }
            finally
            {
                File.Delete(bomless);
                if (File.Exists(scratch))
                    File.Delete(scratch);
            }
        });
    }

    /* ---- Encoding round trips: what a save writes is what the file held ---- */

    private static readonly byte[] Cp1252Bytes =
        Concat(Encoding.ASCII.GetBytes("SELECT N'caf"), new byte[] { 0xE9, 0x20, 0x93 },
               Encoding.ASCII.GetBytes("quoted"), new byte[] { 0x94 }, Encoding.ASCII.GetBytes("';"));

    [Fact]
    public void ABomlessWindows1252FileIsWrittenBackByteForByte()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSqlBytes(Cp1252Bytes);
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(path);
                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;

                Assert.DoesNotContain('\uFFFD', session.QueryEditor.Text);
                Assert.NotNull(session.SourceFileEncoding);

                // Unedited text saves back to the exact bytes it arrived as.
                Assert.True(window.SaveQueryToPath(tab, session, path));
                Assert.Equal(Cp1252Bytes, File.ReadAllBytes(path));

                // An ASCII edit changes only the bytes it adds.
                session.QueryEditor.Text += " -- edited";
                Assert.True(window.SaveQueryToPath(tab, session, path));
                Assert.Equal(Concat(Cp1252Bytes, Encoding.ASCII.GetBytes(" -- edited")), File.ReadAllBytes(path));
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void AnAnsiFileGivenACharacterItsCodePageLacksIsSavedAsUtf8WithABomAndSaysSo()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSqlBytes(Cp1252Bytes);
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(path);
                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;

                // U+1F600 is in no ANSI code page.
                session.QueryEditor.Text += " -- \U0001F600";
                var expected = session.QueryEditor.Text;
                Assert.True(window.SaveQueryToPath(tab, session, path));

                var bytes = File.ReadAllBytes(path);
                Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
                Assert.Equal(expected, new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3));

                // The session now holds the file as UTF-8 with a BOM, so the next save keeps it.
                Assert.NotNull(session.SourceFileEncoding);
                Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, session.SourceFileEncoding!.GetPreamble());
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void ABomlessUtf8FileStaysBomlessUtf8()
    {
        HeadlessUi.Run(() =>
        {
            var original = new UTF8Encoding(false).GetBytes("SELECT N'caf\u00E9 \u201Cx\u201D';");
            var path = TempSqlBytes(original);
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(path);
                var tab = QueryTabs(window).Last();
                var session = (QuerySessionControl)tab.Content!;

                Assert.Equal("SELECT N'caf\u00E9 \u201Cx\u201D';", session.QueryEditor.Text);
                Assert.Null(session.SourceFileEncoding);

                Assert.True(window.SaveQueryToPath(tab, session, path));
                Assert.Equal(original, File.ReadAllBytes(path));
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void FilesWithAByteOrderMarkKeepTheirMark()
    {
        HeadlessUi.Run(() =>
        {
            const string text = "SELECT N'caf\u00E9';";
            foreach (var encoding in new Encoding[]
                     {
                         new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode,
                         new UTF32Encoding(false, true),
                     })
            {
                var original = Concat(encoding.GetPreamble(), encoding.GetBytes(text));
                var path = TempSqlBytes(original);
                try
                {
                    var window = new MainWindow();
                    window.LoadSqlFile(path);
                    var tab = QueryTabs(window).Last();
                    var session = (QuerySessionControl)tab.Content!;

                    Assert.Equal(text, session.QueryEditor.Text);
                    Assert.True(window.SaveQueryToPath(tab, session, path));
                    Assert.Equal(original, File.ReadAllBytes(path));
                }
                finally
                {
                    File.Delete(path);
                }
            }
        });
    }

    /* ---- Opening a file that is already open selects it instead of adding a second tab ---- */

    [Fact]
    public void OpeningAQueryFileThatIsAlreadyOpenSelectsItsTabInsteadOfAddingOne()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1;");
            var other = TempSql("SELECT 2;");
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(path);
                var first = QueryTabs(window).Last();
                window.LoadSqlFile(other);
                Assert.NotSame(first, window.MainTabControl.SelectedItem);
                var count = QueryTabs(window).Count();

                window.LoadSqlFile(path);

                Assert.Equal(count, QueryTabs(window).Count());
                Assert.Same(first, window.MainTabControl.SelectedItem);
            }
            finally
            {
                File.Delete(path);
                File.Delete(other);
            }
        });
    }

    [Fact]
    public void TheAlreadyOpenCheckIgnoresCaseOnWindowsAndTakesFullPaths()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1;");
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(path);
                var count = QueryTabs(window).Count();

                // The same file spelled with a "." segment: same full path on every platform.
                var dir = Path.GetDirectoryName(path)!;
                window.LoadSqlFile(Path.Combine(dir, ".", Path.GetFileName(path)));
                Assert.Equal(count, QueryTabs(window).Count());

                if (OperatingSystem.IsWindows())
                {
                    window.LoadSqlFile(path.ToUpperInvariant());
                    Assert.Equal(count, QueryTabs(window).Count());
                }
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void OpeningAQueryFileThatIsOpenInADetachedWindowAddsNoTab()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1;");
            Window? detached = null;
            QuerySessionControl? session = null;
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(path);
                var tab = QueryTabs(window).Last();
                session = (QuerySessionControl)tab.Content!;
                detached = window.DetachTabToWindow(tab)!;
                var count = QueryTabs(window).Count();

                window.LoadSqlFile(path);

                Assert.Equal(count, QueryTabs(window).Count());
                Assert.Single(window.DetachedQuerySessions);
            }
            finally
            {
                if (detached != null)
                {
                    foreach (var prompt in detached.OwnedWindows.ToList())
                        prompt.Close();
                    session?.MarkClean();
                    detached.Close();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                }
                File.Delete(path);
            }
        });
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static string TempSqlBytes(byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string TempSql(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
        File.WriteAllText(path, text);
        return path;
    }

    private static System.Collections.Generic.IEnumerable<TabItem> PlanTabs(MainWindow window) =>
        window.MainTabControl.Items.OfType<TabItem>().Where(t => t.Content is DockPanel);

    private static System.Collections.Generic.IEnumerable<TabItem> QueryTabs(MainWindow window) =>
        window.MainTabControl.Items.OfType<TabItem>().Where(t => t.Content is QuerySessionControl);

    private static string? TabLabel(TabItem tab) =>
        tab.Header is StackPanel header && header.Children.Count > 0 && header.Children[0] is TextBlock text
            ? text.Text
            : null;
}
