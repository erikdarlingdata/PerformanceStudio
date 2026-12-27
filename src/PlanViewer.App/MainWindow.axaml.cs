using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.LogicalTree;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.App.Mcp;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App;

public partial class MainWindow : Window
{
    private readonly ICredentialService _credentialService;
    private readonly ConnectionStore _connectionStore;
    private readonly CancellationTokenSource _pipeCts = new();
    private McpHostService? _mcpHost;
    private CancellationTokenSource? _mcpCts;
    private int _queryCounter;
    private AppSettings _appSettings;
    private SettingsWindow? _settingsWindow;

    /// <summary>
    /// Set to true when the main window is closing. Detached windows check this
    /// to avoid re-docking into torn-down controls.
    /// </summary>
    internal bool IsShuttingDown { get; private set; }

    /// <summary>
    /// Whether this window's process-external startup services actually launched. Set by the
    /// launch methods themselves rather than by the <see cref="AppRuntimeMode"/> gate, so the
    /// test pinning that they stay off under the harness (#451) still fails if a future change
    /// starts one through a new path. Never read by the app.
    /// </summary>
    internal bool PipeServerStarted { get; private set; }
    internal bool StartupUpdateCheckStarted { get; private set; }
    internal bool McpServerStartAttempted { get; private set; }

    public MainWindow()
    {
        _credentialService = CredentialServiceFactory.Create();
        _connectionStore = new ConnectionStore();
        _appSettings = AppSettingsService.Load();

        // Apply user preferences on startup
        if (Enum.TryParse<TimeDisplayMode>(_appSettings.QueryStoreDefaultTimeDisplay, true, out var tdm))
            TimeDisplayHelper.Current = tdm;

        // Listen for file paths from other launches (SSMS extension, a second Studio
        // launch handing over its file) and for the #489 surface-yourself sentinel a bare
        // second launch sends instead of running a full instance.
        // Not in the test host (#451): every test window would grab the machine's single
        // SQLPerformanceStudio_OpenFile pipe slot and never release it — OnClosed never
        // runs there — racing any real Studio instance on the same box.
        // Not in a secondary instance either: the pipe belongs to the instance that owns the
        // slot. The listener retries until it gets the pipe, so a secondary would take it once
        // the owner exits, and later launches would hand their files to a window whose tabs are
        // never saved. Without it, such a launch finds no pipe, claims the slot, and runs as the
        // new owner.
        if (!AppRuntimeMode.IsTestHost && !SingleInstance.IsSecondaryInstance)
            StartPipeServer();

        InitializeComponent();

        // Check for updates on startup (non-blocking).
        // Not in the test host (#451): one GitHub hit per constructed window meant ~36
        // update checks per local test run.
        if (!AppRuntimeMode.IsTestHost)
            _ = CheckForUpdatesOnStartupAsync();

        // Build the Recent Plans submenu from saved state
        RebuildRecentPlansMenu();
        _appSettings.ReadLate += ApplySettingsReadLate;
        // The File menu, not its submenu: the items are then in place before the submenu opens.
        var fileMenu = (MenuItem)RecentPlansMenu.Parent!;
        fileMenu.SubmenuOpened += (_, e) =>
        {
            if (e.Source == fileMenu)
                ReadRecentPlansAgain();
        };

        // Wire up drag-and-drop
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);

        FocusReturn.Attach(this, () => (MainTabControl.SelectedItem as TabItem)?.Content as Control, MainMenu);

        KeepFocusInTheFrontTab();

        // Track tab changes to update empty overlay
        MainTabControl.SelectionChanged += (_, _) =>
        {
            UpdateEmptyOverlay();
            UpdateSaveQueryState();
        };

        /* #447: one subscription rather than a call at each of the sixteen places that add or
           remove a tab. Compare Plans depends on how many plans exist across the WHOLE window, so
           opening or closing any tab can change whether it is available in every OTHER tab, and a
           refresh that has to be remembered at sixteen call sites is one that gets forgotten at the
           seventeenth.

           Watching content replacement as well as the collection is the part the first attempt at
           this got wrong: Run Repro opens a tab holding a spinner and later swaps in the plan,
           so the tab that gains a plan is one this window already had.

           #490 hangs session persistence on the same watcher, for exactly the reason above: the
           open-tab list used to be written only at clean close (#468's original scope), so any
           abnormal exit — crash, task kill, an OS "shut down anyway" past the dirty-tab prompt —
           restored zero tabs. Requesting a persist at each place that opens or closes a tab is
           the same sixteen-call-sites trap #447 named; the watcher is the one place that sees
           them all. The two changes it cannot see get explicit calls instead: detached windows
           (off the tab strip — see RememberDetachedTabContent / ForgetDetachedTabContent) and a
           tab whose PATH changes while its membership does not (SaveQueryToPath, where a scratch
           gains a file). */
        TabContentWatcher.Watch(MainTabControl, () =>
        {
            RefreshComparePlanAvailability();
            UpdateSaveQueryState();
            RequestSessionPersist();
        });

        // Global hotkeys via tunnel routing so they fire before AvaloniaEdit consumes them
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers == KeyModifiers.Control)
            {
                switch (e.Key)
                {
                    case Key.N:
                        NewQuery_Click(this, new RoutedEventArgs());
                        e.Handled = true;
                        break;
                    case Key.O:
                        OpenFile_Click(this, new RoutedEventArgs());
                        e.Handled = true;
                        break;
                    case Key.S:
                        _ = SaveQueryAsync();
                        e.Handled = true;
                        break;
                    case Key.W:
                        if (MainTabControl.SelectedItem is TabItem selected)
                        {
                            _ = TryCloseTabAsync(selected);
                            e.Handled = true;
                        }
                        break;
                    case Key.V:
                        // Only intercept paste when focus is NOT in a text editor
                        if (e.Source is not TextBox && e.Source is not AvaloniaEdit.Editing.TextArea)
                        {
                            _ = PasteXmlAsync();
                            e.Handled = true;
                        }
                        break;
                    case Key.Tab:
                        var tabCount = MainTabControl.Items.Count;
                        if (tabCount > 1)
                        {
                            MainTabControl.SelectedIndex = (MainTabControl.SelectedIndex + 1) % tabCount;
                            e.Handled = true;
                        }
                        break;
                }
            }
            else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.S)
            {
                _ = SaveQueryAsAsync();
                e.Handled = true;
            }
            else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.O)
            {
                OpenQuery_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.Tab)
            {
                var tabCount = MainTabControl.Items.Count;
                if (tabCount > 1)
                {
                    MainTabControl.SelectedIndex = (MainTabControl.SelectedIndex - 1 + tabCount) % tabCount;
                    e.Handled = true;
                }
            }
            else if (e is { KeyModifiers: KeyModifiers.None, Key: Key.F10 })
            {
                // The other key for the menu bar on Windows and Linux. Avalonia has only Alt.
                if (MainMenu.IsOpen)
                    MainMenu.Close();
                else
                    MainMenu.Open();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);

        // Accept command-line argument or restore previously open plans
        OpenFromStartupArgs(SingleInstance.StartupArguments ?? []);

        /* What Program said on stderr about the pipe is said here too (#881). Once the window
           shows, so that the message is in front of it. */
        if (SingleInstance.PipeNotice is { } notice)
            Opened += (_, _) => ShowError(notice);

        // Start MCP server if enabled in settings.
        // Not in the test host (#451): this reads the user's real ~/.planview settings and,
        // when enabled there, binds a real TCP port from inside the test runner. The menu
        // item needs no fallback write — its XAML default is already "MCP Server: Off".
        if (!AppRuntimeMode.IsTestHost)
            StartMcpServer();
    }

    /// <summary>
    /// The settings file could not be read at the start and was read since: does again what the
    /// constructor did with the defaults.
    /// </summary>
    private void ApplySettingsReadLate()
    {
        // A Time Display box can have moved the mode since, and that choice stays.
        if (TimeDisplayHelper.Current.ToString() == new AppSettings().QueryStoreDefaultTimeDisplay
            && Enum.TryParse<TimeDisplayMode>(_appSettings.QueryStoreDefaultTimeDisplay, true, out var saved))
        {
            TimeDisplayHelper.Current = saved;
        }

        RebuildRecentPlansMenu();
    }

    /// <summary>
    /// Routes the files handed over on the command line — a double-clicked file association, or
    /// "PerformanceStudio.exe path" from a shell. Split from the constructor so the routing can
    /// be tested with an argv of the test's choosing.
    ///
    /// <para>Routed by extension, not straight to LoadPlanFile: every other way a path reaches
    /// this window (the pipe from a second instance, drag-and-drop, session restore) already
    /// goes through <see cref="OpenFileByExtension"/>, and RestoreOpenPlans' own doc comment
    /// describes exactly what skipping it does — "Sending a .sql file to LoadPlanFile would
    /// greet the user with 'the XML is not valid' where their query used to be." That greeting
    /// is precisely what "PerformanceStudio.exe query.sql" produced. Cold start was the one
    /// path left hard-wired to the plan loader.</para>
    /// </summary>
    internal void OpenFromStartupArgs(string[] args)
    {
        /* #489: --new-instance is a launcher directive, not a file, and it is scrubbed
           HERE as well as in Program.Main because this method consumes the raw
           Environment.GetCommandLineArgs() — Program's scrubbed copy never reaches it.
           Without this, "PerformanceStudio.exe --new-instance file.sqlplan" would find the
           flag at args[1]: it happens to fail the File.Exists guard below, but the user's
           file behind it would still be skipped and the launch would silently
           session-restore instead. */
        args = SingleInstance.StripNewInstanceFlag(args);

        /* Restore FIRST, on every cold start — then open the requested file on top, where
           it lands focused. The old either/or (file-arg launches skipped restore entirely)
           turned destructive once #495/#496 made the saved list continuously rewritten from
           live membership: a double-clicked file overwrote the list within a debounce,
           dropping scratch entries, and the NEXT launch's orphan sweep deleted the buffers
           behind them — never-chosen content destroyed by an everyday flow (#496 review,
           blocking finding). Restoring unconditionally closes that chain, and it is also
           what editors do with a double-clicked file; under #489's single instance a
           running Studio receives the file over the pipe and never re-enters this path, so
           this only changes the cold start. The restore's new-tab fallback stays out of the
           way when a file is about to open — a stray empty scratch tab beside the file the
           user asked for is nobody's intent. */
        var files = args.Skip(1).Where(File.Exists).ToList();
        var hasFileArg = files.Count > 0;

        if (SingleInstance.IsSecondaryInstance)
        {
            /* A secondary instance does not restore: one started with --new-instance beside a
               running one, or one that could not hand its work over, see Program.HandOverOrClaim.
               The saved list belongs to the instance that owns the slot, which rewrites it on
               every tab change: restoring it here would open a copy of every one of its tabs
               and share its scratch buffer ids. RestoreOpenPlans is skipped whole, not called
               with a flag, because it also clears and saves the list and sweeps the buffer
               folder — both of which would land on the owner's files. What is left is what a
               launch with nothing to restore does: the file it was given, else a new tab. */
            if (!hasFileArg)
                NewQuery_Click(this, new RoutedEventArgs());
        }
        else
        {
            RestoreOpenPlans(createFallbackTab: !hasFileArg);
        }

        // In the order given, so the last one is the one selected.
        foreach (var file in files)
            OpenFileByExtension(file);
    }

    /// <summary>
    /// Starts the listener. The arguments are the tests' own pipe and pace; the app takes the defaults.
    /// The task ends after <see cref="StopPipeServer"/>.
    /// </summary>
    internal Task StartPipeServer(
        string pipeName = SingleInstance.PipeName, string? folder = null, TimeSpan? socketCheck = null)
    {
        PipeServerStarted = true;

        var token = _pipeCts.Token;
        return Task.Run(() => SingleInstance.ListenAsync(
            () => SingleInstance.CreatePipeServer(pipeName, folder),
            ReceivePipeLine,
            SingleInstance.PipeReadLimit,
            token,
            // Off Windows the pipe is a socket file, which can be removed under a running window.
            socketFile: () => SingleInstance.PipeAddress(pipeName, folder),
            socketCheck: socketCheck), token);
    }

    internal void StopPipeServer() => _pipeCts.Cancel();

    /// <summary>What a pipe line means, <see cref="SingleInstance.Classify"/> unless a test makes it slow.</summary>
    internal Func<string?, SingleInstance.PipeMessage> ClassifyPipeLine { get; set; } = SingleInstance.Classify;

    /// <summary>
    /// Ends when the last line taken is queued for the UI thread, or is dropped. Only the listener
    /// takes lines, one at a time.
    /// </summary>
    internal Task PipeLinesQueued { get; private set; } = Task.CompletedTask;

    /// <summary>How long a line waits for the file check of the one before it, to keep their order.</summary>
    private static readonly TimeSpan PipeOrderWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Takes one line from the pipe, on the listener's task, and returns at once. The file check
    /// runs elsewhere: on a share that does not answer it can take many seconds, and the listener
    /// takes no other launch while it is here (#930). The work then goes to the UI thread, so the
    /// next sender is also taken while a plan loads or the window is still starting. Lines are acted
    /// on in the order of arrival, unless one is held up past <see cref="PipeOrderWait"/>, and a
    /// line that comes while the constructor restores the session is acted on after it.
    /// </summary>
    internal Task ReceivePipeLine(string? line)
    {
        var classify = ClassifyPipeLine;
        PipeLinesQueued = QueuePipeLineAsync(PipeLinesQueued, Task.Run(() => classify(line)), line);
        return Task.CompletedTask;
    }

    private async Task QueuePipeLineAsync(Task before, Task<SingleInstance.PipeMessage> check, string? line)
    {
        await Task.WhenAny(before, Task.Delay(PipeOrderWait)).ConfigureAwait(false);
        var kind = await check.ConfigureAwait(false);
        if (kind == SingleInstance.PipeMessage.Ignore || DroppedByTheClose(kind, line))
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (DroppedByTheClose(kind, line))
                return;

            // Nothing awaits this, so an exception here would end the app.
            try
            {
                DispatchPipeMessage(kind, line!);
            }
            catch (Exception ex)
            {
                CrashLogger.Write("MainWindow.ReceivePipeLine", ex);
            }
        });
    }

    /// <summary>True when the window is closing, which opens nothing more. The log names a lost file.</summary>
    private bool DroppedByTheClose(SingleInstance.PipeMessage kind, string? line)
    {
        if (!_pipeCts.IsCancellationRequested)
            return false;

        if (kind == SingleInstance.PipeMessage.OpenFile)
            CrashLogger.Write($"MainWindow.ReceivePipeLine: not opened, the app was closing: {line}", null);
        return true;
    }

    /// <summary>
    /// Acts on one classified pipe line, on the UI thread. Split from the pipe loop so the
    /// dispatch can be pinned by tests without a pipe (#489).
    ///
    /// <para>The classification is the compatibility contract with every sender version:
    /// an existing file path opens — what the SSMS extension and any Studio build have
    /// always sent, unchanged — the activation sentinel surfaces the window (what a bare
    /// second launch sends since #489), and anything else, including a path that stopped
    /// existing between send and receive, was already dropped silently before the
    /// classifier existed and still is.</para>
    /// </summary>
    internal void DispatchPipeMessage(SingleInstance.PipeMessage kind, string line)
    {
        switch (kind)
        {
            case SingleInstance.PipeMessage.OpenFile:
                // First, so a message about the file, or the query's own window, stays in front of this one.
                SurfaceWindow();
                OpenFileByExtension(line);
                break;

            case SingleInstance.PipeMessage.Activate:
                SurfaceWindow();
                break;
        }
    }

    /// <summary>
    /// Brings the main window back to the user after a second launch handed its work to
    /// this one (#489): restore from minimized, then activate. Deliberately minimal next
    /// to Lite's surface path — Studio never hides to a tray, so there is nothing to
    /// re-show.
    ///
    /// <para>The file-open message uses it too, where the old handler only called
    /// Activate(): a plan sent from SSMS to a minimized window used to load into a window
    /// that stayed in the taskbar.</para>
    /// </summary>
    internal void SurfaceWindow()
    {
        Helpers.DetachedWindowHelper.BringForward(this);
    }

    private void StartMcpServer()
    {
        // Set before the settings read: reading the user's real ~/.planview file is itself
        // part of what the test host must not do, so "attempted" starts here.
        McpServerStartAttempted = true;

        var settings = McpSettings.Load();
        if (!settings.Enabled)
        {
            McpStatusMenuItem.Header = "MCP Server: Off";
            return;
        }

        _mcpCts = new CancellationTokenSource();
        _mcpHost = new McpHostService(
            PlanSessionManager.Instance, _connectionStore, _credentialService, settings.Port);

        // Starting is the honest word for what is true the instant StartAsync is fired off:
        // BackgroundService.StartAsync only kicks ExecuteAsync's Task going, it does not wait
        // for Kestrel to actually bind — Running or Failed is ReportMcpStartResultAsync's call
        // once McpHostService.Started says which one actually happened.
        McpStatusMenuItem.Header = BuildMcpStatusHeader(McpServerStatus.Starting, settings.Port);

        _ = _mcpHost.StartAsync(_mcpCts.Token);
        _ = ReportMcpStartResultAsync(_mcpHost, settings.Port);
    }

    /// <summary>
    /// Waits for the background host to report how its start actually went, then resolves the
    /// menu item to Running or Failed. A cancelled Started (the window closed before Kestrel
    /// finished binding) is neither — there is nothing left to show it on, so this returns
    /// without touching the menu.
    /// </summary>
    private async Task ReportMcpStartResultAsync(McpHostService host, int port)
    {
        string? failureReason;
        try
        {
            failureReason = await host.Started;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            // The window may have closed while Started was still pending.
            if (IsShuttingDown)
                return;

            McpStatusMenuItem.Header = BuildMcpStatusHeader(
                failureReason == null ? McpServerStatus.Running : McpServerStatus.Failed,
                port,
                failureReason);
        });
    }

    /// <summary>
    /// The three states the MCP status menu item shows over a server's lifetime.
    /// </summary>
    internal enum McpServerStatus
    {
        /// <summary>StartAsync has been fired off; Kestrel has not yet said whether it bound.</summary>
        Starting,

        /// <summary>Kestrel is listening on the configured port.</summary>
        Running,

        /// <summary>Kestrel never came up — see the accompanying reason.</summary>
        Failed
    }

    /// <summary>
    /// The menu text for a status, split out from the update itself so the three outcomes can
    /// be tested without a real port or a window to read the menu off of.
    /// </summary>
    internal static string BuildMcpStatusHeader(McpServerStatus status, int port, string? failureReason = null) =>
        status switch
        {
            McpServerStatus.Starting => $"MCP Server: Starting (port {port})",
            McpServerStatus.Running => $"MCP Server: Running (port {port})",
            // A menu header reads "_" as an access key marker, so a reason taken from an
            // exception message doubles it to show it as written.
            McpServerStatus.Failed => $"MCP Server: Failed ({failureReason?.Replace("_", "__")})",
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
        };

    protected override async void OnClosed(EventArgs e)
    {
        try
        {
            IsShuttingDown = true;

            // Before the save, which can wait for seconds: a file that comes meanwhile would never open.
            StopPipeServer();

            /* The debounced writer (#490) is finished: stop its timer so a pending tick cannot
               fire into a window being torn down, and let the write below be the last word.
               It stays the authoritative final write — mostly redundant now that membership
               changes persist continuously, but it covers anything the debounce had not flushed
               yet, and it runs while the detached windows below are still open and registered,
               so their paths are in it. */
            _sessionPersistTimer?.Stop();
            _sessionPersistPending = false;

            /* #496, and the order matters: the scratch content writer drains BEFORE the final
               list write, so the list below references exactly the buffers that exist. On a
               clean close this drain only ever DELETES — every scratch tab with content was
               resolved at the #462/#469/#477 prompts by now (saved ones stopped being
               scratch, Don't-Saved ones already dropped their buffers), so what is left
               pending is at most a clean scratch shedding a stale buffer. Which is the
               invariant #496 promises: after a clean close, zero scratch buffers remain,
               because every one of them was chosen about. */
            _scratchPersistTimer?.Stop();
            FlushScratchBuffers();

            /* A plan pasted just before the close may still be on its way to disk (#925). The
               wait is before the list, which names a plan only once its file is written. */
            PastedPlanStore.Flush();

            // Save the list of currently open tabs (paths, scratch and plan entries) for session restore
            SaveOpenPlans(atExit: true);

            /* Close all detached free-floating windows. Before the first await: they close without
               asking now, so nobody may type in one while the MCP server stops (#1048). */
            if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var otherWindows = desktop.Windows.Where(w => w != this).ToList();
                foreach (var w in otherWindows)
                    w.Close();
            }

            if (_mcpHost != null && _mcpCts != null)
            {
                _mcpCts.Cancel();
                await _mcpHost.StopAsync(CancellationToken.None);
                _mcpHost = null;
            }
        }
        catch (Exception)
        {
            // Prevent unhandled exceptions from async void during shutdown
        }

        base.OnClosed(e);
    }

    /* Only a query tab has text to save. Ctrl+S elsewhere finds none and does nothing. */
    private void UpdateSaveQueryState() =>
        SaveQueryMenuItem.IsEnabled = SaveQueryAsMenuItem.IsEnabled =
            MainTabControl.SelectedItem is TabItem { Content: QuerySessionControl };

    private void UpdateEmptyOverlay()
    {
        EmptyOverlay.IsVisible = MainTabControl.Items.Count == 0;
    }

    /// <summary>
    /// Scrolls the single-row tab strip under a plain mouse wheel. Wheel up scrolls left, the
    /// same direction the session toolbar's strip moves.
    ///
    /// <para>Only plain-wheel is new: dragging the rail, Shift+wheel and a trackpad's horizontal
    /// swipe all worked the moment the strip got a ScrollViewer, and selecting a tab off-screen
    /// (Ctrl+Tab included) brings it into view on its own. Avalonia maps a vertical wheel onto a
    /// horizontal scroller only while Shift is held — ScrollContentPresenter.OnPointerWheelChanged
    /// swaps the delta vector on that modifier alone — and nobody holds Shift to reach a tab.</para>
    /// </summary>
    private void TabStrip_PointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer strip)
            return;

        var max = Math.Max(0, strip.Extent.Width - strip.Viewport.Width);
        if (max <= 0)
            return; // every tab is visible — leave the wheel alone

        var delta = e.Delta.X != 0 ? e.Delta.X : e.Delta.Y;
        if (delta == 0)
            return;

        strip.Offset = new Avalonia.Vector(
            Math.Clamp(strip.Offset.X - (delta * 48), 0, max),
            strip.Offset.Y);
        e.Handled = true;
    }


    // ── Unsaved query changes (#462) ──────────────────────────────────────

    /// <summary>
    /// Set once every tab has been asked about, so the second pass through
    /// <see cref="OnClosing"/> does not ask the whole window again.
    /// </summary>
    private bool _closeConfirmed;

    /* _closeConfirmed only latches AFTER the walk answers yes, so it does nothing about a
       second close request arriving WHILE the walk is still asking — a double-clicked X, or
       another Close() between two of the walk's dialogs (each prompt is modal, but the window
       is briefly its own again between them, and for the whole of a Save As picker). Each
       such request used to start a second concurrent walk: duplicate prompts about the same
       tabs, and a Cancel to one walk that the other never heard about. Same reentrancy class,
       and same one-latch answer, as the About window's update link (#485 review). */
    private bool _closeWalkInProgress;

    private const string CloseGlyph = "\u2715";   // ✕
    private const string ModifiedGlyph = "\u25CF"; // ●

    /// <summary>
    /// What a tab's close button shows. Dirty tabs get a filled dot, but it reverts to the
    /// × while the pointer is over the button — a marker you cannot click through is a tab
    /// you cannot close, which is the trade VS Code makes and the one Josh asked for.
    /// </summary>
    internal static string CloseButtonGlyph(bool isDirty, bool isPointerOver) =>
        isDirty && !isPointerOver ? ModifiedGlyph : CloseGlyph;

    /// <summary>
    /// Whether closing this tab would throw work away. Plan tabs are read-only, so only a
    /// query session can ever answer yes.
    /// </summary>
    internal static bool HasUnsavedChanges(TabItem tab) =>
        tab.Content is QuerySessionControl { IsDirty: true };

    /// <summary>
    /// Every tab that would lose work if the window closed right now, in tab order.
    ///
    /// <para>Deliberately not "the selected tab": the edit at risk is usually in the tab the
    /// user is not looking at, which is the whole reason a window-close prompt exists.</para>
    /// </summary>
    internal List<TabItem> TabsWithUnsavedChanges() =>
        MainTabControl.Items.OfType<TabItem>().Where(HasUnsavedChanges).ToList();

    // ── Unsaved changes in a detached window (#473) ───────────────────────

    /// <summary>
    /// The query sessions living in a detached window right now, and the window each is in.
    ///
    /// <para>A detached session is not in <see cref="MainTabControl"/>.Items, so
    /// <see cref="TabsWithUnsavedChanges"/> cannot see it: without this register the shutdown
    /// prompt honestly reports nothing to save while a dirty edit sits in another window.
    /// Detaching adds to it; re-docking and closing both take back out, which is why the
    /// register is keyed on the content control rather than on the tab it came from — by then
    /// there is no tab.</para>
    ///
    /// <para>Only query sessions go on it. Plan and Query Store windows are read-only and have
    /// nothing to lose, so there is nothing to remember about them.</para>
    /// </summary>
    private readonly List<(Window Window, QuerySessionControl Session)> _detachedQuerySessions = new();

    /// <summary>Every query session currently detached, dirty or not.</summary>
    internal IReadOnlyList<(Window Window, QuerySessionControl Session)> DetachedQuerySessions =>
        _detachedQuerySessions;

    /// <summary>
    /// EVERY top-level tab content currently detached, in detach order — plans and Query Store
    /// windows included, not just the query sessions above.
    ///
    /// <para>#490's second register, kept next to #473's because they answer different
    /// questions. The prompt register above only cares about content that can lose an edit;
    /// session persistence cares about content that came from a FILE, and a detached plan is
    /// exactly that — file-backed, read-only, and invisible to a save list built by walking
    /// MainTabControl. Sub-tab detaches (a plan torn out of a query session's sub-tab strip)
    /// stay off both registers on purpose: their session's own tab is still docked and already
    /// carries the path.</para>
    /// </summary>
    private readonly List<Control> _detachedTabContents = new();

    /// <summary>
    /// Books a detached top-level tab's content into both registers. Named for the content
    /// rather than the session since #490: persistence needs every detached tab remembered,
    /// and only the #473 prompt half is query-session-only.
    /// </summary>
    internal void RememberDetachedTabContent(Window window, Control content)
    {
        _detachedTabContents.Add(content);

        if (content is QuerySessionControl session)
            _detachedQuerySessions.Add((window, session));

        /* This register is half of what CollectOpenTabEntries reads (the tab strip is the other
           half), so a change to it is a membership change the tab watcher cannot see. Detach
           itself also removed a tab — the watcher fired — but by the time the debounced write
           flushes, this entry exists; the debounce is quietly doing ordering work here, since
           a synchronous write at the watcher's moment would have landed in the gap between
           Items.Remove and this call and dropped the detached file. */
        RequestSessionPersist();
    }

    /// <summary>
    /// Takes a detached tab's content back off both registers — on redock, and on the detached
    /// window actually closing.
    /// </summary>
    internal void ForgetDetachedTabContent(Control content)
    {
        _detachedTabContents.Remove(content);

        if (content is QuerySessionControl session)
            _detachedQuerySessions.RemoveAll(d => d.Session == session);

        /* Redock re-adds a tab and the watcher sees that; a detached window closed by its own
           X changes no tab at all, and this is the only place that knows the file left the
           app. One debounced write covers both. */
        RequestSessionPersist();
    }

    /// <summary>
    /// Whether closing a detached window has to stop and ask.
    ///
    /// <para>Static and pure so the decision is testable without a window to click, the same
    /// trade <see cref="DecideClose"/> makes. Three ways to answer no, and each one matters:
    /// read-only content (a plan, a Query Store window) has nothing to save, an unmodified
    /// session has nothing to save, and once the app is shutting down the question has already
    /// been asked — <see cref="ConfirmWindowCloseAsync"/> asks it while the main window is
    /// still up, precisely so that <see cref="OnClosed"/> can force these windows shut without
    /// raising a dialog over a window that no longer exists.</para>
    /// </summary>
    internal static bool DetachedContentNeedsSavePrompt(Control content, bool isShuttingDown) =>
        !isShuttingDown && content is QuerySessionControl { IsDirty: true };

    /// <summary>
    /// The close guard handed to every detached window. Returning null is the whole read-only
    /// path: no prompt, no cancelled close, no detour.
    /// </summary>
    internal Task<bool>? DetachedQueryCloseGuard(Control content, Window detachedWindow) =>
        DetachedContentNeedsSavePrompt(content, IsShuttingDown)
            ? ConfirmDetachedCloseAsync((QuerySessionControl)content, detachedWindow)
            : null;

    /// <summary>
    /// Asks about a detached session, owned by the window that is being closed rather than by
    /// the main one — the answer is about that window's content, and a prompt parented to a
    /// window behind it is a prompt nobody can see. The file picker a Save As needs is taken
    /// from the same window for the same reason.
    /// </summary>
    /// <returns>Whether the close may proceed.</returns>
    private async Task<bool> ConfirmDetachedCloseAsync(
        QuerySessionControl session, Window owner, List<(QuerySessionControl Session, string Text)>? discards = null)
    {
        // Same early out ConfirmCloseAsync has.
        if (!session.IsDirty)
            return true;

        // Show what is being asked about. The taskbar can close a window that is minimized.
        Helpers.DetachedWindowHelper.BringForward(owner);

        var choice = await UnsavedChangesDialog.ShowAsync(owner, owner.Title ?? "this query");

        return await ResolveCloseChoiceAsync(choice, tab: null, session, owner.StorageProvider, discards);
    }

    /// <summary>
    /// Every detached window that would lose work if the app closed right now.
    /// </summary>
    internal List<(Window Window, QuerySessionControl Session)> DetachedSessionsWithUnsavedChanges() =>
        _detachedQuerySessions.Where(d => d.Session.IsDirty).ToList();

    /// <summary>
    /// Everything closing the app would throw away, in the order it will be asked about: the
    /// tabs first in tab order, then the detached windows.
    ///
    /// <para>One list rather than two walks, because two walks is how the second one gets
    /// forgotten — which is the whole of #473. <c>Tab</c> is null for a detached session; there
    /// is no tab, and <c>Owner</c> is the window that has to own its prompt.</para>
    /// </summary>
    internal List<(TabItem? Tab, QuerySessionControl Session, Window Owner)> UnsavedWorkOnClose()
    {
        var work = new List<(TabItem? Tab, QuerySessionControl Session, Window Owner)>();

        foreach (var tab in TabsWithUnsavedChanges())
            work.Add((tab, (QuerySessionControl)tab.Content!, this));

        foreach (var detached in DetachedSessionsWithUnsavedChanges())
            work.Add((null, detached.Session, detached.Window));

        return work;
    }

    /// <summary>
    /// Whether closing the main window has anything to ask about at all. Tabs and detached
    /// windows both count: "Detach to Window" is not a way to opt out of being asked.
    /// </summary>
    internal bool CloseNeedsConfirmation() => UnsavedWorkOnClose().Count > 0;

    /// <summary>
    /// What the close path does with an answer to the prompt.
    /// </summary>
    internal enum CloseAction
    {
        /// <summary>Proceed with the close.</summary>
        Close,

        /// <summary>Leave the tab, and the window, alone.</summary>
        Cancel,

        /// <summary>Overwrite the file the session came from, then close.</summary>
        SaveInPlace,

        /// <summary>Ask where to put it first, then close if it was actually written.</summary>
        SaveAs
    }

    /// <summary>
    /// Turns an answer into an action, split out from the dialog so the decision can be
    /// tested without a window to click. A never-saved scratch tab has nowhere to write, so
    /// its Save has to become a Save As rather than silently doing nothing.
    /// </summary>
    internal static CloseAction DecideClose(UnsavedChangesChoice choice, bool hasFile) => choice switch
    {
        UnsavedChangesChoice.Cancel => CloseAction.Cancel,
        UnsavedChangesChoice.DontSave => CloseAction.Close,
        _ => hasFile ? CloseAction.SaveInPlace : CloseAction.SaveAs
    };

    /// <summary>
    /// Asks about a tab if it needs asking about. Returns whether the close may proceed —
    /// false means the user cancelled, or a save they asked for failed.
    /// </summary>
    private async Task<bool> ConfirmCloseAsync(
        TabItem tab, List<(QuerySessionControl Session, string Text)>? discards = null)
    {
        if (!HasUnsavedChanges(tab))
            return true;

        var session = (QuerySessionControl)tab.Content!;

        MainTabControl.SelectedItem = tab; // show what is being asked about
        SurfaceWindow();
        var choice = await UnsavedChangesDialog.ShowAsync(this, GetTabLabel(tab));

        return await ResolveCloseChoiceAsync(choice, tab, session, storage: null, discards);
    }

    /// <summary>
    /// Acts on the answer to an unsaved-changes prompt, docked and detached alike — the two
    /// switches this replaces had drifted into near-twins, and #496 needed a THIRD copy or
    /// one shared resolution point. The point matters beyond deduplication: #496's
    /// delete-on-choice hooks the RESOLUTION of an answer, not the dialog that collected
    /// it, so every prompt — tab close, detached close, the shutdown and restart walks —
    /// honors Don't Save identically by construction. Internal so a test can also drive an
    /// answer in directly, without a dialog to raise clicks on.
    /// </summary>
    /// <param name="tab">Null for a detached session, which has no tab to retitle (#473).</param>
    /// <param name="storage">
    /// The picker a Save As should come off of — the detached window's own, so the dialog
    /// lands where the user is looking (#473). Null means this window's.
    /// </param>
    /// <param name="discards">
    /// Given by the close walk, which can still be cancelled after this answer: a Don't Save is
    /// noted here, with the text it was about, and the walk drops the buffer once every answer
    /// is in. Null drops at once, which is right for one tab or window closing on its own.
    /// </param>
    /// <returns>Whether the close may proceed.</returns>
    internal async Task<bool> ResolveCloseChoiceAsync(
        UnsavedChangesChoice choice, TabItem? tab, QuerySessionControl session, IStorageProvider? storage,
        List<(QuerySessionControl Session, string Text)>? discards = null)
    {
        switch (DecideClose(choice, session.SourceFilePath != null))
        {
            case CloseAction.Cancel:
                return false;

            case CloseAction.Close:
                /* #496, the chose half of chose-vs-never-got-to-choose: Don't Save is the
                   user explicitly answering "this content may die" — the one signal the
                   crash-protection buffer must obey, or a discarded query would resurrect
                   at the next start and the prompt's answer would mean nothing. The same for
                   discarded edits to a file (#925): the file then opens as it is on disk. */
                if (discards == null)
                    DropScratchBuffer(session);
                else
                    discards.Add((session, session.QueryEditor.Text));
                return true;

            case CloseAction.SaveInPlace:
                // SaveQueryToPath retires any scratch buffer itself — content saved is content chosen.
                // Asks first if the file changed on disk; Cancel there is "not saved", and the close stops.
                return await SaveQueryAskingAsync(tab, session, session.SourceFilePath!);

            default: // SaveAs — DecideClose sends a scratch session's Save here, since it has no path yet.
                return await SaveQueryAsAsync(tab, session, storage);
        }
    }

    /// <summary>
    /// Closes one tab, asking first. Returns false when the close was refused, so callers
    /// closing several tabs can stop rather than plough on past a Cancel.
    /// </summary>
    private async Task<bool> TryCloseTabAsync(TabItem tab)
    {
        if (!await ConfirmCloseAsync(tab))
            return false;

        MainTabControl.Items.Remove(tab);

        /* Every way of closing a tab ends here — the ✕, middle-click, Ctrl+W and the context
           menu's Close, Close Other Tabs and Close All Tabs — so this is the one place that has
           to let go of what the tab's content was holding. */
        ReleaseTabContent(tab.Content as Control);

        /* #496: a tab that actually left the strip has had its fate decided. For a query it was
           answered at the prompt above (where Don't Save already dropped and a save dropped
           too, so this is a no-op), or it was clean and therefore never asked: a tab closed
           inside the content debounce can still have a stale buffer on disk that would
           otherwise sit there until the next startup sweep. A pasted plan's kept copy goes
           here too (#925): closing its tab is how the user ends it. */
        DropKeptContent(tab.Content as Control);

        UpdateEmptyOverlay();
        return true;
    }

    /// <summary>
    /// Closes a run of tabs. Cancelling any one of them abandons the rest: "close all tabs"
    /// answered with Cancel means the user changed their mind about all of them, not about
    /// that one.
    /// </summary>
    private async Task CloseTabsAsync(IEnumerable<TabItem> tabs)
    {
        foreach (var tab in tabs.ToList())
        {
            if (!await TryCloseTabAsync(tab))
                return;
        }
    }

    /// <summary>
    /// Closes everything but one tab, then puts the survivor back in front — it may not have
    /// been the selected tab, and <see cref="ConfirmCloseAsync"/> moves the selection around
    /// to show what it is asking about.
    /// </summary>
    private async Task CloseOtherTabsAsync(TabItem keepTab)
    {
        await CloseTabsAsync(MainTabControl.Items.OfType<TabItem>().Where(t => t != keepTab));

        if (MainTabControl.Items.Contains(keepTab))
            MainTabControl.SelectedItem = keepTab;
    }

    /// <summary>
    /// Holds the window open long enough to ask about every modified tab.
    ///
    /// <para>The prompt is async and Closing is not, so the first pass cancels the close
    /// outright and re-issues it from <see cref="ConfirmWindowCloseAsync"/> once every tab
    /// has answered. Anything that is not a query tab, and any window with nothing modified,
    /// closes on the first pass without a detour.</para>
    ///
    /// <para>#473: "every tab" is not everything. A detached session is off the tab strip and
    /// still holds unsaved work, so <see cref="CloseNeedsConfirmation"/> counts those too.</para>
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_closeConfirmed && CloseNeedsConfirmation())
        {
            /* The cancel is unconditional — a close arriving mid-walk must not fall through
               to base and succeed while the walk is still asking — but only the FIRST one may
               start a walk. The latch check lives inside this branch on purpose: the walk's
               own Close() at the end re-enters here with _closeWalkInProgress still true, and
               it has to sail through on _closeConfirmed above, not be swallowed as a
               duplicate. */
            e.Cancel = true;

            if (!_closeWalkInProgress)
            {
                _closeWalkInProgress = true;
                _ = ConfirmWindowCloseAsync();
            }

            return;
        }

        base.OnClosing(e);
    }

    private async Task ConfirmWindowCloseAsync()
    {
        try
        {
            if (!await ConfirmAllUnsavedWorkAsync())
                return; // one Cancel cancels the shutdown

            _closeConfirmed = true;
            Close();
        }
        finally
        {
            /* Cleared however the walk ends — confirmed, cancelled, or a prompt that threw —
               so a cancelled shutdown leaves the X able to start a fresh walk. */
            _closeWalkInProgress = false;
        }
    }

    /// <summary>
    /// Asks about every piece of unsaved work in the app, and answers whether whatever is
    /// about to destroy that work may proceed.
    ///
    /// <para>Split out of <see cref="ConfirmWindowCloseAsync"/> because the window close is
    /// not the only way the process ends: the About window's Velopack "Restart Now" calls
    /// ApplyUpdatesAndRestart, which exits without ever raising Closing — so #462's and
    /// #473's walk never ran on that route and dirty edits were discarded without a word.
    /// This is only the walk: it does not latch <see cref="_closeConfirmed"/> and does not
    /// Close, so the restart path can take the answer without the close's bookkeeping.</para>
    ///
    /// <para>#473: the sessions that are no longer tabs are asked about here, while every
    /// window is still up, rather than from OnClosed where they are force-closed. By then the
    /// main window is gone and the app is on its way out — a dialog raised there is at best a
    /// window nobody expects and at worst a shutdown that never finishes. Asking here is what
    /// earns DetachedContentNeedsSavePrompt the right to wave that force-close through.</para>
    /// </summary>
    /// <returns>False the moment anyone answers Cancel, or a save they asked for fails.</returns>
    internal async Task<bool> ConfirmAllUnsavedWorkAsync()
    {
        /* A Don't Save answered early in the walk takes effect only when the whole walk has
           succeeded (#813). Dropping the buffer at the answer left a tab that a later Cancel kept
           open with no crash protection until its next edit. */
        var discards = new List<(QuerySessionControl Session, string Text)>();

        /* Looked up again after every answer: a prompt blocks only its own window, so the user can
           type in another one meanwhile (#1048). A Don't Save holds until that text changes. */
        while (UnsavedWorkOnClose().FirstOrDefault(w =>
                   !discards.Any(d => d.Session == w.Session && d.Text == w.Session.QueryEditor.Text))
               is { Session: not null } work)
        {
            var mayClose = work.Tab != null
                ? await ConfirmCloseAsync(work.Tab, discards)
                : await ConfirmDetachedCloseAsync(work.Session, work.Owner, discards);

            if (!mayClose)
                return false;
        }

        // Whatever is still unsaved here was answered Don't Save as it stands now.
        foreach (var (session, _) in discards)
            DropScratchBuffer(session);

        return true;
    }


    private void Exit_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private async void Settings_Click(object? sender, RoutedEventArgs e)
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }

        // Fills _appSettings in when the file could not be read before and can be now.
        AppSettingsService.Load();
        _settingsWindow = new SettingsWindow(_appSettings);
        _settingsWindow.SettingsSaved += settings =>
        {
            _appSettings = settings;
        };
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;

        // Modal: Settings owns the interaction until it closes, so its own child prompts
        // (the unsaved-changes discard dialog) cannot be talked over from this window.
        await _settingsWindow.ShowDialog(this);
    }

    private void About_Click(object? sender, RoutedEventArgs e)
    {
        var about = new AboutWindow();
        about.ShowDialog(this);
    }

    private static readonly string[] _supportedExtensions = { ".sqlplan", ".xml", ".sql" };

    /// <summary>
    /// Re-decides whether Compare Plans is offered, for every Compare button in the window (#447).
    ///
    /// <para>The button used to be enabled from a session's OWN plan count, so two queries in two
    /// separate sessions — one plan each — left it disabled in both, even though comparing them is
    /// exactly what it is for. The plans were always reachable: <see cref="CollectAllPlanTabs"/>
    /// spans sessions and is what the file-mode Compare button has always used, which is why saving
    /// a plan and reopening it worked around this.</para>
    ///
    /// <para>The plan-tab toolbar's own Compare button was left out of that fix and was never
    /// disabled at all: with one plan open it looked available, and clicking it did nothing
    /// whatsoever — <see cref="ShowCompareDialog"/> returns early and silently. It is refreshed
    /// here too now, from the same count, so the two toolbars cannot disagree.</para>
    /// </summary>
    internal void RefreshComparePlanAvailability()
    {
        var comparable = CollectAllPlanTabs().Count >= 2;

        foreach (var item in MainTabControl.Items)
            ApplyCompareAvailability((item as TabItem)?.Content as Control, comparable);

        /* Detached PLAN windows keep their toolbar, and the button on it still opens THIS
           window's picker — which cannot see the detached plan itself — so the window-wide
           count is the honest answer there too. Left out, a plan window detached while a pair
           existed kept an enabled button after the pair stopped existing.

           Detached SESSIONS are deliberately not in this loop: their button falls back to their
           own picker over their own plans, and QuerySessionControl.UpdateCompareButtonState
           answers for them from that count (#447). */
        foreach (var content in _detachedTabContents.OfType<DockPanel>())
            ApplyCompareAvailability(content, comparable);
    }

    /// <summary>
    /// Applies the window-wide answer to whatever Compare button one tab's content owns: a query
    /// session has a named one in its own toolbar, and a plan tab has the code-built one from
    /// <see cref="CreatePlanTabContent"/>.
    /// </summary>
    private static void ApplyCompareAvailability(Control? content, bool comparable)
    {
        if (content is QuerySessionControl session)
        {
            session.SetCompareAvailability(comparable);
            return;
        }

        if (content is not DockPanel dock || PlanToolbarRow(dock) is not { } toolbar) return;

        foreach (var button in toolbar.Children.OfType<Button>())
        {
            if (button.Name == ComparePlansButtonState.Name)
                ComparePlansButtonState.Apply(button, comparable);
        }
    }

    /// <summary>The Compare Plans picker's name for a plan in a query tab.</summary>
    private static string SessionPlanLabel(string sessionLabel, string planLabel) => $"{sessionLabel} > {planLabel}";

    /// <summary>
    /// The picker's name for <paramref name="viewer"/>'s plan, also for one in a detached window,
    /// which the picker does not list and whose window title stands for the tab. Null while the
    /// viewer is in no tab and no window.
    /// </summary>
    internal static string? PickerLabelFor(PlanViewerControl viewer)
    {
        if (viewer.FindLogicalAncestorOfType<QuerySessionControl>() is { } session)
        {
            var planLabel = HomeLabel(viewer);
            var sessionLabel = HomeLabel(session);
            return planLabel == null || sessionLabel == null ? null : SessionPlanLabel(sessionLabel, planLabel);
        }

        return HomeLabel(viewer);
    }

    /// <summary>The header of the nearest tab around <paramref name="content"/>, or its window's title.</summary>
    private static string? HomeLabel(Control content)
    {
        for (var parent = content.GetLogicalParent(); parent != null; parent = parent.GetLogicalParent())
        {
            if (parent is TabItem tab) return GetTabLabel(tab);
            if (parent is Window window) return window is MainWindow ? null : window.Title;
        }
        return null;
    }

    internal List<(string label, PlanViewerControl viewer)> CollectAllPlanTabs()
    {
        var entries = new List<(string label, PlanViewerControl viewer)>();

        foreach (var item in MainTabControl.Items)
        {
            if (item is not TabItem tab) continue;

            // File-mode tabs: DockPanel containing PlanViewerControl
            if (tab.Content is DockPanel dock)
            {
                var viewer = dock.Children.OfType<PlanViewerControl>().FirstOrDefault();
                if (viewer?.LoadedPlan != null)
                {
                    var label = GetTabLabel(tab);
                    entries.Add((label, viewer));
                }
            }

            // Query session tabs: iterate sub-tabs
            if (tab.Content is QuerySessionControl session)
            {
                var sessionLabel = GetTabLabel(tab);
                foreach (var (planLabel, viewer) in session.GetPlanTabs())
                {
                    entries.Add((SessionPlanLabel(sessionLabel, planLabel), viewer));
                }
            }
        }

        return entries;
    }


    // ── Recent Plans & Session Restore ────────────────────────────────────


    /// <summary>
    /// One modal for everything that goes wrong outside a file operation — a plan that is not
    /// a plan, a clipboard with nothing in it, advice that could not be built.
    ///
    /// <para>Shown ownerless until this window is visible, for the same reason ShowFileError is.
    /// Both the command-line open and the restore of the previous session's tabs run from the
    /// constructor, so a plan file that fails XML validation at startup reaches here before there
    /// is anything to be modal over, and ShowDialog against a window that has not been shown
    /// throws rather than reporting the problem it was called about.</para>
    /// </summary>
    private void ShowError(string message, Window? owner = null)
    {
        var over = owner is { IsVisible: true } ? owner : this;
        var dialog = new Window
        {
            Title = "Performance Studio",
            Width = 450,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Icon = this.Icon,
            Background = (IBrush)this.FindResource("BackgroundBrush")!,
            Foreground = (IBrush)this.FindResource("ForegroundBrush")!
        };

        /* Enter and Esc both dismiss it. It used to have no way out but the titlebar X, and Alt+Tab
           could park it over the app indefinitely. */
        Helpers.DialogKeys.SetMessage(dialog, over, new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13
        });

        if (over.IsVisible)
            dialog.ShowDialog(over);
        else
            dialog.Show();
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        // Before the first await, so the flag is visible to a caller synchronously.
        StartupUpdateCheckStarted = true;

        try
        {
            await Task.Delay(5000); // Don't slow down startup

            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                System.Runtime.InteropServices.OSPlatform.Windows))
            {
                try
                {
                    var mgr = new Velopack.UpdateManager(
                        new Velopack.Sources.GithubSource(
                            "https://github.com/erikdarlingdata/PerformanceStudio", null, false));

                    var update = await mgr.CheckForUpdatesAsync();
                    if (update != null)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            Title = $"Performance Studio, update v{update.TargetFullRelease.Version} available (Help > About)";
                        });
                        return;
                    }
                }
                catch
                {
                    // Velopack not available — fall through
                }
            }

            var currentVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version
                ?? new Version(0, 0, 0);
            var result = await UpdateChecker.CheckAsync(currentVersion);
            if (result.UpdateAvailable)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Title = $"Performance Studio, update {result.LatestVersion} available (Help > About)";
                });
            }
        }
        catch
        {
            // Never crash on update check
        }
    }
}
