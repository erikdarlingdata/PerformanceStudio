using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App;

public partial class MainWindow : Window
{
    internal void NewQuery_Click(object? sender, RoutedEventArgs e)
    {
        _queryCounter++;
        var label = $"Query {_queryCounter}";

        var session = new QuerySessionControl(_credentialService, _connectionStore);
        var tab = CreateTab(label, session);

        MainTabControl.Items.Add(tab);
        MainTabControl.SelectedItem = tab;
        UpdateEmptyOverlay();
    }

    /// <summary>
    /// Internal, like <see cref="NewQuery_Click"/>: the empty state on a fresh query tab offers
    /// this action and calls the menu's own handler rather than growing a second copy of it.
    /// </summary>
    internal async void OpenFile_Click(object? sender, RoutedEventArgs e)
    {
        var storage = StorageProvider;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open File",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("SQL Server Execution Plans")
                {
                    Patterns = new[] { "*.sqlplan" }
                },
                new FilePickerFileType("SQL Scripts")
                {
                    Patterns = new[] { "*.sql" }
                },
                new FilePickerFileType("XML Files")
                {
                    Patterns = new[] { "*.xml" }
                },
                FilePickerFileTypes.All
            }
        });

        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (path != null)
                OpenFileByExtension(path);
        }
    }

    private async void OpenQuery_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Query",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("SQL Scripts")
                {
                    Patterns = new[] { "*.sql" }
                },
                FilePickerFileTypes.All
            }
        });

        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (path != null)
                LoadSqlFile(path);
        }
    }

    private async void SaveQuery_Click(object? sender, RoutedEventArgs e)
    {
        await SaveQueryAsync();
    }

    private async void SaveQueryAs_Click(object? sender, RoutedEventArgs e)
    {
        await SaveQueryAsAsync();
    }

    /// <summary>
    /// Save (Ctrl+S): writes the active query tab to its file, asking first when the file changed
    /// on disk, and asks where when it has no file yet. Silently does nothing when the active tab
    /// is a plan rather than a query - the key is reachable from anywhere and there is nothing to
    /// save.
    /// </summary>
    private async Task SaveQueryAsync()
    {
        if (MainTabControl.SelectedItem is not TabItem { Content: QuerySessionControl session } tab)
            return;

        await SaveQueryAsync(tab, session);
    }

    /// <summary>Save, for a tab or, with no <paramref name="tab"/>, a window of its own.</summary>
    private async Task SaveQueryAsync(TabItem? tab, QuerySessionControl session, IStorageProvider? storage = null)
    {
        if (session.SourceFilePath is { } path)
            await SaveQueryAskingAsync(tab, session, path);
        else
            await SaveQueryAsAsync(tab, session, storage);
    }

    /// <summary>
    /// The keys this window handles for the selected query tab, for a query in a window of its own:
    /// Save, Save As and Close. F5, Ctrl+E and the rest are the session's own and go with it.
    /// </summary>
    private void HandleDetachedQueryKeys(Window window, QuerySessionControl session)
    {
        window.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.S)
                _ = SaveQueryAsync(null, session, window.StorageProvider);
            else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.S)
                _ = SaveQueryAsAsync(null, session, window.StorageProvider);
            else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.W)
                window.Close(); // the close guard asks about unsaved text
            else
                return;

            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>Save As (Ctrl+Shift+S): asks where, whether or not the query has a file.</summary>
    private async Task SaveQueryAsAsync()
    {
        if (MainTabControl.SelectedItem is not TabItem { Content: QuerySessionControl session } tab)
            return;

        await SaveQueryAsAsync(tab, session);
    }

    /// <summary>
    /// Asks where to save a query and returns the path, or null when the user closed the dialog.
    /// A test replaces it: the headless platform has no file dialog.
    /// </summary>
    internal Func<IStorageProvider, FilePickerSaveOptions, Task<string?>> PickSavePath { get; set; } =
        async (picker, options) => (await picker.SaveFilePickerAsync(options))?.TryGetLocalPath();

    /// <summary>
    /// Asks where, then saves a named tab rather than whichever one is selected. The
    /// unsaved-changes prompt (#462) walks every tab, so it needs to save one that is not the
    /// active one, and a scratch tab answering Save arrives here to get a path.
    ///
    /// <para>#473 brings two wrinkles, both from sessions that are no longer tabs. A detached
    /// session has no <paramref name="tab"/> to retitle, hence the null. And the picker has to
    /// come off the window doing the asking: <see cref="Window.StorageProvider"/> here is the
    /// main window's, so a detached window closing with unsaved work would put its Save As
    /// dialog on a window behind the one the user is looking at — and, at shutdown, on one
    /// that is closing. <paramref name="storage"/> is how the caller says which window.</para>
    /// </summary>
    /// <returns>Whether the query reached disk. False also covers the user closing the picker.</returns>
    private async Task<bool> SaveQueryAsAsync(TabItem? tab, QuerySessionControl session, IStorageProvider? storage = null)
    {
        /* The keys and menu items drop this task, so what the folder lookup or the picker throws
           is reported here or nowhere. */
        try
        {
            return await PickAndSaveAsync(tab, session, storage);
        }
        catch (Exception ex)
        {
            ShowSaveError(session, session.SourceFilePath, ex);
            return false;
        }
    }

    private async Task<bool> PickAndSaveAsync(TabItem? tab, QuerySessionControl session, IStorageProvider? storage)
    {
        var picker = storage ?? StorageProvider;
        var existing = session.SourceFilePath;

        var options = new FilePickerSaveOptions
        {
            Title = existing != null ? "Save Query As" : "Save Query",
            SuggestedFileName = existing != null ? Path.GetFileName(existing) : "Query.sql",
            DefaultExtension = "sql",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("SQL Scripts")
                {
                    Patterns = new[] { "*.sql" }
                },
                FilePickerFileTypes.All
            }
        };

        if (existing != null)
        {
            var directory = Path.GetDirectoryName(existing);
            if (!string.IsNullOrEmpty(directory))
                options.SuggestedStartLocation = await picker.TryGetFolderFromPathAsync(directory);
        }

        var path = await PickSavePath(picker, options);
        return path != null && await SaveQueryAskingAsync(tab, session, path);
    }

    /// <summary>
    /// <see cref="SaveQueryToPath"/>, asking first when <paramref name="path"/> is the session's
    /// own file and something outside the app changed it since this session last read or wrote
    /// it (#813). Both ways of saving come through here: the picker, and Save at a close prompt,
    /// which writes without one. A different path needs no question of ours, because the picker
    /// has already asked before overwriting.
    /// </summary>
    /// <returns>Whether the query reached disk. False also covers answering Cancel.</returns>
    internal async Task<bool> SaveQueryAskingAsync(TabItem? tab, QuerySessionControl session, string path)
    {
        try
        {
            if (ChangedOnDisk(session, path))
            {
                // A detached session's own window, so the question is where the user is looking.
                var owner = TopLevel.GetTopLevel(session) as Window ?? this;
                var overwrite = await ConfirmationDialog.ShowAsync(
                    owner,
                    "File Changed on Disk",
                    $"{Path.GetFileName(path)} was changed outside Performance Studio after it was opened or last saved here.\n\nOverwrite it with the text in this tab? The changes made outside will be lost.",
                    confirmCaption: "Overwrite",
                    destructive: true);

                if (!overwrite)
                    return false;
            }

            return SaveQueryToPath(tab, session, path);
        }
        catch (Exception ex)
        {
            ShowSaveError(session, path, ex);
            return false;
        }
    }

    /// <summary>A save that failed, over the window the query is in.</summary>
    private void ShowSaveError(QuerySessionControl session, string? path, Exception ex) =>
        ShowFileError("Error Saving File",
            path == null ? "Failed to save the query." : $"Failed to save: {Path.GetFileName(path)}",
            ex.Message,
            TopLevel.GetTopLevel(session) as Window);

    /// <summary>
    /// Whether <paramref name="path"/> is the session's file and no longer holds what the session
    /// last read or wrote. A file that was deleted is not changed: it is written without a
    /// question. One that cannot be read is left for the write itself to report.
    /// </summary>
    private static bool ChangedOnDisk(QuerySessionControl session, string path)
    {
        if (session.SourceFilePath is not { } own || session.SourceFileHash is not { } hash || !SamePath(own, path))
            return false;

        try
        {
            return !SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool SamePath(string first, string second) => FilePaths.Same(first, second);

    private const int BigEndianUtf16CodePage = 1201;

    /// <summary>
    /// The half of saving that does not need a human: write the text, remember where it went,
    /// and retitle the tab to match. Split out from the picker so it can be tested.
    ///
    /// <para><paramref name="tab"/> is null for a session that has been detached into its own
    /// window (#473). There is no tab to retitle; everything else about the save is the same,
    /// including which side of the write settles the dirty state.</para>
    /// </summary>
    internal bool SaveQueryToPath(TabItem? tab, QuerySessionControl session, string path)
    {
        try
        {
            /* Atomic on purpose: on the save-in-place path this file is the user's only copy
               of their query, and a plain truncate-then-write destroys it when the write dies
               halfway — disk full, crash, yanked share. AtomicFile stages a new file beside it and
               renames that over the top, so a failed save leaves the original bytes on disk and
               lands in the catch below with the session still dirty. The rename gives the file
               the temp's attributes and inherited ACLs rather than preserving the original's —
               the trade every editor that saves this way makes. */
            /* In the encoding the file was opened with, when it declared one: a .sql from SSMS
               is UTF-16 with a BOM, and writing it back as the default UTF-8 was a silent
               transcode of the user's only copy — reading honored the BOM, saving discarded
               it. A scratch session (and a BOM-less file) has null here and keeps the default
               UTF-8-without-BOM this always wrote. */
            var text = session.QueryEditor.Text;
            var previousPath = session.SourceFilePath;
            var encoding = session.SourceFileEncoding;
            string? encodingNotice = null;
            /* A file opened as ANSI keeps that code page, but text typed since may hold a
               character the code page has no byte for (an emoji, CJK). Writing a question mark
               there would lose it for good, so the file moves to UTF-8 with a BOM — which
               every reader can tell from ANSI — and the status line says so. */
            if (encoding != null && !CanEncode(encoding, text))
            {
                encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
                encodingNotice = "Saved as UTF-8: the text has characters the file's ANSI code page cannot hold.";
            }
            else if (encoding is UnicodeEncoding { Preamble.Length: 0 }
                && PlanXml.UnmarkedUtf16(encoding.GetBytes(text))?.CodePage != encoding.CodePage)
            {
                // Without a mark the next open would not know this text for UTF-16 any more.
                encoding = new UnicodeEncoding(encoding.CodePage == BigEndianUtf16CodePage, byteOrderMark: true);
            }

            // What this session now knows the file holds: the hash of the bytes just written.
            session.SourceFileHash = AtomicFile.WriteAllText(path, text, encoding);
            // What the file is in from here on, so later saves write it that way.
            session.SourceFileEncoding = encoding;
            if (encodingNotice != null)
                session.ShowSaveNotice(encodingNotice);
            /* #924: a name the user gave goes when the content gets its first file or moves to
               another one, and the tab takes the file's name. A save to the same file keeps it. */
            if (previousPath == null || !SamePath(previousPath, path))
                _userTabNames.Remove(session);
            session.SourceFilePath = path;
            ForgetUnreadFile(path);
            /* #496: a successful save is the user CHOOSING where this content lives — the
               real file just written — so the scratch buffer that was protecting it retires
               here, at the moment the choice lands. The same for a buffer of unsaved edits to
               a file (#925). After the SourceFilePath assignment above on purpose: the persist
               below writes the list with the path where the scratch:<guid> entry used to be. */
            DropScratchBuffer(session);
            /* #490: the one way a tab's place in the session-restore list changes while tab
               membership stays constant — a scratch gaining its first file, or Save As moving
               an existing one. The tab watcher sees neither (no tab was added, removed, or
               swapped), so the persist trigger lives at the assignment. Detached sessions save
               through here too (tab == null); their register entry serves up the new path the
               same way. */
            RequestSessionPersist();
            // Only a write that actually happened settles the dirty state; the catch below
            // deliberately leaves the session modified so the work is still guarded.
            session.MarkClean();

            var label = _userTabNames.TryGetValue(session, out var name) ? name : Path.GetFileName(path);
            if (tab != null)
                SetTabLabel(tab, label);
            // A window of its own has its label in its title.
            else if (_detachedTabContents.Contains(session) && TopLevel.GetTopLevel(session) is Window window)
                window.Title = label;

            return true;
        }
        catch (Exception ex)
        {
            ShowSaveError(session, path, ex);
            return false;
        }
    }

    /// <summary>Internal for the same reason as <see cref="OpenFile_Click"/>.</summary>
    internal async void PasteXml_Click(object? sender, RoutedEventArgs e)
    {
        await PasteXmlAsync();
    }

    private static bool IsSupportedFile(string? path)
    {
        return path != null && _supportedExtensions.Any(ext =>
            path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.None;

        if (e.DataTransfer.Contains(DataFormat.File))
        {
            var files = e.DataTransfer.TryGetFiles();
            if (files != null && files.Any(f => IsSupportedFile(f.TryGetLocalPath())))
                e.DragEffects = DragDropEffects.Copy;
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;

        var files = e.DataTransfer.TryGetFiles();
        if (files == null) return;

        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (IsSupportedFile(path))
                OpenFileByExtension(path!);
        }
    }

    /// <summary>
    /// Opens one or more files by path. Used by the macOS activation handler when a
    /// plan is double-clicked in Finder (the path arrives via an event, not argv).
    /// Marshals to the UI thread and skips paths that no longer exist.
    /// </summary>
    public void OpenFiles(IEnumerable<string> paths)
    {
        void OpenAll()
        {
            // First, so a message about a file, or a query's own window, stays in front of this one.
            SurfaceWindow();
            foreach (var path in paths)
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    OpenFileByExtension(path);
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            OpenAll();
        else
            Dispatcher.UIThread.Post(OpenAll);
    }

    /// <summary>
    /// The path a tab stores for its file. A terminal launch can pass a relative path, and the tab keeps
    /// that path for saving and for the next start, when the working directory can differ, so it stores
    /// the full path. An empty path is returned as it is, because Path.GetFullPath throws on one.
    /// </summary>
    internal static string FullSourcePath(string filePath) =>
        string.IsNullOrWhiteSpace(filePath) ? filePath : Path.GetFullPath(filePath);

    private static bool IsSqlPath(string path) => path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    internal void OpenFileByExtension(string filePath)
    {
        if (IsSqlPath(filePath))
            LoadSqlFile(filePath);
        else
            LoadPlanFile(filePath);
    }

    /// <returns>What the open failed with, or null. The user has been told either way.</returns>
    internal Exception? LoadSqlFile(string filePath)
    {
        try
        {
            /* Reopening a query that is already open (docked or in its own window) shows that
               one instead of stacking a second editor on the same file: two tabs on one path
               each hold their own buffer, and whichever saves last silently overwrites the
               other's save. Session restore comes through here too, so a restore list that
               accumulated duplicates heals down to one tab per file. */
            if (FindOpenQuerySession(filePath) is { } open)
            {
                if (open.Tab != null)
                    MainTabControl.SelectedItem = open.Tab;
                else if (open.Window != null)
                    Helpers.DetachedWindowHelper.BringForward(open.Window);
                RefreshFromDisk(open.Session);
                return null;
            }

            AddFileQueryTab(filePath);
            return null;
        }
        catch (Exception ex)
        {
            ShowFileError("Error Opening File", $"Failed to open: {Path.GetFileName(filePath)}", ex.Message);
            return ex;
        }
    }

    /// <summary>A new query tab on a .sql file. Throws when the file cannot be read.</summary>
    private QuerySessionControl AddFileQueryTab(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        var text = DecodeSqlText(bytes, out var sourceEncoding);
        var fileName = Path.GetFileName(filePath);

        _queryCounter++;
        var session = new QuerySessionControl(_credentialService, _connectionStore);
        session.QueryEditor.Text = text;
        session.SourceFilePath = FullSourcePath(filePath);
        // What the file declared is what a save must write back — see SourceFileEncoding.
        session.SourceFileEncoding = sourceEncoding;
        session.SourceFileHash = SHA256.HashData(bytes);
        // What was just loaded is what is on disk — the baseline every later edit is measured against.
        session.MarkClean();

        var tab = CreateTab(fileName, session);
        MainTabControl.Items.Add(tab);
        MainTabControl.SelectedItem = tab;
        UpdateEmptyOverlay();
        ForgetUnreadFile(session.SourceFilePath);
        return session;
    }

    /// <summary>
    /// Brings an already open query up to what is on disk now, on a second open of its file
    /// (#813). With no unsaved edits the text is reloaded. With unsaved edits the text stays and
    /// the session says the file changed; the session's hash is left as it was, so the next save
    /// asks before overwriting. A file that is gone or cannot be read leaves the tab as it is, and
    /// the session says so.
    /// </summary>
    private static void RefreshFromDisk(QuerySessionControl session)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(session.SourceFilePath!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            session.ShowSaveNotice(File.Exists(session.SourceFilePath)
                ? "This file could not be read again. The text in this tab was kept."
                : "This file is no longer on disk. The text in this tab was kept.");
            return;
        }

        var hash = SHA256.HashData(bytes);
        if (session.SourceFileHash is { } known && hash.AsSpan().SequenceEqual(known))
            return;

        var text = DecodeSqlText(bytes, out var encoding);
        var sameText = string.Equals(session.QueryEditor.Text, text, StringComparison.Ordinal);
        if (session.IsDirty && !sameText)
        {
            session.ShowSaveNotice("This file changed on disk. Your unsaved text was kept.");
            return;
        }

        // Assigning the text moves the caret and clears undo, so only when it differs.
        if (!sameText)
            session.QueryEditor.Text = text;
        session.SourceFileEncoding = encoding;
        session.SourceFileHash = hash;
        session.MarkClean();
    }

    /// <summary>The UTF-8 reader that refuses bad bytes instead of turning them into U+FFFD.</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Reads a .sql file and works out the encoding a save must write it back in.
    ///
    /// <para>A byte order mark decides it. A file with no mark that starts as UTF-16 text does
    /// is read as UTF-16, and its encoding writes no mark. Any other file with no mark is UTF-8
    /// when its bytes are valid UTF-8, and then the encoding is null, so a save writes UTF-8
    /// without a mark. When the bytes are not valid UTF-8 the file is an ANSI file (older SSMS
    /// and other Windows tools write them): it is read with the system ANSI code page and that
    /// encoding is returned, so the save writes the same bytes back. Read as UTF-8, every
    /// accented letter and curly quote would become U+FFFD, and the save would write those over
    /// the user's only copy.</para>
    /// </summary>
    internal static string ReadSqlText(string filePath, out Encoding? encoding) =>
        DecodeSqlText(File.ReadAllBytes(filePath), out encoding);

    /// <summary><see cref="ReadSqlText"/> for bytes already read, so the caller can hash the same ones.</summary>
    private static string DecodeSqlText(byte[] bytes, out Encoding? encoding)
    {
        bytes = SqlFileText.WithoutDanglingByte(bytes);

        encoding = DetectBomEncoding(bytes);
        if (encoding != null)
        {
            using var reader = new StreamReader(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        /* #924: before the UTF-8 read, which takes UTF-16 text without a mark as valid, with a
           NUL between all letters. */
        if (PlanXml.UnmarkedUtf16(bytes) is { } utf16)
        {
            encoding = utf16;
            return utf16.GetString(bytes);
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Not UTF-8: fall through to the ANSI reading below.
        }

        var ansi = AnsiFileEncoding();
        try
        {
            var text = ansi.GetString(bytes);
            encoding = ansi;
            return text;
        }
        catch (DecoderFallbackException)
        {
            // A byte the code page leaves undefined. Latin-1 maps every byte to a character,
            // so the file still round-trips exactly.
            var latin1 = Encoding.GetEncoding(28591, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            encoding = latin1;
            return latin1.GetString(bytes);
        }
    }

    /// <summary>
    /// The system ANSI code page as an encoding that throws on a character it cannot hold,
    /// both ways, so a save never writes a question mark in a character's place and a read
    /// never swaps a byte for U+FFFD.
    ///
    /// <para>Code pages other than the Unicode ones and the few built in come from
    /// <see cref="CodePagesEncodingProvider"/>, part of the shared framework, which has to be
    /// registered once. The ANSI code page is a Windows setting, read with GetACP; macOS and
    /// Linux have none, so the culture's code page is used there, and Windows-1252 when
    /// nothing usable comes back.</para>
    /// </summary>
    internal static Encoding AnsiFileEncoding()
    {
        // Registering the same provider again is harmless.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var codePage = SystemAnsiCodePage();
        // 0 is "none"; 65001 is a system set to UTF-8 (and the file is not valid UTF-8);
        // the 12xx/20127 pages cannot hold the bytes of an ANSI file either.
        if (codePage <= 0 || codePage >= 65000 || codePage is 1200 or 1201 or 12000 or 12001 or 20127)
            codePage = 1252;

        try
        {
            return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetACP();

    private static int SystemAnsiCodePage()
    {
        if (OperatingSystem.IsWindows())
        {
            try { return (int)GetACP(); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }

        try { return System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage; }
        catch (Exception) { return 1252; }
    }

    /// <summary>True when <paramref name="encoding"/> can write every character of <paramref name="text"/>.</summary>
    private static bool CanEncode(Encoding encoding, string text)
    {
        try
        {
            encoding.GetByteCount(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>
    /// The query session already open on <paramref name="filePath"/>, in a docked tab (Tab set)
    /// or a detached window (Window set), or null. Paths are compared by <see cref="SamePath"/>.
    /// </summary>
    internal (TabItem? Tab, Window? Window, QuerySessionControl Session)? FindOpenQuerySession(string filePath)
    {
        bool Same(QuerySessionControl session) =>
            session.SourceFilePath is { } openPath && SamePath(openPath, filePath);

        foreach (var item in MainTabControl.Items)
        {
            if (item is TabItem tab && tab.Content is QuerySessionControl docked && Same(docked))
                return (tab, null, docked);
        }

        foreach (var (window, detached) in _detachedQuerySessions)
        {
            if (Same(detached))
                return (null, window, detached);
        }

        return null;
    }

    /// <summary>
    /// The encoding a file's byte order mark declares, or null when it has none.
    ///
    /// <para>Deliberately a sniff of the mark rather than StreamReader.CurrentEncoding after a
    /// read: CurrentEncoding only moves off its default for UTF-16/32 marks, so it cannot tell
    /// a UTF-8-with-BOM file from a plain one — and the default instance it reports EMITS a
    /// mark on write, so handing it to the save would stamp BOMs onto files that never had
    /// one, a silent change in the opposite direction from the one being fixed. The mark is
    /// the fact being preserved, so the mark is what gets read.</para>
    /// </summary>
    private static Encoding? DetectBomEncoding(ReadOnlySpan<byte> bytes)
    {
        var mark = bytes.Length > 4 ? bytes[..4] : bytes;
        var read = mark.Length;

        // UTF-32 LE opens with UTF-16 LE's mark plus two zero bytes, so it is checked first.
        if (read >= 4 && mark[0] == 0xFF && mark[1] == 0xFE && mark[2] == 0x00 && mark[3] == 0x00)
            return new UTF32Encoding(bigEndian: false, byteOrderMark: true);
        if (read >= 4 && mark[0] == 0x00 && mark[1] == 0x00 && mark[2] == 0xFE && mark[3] == 0xFF)
            return new UTF32Encoding(bigEndian: true, byteOrderMark: true);
        if (read >= 3 && mark[0] == 0xEF && mark[1] == 0xBB && mark[2] == 0xBF)
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        if (read >= 2 && mark[0] == 0xFF && mark[1] == 0xFE)
            return Encoding.Unicode;
        if (read >= 2 && mark[0] == 0xFE && mark[1] == 0xFF)
            return Encoding.BigEndianUnicode;

        return null;
    }

    /// <summary>
    /// One modal for every file operation that can fail, so opening and saving report
    /// trouble the same way.
    ///
    /// <para>Shown ownerless until this window is visible. Both the command-line open and the
    /// restore of the previous session's tabs run from the constructor, so a file that is
    /// missing or unreadable at startup reaches here before there is anything to be modal
    /// over, and ShowDialog against a window that has not been shown throws rather than
    /// reporting the problem it was called about.</para>
    /// </summary>
    /// <param name="owner">The window the question came from, when that is not this one. One that is
    /// not visible cannot own a dialog, and this window does then.</param>
    private void ShowFileError(string title, string headline, string detail, Window? owner = null)
    {
        var over = owner is { IsVisible: true } ? owner : this;
        var dialog = new Window
        {
            Title = title,
            Width = 450,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        Helpers.DialogKeys.SetMessage(dialog, over, new StackPanel
        {
            Children =
            {
                new TextBlock
                {
                    Text = headline,
                    FontWeight = FontWeight.Bold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Avalonia.Thickness(0, 0, 0, 10)
                },
                new TextBlock
                {
                    Text = detail,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        });

        if (over.IsVisible)
            dialog.ShowDialog(over);
        else
            dialog.Show();
    }

    internal Exception? LoadPlanFile(string filePath)
    {
        try
        {
            /* Reopening a plan that is already open shows its tab, or its own window, instead of stacking a
               duplicate: three tabs all named another-parallel-spill.sqlplan cannot be told
               apart, and the strip starts wrapping rows for no new information. Session
               restore comes through here too, so a restore list that accumulated duplicates
               heals down to one tab per file. When the file has changed since the tab loaded it,
               the tab loads it again (#813). */
            var fullPath = Path.GetFullPath(filePath);
            foreach (var item in MainTabControl.Items)
            {
                if (item is TabItem existing && existing.Content is DockPanel dock
                    && dock.Children.OfType<PlanViewerControl>().FirstOrDefault() is { } open
                    && open.SourceFilePath is { } openPath
                    && SamePath(openPath, fullPath))
                {
                    MainTabControl.SelectedItem = existing;
                    ReloadPlanIfChanged(open, filePath);
                    TrackRecentPlan(filePath);
                    return null;
                }
            }

            foreach (var dock in _detachedTabContents.OfType<DockPanel>())
            {
                if (dock.Children.OfType<PlanViewerControl>().FirstOrDefault() is { SourceFilePath: { } openPath } open
                    && SamePath(openPath, fullPath)
                    && TopLevel.GetTopLevel(dock) is Window window)
                {
                    Helpers.DetachedWindowHelper.BringForward(window);
                    ReloadPlanIfChanged(open, filePath);
                    TrackRecentPlan(filePath);
                    return null;
                }
            }

            var xml = ReadPlanFile(filePath);

            /* A plan sent from SSMS arrives as a temp file that the extension wrote for this one
               handoff. It holds the query text and any parameter values, so once the plan has
               loaded, the file is deleted. The tab then has no file behind it: it goes on
               neither the recent list nor the tabs restored at the next start (unlike a pasted
               plan, which is kept, #925). A file that fails to load, or to delete, is left for the extension's
               own sweep of files older than an hour. */
            var ssmsHandoff = IsSsmsHandoffFile(fullPath);

            var fileName = Path.GetFileName(filePath);

            if (!ValidatePlanXml(xml, fileName))
                return null;

            var viewer = new PlanViewerControl();
            viewer.SetConnectionServices(_credentialService, _connectionStore);
            var loaded = viewer.LoadPlan(xml, fileName);
            if (!ssmsHandoff)
                viewer.SourceFilePath = FullSourcePath(filePath);
            else if (loaded)
            {
                try { File.Delete(fullPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            // Wrap viewer with advice toolbar
            var content = CreatePlanTabContent(viewer);

            var tab = CreateTab(fileName, content);
            MainTabControl.Items.Add(tab);
            MainTabControl.SelectedItem = tab;
            UpdateEmptyOverlay();

            ForgetUnreadFile(fullPath);

            // Track in recent plans list and persist
            if (!ssmsHandoff)
                TrackRecentPlan(filePath);
            return null;
        }
        catch (Exception ex)
        {
            ShowError($"Failed to open {Path.GetFileName(filePath)}:\n\n{ex.Message}");
            return ex;
        }
    }

    /// <summary>
    /// A plan file's text as the viewer loads it. The length is checked before any of the file is
    /// read, and the read stops at the plan size limit, so a huge file is refused with the size
    /// message and not read whole.
    /// </summary>
    private static string ReadPlanFile(string filePath) =>
        // SSMS saves plans as UTF-16 with encoding="utf-16" in the XML declaration. The read
        // honors the BOM, but the resulting C# string still says utf-16, which
        // XDocument.Parse refuses.
        PlanXml.ReadFile(filePath).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");

    /// <summary>
    /// Loads an open plan tab's file again when it no longer holds what the tab loaded. The same
    /// viewer is kept, with its connection and its place in the tab. A file that is no longer a
    /// plan says so and the loaded plan stays. So does a file that cannot be read, or that grew
    /// past the plan size limit, with a note in the plan's toolbar. A file that was deleted has
    /// nothing newer to show, so its open tab is all there is.
    /// </summary>
    private void ReloadPlanIfChanged(PlanViewerControl viewer, string filePath)
    {
        if (!File.Exists(filePath))
            return;

        string xml;
        try
        {
            xml = ReadPlanFile(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            viewer.ShowFileNotice("This file could not be read again. The plan in this tab was kept.", ex.Message);
            return;
        }

        var fileName = Path.GetFileName(filePath);
        if (string.Equals(xml, viewer.RawXml, StringComparison.Ordinal) || !ValidatePlanXml(xml, fileName, TopLevel.GetTopLevel(viewer) as Window))
            return;

        viewer.Clear();
        viewer.LoadPlan(xml, fileName);

        /* Whether the plan loads can change here, and the tabs did not, so nothing else counts again. */
        RefreshComparePlanAvailability();
    }

    /// <summary>
    /// True for a plan file that the SSMS extension wrote to hand over one plan: a name of the
    /// form it writes (<see cref="PlanViewer.Ssms.HandoffFileName"/>), directly in this
    /// user's temp folder, on Windows (the only place the extension runs). All three must hold,
    /// so that a file of the user's own is not deleted.
    /// </summary>
    internal static bool IsSsmsHandoffFile(string fullPath)
    {
        return OperatingSystem.IsWindows()
            && PlanViewer.Ssms.HandoffFileName.IsHandoff(fullPath, File.GetLastWriteTimeUtc(fullPath), DateTime.UtcNow)
            && string.Equals(
                Path.GetDirectoryName(fullPath),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                StringComparison.OrdinalIgnoreCase);
    }

    private async Task PasteXmlAsync()
    {
        var xml = await ClipboardHelper.TryGetTextAsync(this);
        if (string.IsNullOrWhiteSpace(xml))
        {
            ShowError("Could not read any text from the clipboard.");
            return;
        }

        xml = xml.Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");

        if (!ValidatePlanXml(xml, "Pasted Plan"))
            return;

        AddPastedPlanTab(xml);
    }

    /// <param name="owner">The window of the plan the XML is for, when that is not this one.</param>
    private bool ValidatePlanXml(string xml, string label, Window? owner = null)
    {
        try
        {
            var doc = PlanXml.Parse(xml);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            if (doc.Root?.Name.LocalName != "ShowPlanXML" &&
                doc.Descendants(ns + "ShowPlanXML").FirstOrDefault() == null)
            {
                ShowError($"{label}: XML is valid but does not appear to be a SQL Server execution plan.\n\nExpected root element: ShowPlanXML", owner);
                return false;
            }
            return true;
        }
        catch (System.Xml.XmlException ex)
        {
            ShowError($"{label}: The XML is not valid.\n\n{ex.Message}", owner);
            return false;
        }
    }

    /// <summary>
    /// The session-restore entry for every open tab that has one, in tab order, then for
    /// every detached window that has one, in detach order. Plans and queries both, since
    /// <see cref="GetContentSessionEntry"/> answers for either shape — and since #496 the
    /// entries are not all paths: a scratch tab with a persisted buffer rides along as
    /// <c>scratch:&lt;guid&gt;</c>, IN PLACE, so the strip order the user arranged survives
    /// a restart with scratch tabs interleaved among the files exactly where they were
    /// (deliberately better than #495's append-after compromise, which was about detached
    /// windows, not about tabs sitting between other tabs).
    /// Last come the entries this start could not read (<see cref="_unreadEntries"/>): behind the
    /// tabs, so that a file's own tab is restored before the buffer of its edits.
    /// </summary>
    /// <remarks>
    /// <para>Separate from <see cref="SaveOpenPlans"/> so a test can assert what would be
    /// persisted without writing over the user's real settings file.</para>
    ///
    /// <para>#490's detached half: this used to walk MainTabControl alone, so a file-backed
    /// plan or query detached into its own window at exit was never written down and never
    /// came back. Detached entries are appended AFTER the docked tabs — docked order is the
    /// order the user arranged and keeps it; detach order is best-effort. On the next start
    /// they all come back as ordinary docked tabs, not re-detached windows: remembering THAT
    /// a file was open is the data-loss fix, remembering window geometry is a different
    /// feature, deliberately not built here.</para>
    /// </remarks>
    internal List<string> CollectOpenTabEntries()
    {
        var entries = new List<string>();

        foreach (var content in SessionContents())
        {
            var entry = GetContentSessionEntry(content);
            if (!string.IsNullOrEmpty(entry))
                entries.Add(entry);
        }

        entries.AddRange(_unreadEntries.Select(u => u.Entry));
        return entries;
    }

    /// <summary>The content of every docked tab, in tab order, then of every detached window.</summary>
    private IEnumerable<Control?> SessionContents() =>
        MainTabControl.Items.OfType<TabItem>()
            .Select(tab => tab.Content as Control)
            .Concat(_detachedTabContents);

    /// <summary>
    /// The names the user gave, keyed by session entry (#924). Built from what is open now, so
    /// a name leaves the saved file with its tab.
    /// </summary>
    private Dictionary<string, string> CollectOpenTabNames()
    {
        var names = new Dictionary<string, string>();

        foreach (var content in SessionContents())
        {
            var entry = GetContentSessionEntry(content);
            if (!string.IsNullOrEmpty(entry) && _userTabNames.TryGetValue(content!, out var name))
                names[entry] = name;
        }

        foreach (var (entry, name, _) in _unreadEntries)
        {
            if (name != null)
                names[entry] = name;
        }

        return names;
    }

    /// <summary>
    /// Saves the restore entries of all currently open tabs — file paths, and since #496
    /// scratch buffer entries — docked and detached alike (#490).
    ///
    /// <para>A secondary instance (<see cref="SingleInstance.IsSecondaryInstance"/>) writes only its
    /// other settings here, and only at exit when a save of them has failed:
    /// the list on disk is the owner's, and this is the one writer that would replace it
    /// with the secondary's own tabs. Every write of the list comes through here — the
    /// debounce, the final write in <see cref="OnClosed"/>, and the update restart — so the
    /// one guard covers all three.</para>
    /// </summary>
    /// <param name="atExit">No later save follows, so this one waits longer for another copy's.</param>
    /// <returns>False when the list is still to be written.</returns>
    private bool SaveOpenPlans(bool atExit = false)
    {
        if (SingleInstance.IsSecondaryInstance)
        {
            // Such as a recent plan that an earlier save could not write.
            if (atExit && AppSettingsService.HasUnsavedChanges(_appSettings))
                AppSettingsService.SaveAtExit(_appSettings);
            return true;
        }

        KeepTabsReadLate();

        _appSettings.OpenTabs.Clear();
        _appSettings.OpenTabs.AddRange(CollectOpenTabEntries());
        _appSettings.OpenTabNames = CollectOpenTabNames();

        if (!atExit)
            return AppSettingsService.TrySave(_appSettings, out _);

        AppSettingsService.SaveAtExit(_appSettings);
        return true;
    }

    // ── Continuous session persistence (#490) ─────────────────────────────

    /* #468 wrote the list once, at clean close, and #490 is what that cost: any abnormal exit
       — a crash, a task kill, an OS "shut down anyway" past the dirty-tab prompt — restored
       zero tabs, because the only writer never ran. Membership changes now write the list as
       they happen, debounced so a burst (session restore, Close All) lands as one write. The
       triggers are wired centrally, not per call site — see the TabContentWatcher hookup in
       the constructor for why. */

    /// <summary>How long the writer waits for a burst of membership changes to settle.</summary>
    private static readonly TimeSpan SessionPersistDebounce = TimeSpan.FromSeconds(1);

    /// <summary>Trailing-edge debounce for <see cref="SaveOpenPlans"/>; every request restarts it.</summary>
    private DispatcherTimer? _sessionPersistTimer;

    /// <summary>
    /// Whether a membership change is waiting to be written. Under the test host this flag is
    /// the whole mechanism — see <see cref="RequestSessionPersist"/>.
    /// </summary>
    private bool _sessionPersistPending;

    /// <summary>
    /// Notes that tab membership changed — a tab opened, closed, detached, redocked, or gained
    /// a file path — and schedules the debounced write. Called by the tab watcher for
    /// everything visible on the strip, and explicitly by the detached register and
    /// <see cref="SaveQueryToPath"/> for the two changes the strip cannot show.
    /// </summary>
    /// <param name="delay">How long to wait, <see cref="SessionPersistDebounce"/> when null.</param>
    private void RequestSessionPersist(TimeSpan? delay = null)
    {
        /* OnClosed is already writing the final authoritative list (and force-closing the
           detached windows, whose Forget calls land right back here). Nothing may re-arm the
           timer against a window being torn down. */
        if (IsShuttingDown)
            return;

        /* A secondary instance writes no session state (see SaveOpenPlans), so there is
           nothing to schedule: no pending flag, and no timer that would tick just to find
           the write refused. */
        if (SingleInstance.IsSecondaryInstance)
            return;

        _sessionPersistPending = true;

        /* No real timer under the test host, in #451's pattern: the suite shares one
           dispatcher across every test, so a timer armed here would tick during some LATER
           test's RunJobs and write THIS window's tab list over whatever that test had staged
           in the redirected settings file — exactly the cross-test bleed the redirect exists
           to stop. Tests drive the flush deterministically through
           <see cref="FlushPendingSessionPersistForTests"/> instead. */
        if (AppRuntimeMode.IsTestHost)
            return;

        if (_sessionPersistTimer == null)
        {
            _sessionPersistTimer = new DispatcherTimer();
            _sessionPersistTimer.Tick += (_, _) => FlushSessionPersist();
        }

        // Stop-then-start restarts the interval, which is what makes it a debounce.
        _sessionPersistTimer.Stop();
        _sessionPersistTimer.Interval = delay ?? SessionPersistDebounce;
        _sessionPersistTimer.Start();
    }

    /// <summary>
    /// Writes a pending membership change down now. The timer's tick, the end of
    /// <see cref="RestoreOpenPlans"/>, and the test seam all land here; a flush with nothing
    /// pending is free.
    /// </summary>
    private void FlushSessionPersist()
    {
        _sessionPersistTimer?.Stop();

        if (IsShuttingDown)
            return;

        /* #496: the list and the buffers it references travel together — any moment the
           membership list could be written is a moment the scratch content backing its
           scratch:<guid> entries must already be on disk, or a crash right after the write
           leaves entries pointing at stale buffers. Draining the content writer here also
           means every #495 flush point (end of restore, the membership debounce, the test
           seam) drains scratch for free. Note the ordering dependency: this can mint a
           first buffer id and set _sessionPersistPending, which is exactly why it runs
           before the pending check below — the entry the mint created gets written in the
           same flush, not a debounce later. */
        FlushScratchBuffers();

        if (!_sessionPersistPending)
            return;

        _sessionPersistPending = false;

        // The settings file can be in use, at the start or later. The buffers need their list (#1048).
        if (!SaveOpenPlans())
            RequestSessionPersist(PersistRetryDelay);
    }

    /// <summary>
    /// The deterministic stand-in for the debounce timer's tick — tests call this where the
    /// real app waits out <see cref="SessionPersistDebounce"/>. A seam rather than a sleep
    /// because the harness shares one dispatcher across the whole suite; see
    /// <see cref="RequestSessionPersist"/> for what a real timer does to that arrangement.
    /// </summary>
    internal void FlushPendingSessionPersistForTests() => FlushSessionPersist();

    /// <summary>
    /// Writes the open-tab list down for the session that comes back after a Velopack
    /// restart. <see cref="OnClosed"/> does this on every ordinary shutdown, but
    /// ApplyUpdatesAndRestart exits the process without closing the window — and
    /// <see cref="RestoreOpenPlans"/> already cleared the saved list at startup, so without
    /// this the updated app relaunched with nothing. #490's continuous writer usually has the
    /// list current by now anyway, but "usually" is a debounce interval wide; this write is
    /// what makes the restart exact.
    /// </summary>
    internal void PersistSessionForRestart()
    {
        /* #496: same reasoning as the write itself, one layer down — the restart skips
           OnClosed, so this is the last chance for scratch content typed inside the content
           debounce to reach disk, and the list written below must reference buffers that
           exist. */
        FlushScratchBuffers();
        // Before the list, which names a pasted plan only once its file is written.
        PastedPlanStore.Flush();
        SaveOpenPlans(atExit: true);
    }

    /// <summary>
    /// Restores the tabs from the previous session. Skips files that no longer exist.
    /// Falls back to a new query tab if nothing was restored.
    ///
    /// <para>The saved list holds queries as well as plans, so it routes on extension the
    /// same way an ordinary file open does. Sending a .sql file to LoadPlanFile would greet
    /// the user with "the XML is not valid" where their query used to be.</para>
    ///
    /// <para><b>The crash-loop defense (#490).</b> The list is cleared and saved EMPTY before
    /// the first file is opened, so a file that crashes the app during its own load is already
    /// off the list when the next start reads it — a poisoned entry can never wedge the app
    /// into crashing at every launch. (The clear used to run after the loop, which only
    /// defended against crashes AFTER restore finished; a file that crashed DURING it left
    /// the list intact and looped forever.) Every file that opens successfully re-enters the
    /// list through the debounced writer, so the net behavior is strictly better than the old
    /// all-or-nothing: the poison never persists, and everything that actually opened
    /// does.</para>
    ///
    /// <para>Honestly, "everything that opened" holds for a crash after restore, not during
    /// it. The re-adds are debounced and this loop runs synchronously on the UI thread, so a
    /// crash while file B loads means file A's pending re-add never flushed and A is lost for
    /// that start too. Accepted: the invariant being defended is that the poison never
    /// persists, not that every good tab survives a mid-restore crash. The flush at the end
    /// is the other half of the deal — once restore completes, the rebuilt list is on disk
    /// immediately rather than a debounce-interval later, so the common case (restore fine,
    /// crash any time afterwards) loses nothing.</para>
    ///
    /// <para><b>Scratch entries (#496).</b> The list routes five ways now: a
    /// <c>query:&lt;path&gt;</c> entry opens a query whose file is not named .sql
    /// (<see cref="QueryEntryPrefix"/>), a
    /// <c>scratch:&lt;guid&gt;</c> entry recreates a tab from its persisted buffer (a never-saved
    /// query, or unsaved edits to a file, #925), a <c>plan:&lt;guid&gt;</c> entry reopens a kept
    /// pasted plan (#925), a plain path opens by extension as always, and an old build reading a list
    /// with scratch entries in it skips them on its File.Exists guard (see
    /// <see cref="ScratchBufferStore"/> for why that is guaranteed). Scratch buffers share
    /// the poison defense wholesale — the entry is already off the cleared list before its
    /// buffer is read, and a buffer that fails to load is not re-added. The one exception is a
    /// file that is there but cannot be read now, which stays listed
    /// (<see cref="TryRestoreScratchTab"/>).</para>
    ///
    /// <para><b>Never in a secondary instance.</b> Everything above is written for the one
    /// instance that owns the saved session: the clear-and-save empties the owner's list on
    /// disk, and the sweep deletes buffers the owner still needs. <see cref="OpenFromStartupArgs"/>
    /// skips this method when <see cref="SingleInstance.IsSecondaryInstance"/> is set.</para>
    /// </summary>
    /// <param name="createFallbackTab">
    /// Whether an empty restore opens a fresh query tab. False when the caller is about to
    /// open a file-argument on top (#496 review) — the fallback exists so a bare launch
    /// never greets the user with an empty window, and a launch that carries a file is not
    /// that.
    /// </param>
    private void RestoreOpenPlans(bool createFallbackTab = true)
    {
        // The window read the settings a moment ago. When that failed, this may give the list in time.
        if (AppSettingsService.SaveBlocked)
        {
            AppSettingsService.Load();
            AppSettingsService.TakeTabsReadLate();
        }

        /* Snapshot first: SaveOpenPlans and this method share the live list, and the clear
           below would otherwise empty the very thing being iterated. */
        var savedTabs = _appSettings.OpenTabs.ToList();
        var savedNames = new Dictionary<string, string>(_appSettings.OpenTabNames);

        _appSettings.OpenTabs.Clear();
        _appSettings.OpenTabNames.Clear();
        AppSettingsService.Save(_appSettings);

        /* #496 orphan sweep, from the just-read snapshot and independent of the poison
           clear above. It deletes what nothing references and the user has seen, and an
           AtomicFile .tmp. Before the restore loop, so what the loop is about to read (the
           referenced set) is exactly what the sweep keeps. */
        var referencedScratch = new HashSet<Guid>();
        var referencedPlans = new HashSet<Guid>();
        foreach (var entry in savedTabs)
        {
            if (ScratchBufferStore.TryParseEntry(entry, out var referencedId))
                referencedScratch.Add(referencedId);
            else if (PastedPlanStore.TryParseEntry(entry, out var referencedPlan))
                referencedPlans.Add(referencedPlan);
        }
        /* Not when the settings file could not be read (#813): the list is then empty because it
           is unknown, and every buffer on disk would look unreferenced. Those buffers are opened
           below instead. */
        var tabsUnknown = AppSettingsService.SavedTabsUnknown;
        if (!tabsUnknown)
        {
            ScratchBufferStore.SweepAllExcept(referencedScratch);
            PastedPlanStore.SweepAllExcept(referencedPlans);
        }

        var restored = false;
        var restoredScratch = new HashSet<Guid>();
        var restoredPlans = new HashSet<Guid>();

        foreach (var entry in savedTabs)
        {
            if (ScratchBufferStore.TryParseEntry(entry, out var scratchId))
            {
                /* Add() doubling as the seen-check: a list corrupted into naming the same
                   buffer twice must not open two tabs continuing one file — their flushes
                   would silently overwrite each other forever after. */
                if (restoredScratch.Add(scratchId) && TryRestoreScratchTab(scratchId, names: savedNames))
                    restored = true;
            }
            else if (PastedPlanStore.TryParseEntry(entry, out var planId))
            {
                if (restoredPlans.Add(planId) && TryRestorePastedPlan(planId, names: savedNames))
                    restored = true;
            }
            else if (entry.StartsWith(QueryEntryPrefix, StringComparison.Ordinal))
            {
                if (RestoreFileTab(entry, entry[QueryEntryPrefix.Length..], query: true, savedNames))
                    restored = true;
            }
            else if (RestoreFileTab(entry, entry, IsSqlPath(entry), savedNames))
            {
                restored = true;
            }

            RestoreTabName(entry, savedNames);
        }

        /* Text that the list does not name and nobody has seen: the app went down before the list
           was written, or it could not be saved (#1048), or this start does not know the list
           (#813). A settings file that was only locked is not written over: once it can be read,
           its list joins this session's (KeepTabsReadLate). */
        foreach (var id in ScratchBufferStore.ListBuffers().Except(referencedScratch))
            restored |= OpenUnseen(id, ScratchBufferStore.BufferPathFor, ScratchBufferStore.EntryFor, copy => TryRestoreScratchTab(copy));

        foreach (var id in PastedPlanStore.List().Except(referencedPlans))
            restored |= OpenUnseen(id, PastedPlanStore.PathFor, PastedPlanStore.EntryFor, copy => TryRestorePastedPlan(copy));

        /* Each successful open armed the debounced writer through the tab watcher; write it
           down NOW so a crash a moment after startup still finds the session on disk. */
        FlushSessionPersist();

        if (!restored && createFallbackTab)
        {
            // Nothing to restore — open a fresh query editor like before
            NewQuery_Click(this, new RoutedEventArgs());
        }

        SayWhatWasNotOpened();
    }

    /// <summary>
    /// Says once, in the selected tab's status line, that a kept query or plan was not opened
    /// because an earlier start never finished opening it.
    /// </summary>
    private void SayWhatWasNotOpened()
    {
        var content = (MainTabControl.SelectedItem as TabItem)?.Content;
        var viewer = (content as Control)?.GetSelfAndLogicalDescendants().OfType<PlanViewerControl>().FirstOrDefault();
        if (content is not QuerySessionControl && viewer == null)
            return; // No tab to say it in. The next start does.

        var files = ScratchBufferStore.ListBuffers().Select(ScratchBufferStore.BufferPathFor)
            .Concat(PastedPlanStore.List().Select(PastedPlanStore.PathFor))
            .Where(ScratchBufferStore.TakeUnfinishedOpening)
            .ToList();
        if (files.Count == 0)
            return;

        var text = files.Count == 1
            ? $"A kept tab was not opened because the app closed while opening it. Its text is in {files[0]}"
            : $"{files.Count} kept tabs were not opened because the app closed while opening them. Their text is in {string.Join(", ", files)}";

        // Behind what the tab already says, such as why it was recovered.
        if (content is QuerySessionControl session)
        {
            session.ShowRestoreNotice(Behind(session.StatusText.Text));
        }
        else
        {
            var both = Behind(viewer!.CostText.Text);
            viewer.ShowFileNotice(both, both);
        }

        string Behind(string? said) => string.IsNullOrEmpty(said) ? text : $"{said} {text}";
    }

    /// <summary>
    /// Opens a copy of a kept file that no list names, if the user has not seen it yet. False when
    /// no tab came of it.
    /// </summary>
    private bool OpenUnseen(Guid id, Func<Guid, string> pathFor, Func<Guid, string> entryFor, Func<Guid, bool> open)
    {
        var copy = Guid.NewGuid();
        if (!ScratchBufferStore.IsUnseen(pathFor(id))
            || !ScratchBufferStore.TryCopyToOpen(pathFor(id), pathFor(copy)))
        {
            return false;
        }

        var opened = open(copy);
        ScratchBufferStore.EndOpening(pathFor(copy));
        _openedCopies[entryFor(id)] = entryFor(copy);
        return opened;
    }

    /// <summary>The entries of the copies that <see cref="OpenUnseen"/> opened, by the original's entry.</summary>
    private readonly Dictionary<string, string> _openedCopies = new();

    /// <summary>
    /// Keeps the previous session's tabs when the settings file could not be read at the start and
    /// can be now (#1048). They are not opened in the middle of this session: like the entries of
    /// <see cref="_unreadEntries"/>, they stay on the list for the next start. The name of one that
    /// is open already goes to its tab, unless the user has named that since.
    /// </summary>
    private void KeepTabsReadLate()
    {
        if (AppSettingsService.SaveBlocked)
            AppSettingsService.Load();

        if (AppSettingsService.TakeTabsReadLate() is not { } late)
            return;

        var open = CollectOpenTabEntries();
        foreach (var entry in late.Tabs.Distinct())
        {
            var name = late.Names.GetValueOrDefault(entry);
            // A copy of the buffer is open, so the original is not for the next start to open too.
            var openEntry = _openedCopies.GetValueOrDefault(entry, entry);
            if (openEntry != entry || open.Contains(openEntry))
            {
                NameOpenContent(c => GetContentSessionEntry(c) == openEntry, name);
                continue;
            }

            var isFile = !ScratchBufferStore.TryParseEntry(entry, out _) && !PastedPlanStore.TryParseEntry(entry, out _);
            var path = !isFile ? null
                : entry.StartsWith(QueryEntryPrefix, StringComparison.Ordinal) ? entry[QueryEntryPrefix.Length..]
                : entry;

            // A file with unsaved edits is open under its buffer's entry.
            if (path != null && FindOpenQuerySession(path)?.Session is { } session)
                NameOpenContent(c => c == session, name);
            else
                _unreadEntries.Add((entry, name, path));
        }
    }

    /// <summary>Gives a name to open content, docked or detached, that has none from the user.</summary>
    private void NameOpenContent(Func<Control?, bool> isIt, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || SessionContents().FirstOrDefault(isIt) is not { } content
            || _userTabNames.TryGetValue(content, out _))
        {
            return;
        }

        if (MainTabControl.Items.OfType<TabItem>().FirstOrDefault(t => t.Content == content) is { } tab)
            SetUserTabName(tab, name);
        else
            _userTabNames.AddOrUpdate(content, name);
    }

    /// <summary>
    /// Reopens a file the list names. False when no tab came of it: the file is gone, and its entry
    /// with it, or it cannot be read now (a lock, a refused read) and the entry is kept for the
    /// next start (<see cref="_unreadEntries"/>).
    /// </summary>
    private bool RestoreFileTab(string entry, string path, bool query, IReadOnlyDictionary<string, string> names)
    {
        if (!File.Exists(path))
            return false;

        var failure = query ? LoadSqlFile(path) : LoadPlanFile(path);
        if (failure is not (IOException or UnauthorizedAccessException))
            return true;

        KeepUnreadEntry(entry, names, path);
        return false;
    }

    /// <summary>Puts the saved name on the tab that <paramref name="entry"/> reopened, if it did (#924).</summary>
    private void RestoreTabName(string entry, IReadOnlyDictionary<string, string> names)
    {
        if (!names.TryGetValue(entry, out var name) || string.IsNullOrWhiteSpace(name))
            return;

        var tab = MainTabControl.Items.OfType<TabItem>()
            .FirstOrDefault(t => GetContentSessionEntry(t.Content as Control) == entry);
        if (tab != null)
            SetUserTabName(tab, name);
    }
}
