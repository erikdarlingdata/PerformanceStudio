using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Media;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class QueryStoreGridControl : UserControl
{
    private readonly ServerConnection _serverConnection;
    private readonly ICredentialService _credentialService;
    /// <summary>
    /// The offset holder of the connection this grid was opened on (E5). Kept for the grid's whole
    /// life and handed to everything it builds — rows, slicer, ribbon, History — because they show
    /// this server's data, whichever connection the session is on by the time they draw.
    /// </summary>
    private readonly ServerUtcOffset _serverOffset;
    private string _connectionString;
    private string _database;
    /// <summary>
    /// The newest fetch's source. Never null, so whatever starts under it (the wait stats of a panel
    /// being opened) has a token that the next fetch or database switch cancels.
    /// </summary>
    private CancellationTokenSource _fetchCts = new();
    /// <summary>
    /// The check of the newest database pick. A newer pick cancels it, so only the newest pick can
    /// switch the grid, whichever check finishes first. See <see cref="QsDatabase_SelectionChanged"/> (E6).
    /// </summary>
    private CancellationTokenSource? _databaseCheckCts;
    /// <summary>What the status strip said when a database check began, for a pick that is called off.</summary>
    private string _statusBeforeCheck = "";
    /// <summary>
    /// Why a pick was refused while a fetch was still running. That fetch writes its own status when
    /// it lands, and then puts this in front of it. A fetch the user starts afterwards clears it.
    /// </summary>
    private string? _refusedPickReason;
    private ObservableCollection<QueryStoreRow> _rows = new();
    private ObservableCollection<QueryStoreRow> _filteredRows = new();
    private readonly Dictionary<string, ColumnFilterState> _activeFilters = new();
    /// <summary>
    /// Column id → the filter a "Search server" promotion kept on the grid beside the server criterion.
    /// Closing that criterion's chip removes it again, if it is still the one in <see cref="_activeFilters"/>.
    /// </summary>
    private readonly Dictionary<string, ColumnFilterState> _promotedColumnFilters = new();
    /// <summary>Column id → the header text shown in the grid, for user-facing filter labels.</summary>
    private readonly Dictionary<string, string> _columnLabels = new();
    private Popup? _filterPopup;
    private ColumnFilterPopup? _filterPopupContent;
    private string? _sortedColumnTag;
    private bool _sortAscending;
    private DateTime? _slicerStartUtc;
    private DateTime? _slicerEndUtc;
    private int _slicerDaysBack = 30;
    private string _lastFetchedOrderBy = "cpu";
    private bool _initialOrderByLoaded;
    private bool _suppressRangeChanged;
    /// <summary>True while a fetch loads its own slicer, which raises the range change that asks for
    /// its plans: that is the same fetch, not one the user started.</summary>
    private bool _loadingSlicer;
    private string? _waitHighlightCategory;
    /// <summary>The wait category the rows are sorted by (the chart's double-click), in place of a
    /// column. Null when the sort is a column's, or there is none. A fetch of the same view keeps it:
    /// a header click, or a change of Group By, Order by or database, ends it.</summary>
    private string? _waitSortCategory;
    private const int AutoSelectTopN = 1; // number of rows auto-selected after each fetch
    private bool _waitStatsSupported;  // false until version + capture mode confirmed
    private bool _waitStatsEnabled = true;
    private bool _waitPercentMode;
    private QueryStoreGroupBy _groupByMode = QueryStoreGroupBy.QueryHash;
    private List<QueryStoreRow> _groupedRootRows = new(); // top-level rows for grouped mode

    public event EventHandler<List<QueryStorePlan>>? PlansSelected;
    public event EventHandler<string>? DatabaseChanged;

    public string Database => _database;

    /* What a database pick, a fetch and its wait stats ask the server, so a test can hold each
       answer and choose the order they land in. */
    internal Func<string, CancellationToken, System.Threading.Tasks.Task<(bool Enabled, string? State, bool ReadOnlyReplica)>> QueryStoreCheck { get; set; }
        = QueryStoreService.CheckEnabledAsync;
    internal Func<string, CancellationToken, System.Threading.Tasks.Task<bool>> WaitCaptureCheck { get; set; }
        = QueryStoreService.IsWaitStatsCaptureEnabledAsync;
    internal Func<string, CancellationToken, System.Threading.Tasks.Task<List<QueryStorePlan>>>? TopPlansFetcher { get; set; }
    /// <summary>The flag says whether the plans behind the groups are asked for.</summary>
    internal Func<string, bool, CancellationToken, System.Threading.Tasks.Task<QueryStoreGroupedResult>>? GroupedFetcher { get; set; }
    internal Func<string, CancellationToken, System.Threading.Tasks.Task<List<QueryStoreTimeSlice>>>? TimeSliceFetcher { get; set; }
    internal Func<string, string[]?, CancellationToken, System.Threading.Tasks.Task<List<WaitCategoryTotal>>>? GlobalWaitsFetcher { get; set; }
    internal Func<IReadOnlyList<long>, IDictionary<long, double>?, string[]?, CancellationToken,
        System.Threading.Tasks.Task<List<(long PlanId, WaitCategoryTotal Wait)>>>? PlanWaitsFetcher { get; set; }
    internal Func<string, string[]?, CancellationToken, System.Threading.Tasks.Task<List<WaitCategoryTimeSlice>>>? RibbonFetcher { get; set; }

    /// <summary>What Top N stands for, also while its box is empty or holds a text it refuses.</summary>
    private int _topN;

    public QueryStoreGridControl(ServerConnection serverConnection, ICredentialService credentialService,
        ServerUtcOffset serverOffset, string initialDatabase, List<string> databases, bool supportsWaitStats = false)
    {
        _serverConnection = serverConnection;
        _credentialService = credentialService;
        _serverOffset = serverOffset;
        _database = initialDatabase;
        _connectionString = serverConnection.GetConnectionString(credentialService, initialDatabase);
        _waitStatsSupported = supportsWaitStats;

        var userSettings = AppSettingsService.Load();
        _slicerDaysBack = userSettings.QueryStoreSlicerDays;

        InitializeComponent();

        // The slicer and the ribbon are declared in XAML, so they are handed the holder here,
        // before any data reaches them.
        TimeRangeSlicer.ServerOffset = serverOffset;
        WaitStatsProfile.ServerOffset = serverOffset;

        // Apply user defaults to UI controls
        TopNBox.Value = userSettings.QueryStoreTopLimit;
        _topN = userSettings.QueryStoreTopLimit;
        NumberBoxInput.WatchWithTip(TopNBox, value => _topN = value);
        foreach (var box in new[] { MinExecBox, MinCpuBox, MinDurBox })
            NumberBoxInput.WatchWithTip(box, apply: null, optional: true, says: "Type a number, 0 or more.");
        SelectComboByTag(OrderByBox, userSettings.QueryStoreDefaultMetric);
        SelectComboByTag(GroupByBox, userSettings.QueryStoreDefaultGroupBy switch
        {
            "QueryHash" => "query-hash",
            "Module" => "module",
            "None" => "none",
            _ => "query-hash"
        });
        /* The box's handler stands down until the first fetch is away, so the grouping it names is
           read here. Before the headers are built, which ask the grouping what can be filtered. */
        _groupByMode = GroupByInBox();

        /* The time display mode is one setting for the whole app, so the box opens on the mode in
           effect, whether the setting or another grid chose it. The tags are the mode names. */
        SelectComboByTag(TimeDisplayBox, TimeDisplayHelper.Current.ToString());
        Helpers.TimeDisplayFollower.Follow(this, ShowTimeDisplayMode);

        // Restore the server-filter panel's expanded state, then subscribe — restoring first
        // means the restore itself never triggers a save.
        ServerFilterExpander.IsExpanded = userSettings.QueryStoreFilterPanelExpanded;
        ServerFilterExpander.Expanded += ServerFilterExpander_StateChanged;
        ServerFilterExpander.Collapsed += ServerFilterExpander_StateChanged;

        /* #452's pattern, carried to this surface: the status on hover. QuerySessionControl
           funnels every status through SetStatus, which mirrors the text into the tooltip; this
           control writes StatusText.Text from a dozen sites across five partials, so the mirror
           is one subscription rather than a funnel every future site would have to remember —
           and a tooltip set at just the error sites would go stale the moment "Fetching plans..."
           was written over the text but not the tip. */
        StatusText.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty)
                ToolTip.SetTip(StatusText, string.IsNullOrEmpty(StatusText.Text) ? null : StatusText.Text);
        };

        // A message too wide for the toolbar goes whole to the line at the bottom.
        LongStatus.Follow(StatusText, ToolbarWrap, () => Helpers.FocusReturn.FocusWhole(this));
        KeepResultsHeightUnderLongStatus();

        ResultsGrid.ItemsSource = _filteredRows;
        WatchSelection();
        ResultsGrid.Columns[0].IsVisible = _groupByMode != QueryStoreGroupBy.None;
        Helpers.DataGridBehaviors.Attach(ResultsGrid);
        Helpers.DataGridBehaviors.AttachCopyGuard(ResultsGrid,
            item => item is QueryStoreRow row ? FormatRowForClipboard(row) : null);
        EnsureFilterPopup();
        SetupColumnHeaders();
        UpdateFilterButtonStyles();
        PopulateDatabaseBox(databases, initialDatabase);
        TimeRangeSlicer.RangeChanged += OnTimeRangeChanged;

        WaitStatsProfile.CategoryClicked += OnWaitCategoryClicked;
        WaitStatsProfile.CategoryDoubleClicked += OnWaitCategoryDoubleClicked;
        WaitStatsProfile.CollapsedChanged += OnWaitStatsCollapsedChanged;

        if (!_waitStatsSupported)
            ShowWaitStatsSupport();

        // Auto-fetch with default settings on connect
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ReorderColumnsForGroupBy();
            Fetch_Click(null, new RoutedEventArgs());
            _initialOrderByLoaded = true;
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Sets the initial slicer time range (e.g. from overview drill-down).
    /// Must be called before the control is loaded to take effect on the first fetch.
    /// </summary>
    public void SetInitialTimeRange(DateTime startUtc, DateTime endUtc)
    {
        _slicerStartUtc = startUtc;
        _slicerEndUtc = endUtc;
    }

    private void PopulateDatabaseBox(List<string> databases, string selectedDatabase)
    {
        QsDatabaseBox.ItemsSource = databases;
        QsDatabaseBox.SelectedItem = selectedDatabase;
    }

    /* ── The database this grid shows ───────────────────────────────────────
       _database, _connectionString, the rows, the wait stats, the wait panel and the slicer all
       belong to one database. SwitchToDatabase is the one place that changes it, and it changes
       them together: Database tags every plan the grid sends out, and that tag decides where a
       captured query runs, so a row must never be shown under another database's name. A pick is
       only a request until the check for it lands; a newer pick, or picking the shown database
       again, calls it off, and a failed check puts the picker back. */

    private const string CheckingStatus = "Checking Query Store...";

    private async void QsDatabase_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (QsDatabaseBox.SelectedItem is not string db) return;

        if (db == _database)
        {
            /* Back to what is shown, so the pick still being checked is off and must not switch the
               grid under a picker saying otherwise. Also where a failed check's own revert arrives,
               with nothing pending and its message to keep. */
            if (_databaseCheckCts is { } pending)
            {
                _databaseCheckCts = null;
                pending.Cancel();
                // A fetch that landed during the check has written its own status, which stays.
                if (StatusText.Text == CheckingStatus)
                    StatusText.Text = _statusBeforeCheck;
            }
            return;
        }

        /* A fetch of the shown database runs on while the check is out: the pick may be called off or
           fail, and then those are the rows the grid still wants. SwitchToDatabase drops it. */

        /* Only the newest pick may switch the grid (E6). The older check is cancelled, never
           disposed: it is still awaiting and reads its own token when it wakes, and Token on a
           disposed source throws — same rule as the Overview's OnSlicerRangeChanged. */
        _databaseCheckCts?.Cancel();
        var cts = new CancellationTokenSource();
        _databaseCheckCts = cts;
        _refusedPickReason = null;

        string newConnStr;
        bool waitStats;
        string? waitStatsFailure = null;
        try
        {
            newConnStr = _serverConnection.GetConnectionString(_credentialService, db);
            // An older check's "Checking..." is not what to go back to.
            if (StatusText.Text != CheckingStatus)
                _statusBeforeCheck = StatusText.Text ?? "";
            StatusText.Text = CheckingStatus;

            var (enabled, state, readOnlyReplica) = await QueryStoreCheck(newConnStr, cts.Token);
            if (cts.Token.IsCancellationRequested) return; // superseded — the newer pick owns this

            if (!enabled)
            {
                KeepShownDatabase(Helpers.QueryStoreRefusalText.For(db, state, readOnlyReplica));
                return;
            }

            /* False on a server without wait stats capture (2016, or turned off). A check that fails
               does not hold up the switch: the wait stats stay hidden and the strip says why. That
               includes a cancel this pick did not ask for. Its own goes on to the handlers below. */
            try
            {
                waitStats = await WaitCaptureCheck(newConnStr, cts.Token);
            }
            catch (Exception ex) when (!cts.Token.IsCancellationRequested)
            {
                waitStats = false;
                waitStatsFailure = ex.Message;
            }
            if (cts.Token.IsCancellationRequested) return;
        }
        catch (Exception) when (cts.Token.IsCancellationRequested)
        {
            return; // superseded — the newer pick owns this
        }
        catch (Exception ex)
        {
            /* The full message: the strip clips it at its own edge and the tooltip carries the
               rest (#452). A cancel nothing here asked for is a failed check like any other. */
            KeepShownDatabase(ex.Message);
            return;
        }

        SwitchToDatabase(db, newConnStr, waitStats);
        if (waitStatsFailure is not null)
            StatusText.Text = $"Wait stats are hidden, the capture check on {db} failed: {waitStatsFailure}";
    }

    /// <summary>A pick that cannot be shown: says why, and puts the picker back on what is shown.</summary>
    private void KeepShownDatabase(string reason)
    {
        _databaseCheckCts = null;
        StatusText.Text = reason;
        if (!FetchButton.IsEnabled)
            _refusedPickReason = reason;
        QsDatabaseBox.SelectedItem = _database;
    }

    /// <summary>
    /// Points the grid at another database and drops everything it showed or was fetching for the
    /// old one. The grouped root rows are the source a sort or filter rebuilds the visible list
    /// from, so they go too, or a header click would show the old database's groups under the new one.
    /// </summary>
    private void SwitchToDatabase(string db, string newConnStr, bool supportsWaitStats)
    {
        _databaseCheckCts = null;
        /* A fetch still running reads the old connection, and would add its rows after this clears
           them. */
        DropFetch();

        _database = db;
        _connectionString = newConnStr;
        ClearRows();
        _waitSortCategory = null;
        /* A column filter on Query ID or Plan ID names another query or plan, or none, in the next
           database. Every other column filter means the same there and stays. */
        _activeFilters.Remove("QueryId");
        _activeFilters.Remove("PlanId");
        UpdateFilterButtonStyles();

        // Empty until the next fetch: a slicer with no buckets fires no range change.
        if (TimeRangeSlicer.SelectionStart != null)
            TimeRangeSlicer.LoadData(new List<QueryStoreTimeSlice>(), _lastFetchedOrderBy);
        _waitHighlightCategory = null;
        WaitStatsProfile.SetHighlight(null);
        WaitStatsProfile.SetBarProfile(null);
        WaitStatsProfile.SetRibbonData(new List<WaitCategoryTimeSlice>());
        if (_waitStatsSupported != supportsWaitStats)
        {
            _waitStatsSupported = supportsWaitStats;
            ShowWaitStatsSupport();
        }

        /* Query and plan ids (the Search by chips and the panel's id lists) belong to one database:
           the same number names another query, or none, in the next. Left on, the next fetch
           would search the new database for ids from the old one and find nothing, under a chip that
           still looks current. Hashes, module, text and the thresholds mean the same in every
           database and stay. */
        _serverFilterState.ClearDatabaseScoped();
        foreach (var kind in QueryStoreServerFilterState.DatabaseScopedKinds)
            ResetPanelInputForKind(kind);
        RebuildChips();
        StatusText.Text = "";
        // The grid stays empty until a fetch, and a blank one reads as a database with no data.
        GridEmptyMessageText.Text = $"Press Fetch to load Query Store data from {db}.";
        GridEmptyMessage.IsVisible = true;
        DatabaseChanged?.Invoke(this, db);
    }

    /// <summary>
    /// Cancels whatever fetch is running and puts a new source in its place, so the cancelled run is
    /// no longer the current one. Its wait panel spinner goes off here: a replaced fetch leaves the
    /// spinner alone when it wakes, and the one replacing it may start no wait fetch of its own.
    /// </summary>
    private CancellationTokenSource BeginFetch()
    {
        _fetchCts.Cancel();
        _fetchCts.Dispose();
        _fetchCts = new CancellationTokenSource();
        WaitStatsProfile.SetLoading(false);
        _failedWaitReads.Clear();
        return _fetchCts;
    }

    /// <summary>Cancels whatever fetch is running and leaves nothing looking busy.</summary>
    private void DropFetch()
    {
        BeginFetch();
        GridLoadingOverlay.IsVisible = false;
        FetchButton.IsEnabled = true;
    }


    private int[]? _savedColumnDisplayIndices;


    // ── Wait stats ─────────────────────────────────────────────────────────


    // ── Context menu ────────────────────────────────────────────────────────


    // ── Column filter infrastructure ───────────────────────────────────────

    private static readonly Dictionary<string, Func<QueryStoreRow, string>> TextAccessors = new()
    {
        ["QueryHash"]     = r => r.QueryHash,
        ["PlanHash"]      = r => r.QueryPlanHash,
        ["ModuleName"]    = r => r.ModuleName,
        ["LastExecuted"]  = r => r.LastExecutedLocal, // text operators; comparisons read the date
        ["QueryText"]     = r => r.FullQueryText,
    };

    /// <summary>What a column holds, which says what a filter on it can do.</summary>
    internal static ColumnFilterKind KindOfColumn(string columnId) =>
        columnId == "LastExecuted" ? ColumnFilterKind.Date
        : columnId is "QueryId" or "PlanId" ? ColumnFilterKind.Id
        : NumericAccessors.ContainsKey(columnId) ? ColumnFilterKind.Number
        : ColumnFilterKind.Text;

    private static readonly Dictionary<string, Func<QueryStoreRow, double>> NumericAccessors = new()
    {
        ["QueryId"]        = r => r.QueryId,
        ["PlanId"]         = r => r.PlanId,
        ["Executions"]     = r => r.ExecsSort,
        ["TotalCpu"]       = r => r.TotalCpuSort / 1000.0,       // µs → ms (matches display)
        ["AvgCpu"]         = r => r.AvgCpuSort / 1000.0,         // µs → ms
        ["TotalDuration"]  = r => r.TotalDurSort / 1000.0,       // µs → ms
        ["AvgDuration"]    = r => r.AvgDurSort / 1000.0,         // µs → ms
        ["TotalReads"]     = r => r.TotalReadsSort,
        ["AvgReads"]       = r => r.AvgReadsSort,
        ["TotalWrites"]    = r => r.TotalWritesSort,
        ["AvgWrites"]      = r => r.AvgWritesSort,
        ["TotalPhysReads"] = r => r.TotalPhysReadsSort,
        ["AvgPhysReads"]   = r => r.AvgPhysReadsSort,
        ["TotalMemory"]    = r => r.TotalMemSort * 8.0 / 1024.0, // pages → MB (matches display)
        ["AvgMemory"]      = r => r.AvgMemSort * 8.0 / 1024.0,   // pages → MB
    };


    // ── Bar chart ratio computation ────────────────────────────────────────

    // Maps a ColumnId (used in BarChartConfig) to the accessor that returns the raw sort value.
    private static readonly (string ColumnId, Func<QueryStoreRow, double> Accessor)[] BarColumns =
    [
        ("Executions",    r => r.ExecsSort),
        ("TotalCpu",      r => r.TotalCpuSort),
        ("AvgCpu",        r => r.AvgCpuSort),
        ("TotalDuration", r => r.TotalDurSort),
        ("AvgDuration",   r => r.AvgDurSort),
        ("TotalReads",    r => r.TotalReadsSort),
        ("AvgReads",      r => r.AvgReadsSort),
        ("TotalWrites",   r => r.TotalWritesSort),
        ("AvgWrites",     r => r.AvgWritesSort),
        ("TotalPhysReads",r => r.TotalPhysReadsSort),
        ("AvgPhysReads",  r => r.AvgPhysReadsSort),
        ("TotalMemory",   r => r.TotalMemSort),
        ("AvgMemory",     r => r.AvgMemSort),
    ];

    // Maps a SortMemberPath tag (used in the sort dictionary) → ColumnId
    private static readonly Dictionary<string, string> SortTagToColumnId = new()
    {
        ["ExecsSort"]          = "Executions",
        ["TotalCpuSort"]       = "TotalCpu",
        ["AvgCpuSort"]         = "AvgCpu",
        ["TotalDurSort"]       = "TotalDuration",
        ["AvgDurSort"]         = "AvgDuration",
        ["TotalReadsSort"]     = "TotalReads",
        ["AvgReadsSort"]       = "AvgReads",
        ["TotalWritesSort"]    = "TotalWrites",
        ["AvgWritesSort"]      = "AvgWrites",
        ["TotalPhysReadsSort"] = "TotalPhysReads",
        ["AvgPhysReadsSort"]   = "AvgPhysReads",
        ["TotalMemSort"]       = "TotalMemory",
        ["AvgMemSort"]         = "AvgMemory",
    };

    private QueryStoreGroupBy GroupByInBox() =>
        (GroupByBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
        {
            "query-hash" => QueryStoreGroupBy.QueryHash,
            "module" => QueryStoreGroupBy.Module,
            _ => QueryStoreGroupBy.None,
        };

    private static void SelectComboByTag(ComboBox box, string tag)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && item.Tag?.ToString() == tag)
            {
                box.SelectedIndex = i;
                return;
            }
        }
        // Unknown tag — fall back to the first item so the combo is never empty
        if (box.Items.Count > 0)
            box.SelectedIndex = 0;
    }


}

public class QueryStoreRow : INotifyPropertyChanged
{
    private bool _isSelected = false;

    // Bar ratios [0..1] per column
    private double _execsRatio;
    private double _totalCpuRatio;
    private double _avgCpuRatio;
    private double _totalDurRatio;
    private double _avgDurRatio;
    private double _totalReadsRatio;
    private double _avgReadsRatio;
    private double _totalWritesRatio;
    private double _avgWritesRatio;
    private double _totalPhysReadsRatio;
    private double _avgPhysReadsRatio;
    private double _totalMemRatio;
    private double _avgMemRatio;

    // IsSortedColumn flags
    private bool _isSorted_Executions;
    private bool _isSorted_TotalCpu;
    private bool _isSorted_AvgCpu;
    private bool _isSorted_TotalDuration;
    private bool _isSorted_AvgDuration;
    private bool _isSorted_TotalReads;
    private bool _isSorted_AvgReads;
    private bool _isSorted_TotalWrites;
    private bool _isSorted_AvgWrites;
    private bool _isSorted_TotalPhysReads;
    private bool _isSorted_AvgPhysReads;
    private bool _isSorted_TotalMemory;
    private bool _isSorted_AvgMemory;

    // Wait stats
    private WaitProfile? _waitProfile;
    private string? _waitHighlightCategory;

    /// <summary>
    /// On a grouped parent row, every plan behind its totals, shown or not. Its wait profile is
    /// taken over these. Empty when the server sent none: the leaves under the row stand for them.
    /// </summary>
    public IReadOnlyList<long> PlanIdsBehindTotals { get; set; } = [];

    // Hierarchy support
    private bool _isExpanded;
    private int _indentLevel;

    // The connection's offset holder (E5): read each time the row formats its time, so Server
    // mode shows this row's own server's time whatever else the process is connected to.
    private readonly ServerUtcOffset _serverOffset;

    /// <summary>Standard constructor for flat (ungrouped) rows.</summary>
    public QueryStoreRow(QueryStorePlan plan, ServerUtcOffset serverOffset)
    {
        Plan = plan;
        _serverOffset = serverOffset;
    }

    /// <summary>Constructor for grouped parent/intermediate rows (aggregated, no single plan).</summary>
    public QueryStoreRow(QueryStorePlan syntheticPlan, int indentLevel, List<QueryStoreRow> children,
        ServerUtcOffset serverOffset)
    {
        Plan = syntheticPlan;
        _indentLevel = indentLevel;
        Children = children;
        _serverOffset = serverOffset;
    }

    public QueryStorePlan Plan { get; }

    // ── Hierarchy properties ───────────────────────────────────────────────

    /// <summary>Indentation level: 0 = top group, 1 = intermediate, 2 = leaf.</summary>
    public int IndentLevel
    {
        get => _indentLevel;
        set { _indentLevel = value; OnPropertyChanged(); }
    }

    /// <summary>On a top group row, what its group is grouped by. None on a child and in the flat list.</summary>
    public QueryStoreGroupBy GroupedBy { get; init; }

    /// <summary>A top group row's own value is bold in its column.</summary>
    public FontWeight QueryHashWeight => GroupedBy == QueryStoreGroupBy.QueryHash ? FontWeight.Bold : FontWeight.Normal;

    public FontWeight ModuleWeight => GroupedBy == QueryStoreGroupBy.Module ? FontWeight.Bold : FontWeight.Normal;

    /// <summary>Direct children of this group row.</summary>
    public List<QueryStoreRow> Children { get; set; } = new();

    public bool HasChildren => Children.Count > 0;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            _isExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ExpandChevron));
            OnPropertyChanged(nameof(ChildNote));
            OnPropertyChanged(nameof(HasChildNote));
        }
    }

    /// <summary>How many children this group has on the server, those the fetch left out included.</summary>
    public long ChildTotal { get; init; }

    /// <summary>Says on an open group that it shows only some of its children, and of how many.</summary>
    public string ChildNote => IsExpanded && ChildTotal > Children.Count
        ? $"{Children.Count} of {ChildTotal:N0} shown"
        : "";

    public bool HasChildNote => ChildNote.Length > 0;

    public string ExpandChevron => HasChildren ? (IsExpanded ? "▾" : "▸") : "";

    /// <summary>Left margin that increases with indent level to visually show hierarchy.</summary>
    public Avalonia.Thickness IndentMargin => new(IndentLevel * 20, 0, 0, 0);

    /// <summary>A leaf that is the top representative of its group.</summary>
    public bool IsTopPlan { get; init; }

    /// <summary>The star of the top representative. No column of its own shows it.</summary>
    public string TopPlanMark => IsTopPlan ? "★" : "";

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    // ── Bar ratio properties ───────────────────────────────────────────────
    public double ExecsRatio         { get => _execsRatio;          private set { _execsRatio = value;          OnPropertyChanged(); } }
    public double TotalCpuRatio      { get => _totalCpuRatio;       private set { _totalCpuRatio = value;       OnPropertyChanged(); } }
    public double AvgCpuRatio        { get => _avgCpuRatio;         private set { _avgCpuRatio = value;         OnPropertyChanged(); } }
    public double TotalDurRatio      { get => _totalDurRatio;       private set { _totalDurRatio = value;       OnPropertyChanged(); } }
    public double AvgDurRatio        { get => _avgDurRatio;         private set { _avgDurRatio = value;         OnPropertyChanged(); } }
    public double TotalReadsRatio    { get => _totalReadsRatio;     private set { _totalReadsRatio = value;     OnPropertyChanged(); } }
    public double AvgReadsRatio      { get => _avgReadsRatio;       private set { _avgReadsRatio = value;       OnPropertyChanged(); } }
    public double TotalWritesRatio   { get => _totalWritesRatio;    private set { _totalWritesRatio = value;    OnPropertyChanged(); } }
    public double AvgWritesRatio     { get => _avgWritesRatio;      private set { _avgWritesRatio = value;      OnPropertyChanged(); } }
    public double TotalPhysReadsRatio{ get => _totalPhysReadsRatio; private set { _totalPhysReadsRatio = value; OnPropertyChanged(); } }
    public double AvgPhysReadsRatio  { get => _avgPhysReadsRatio;   private set { _avgPhysReadsRatio = value;   OnPropertyChanged(); } }
    public double TotalMemRatio      { get => _totalMemRatio;       private set { _totalMemRatio = value;       OnPropertyChanged(); } }
    public double AvgMemRatio        { get => _avgMemRatio;         private set { _avgMemRatio = value;         OnPropertyChanged(); } }

    // ── IsSortedColumn properties ──────────────────────────────────────────
    public bool IsSortedColumn_Executions    { get => _isSorted_Executions;    private set { _isSorted_Executions = value;    OnPropertyChanged(); } }
    public bool IsSortedColumn_TotalCpu      { get => _isSorted_TotalCpu;      private set { _isSorted_TotalCpu = value;      OnPropertyChanged(); } }
    public bool IsSortedColumn_AvgCpu        { get => _isSorted_AvgCpu;        private set { _isSorted_AvgCpu = value;        OnPropertyChanged(); } }
    public bool IsSortedColumn_TotalDuration { get => _isSorted_TotalDuration; private set { _isSorted_TotalDuration = value; OnPropertyChanged(); } }
    public bool IsSortedColumn_AvgDuration   { get => _isSorted_AvgDuration;   private set { _isSorted_AvgDuration = value;   OnPropertyChanged(); } }
    public bool IsSortedColumn_TotalReads    { get => _isSorted_TotalReads;    private set { _isSorted_TotalReads = value;    OnPropertyChanged(); } }
    public bool IsSortedColumn_AvgReads      { get => _isSorted_AvgReads;      private set { _isSorted_AvgReads = value;      OnPropertyChanged(); } }
    public bool IsSortedColumn_TotalWrites   { get => _isSorted_TotalWrites;   private set { _isSorted_TotalWrites = value;   OnPropertyChanged(); } }
    public bool IsSortedColumn_AvgWrites     { get => _isSorted_AvgWrites;     private set { _isSorted_AvgWrites = value;     OnPropertyChanged(); } }
    public bool IsSortedColumn_TotalPhysReads{ get => _isSorted_TotalPhysReads;private set { _isSorted_TotalPhysReads = value;OnPropertyChanged(); } }
    public bool IsSortedColumn_AvgPhysReads  { get => _isSorted_AvgPhysReads;  private set { _isSorted_AvgPhysReads = value;  OnPropertyChanged(); } }
    public bool IsSortedColumn_TotalMemory   { get => _isSorted_TotalMemory;   private set { _isSorted_TotalMemory = value;   OnPropertyChanged(); } }
    public bool IsSortedColumn_AvgMemory     { get => _isSorted_AvgMemory;     private set { _isSorted_AvgMemory = value;     OnPropertyChanged(); } }

    /// <summary>Called by the grid after each sort/filter pass to update bar rendering.</summary>
    public void SetBar(string columnId, double ratio, bool isSorted)
    {
        switch (columnId)
        {
            case "Executions":     ExecsRatio = ratio;          IsSortedColumn_Executions = isSorted;     break;
            case "TotalCpu":       TotalCpuRatio = ratio;       IsSortedColumn_TotalCpu = isSorted;       break;
            case "AvgCpu":         AvgCpuRatio = ratio;         IsSortedColumn_AvgCpu = isSorted;         break;
            case "TotalDuration":  TotalDurRatio = ratio;       IsSortedColumn_TotalDuration = isSorted;  break;
            case "AvgDuration":    AvgDurRatio = ratio;         IsSortedColumn_AvgDuration = isSorted;    break;
            case "TotalReads":     TotalReadsRatio = ratio;     IsSortedColumn_TotalReads = isSorted;     break;
            case "AvgReads":       AvgReadsRatio = ratio;       IsSortedColumn_AvgReads = isSorted;       break;
            case "TotalWrites":    TotalWritesRatio = ratio;    IsSortedColumn_TotalWrites = isSorted;    break;
            case "AvgWrites":      AvgWritesRatio = ratio;      IsSortedColumn_AvgWrites = isSorted;      break;
            case "TotalPhysReads": TotalPhysReadsRatio = ratio; IsSortedColumn_TotalPhysReads = isSorted; break;
            case "AvgPhysReads":   AvgPhysReadsRatio = ratio;   IsSortedColumn_AvgPhysReads = isSorted;   break;
            case "TotalMemory":    TotalMemRatio = ratio;       IsSortedColumn_TotalMemory = isSorted;    break;
            case "AvgMemory":      AvgMemRatio = ratio;         IsSortedColumn_AvgMemory = isSorted;      break;
        }
    }

    // ── Wait profile ───────────────────────────────────────────────────────

    public WaitProfile? WaitProfile
    {
        get => _waitProfile;
        set { _waitProfile = value; OnPropertyChanged(); }
    }

    public string? WaitHighlightCategory
    {
        get => _waitHighlightCategory;
        set { _waitHighlightCategory = value; OnPropertyChanged(); }
    }

    private IReadOnlyList<string>? _waitChartCategories;

    /// <summary>The categories the chart names, which say what its "Others" is.</summary>
    public IReadOnlyList<string>? WaitChartCategories
    {
        get => _waitChartCategories;
        set { _waitChartCategories = value; OnPropertyChanged(); }
    }

    private bool _waitPercentMode;
    private double _waitMaxGrandTotal = 1.0;

    public bool WaitPercentMode
    {
        get => _waitPercentMode;
        set { _waitPercentMode = value; OnPropertyChanged(); }
    }

    public double WaitMaxGrandTotal
    {
        get => _waitMaxGrandTotal;
        set { _waitMaxGrandTotal = value; OnPropertyChanged(); }
    }

    public double WaitGrandTotalSort => _waitProfile?.GrandTotalRatio ?? 0;

    public long QueryId => Plan.QueryId;
    public long PlanId => Plan.PlanId;

    /// <summary>
    /// The ids as the grid shows them. A grouped parent row is an aggregate over many
    /// plans, so the synthetic plan behind it carries no id at all and both come back 0 —
    /// and a column of zeros reads like a real Query Store id rather than "not applicable".
    /// Query Store ids start at 1, so anything at or below zero is the aggregate case and
    /// shows blank; leaf rows keep the ids they actually have.
    /// </summary>
    public string QueryIdDisplay => QueryId > 0 ? QueryId.ToString() : "";
    public string PlanIdDisplay => PlanId > 0 ? PlanId.ToString() : "";

    public string QueryHash => Plan.QueryHash;
    public string QueryPlanHash => Plan.QueryPlanHash;
    public string ModuleName => Plan.ModuleName;

    /// <summary>
    /// On a query hash's group row whose totals cover more than one module, or a module and ad hoc
    /// queries, the names known. <see cref="ModuleName"/> then says how many. Null on every other row.
    /// </summary>
    public IReadOnlyList<string>? CoveredModules { get; init; }

    /// <summary>The Module cell's tooltip on such a row: one line for each module.</summary>
    internal string? CoveredModulesTip { get; init; }

    /// <summary>On such a row, the one name its Module cell gives. Null when it only counts.</summary>
    internal string? ModuleNamed { get; init; }

    /// <summary>What Copy Module copies. Empty when the row names no module.</summary>
    internal string ModuleToCopy => CoveredModules is null ? ModuleName : ModuleNamed ?? "";

    /// <summary>The names a Module filter reads.</summary>
    internal IReadOnlyList<string> ModulesToFilter => CoveredModules ?? [ModuleName];

    /// <summary>The Module cell's tooltip: none for a row that is in no module.</summary>
    public string? ModuleTip => CoveredModulesTip ?? (string.IsNullOrEmpty(ModuleName) ? null : ModuleName);
    public string ExecutionTypeDesc => Plan.ExecutionTypeDesc;

    public string ExecsDisplay => Plan.CountExecutions.ToString("N0");
    public string TotalCpuDisplay => QueryStoreMetricFormat.FormatCell(Plan.TotalCpuTimeUs / 1000.0, 0);
    public string AvgCpuDisplay => QueryStoreMetricFormat.FormatCell(Plan.AvgCpuTimeUs / 1000.0, 1);
    public string TotalDurDisplay => QueryStoreMetricFormat.FormatCell(Plan.TotalDurationUs / 1000.0, 0);
    public string AvgDurDisplay => QueryStoreMetricFormat.FormatCell(Plan.AvgDurationUs / 1000.0, 1);
    public string TotalReadsDisplay => Plan.TotalLogicalIoReads.ToString("N0");
    public string AvgReadsDisplay => QueryStoreMetricFormat.FormatCell(Plan.AvgLogicalIoReads, 0);
    public string TotalWritesDisplay => Plan.TotalLogicalIoWrites.ToString("N0");
    public string AvgWritesDisplay => QueryStoreMetricFormat.FormatCell(Plan.AvgLogicalIoWrites, 0);
    public string TotalPhysReadsDisplay => Plan.TotalPhysicalIoReads.ToString("N0");
    public string AvgPhysReadsDisplay => QueryStoreMetricFormat.FormatCell(Plan.AvgPhysicalIoReads, 0);
    public string TotalMemDisplay => QueryStoreMetricFormat.FormatCell(Plan.TotalMemoryGrantPages * 8.0 / 1024.0, 1);
    public string AvgMemDisplay => QueryStoreMetricFormat.FormatCell(Plan.AvgMemoryGrantPages * 8.0 / 1024.0, 1);

    // Numeric sort properties (DataGrid SortMemberPath targets)
    public long ExecsSort => Plan.CountExecutions;
    public long TotalCpuSort => Plan.TotalCpuTimeUs;
    public double AvgCpuSort => Plan.AvgCpuTimeUs;
    public long TotalDurSort => Plan.TotalDurationUs;
    public double AvgDurSort => Plan.AvgDurationUs;
    public long TotalReadsSort => Plan.TotalLogicalIoReads;
    public double AvgReadsSort => Plan.AvgLogicalIoReads;
    public long TotalWritesSort => Plan.TotalLogicalIoWrites;
    public double AvgWritesSort => Plan.AvgLogicalIoWrites;
    public long TotalPhysReadsSort => Plan.TotalPhysicalIoReads;
    public double AvgPhysReadsSort => Plan.AvgPhysicalIoReads;
    public long TotalMemSort => Plan.TotalMemoryGrantPages;
    public double AvgMemSort => Plan.AvgMemoryGrantPages;

    public string LastExecutedLocal => TimeDisplayHelper.FormatForDisplay(Plan.LastExecutedUtc, _serverOffset);

    /// <summary>The date and time <see cref="LastExecutedLocal"/> shows, in the current display mode.</summary>
    internal DateTime LastExecutedShown =>
        TimeDisplayHelper.ConvertForDisplay(Plan.LastExecutedUtc, _serverOffset);

    public void NotifyTimeDisplayChanged() => OnPropertyChanged(nameof(LastExecutedLocal));

    public string QueryPreview => Plan.QueryText.Length > 80
        ? TextCut.Head(Plan.QueryText, 80).Replace("\n", " ").Replace("\r", "") + "..."
        : Plan.QueryText.Replace("\n", " ").Replace("\r", "");
    public string FullQueryText => Plan.QueryText;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
