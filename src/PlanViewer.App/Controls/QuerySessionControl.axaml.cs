using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.TextMate;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using TextMateSharp.Grammars;

namespace PlanViewer.App.Controls;

public partial class QuerySessionControl : UserControl
{
    private readonly ICredentialService _credentialService;
    /* What the current connection reads its login through: it holds the login the connection
       opened with until the session connects again. A reconnect shows it in the dialog. */
    private ICredentialService _sessionCredentials;
    private readonly ConnectionStore _connectionStore;

    /// <summary>
    /// Full path on disk when the query was loaded from, or last saved to, a file.
    /// </summary>
    public string? SourceFilePath { get; set; }

    /// <summary>
    /// Opens a statement in a new query tab, connected as the session handed in is. Set by the
    /// window that gives this session a tab.
    /// </summary>
    internal Action<QuerySessionControl, string>? OpenInNewSession { get; set; }

    /// <summary>
    /// Identity of this session's persisted scratch buffer (#496), or null while it has
    /// none. Assigned by MainWindow the first time the session's unsaved content is
    /// actually written to the scratch store — not at construction, so an empty tab never
    /// mints a buffer — and carried back onto the restored session at the next start, which
    /// is what makes a restored scratch CONTINUE its buffer instead of forking a new one.
    /// Cleared when the buffer is deleted: the user chose its fate at a prompt (Don't Save,
    /// or a save that moved the content into a real file), or there is nothing unsaved left
    /// to protect.
    ///
    /// <para>On the session rather than the tab for the same reason <see cref="SourceFilePath"/>
    /// is: detach discards the TabItem and the session lives on in its own window (#473),
    /// and its buffer identity has to travel with it.</para>
    /// </summary>
    internal Guid? ScratchBufferId { get; set; }

    /// <summary>
    /// The encoding the file behind <see cref="SourceFilePath"/> declared with its byte order
    /// mark, or null for a BOM-less file and for a scratch session — both of which save as
    /// UTF-8 without a BOM, which is what every save wrote before this existed.
    ///
    /// <para>Captured at open so a save writes the bytes the file arrived with. SSMS writes
    /// .sql files as UTF-16 with a BOM; opening one read fine (File.ReadAllText honors the
    /// mark) and then the first Ctrl+S silently transcoded the whole file to UTF-8 — every
    /// byte changed, the BOM gone, without the user asking for any of it.</para>
    /// </summary>
    public Encoding? SourceFileEncoding { get; set; }

    /// <summary>
    /// SHA-256 of the bytes of <see cref="SourceFilePath"/> as this session last read or wrote
    /// them, or null with no file behind it. Compared with the disk to see a change made outside
    /// the app: the bytes and not the time, so a file that was only touched does not count.
    /// </summary>
    internal byte[]? SourceFileHash { get; set; }

    /// <summary>
    /// The last-write time and length of <see cref="SourceFilePath"/> as this session last read or
    /// wrote it, or null. Kept with a buffer of unsaved edits (#925), where
    /// <see cref="SourceFileHash"/> is what says whether the file is still the one they were made to.
    /// </summary>
    internal Services.FileStamp? SourceFileStamp { get; set; }

    /// <summary>What the file beside this session's buffer says now, so it is only written when that changes.</summary>
    internal Services.FileOrigin? PersistedOrigin { get; set; }

    /// <summary>Set once a never-saved tab's buffer is known to have no origin file beside it.</summary>
    internal bool OriginRemoved { get; set; }

    /// <summary>Set once the tab has said that its file is too big to be kept.</summary>
    internal bool SaidTooBigToKeep { get; set; }

    /// <summary>
    /// The editor text as of the last load or save. A new session starts empty, so a
    /// never-saved scratch tab with anything typed into it is dirty too (#462).
    /// </summary>
    private string _savedText = "";

    /// <summary>
    /// Whether the editor holds work that is not on disk.
    ///
    /// <para>This compares text rather than latching a "was edited" bool on the first
    /// keystroke, so typing something and typing it back out again leaves the session
    /// clean — an undo to the original is not unsaved work, and prompting about it is
    /// how a save prompt teaches people to dismiss save prompts.</para>
    /// </summary>
    public bool IsDirty => !string.Equals(QueryEditor.Text, _savedText, StringComparison.Ordinal);

    /// <summary>
    /// Raised whenever the editor text changes or the session is marked clean. The tab
    /// header subscribes to this to keep its modified marker honest; the session cannot
    /// reach its own tab, and polling <see cref="IsDirty"/> per render would be worse.
    /// </summary>
    public event EventHandler? DirtyStateChanged;

    /// <summary>
    /// Declares the current text to be what is on disk. Called after a load and after a
    /// successful save — not after a failed one, which must leave the session dirty.
    /// </summary>
    public void MarkClean()
    {
        _savedText = QueryEditor.Text;
        DirtyStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private ServerConnection? _serverConnection;
    private string? _connectionString;

    /// <summary>What the session connects with, or null when it has no connection.</summary>
    internal string? ConnectionString => _connectionString;
    private string? _selectedDatabase;

    /// <summary>
    /// The offset from UTC to the server this session is connected to, for Server time display
    /// (E5). Every connect replaces it (<see cref="BeginServerConnection"/>), and every document
    /// opened on a connection keeps the one that connection had, so a reconnect — or another
    /// session on a server in a different time zone — cannot move times that are already on
    /// screen. Never null: a session that has not connected holds an empty one, which is zero.
    /// </summary>
    private ServerUtcOffset _serverOffset = new();

    /// <summary>Set by <see cref="ReleaseOnClose"/>, for work that comes back after it.</summary>
    private bool _closedForGood;

    private int _planCounter;
    /// <summary>
    /// The run in flight, or the last one that was: the source of the query or plan capture the
    /// session started most recently. Starting another run cancels this one, so it is the only
    /// source that can still be live. Read by the editor's Escape and by closing the session.
    /// </summary>
    private CancellationTokenSource? _executionCts;

    /// <summary>
    /// Which run each loading tab is showing, so closing the tab can stop the run it owns.
    /// Weak, so a tab that is closed and forgotten takes its entry with it.
    /// </summary>
    private readonly ConditionalWeakTable<TabItem, CancellationTokenSource> _tabRuns = new();
    private ServerMetadata? _serverMetadata;
    /// <summary>
    /// Guards FetchDatabaseMetadataAsync's own stale-result race: the database picker can change
    /// again before a fetch lands, and without this whichever fetch finished last used to
    /// overwrite _serverMetadata.Database, even for a database already clicked past (E7).
    /// </summary>
    private CancellationTokenSource? _databaseMetadataCts;

    // TextMate installation for syntax highlighting
    private TextMate.Installation? _textMateInstallation;
    private CancellationTokenSource? _statusClearCts;
    private CompletionWindow? _completionWindow;

    /// <summary>
    /// The toolbar's overflow: which trailing commands have moved into the chevron menu because
    /// the row is wider than the window, and the menu they moved into.
    /// </summary>
    public Helpers.ToolbarOverflow Overflow { get; }

    public QuerySessionControl(ICredentialService credentialService, ConnectionStore connectionStore)
    {
        _credentialService = credentialService;
        _sessionCredentials = credentialService;
        _connectionStore = connectionStore;
        InitializeComponent();
        LongStatus.Follow(StatusText, slot: null, FocusShown);

        /* Icon adoption for the XAML-declared toolbar. Set here rather than in the XAML
           because a bare PathIcon's stock theme overrides the inherited foreground;
           AppIcons.MakeContent installs the corrected theme. The Actual/Estimated pair
           stays text-only on purpose: they are the primary verbs of this toolbar and no
           icon in the set says "estimated" — a lone play glyph on one of the pair would
           read as the difference between them being run-vs-not, which it is not. */
        ConnectButton.Content = Helpers.AppIcons.MakeContent(Helpers.AppIcons.Connect, "Connect");
        ToolbarOverflowButton.Content = Helpers.AppIcons.MakeIcon(Helpers.AppIcons.More);

        /* The rest of the icon-bearing buttons are also the ones allowed to leave the row when it
           runs out of width, and the menu entry that stands in for one has to wear the same icon
           and label the button does — so both are said once, here, rather than spelled out again in
           a list somewhere else that could quietly disagree.

           The order is the order they LEAVE: Format first, then backwards along the row. It is
           deliberately the reverse of the XAML's, because what the row gives up is always its tail.
           Est Plan and then Actual Plan leave last, so that neither is ever cut by the edge of a
           row too narrow for it (#944). F5 (outside a Query Store view), Ctrl+E and Ctrl+L
           run them from the row or the menu. Connect, the server label and the database picker are not in this list. */
        var collapsible = new List<Helpers.ToolbarOverflow.Item>();

        void Collapsible(Button button, StreamGeometry icon, string label, Border? groupSeparator = null)
        {
            button.Content = Helpers.AppIcons.MakeContent(icon, label);
            collapsible.Add(new Helpers.ToolbarOverflow.Item(button, icon, label, groupSeparator));
        }

        Collapsible(FormatButton, Helpers.AppIcons.Format, "Format", FormatGroupSeparator);
        Collapsible(GetActualPlanButton, Helpers.AppIcons.RunRepro, "Run Repro");
        Collapsible(CopyReproButton, Helpers.AppIcons.CopyRepro, "Copy Repro", ReproGroupSeparator);
        Collapsible(QueryStoreOverviewButton, Helpers.AppIcons.Overview, "QS Overview");
        Collapsible(QueryStoreButton, Helpers.AppIcons.QueryStore, "Query Store", QueryStoreGroupSeparator);
        Collapsible(ComparePlansButton, Helpers.AppIcons.Compare, "Compare Plans");
        Collapsible(RobotAdviceButton, Helpers.AppIcons.RobotAdvice, "Robot Advice");
        Collapsible(HumanAdviceButton, Helpers.AppIcons.HumanAdvice, "Human Advice", AdviceGroupSeparator);

        // Text only, on the row and in the menu.
        collapsible.Add(new Helpers.ToolbarOverflow.Item(ExecuteEstButton, null, "Est Plan"));
        collapsible.Add(new Helpers.ToolbarOverflow.Item(ExecuteButton, null, "Actual Plan", ExecuteGroupSeparator));

        Overflow = Helpers.ToolbarOverflow.Attach(
            ToolbarScroll, ToolbarOverflowButton, new MenuFlyout(), collapsible);

        // Initialize editor with empty text so the document is ready
        QueryEditor.Text = "";
        ZoomBox.SelectedIndex = 2; // 100%
        /* Ahead of the box's own handling, which starts from the first preset when none is selected. */
        ZoomBox.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, (_, e) =>
        {
            if (!ZoomBox.IsDropDownOpen && e.KeyModifiers == Avalonia.Input.KeyModifiers.None
                && e.Key is Avalonia.Input.Key.Up or Avalonia.Input.Key.Down)
                e.Handled = StepFromOffPresetZoom(e.Key == Avalonia.Input.Key.Down);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ZoomBox.AddHandler(Avalonia.Input.InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            if (!ZoomBox.IsDropDownOpen && ZoomBox.IsKeyboardFocusWithin && e.Delta.Y != 0)
                e.Handled = StepFromOffPresetZoom(e.Delta.Y < 0);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // The theme draws a placeholder at half strength. Here it is the editor's real size.
        ZoomBox.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<TextBlock>("PlaceholderTextBlock") is { } placeholder)
                placeholder.Opacity = 1;
        };

        SetupSyntaxHighlighting();
        SetupEditorContextMenu();

        /* Before anything can leave the document surface, the strip has to be able to show no
           selection at all; and the view bar has to be latched to the surface the session starts
           on, which is the editor. */
        MakeStripDeselectable();
        SetupViewBar();
        ApplySurface();

        // Keybindings: F5/Ctrl+E for Execute, Ctrl+L for Estimated Plan. F5 refreshes in a Query Store view.
        KeyDown += OnKeyDown;

        // Ctrl+mousewheel for font zoom — use Tunnel so it fires before ScrollViewer consumes scroll-down
        QueryEditor.AddHandler(Avalonia.Input.InputElement.PointerWheelChangedEvent, OnEditorPointerWheel, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        /* The toolbar is one non-wrapping row that scrolls when it is wider than the window, and
           Avalonia only turns a vertical wheel into horizontal scrolling when Shift is held
           (ScrollContentPresenter.OnPointerWheelChanged swaps the delta vector on Shift alone).
           A toolbar you can only pan with a modifier held is a toolbar nobody pans, so a plain
           wheel over it scrolls it. Tunnel, so the buttons underneath never eat the wheel first.

           One deliberate consequence: while the toolbar overflows, this also swallows the wheel
           over the database ComboBox, which would otherwise change the database under you. An
           accidental scroll that silently moves your execution context is the worse of the two. */
        ToolbarScroll.AddHandler(Avalonia.Input.InputElement.PointerWheelChangedEvent, OnToolbarWheel, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // Code completion
        // The text area takes the focus, not the editor around it.
        Avalonia.Automation.AutomationProperties.SetName(QueryEditor.TextArea, "Query editor");
        QueryEditor.TextArea.TextEntering += OnTextEntering;
        QueryEditor.TextArea.TextEntered += OnTextEntered;
        QueryEditor.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, OnEditorEnterPreview,
            Avalonia.Interactivity.RoutingStrategies.Tunnel);
        QueryEditor.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, OnEditorEscapePreview,
            Avalonia.Interactivity.RoutingStrategies.Tunnel);
        RunCancelButton.Content = Helpers.AppIcons.MakeContent(Helpers.AppIcons.Stop, "Cancel");

        QueryEditor.Document.Changed += OnEditorDocumentChanged;
        SqlColours.KeepOnResize(QueryEditor, () => _textMateInstallation);

        // #462: every edit is a chance for the tab's modified marker to change, in both
        // directions — an undo back to the saved text clears it again.
        QueryEditor.TextChanged += (_, _) =>
        {
            DirtyStateChanged?.Invoke(this, EventArgs.Empty);
            // The first keystroke is what takes the empty state away, and deleting the last
            // one is what brings it back.
            RefreshEmptyState();
        };

        // Focus the editor, or the plan or view in its place, when the control is attached to the visual tree
        // Re-install TextMate if it was disposed on detach (tab switching disposes it)
        AttachedToVisualTree += (_, _) =>
        {
            if (_textMateInstallation == null)
                SetupSyntaxHighlighting();

            /* Posted rather than called: while this event runs, the tab strip and window are
               still arbitrating focus, and whatever runs after this handler wins — a synchronous
               claim here loses, and the first keystrokes after Ctrl+N land nowhere (#551; the
               same in a real window on Avalonia 11 and 12, invisible headlessly because no
               arbitration runs there). One Loaded-priority hop later the layout pass is done and
               the editor's claim sticks. */
            Dispatcher.UIThread.Post(FocusAttached, DispatcherPriority.Loaded);

            /* The empty state's recent plans come off the owning window, which a session built
               moments ago cannot see yet. Attaching is when it can. */
            RefreshEmptyState();
        };

        // Dispose TextMate when detached (e.g. tab switch) to release renderers/transformers.
        /* Emptying the strip cancels the in-flight status-clear dispatch — it must not fire on a
           dead control — and, since the timer is what would have taken the message down, it is
           also the only thing that can: a session detaches when the user switches to another
           top-level tab, and whatever the strip was saying would otherwise be waiting, timer
           cancelled and therefore forever, when they came back. */
        DetachedFromVisualTree += (_, _) =>
        {
            _textMateInstallation?.Dispose();
            _textMateInstallation = null;
            ClearStatus();
        };

        /* #447: a plan appearing in — or leaving — this session changes whether Compare Plans is
           offered in every session in the window, not just this one. Watched here rather than
           called at each site that produces a plan, because the sites that produce a plan are the
           ones nobody remembers: executing a query fills in a tab that already exists, which is
           neither an Add nor a Remove and is exactly the case the first fix missed. */
        TabContentWatcher.Watch(SubTabControl, () =>
        {
            UpdateCompareButtonState();
            // A plan, Query Store grid or schema tab opening or closing decides the other half
            // of whether this session is empty.
            RefreshEmptyState();
        });

        /* The strip raises this for the seam's own writes as well as for a press on a header, and
           the press is the one arrival the seam does not already own: a selection that is not null
           IS the document surface, however it got there. The two calls below follow the strip
           rather than the surface on purpose — moving from one document to the next changes which
           plan the toolbar is talking about, and what the status strip was talking about, without
           changing the surface at all. */
        SubTabControl.SelectionChanged += (_, _) =>
        {
            if (SelectedDocument != null)
                SetSurface(SessionSurface.Documents);

            UpdatePlanTabButtonState();

            /* The strip sits above the surfaces and says nothing about which one it is talking
               about, so a message that outlives its view reads as a complaint about the view the
               user moved to. Whatever it was saying was about the view they just left. */
            ClearStatus();
        };

        /* A brand new session is the empty state's whole reason for existing, and neither the
           watcher (which only reports changes) nor a keystroke (there has been none) would say
           so. The attach above refreshes it again once there is a window to read recent plans
           from. */
        RefreshEmptyState();
    }


    // Schema context menu items — stored as fields so we can toggle visibility on menu open
    private MenuItem? _showIndexesItem;
    private MenuItem? _showTableDefItem;
    private MenuItem? _showObjectDefItem;
    private MenuItem? _lookupRefusedItem;
    private Separator? _schemaSeparator;
    private ResolvedSqlObject? _contextMenuObject;


    private enum SchemaInfoKind { Indexes, TableDefinition, ObjectDefinition }


    private (string prefix, int startOffset) GetWordBeforeCaret()
    {
        var doc = QueryEditor.Document;
        var offset = QueryEditor.CaretOffset;
        var start = offset;

        while (start > 0)
        {
            var ch = doc.GetCharAt(start - 1);
            if (char.IsLetterOrDigit(ch) || ch == '_')
                start--;
            else
                break;
        }

        return (doc.GetText(start, offset - start), start);
    }


    private bool IsAzureConnection =>
        _serverConnection != null && IsAzureServer(_serverConnection);

    private static bool IsAzureServer(ServerConnection connection) =>
        connection.ServerName.Contains(".database.windows.net", StringComparison.OrdinalIgnoreCase) ||
        connection.ServerName.Contains(".database.azure.com", StringComparison.OrdinalIgnoreCase);


    internal (AnalysisResult? Analysis, PlanViewerControl? Viewer) GetCurrentAnalysisWithViewer()
    {
        // Find the currently selected plan tab's PlanViewerControl
        if (SelectedDocument is { Content: PlanViewerControl viewer } && viewer.CurrentPlan != null)
        {
            return (ResultMapper.Map(viewer.CurrentPlan, "query editor", MetadataFor(viewer), viewer.QueryText), viewer);
        }

        // Fallback: find the most recent plan tab
        foreach (var planTab in DocumentTabs.Reverse())
        {
            if (planTab.Content is PlanViewerControl v && v.CurrentPlan != null)
            {
                /* The fallback tab's advice gets the Server Context section the selected-tab
                   path above already had, from the tab's own metadata, not the toolbar's. */
                return (ResultMapper.Map(v.CurrentPlan, "query editor", MetadataFor(v), v.QueryText), v);
            }
        }

        return (null, null);
    }


    /// <summary>
    /// Pans the fixed toolbar row when it is wider than the window. Wheel up scrolls left, the
    /// same direction the tab strip's handler moves, and a horizontal wheel (trackpad swipe)
    /// wins over the vertical one when the device sends both.
    /// </summary>
    private void OnToolbarWheel(object? sender, PointerWheelEventArgs e)
    {
        var max = Math.Max(0, ToolbarScroll.Extent.Width - ToolbarScroll.Viewport.Width);
        if (max <= 0)
            return; // whole toolbar is visible — leave the wheel to whatever is under it

        var delta = e.Delta.X != 0 ? e.Delta.X : e.Delta.Y;
        if (delta == 0)
            return;

        ToolbarScroll.Offset = new Avalonia.Vector(
            Math.Clamp(ToolbarScroll.Offset.X - (delta * 48), 0, max),
            ToolbarScroll.Offset.Y);
        e.Handled = true;
    }

    /// <summary>
    /// Pans the document strip when it holds more documents than the row is wide. Wheel up scrolls
    /// left, the same direction the toolbar above it and the window's own tab strip both move.
    /// </summary>
    /// <remarks>
    /// The ScrollViewer is inside the strip's template, so it has its own namescope and
    /// <c>FindControl</c> from here returns null for it — <paramref name="sender"/> is the handle.
    /// The handler is reachable at all only because ScrollContentPresenter leaves a wheel unhandled
    /// when it moved no offset, which is why the template keeps vertical scrolling Disabled and
    /// never touches IsScrollChainingEnabled.
    /// </remarks>
    private void DocumentStrip_PointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer strip)
            return;

        var max = Math.Max(0, strip.Extent.Width - strip.Viewport.Width);
        if (max <= 0)
            return; // every document header is visible — leave the wheel alone

        var delta = e.Delta.X != 0 ? e.Delta.X : e.Delta.Y;
        if (delta == 0)
            return;

        strip.Offset = new Avalonia.Vector(
            Math.Clamp(strip.Offset.X - (delta * 48), 0, max),
            strip.Offset.Y);
        e.Handled = true;
    }

    /* The colours the theme holds today, as literals, so a key missing from the dictionary renders
       something sane rather than nothing. Two of them are exactly what the code used to construct
       inline at each site; FallbackMuted is not, because the muted site was constructing #A0A0A0
       and the theme's muted brush is #B0B6C0 -- taking the token means taking its colour. */
    private static readonly IBrush FallbackForeground = new SolidColorBrush(Color.FromRgb(0xE4, 0xE6, 0xEB));
    private static readonly IBrush FallbackBackground = new SolidColorBrush(Color.FromRgb(0x1A, 0x1D, 0x23));
    private static readonly IBrush FallbackMuted = new SolidColorBrush(Color.FromRgb(0xB0, 0xB6, 0xC0));

    /// <summary>
    /// A theme brush by key, or <paramref name="fallback"/> when the key is not in the
    /// dictionary — so a control still renders something sane if a token is missing.
    /// </summary>
    private static IBrush Token(IResourceHost host, string key, IBrush fallback) =>
        host.TryFindResource(key, out var value) && value is IBrush brush ? brush : fallback;

    private IBrush Token(string key, IBrush fallback) => Token(this, key, fallback);

    private IBrush ForegroundToken => Token("ForegroundBrush", FallbackForeground);
    private IBrush BackgroundToken => Token("BackgroundBrush", FallbackBackground);
    private IBrush MutedToken => Token("ForegroundMutedBrush", FallbackMuted);


    public IEnumerable<(string label, PlanViewerControl viewer)> GetPlanTabs()
    {
        foreach (var tab in DocumentTabs)
        {
            if (tab.Content is PlanViewerControl viewer && viewer.CurrentPlan != null)
            {
                yield return (GetTabLabel(tab), viewer);
            }
        }
    }


}
