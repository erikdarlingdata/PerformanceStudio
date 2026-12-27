using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Helpers;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App;

public partial class MainWindow : Window
{
    private static string GetTabLabel(TabItem tab)
    {
        if (tab.Header is StackPanel sp && sp.Children.OfType<TextBlock>().FirstOrDefault() is { } tb)
            return tb.Text ?? "Tab";
        if (tab.Header is string s)
            return s;
        return "Tab";
    }

    /* The glyph refresher CreateTab subscribes onto a query session, keyed by the tab it was
       built for, so DetachTabToWindow can take exactly its own subscription off again. The
       session OUTLIVES its tab on the detach path — the tab is discarded, the session moves
       into the detached window still holding a handler that closes over the dead tab's close
       button — and redock re-subscribes through CreateTab, so every detach/redock cycle used
       to pin one more dead TabItem (visual tree and all) to the session for the session's
       lifetime. A ConditionalWeakTable rather than a Dictionary so the bookkeeping cannot
       become its own leak: a tab closed normally dies together with its session, and its
       entry evaporates with the key. */
    private readonly ConditionalWeakTable<TabItem, Action> _tabDirtyGlyphUnhooks = new();

    /* #924: the name the user gave a tab, kept with its content rather than the tab, because
       detach and redock keep the content and make a new tab. A name here is one the user typed:
       it is what SaveOpenPlans writes down next to the content's session entry. */
    private readonly ConditionalWeakTable<Control, string> _userTabNames = new();

    private TabItem CreateTab(string label, Control content)
    {
        var headerText = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12
        };

        var closeBtn = new Button
        {
            Content = CloseGlyph,
            MinWidth = 22,
            MinHeight = 22,
            Width = 22,
            Height = 22,
            Padding = new Avalonia.Thickness(0),
            FontSize = 11,
            Margin = new Avalonia.Thickness(6, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Avalonia.Thickness(0),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE4, 0xE6, 0xEB)),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Background = Brushes.Transparent,
            Children = { headerText, closeBtn }
        };

        var tab = new TabItem { Header = header, Content = content };
        closeBtn.Tag = tab;
        AutomationProperties.SetName(closeBtn, "Close tab");
        closeBtn.Click += CloseTab_Click;
        var nameTab = TabNames.Follow(tab, headerText, () => HasUnsavedChanges(tab));

        /* #462: the modified marker. Only query sessions have a dirty state, and the button
           has to re-decide on pointer-over as well as on edits, because hovering is what turns
           the dot back into a close button. */
        if (content is QuerySessionControl querySession)
        {
            void RefreshCloseGlyph() =>
                closeBtn.Content = CloseButtonGlyph(querySession.IsDirty, closeBtn.IsPointerOver);

            /* Named and written down rather than subscribed inline: of everything wired up
               here, this is the one subscription that lands on an object that can outlive the
               tab, so it is the one detach has to be able to undo — see _tabDirtyGlyphUnhooks.
               The pointer handlers below live and die with the button itself. */
            EventHandler refreshOnDirtyChange = (_, _) =>
            {
                // Read once: it compares the whole text, and this runs on every key press.
                var dirty = querySession.IsDirty;
                closeBtn.Content = CloseButtonGlyph(dirty, closeBtn.IsPointerOver);
                nameTab(dirty);
            };
            querySession.DirtyStateChanged += refreshOnDirtyChange;
            _tabDirtyGlyphUnhooks.Add(tab, () => querySession.DirtyStateChanged -= refreshOnDirtyChange);

            closeBtn.PointerEntered += (_, _) => RefreshCloseGlyph();
            closeBtn.PointerExited += (_, _) => RefreshCloseGlyph();

            // A session can arrive already modified — re-docking a detached window builds a
            // fresh tab around a session that has been edited since it left.
            RefreshCloseGlyph();

            /* #496: every top-level query session passes through here exactly when it gets
               its first tab, which makes this the one wiring point for scratch content
               persistence — same single-subscription argument as the #495 tab watcher.
               Idempotent, because redock passes the same living session through again. */
            HookScratchPersistence(querySession);

            /* And, for the same "every session, exactly here" reason, the moment it gains a
               window. Its empty state lists this window's recent plans and runs this window's
               File actions, and it cannot find the window by looking: a tab that opens behind
               the selected one is never realised, so there is no tree to walk up. */
            querySession.SetOwningWindow(this);
            // Kept when the session moves into a window of its own.
            querySession.OpenInNewSession = OpenStatementInNewSession;
        }

        // Middle-click to close
        header.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(null).Properties.PointerUpdateKind == PointerUpdateKind.MiddleButtonPressed)
            {
                _ = TryCloseTabAsync(tab);
                e.Handled = true;
            }
        };

        // Right-click context menu
        var copyPathItem = new MenuItem { Header = "Copy Path", Tag = tab };
        // Only visible when tab content has a file path
        void RefreshCopyPathVisibility() => copyPathItem.IsVisible = GetTabFilePath(tab) != null;
        RefreshCopyPathVisibility();

        /* #627: a tab that is still waiting on its capture cannot leave the strip. The run puts
           its plan in this tab when it finishes, and a tab that has been detached is off the
           screen, so the plan would land where nobody can see it. */
        var detachItem = new MenuItem { Header = "Detach to Window", Tag = tab };
        void RefreshDetachEnabled() => detachItem.IsEnabled = !IsCaptureRunning(tab.Content as Control);
        RefreshDetachEnabled();

        var contextMenu = new ContextMenu
        {
            Items =
            {
                new MenuItem { Header = "Rename Tab", Tag = new object[] { tab, header, headerText } },
                copyPathItem,
                new Separator(),
                detachItem,
                new Separator(),
                new MenuItem { Header = "Close", Tag = tab, InputGesture = new KeyGesture(Key.W, KeyModifiers.Control) },
                new MenuItem { Header = "Close Other Tabs", Tag = tab },
                new MenuItem { Header = "Close All Tabs" }
            }
        };

        /* #472: whether there is a path to copy is not a fact about the tab's birth. A scratch
           query gains one the moment it is saved, and a tab can lose one. The menu is only
           consulted when it opens, so that is when the question gets asked — the call above is
           just the answer for a menu nobody has opened yet.

           #627: Detach to Window has the same shape. A capture ends while the tab sits in the
           strip (it fails, or its plan replaces the panel), so whether the tab can leave is
           asked here too, not once at construction. */
        contextMenu.Opening += (_, _) =>
        {
            RefreshCopyPathVisibility();
            RefreshDetachEnabled();
        };

        foreach (var item in contextMenu.Items.OfType<MenuItem>())
            item.Click += TabContextMenu_Click;

        header.ContextMenu = contextMenu;

        return tab;
    }

    /// <summary>
    /// A switch of the window's tabs ends with the focus in the tab's content, not on its header
    /// and not nowhere (#954). Arrow keys along the headers keep it on the headers.
    /// </summary>
    private void KeepFocusInTheFrontTab()
    {
        // The click that selects a tab, or clicks the one in front, leaves the focus on its header.
        MainTabControl.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left)
                return;

            /* Only a header counts as that click. The empty part of the strip, its scroll bar and
               the content come through here too, and a user walking the headers with the keys is
               left there by those. */
            var onAHeader = (e.Source as Visual)?.GetSelfAndVisualAncestors()
                .OfType<TabItem>().Any(tab => MainTabControl.Items.Contains(tab)) == true;
            Dispatcher.UIThread.Post(() => FocusFrontTab(clicked: onAHeader), DispatcherPriority.Loaded);
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        // Ctrl+Tab, and a closed tab: what had the focus has left the screen.
        MainTabControl.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.Source, MainTabControl))
                Dispatcher.UIThread.Post(() => FocusFrontTab(clicked: false), DispatcherPriority.Loaded);
        };
    }

    private void FocusFrontTab(bool clicked)
    {
        if (!IsActive || FocusReturn.DialogUp(this)
            || MainTabControl.SelectedItem is not TabItem { Content: Control content })
            return;

        // A click inside the content lands on something else, and is left there.
        var onHeader = FocusManager?.GetFocusedElement() is TabItem tab && MainTabControl.Items.Contains(tab);
        if (onHeader ? clicked || !FocusReturn.OnWalkedTab(this) : FocusReturn.IsNowhere(this))
            FocusReturn.FocusContent(content);
    }

    private void CloseTab_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TabItem tab })
            return;

        /* A question comes first, and the dialog that asks it gives the focus back to what had it,
           which after a click is this button: typing goes nowhere there, and Space asks again. So
           the tab being asked about gets the focus before the question does (#991). */
        if (HasUnsavedChanges(tab))
        {
            MainTabControl.SelectedItem = tab;
            MainTabControl.UpdateLayout();
            FocusFrontContent();
        }

        _ = TryCloseTabAsync(tab);
    }

    /// <summary>Gives the focus to what the front tab holds.</summary>
    private void FocusFrontContent()
    {
        if (MainTabControl.SelectedItem is TabItem { Content: Control content })
            FocusReturn.FocusContent(content);
    }

    /// <summary>
    /// Which run each window-level loading panel is showing, so closing the tab that holds the
    /// panel can stop the run. Keyed by the panel rather than the tab because the panel is what
    /// moves if the tab is detached. Weak, so a panel that was replaced by its plan takes its
    /// entry with it.
    /// </summary>
    private readonly ConditionalWeakTable<Control, CancellationTokenSource> _loadingRuns = new();

    /// <summary>
    /// Opens a tab that shows a progress panel for a run that will fill it in later, and selects it.
    /// The run is remembered against the panel, so closing the tab cancels it: a Run Repro
    /// against a server runs with no timeout, and used to keep running there for a tab nobody
    /// could see.
    /// </summary>
    /// <remarks>
    /// Cancelled, never disposed: the panel's Cancel button and Escape handler hold the same
    /// source and can fire after anything else has.
    /// </remarks>
    internal TabItem AddLoadingTab(string label, Control loadingPanel, CancellationTokenSource run)
    {
        // Before the tab is built, so what the tab first says about its content (#627: whether it
        // can be detached) already knows the panel is a capture.
        _loadingRuns.AddOrUpdate(loadingPanel, run);
        var tab = CreateTab(label, loadingPanel);

        MainTabControl.Items.Add(tab);
        MainTabControl.SelectedItem = tab;
        UpdateEmptyOverlay();
        loadingPanel.Focus();

        return tab;
    }

    /// <summary>
    /// Whether this tab content is a capture that has not ended yet: a panel that
    /// <see cref="AddLoadingTab"/> registered, whose run has not reported an outcome.
    ///
    /// <para>#627: such a tab cannot be detached. <see cref="_loadingRuns"/> says which content is a
    /// capture, but not whether it is still going — its entries are never removed, and a run that
    /// fails leaves its panel in the tab, with the error on it and the run's source uncancelled. The
    /// panel is what knows. A run that succeeds is not a case here at all: its plan replaces the
    /// panel, so the tab's content is no longer registered.</para>
    ///
    /// <para>A registered panel that cannot say is taken as running, so any doubt keeps the tab
    /// where its run will find it.</para>
    /// </summary>
    private bool IsCaptureRunning(Control? content) =>
        content != null
        && _loadingRuns.TryGetValue(content, out _)
        && CaptureProgressPanel.From(content) is not { IsRunning: false };

    /// <summary>
    /// Gives up what a tab's content was holding, once the content is gone for good: the tab has
    /// been closed, or the detached window that held it has closed.
    /// </summary>
    /// <remarks>
    /// <para>Every plan viewer registers its plan with <see cref="PlanSessionManager"/> when it
    /// loads, and only <see cref="PlanViewerControl.Clear"/> takes it back out. Closing a tab used
    /// to remove the tab and nothing else, so the plan stayed in memory and in the MCP
    /// <c>list_plans</c> answer until the app exited. It reads the content as it is at close time,
    /// so a "Run Repro" tab that started as a spinner is released as the plan viewer that
    /// replaced it.</para>
    ///
    /// <para>Not called on detach or re-dock. There the content moves to another home and is
    /// still on screen, so its plan must stay registered.</para>
    /// </remarks>
    private void ReleaseTabContent(Control? content)
    {
        // A tab still waiting on the run that will fill it: stop the run.
        if (content != null && _loadingRuns.TryGetValue(content, out var run))
            run.Cancel();

        switch (content)
        {
            case QuerySessionControl session:
                session.ReleaseOnClose();
                break;

            // Plans opened from a file, a paste or a capture: the viewer is a child of the DockPanel
            // that carries the advice toolbar.
            case DockPanel dock:
                foreach (var viewer in dock.Children.OfType<PlanViewerControl>())
                    viewer.ReleaseOnClose();
                break;
        }
    }

    private void TabContextMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item) return;

        var headerText = item.Header?.ToString();

        switch (headerText)
        {
            case "Rename Tab":
                if (item.Tag is object[] parts)
                    StartRename((TabItem)parts[0], (StackPanel)parts[1], (TextBlock)parts[2]);
                break;

            case "Copy Path":
                if (item.Tag is TabItem pathTab)
                {
                    var path = GetTabFilePath(pathTab);
                    if (path != null)
                        _ = ClipboardHelper.TrySetTextAsync(this, path);
                }
                break;

            case "Close":
                if (item.Tag is TabItem tab)
                    _ = TryCloseTabAsync(tab);
                break;

            case "Close Other Tabs":
                if (item.Tag is TabItem keepTab)
                    _ = CloseOtherTabsAsync(keepTab);
                break;

            case "Close All Tabs":
                _ = CloseTabsAsync(MainTabControl.Items.Cast<TabItem>().ToList());
                break;

            case "Detach to Window":
                if (item.Tag is TabItem detachTab)
                    DetachTabToWindow(detachTab);
                break;
        }
    }

    /// <summary>
    /// Retitles a tab. The header is a StackPanel whose first child carries the text,
    /// which is also what StartRename edits.
    /// </summary>
    private static void SetTabLabel(TabItem tab, string label)
    {
        if (tab.Header is StackPanel header && header.Children.Count > 0 && header.Children[0] is TextBlock text)
            text.Text = label;
    }

    /// <summary>
    /// Puts a name the user gave on a tab, and keeps it for the session list (#924).
    /// </summary>
    private void SetUserTabName(TabItem tab, string name)
    {
        SetTabLabel(tab, name);
        if (tab.Content is Control content)
            _userTabNames.AddOrUpdate(content, name);
    }

    /// <summary>
    /// The file a tab was opened from, or null when nothing on disk is behind it
    /// (a pasted plan, a scratch query, a Query Store tab).
    ///
    /// <para>Every tab shape that can carry a path has to be recognised here, because this one
    /// method answers two questions: what <see cref="SaveOpenPlans"/> writes down for the next
    /// session, and whether <b>Copy Path</b> appears on the tab's context menu. A shape it does
    /// not know about loses both without saying anything.</para>
    /// </summary>
    private static string? GetTabFilePath(TabItem tab) => GetContentFilePath(tab.Content as Control);

    /// <summary>
    /// The same answer keyed on the content itself, because since #490 the question is also
    /// asked about content with no tab behind it: a detached window holds the control that WAS
    /// a tab's content, and what file backs it is a fact about the control, not the strip.
    /// </summary>
    private static string? GetContentFilePath(Control? content)
    {
        // Plans opened from file are wrapped in a DockPanel with the viewer as the last child
        if (content is DockPanel dp)
        {
            foreach (var child in dp.Children)
            {
                if (child is PlanViewerControl v)
                    return v.SourceFilePath;
            }
        }

        // Queries are the session control itself, with no wrapper around it
        if (content is QuerySessionControl session)
            return session.SourceFilePath;

        return null;
    }

    /// <summary>
    /// What marks a session-restore entry as a query on a file whose name does not say so. A start
    /// tells a query from a plan by ".sql", so query.txt listed by its path alone came back as a
    /// plan that is not valid XML, and its tab was lost. An older version finds no file by this
    /// entry and skips it, as it does with <c>scratch:</c> and <c>plan:</c>. It also writes its list
    /// without the entry, so upgrading again does not bring the tab back.
    /// </summary>
    internal const string QueryEntryPrefix = "query:";

    /// <summary>
    /// What the session-restore list records for a tab's content: the <c>scratch:&lt;guid&gt;</c>
    /// entry for a query session with a persisted buffer (#496; with a file behind it, the
    /// buffer is of its unsaved edits, #925), else the file path, else the <c>plan:&lt;guid&gt;</c>
    /// entry of a kept pasted plan (#925), else nothing. Layered ON TOP of
    /// <see cref="GetContentFilePath"/> rather than folded into it, because that method
    /// also answers Copy Path — and a scratch buffer id is precisely not a path anyone
    /// should be handed to paste somewhere.
    ///
    /// <para>The no-id case is deliberate, not a gap: an empty scratch tab has no buffer
    /// (ids are minted at first persist), and restoring a parade of blank "Query N" tabs
    /// would make persistence feel like clutter. A scratch tab earns its entry by having
    /// content on disk worth coming back for.</para>
    /// </summary>
    private static string? GetContentSessionEntry(Control? content)
    {
        if (content is QuerySessionControl { ScratchBufferId: { } id })
            return ScratchBufferStore.EntryFor(id);

        var path = GetContentFilePath(content);
        if (path != null)
            return content is QuerySessionControl && !IsSqlPath(path) ? QueryEntryPrefix + path : path;

        if (content is DockPanel dock
            && dock.Children.OfType<PlanViewerControl>().FirstOrDefault()
                is { PastedPlanId: { } planId, IsPastedPlanOnDisk: true })
        {
            return PastedPlanStore.EntryFor(planId);
        }

        return null;
    }

    private void StartRename(TabItem tab, StackPanel header, TextBlock headerText)
    {
        var textBox = new TextBox
        {
            Text = headerText.Text,
            FontSize = 12,
            MinWidth = 80,
            Padding = new Avalonia.Thickness(2, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        // Hide the text, show the textbox
        headerText.IsVisible = false;
        AutomationProperties.SetName(textBox, "Tab name");
        header.Children.Insert(0, textBox);
        textBox.Focus();
        textBox.SelectAll();

        void CommitRename()
        {
            var newName = textBox.Text?.Trim();
            var renamed = !string.IsNullOrEmpty(newName) && newName != headerText.Text;
            if (renamed)
                headerText.Text = newName;

            headerText.IsVisible = true;
            header.Children.Remove(textBox);

            if (renamed)
            {
                SetUserTabName(tab, newName!);
                // The tab watcher sees no rename, so the session save is asked for here.
                RequestSessionPersist();
            }
        }

        textBox.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter || ke.Key == Key.Escape)
            {
                if (ke.Key == Key.Escape)
                    textBox.Text = headerText.Text; // revert
                CommitRename();
                ke.Handled = true;
                // The box took the focus with it (#991).
                FocusFrontContent();
            }
        };

        textBox.LostFocus += (_, _) => CommitRename();
    }

    /// <summary>
    /// A new query tab holding <paramref name="statement"/>, connected as <paramref name="from"/> is,
    /// for a session whose editor holds a file.
    /// </summary>
    private void OpenStatementInNewSession(QuerySessionControl from, string statement)
    {
        var fromItsOwnWindow = _detachedTabContents.Contains(from);

        _queryCounter++;
        var session = new QuerySessionControl(_credentialService, _connectionStore);
        session.QueryEditor.Text = statement;
        var tab = CreateTab($"Query {_queryCounter}", session);
        MainTabControl.Items.Add(tab);
        MainTabControl.SelectedItem = tab;
        UpdateEmptyOverlay();
        session.ConnectAs(from);

        // The new tab is in this window, which may be behind the one that asked.
        if (fromItsOwnWindow)
            SurfaceWindow();
    }

    /// <summary>
    /// Gets query text from a PlanViewerControl — uses QueryText if set,
    /// otherwise concatenates StatementText from all parsed statements.
    /// </summary>
    private static string GetQueryTextFromPlan(PlanViewerControl viewer)
    {
        if (!string.IsNullOrEmpty(viewer.QueryText))
            return viewer.QueryText;

        if (viewer.CurrentPlan == null)
            return "";

        var statements = viewer.CurrentPlan.Batches
            .SelectMany(b => b.Statements)
            .Select(s => s.StatementText)
            .Where(t => !string.IsNullOrEmpty(t));

        return string.Join(Environment.NewLine, statements);
    }

    /// <summary>
    /// Detaches a tab's content into a standalone free-floating window.
    /// The window's Close button closes it permanently.
    /// A "Re-dock" button in the toolbar allows the user to explicitly return the content to a tab.
    ///
    /// <para>#473: permanently used to mean silently. A query session that leaves the tab strip
    /// takes its unsaved edit with it, out of reach of both #462 prompts, so the window gets a
    /// close guard and the session goes on the detached register until it comes back or the
    /// window closes.</para>
    /// </summary>
    /// <remarks>
    /// <para>#627: a tab whose capture is still running is not detached. The run keeps hold of the
    /// tab it started in, not of the progress panel, and puts its plan there when it finishes. A tab
    /// that had been detached got the plan in a tab nobody could see, and the detached window kept a
    /// spinner and a Cancel button for a run that was already over. The menu item is disabled for
    /// this case, and the method refuses on its own so that no other caller can bring the bug
    /// back.</para>
    /// </remarks>
    /// <returns>The detached window, or null when the tab had no content to detach or its content is a
    /// capture that is still running. The tab is left exactly where it was.</returns>
    internal Window? DetachTabToWindow(TabItem tab)
    {
        var content = tab.Content as Control;
        if (content == null) return null;

        // Before anything is taken off the tab: a refusal has to leave it as it found it.
        if (IsCaptureRunning(content)) return null;

        var label = GetTabLabel(tab);
        var pathAtDetach = GetContentFilePath(content);

        /* The session is about to leave this tab behind. Take the glyph subscription off it
           first: the handler is the one reference that would keep the discarded TabItem alive
           from the still-living session (see _tabDirtyGlyphUnhooks), and redock subscribes
           afresh through CreateTab. */
        if (_tabDirtyGlyphUnhooks.TryGetValue(tab, out var unhookDirtyGlyph))
        {
            unhookDirtyGlyph();
            _tabDirtyGlyphUnhooks.Remove(tab);
        }

        // Remove the tab
        MainTabControl.Items.Remove(tab);
        tab.Content = null;
        UpdateEmptyOverlay();

        if (content is QueryStoreHistoryControl historyControl)
            historyControl.ShowCloseButton(false);

        var detachedWindow = DetachedWindowHelper.ShowDetached(
            content,
            title: label,
            icon: this.Icon,
            backgroundBrush: (Avalonia.Media.IBrush?)this.FindResource("BackgroundBrush"),
            onRedock: c =>
            {
                ForgetDetachedTabContent(c);

                if (!IsShuttingDown)
                {
                    var newTab = CreateTab(RedockLabel(c, label, pathAtDetach), c);
                    MainTabControl.Items.Add(newTab);
                    MainTabControl.SelectedItem = newTab;
                    UpdateEmptyOverlay();
                }
            },
            onClosing: c =>
            {
                ForgetDetachedTabContent(c);

                /* #496: a detached window ACTUALLY closing is its content leaving the app by
                   the user's hand — the detached twin of TryCloseTabAsync's drop, for a
                   query's buffer and a pasted plan alike. This callback never runs on redock
                   (the helper's redocked latch returns first), so redocked content keeps both.

                   Gated off during shutdown's force-close (#496 review, third finding):
                   the walk's prompts are modal only to their own window, so the user can
                   type into a DIFFERENT detached scratch while a prompt is up — dirty,
                   never asked. OnClosed's final flush writes that buffer and lists its
                   entry; letting this drop run in the force-close storm afterwards would
                   delete the just-written buffer and leave the entry dangling. By then the
                   final write has already made every keep-or-drop decision, and skipping
                   here loses nothing: OnClosed's flush sheds clean sessions' stale buffers
                   itself. */
                if (!IsShuttingDown)
                    DropKeptContent(c);

                /* The detached twin of TryCloseTabAsync's release: this window closing is the
                   content leaving the app, so its plans have to come off the MCP session list
                   too. Not during shutdown, when the process is about to take everything with it
                   and the windows are being force-closed around a main window that is going away. */
                if (!IsShuttingDown)
                {
                    // The text of the advice is still worth reading, so it stays open and says the plan is closed.
                    if (c.FindLogicalAncestorOfType<Window>() is { } closing)
                        Services.AdviceWindowHelper.MoveAdviceWindows(closing, this);
                    ReleaseTabContent(c);
                }

                if (c is QueryStoreHistoryControl hc)
                    hc.CancelFetch();
            },
            closeGuard: DetachedQueryCloseGuard,
            // Advice asked for in a detached window is owned by it, and would close with it.
            onRedocking: window => Services.AdviceWindowHelper.MoveAdviceWindows(window, this));

        RememberDetachedTabContent(detachedWindow, content);

        /* #447 made Compare a window-wide count, and this session just left the window: the
           count it is showing is about tabs it can no longer reach. Nothing else recomputes it
           here — the session's sub-tab watcher fires on sub-tab changes only, and detaching
           changes none — so the pre-detach state stuck until the next plan landed. Recompute
           now; with no MainWindow above it any more, the method's own fallback counts the
           session's plans, which inside a detached window is the only honest answer. Redock
           needs no twin call: adding the tab back fires MainWindow's collection watcher. */
        if (content is QuerySessionControl detachedSession)
        {
            detachedSession.UpdateCompareButtonState();

            /* Off the tab strip, its empty state has no window to open files into. Redock hands
               it back through CreateTab. */
            detachedSession.SetOwningWindow(null);
            HandleDetachedQueryKeys(detachedWindow, detachedSession);
        }
        else
        {
            /* A detached plan window keeps its own Compare button, still wired to THIS window's
               picker — and the plan that just left is no longer in it, so the pair it was
               offering may no longer exist. The watcher fired on the tab's removal, which was
               before the detached register knew about this window. */
            RefreshComparePlanAvailability();
        }

        return detachedWindow;
    }

    /// <summary>
    /// The label of a re-docked tab: the name the user gave, which a save to a file takes away
    /// (#924). Without one, content that got another file while it was detached takes that
    /// file's name, as a save in a tab does. Otherwise the label it left with.
    /// </summary>
    private string RedockLabel(Control content, string label, string? pathAtDetach)
    {
        if (_userTabNames.TryGetValue(content, out var name))
            return name;

        var path = GetContentFilePath(content);
        var sameFile = path == null || (pathAtDetach != null && SamePath(path, pathAtDetach));
        return sameFile ? label : Path.GetFileName(path!);
    }
}
