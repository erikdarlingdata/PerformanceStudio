using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using ScottPlot;

namespace PlanViewer.App.Controls;

public partial class QueryStoreHistoryControl : UserControl
{
	private readonly string _connectionString;
	private readonly string _queryHash;
	private readonly string _database;
	private readonly string _queryText;
	/// <summary>
	/// The offset holder of the connection this History was opened from (E5): the grid's, not the
	/// session's current one, because the data it fetches comes from the grid's server.
	/// </summary>
	private readonly ServerUtcOffset _serverOffset;
	private readonly DateTime? _slicerStartUtc;
	private readonly DateTime? _slicerEndUtc;
	private readonly int _maxHoursBack;
	private bool _useFullHistory;
	/// <summary>
	/// Which range the rows on screen were loaded for, or null before any load finished. A switch
	/// that is cancelled or fails goes back to it, so the lit button names the rows shown.
	/// </summary>
	private bool? _shownFullHistory;
	private CancellationTokenSource? _fetchCts;
	/// <summary>
	/// The load that has started and not yet finished, so a detach can tell a load it is about to
	/// cancel from one that already completed. <see cref="_fetchCts"/> cannot say: it stays set
	/// after a load ends.
	/// </summary>
	private CancellationTokenSource? _runningLoad;
	/// <summary>
	/// Set when a detach cancels a load that was still running, so the next attach reloads rather
	/// than leaving the old rows under a range button the user has already switched.
	/// </summary>
	private bool _reloadOnAttach;
	/// <summary>
	/// Test seam: stands in for the plan-by-hash lookup (plan hash, oldest) so a test can see which
	/// hash the menu asked for without a server.
	/// </summary>
	internal Func<string, bool, System.Threading.Tasks.Task<QueryStorePlan?>>? PlanFetcher { get; set; }
	/// <summary>Test seam: stands in for the history fetch, so a test can hold a load open.</summary>
	internal Func<CancellationToken, System.Threading.Tasks.Task<List<QueryStoreHistoryRow>>>? HistoryFetcher { get; set; }

	/// <summary>Takes the server's place for a fetch of a range. A test sets it to see the range.</summary>
	internal Func<DateTime, DateTime, CancellationToken, System.Threading.Tasks.Task<List<QueryStoreHistoryRow>>>? RangeFetcher { get; set; }
	private List<QueryStoreHistoryRow> _historyData = new();
	private readonly List<(ScottPlot.Plottables.Scatter Scatter, string Label, string PlanHash)> _scatters = new();

	// Hover tooltip
	private Popup? _tooltip;
	private TextBlock? _tooltipText;

	// Box selection state
	private bool _isDragging;
	private Point _dragStartPoint;
	private ScottPlot.Plottables.Rectangle? _selectionRect;
	private readonly HashSet<int> _selectedRowIndices = new();
	/// <summary>
	/// The same selection as <see cref="_selectedRowIndices"/>, as the row objects. The indices are
	/// positions in <see cref="_historyData"/>; a sorted grid shows its rows in another order, so
	/// anything that decides what a grid row looks like asks this set about the row's own data item.
	/// </summary>
	private readonly HashSet<QueryStoreHistoryRow> _selectedRows = new(ReferenceEqualityComparer.Instance);

	// Highlight markers for selected dots
	private readonly List<ScottPlot.Plottables.Scatter> _highlightMarkers = new();

	// Color mapping: plan hash -> color
	private readonly Dictionary<string, ScottPlot.Color> _planHashColorMap = new();

	/// <summary>
	/// The colour of every plan that did not get a palette colour: one shared grey, so a plan is
	/// never drawn in another plan's colour.
	/// </summary>
	internal static readonly ScottPlot.Color OthersColor = ScottPlot.Color.FromHex("#7F8794");

	/// <summary>The most plans that can have a colour of their own: the size of the palette.</summary>
	internal static int MaxColoredPlans => PlanColors.Length;

	internal ScottPlot.Color ColorForPlan(string planHash) =>
		_planHashColorMap.GetValueOrDefault(planHash, OthersColor);

	// Legend state
	private bool _legendExpanded;
	private bool _isLoadingPlan;
	private bool _canLoadPlans = true;
	private string _dataSummaryText = "";

	// Legend highlight: which plan hash is currently highlighted (null = none)
	private string? _highlightedPlanHash;
	private ScottPlot.Plottables.HorizontalLine? _avgLine;

	// Active button highlight brush
	private static readonly SolidColorBrush ActiveButtonBg = new(Avalonia.Media.Color.FromRgb(0x4F, 0xC3, 0xF7));
	private static readonly SolidColorBrush ActiveButtonFg = new(Avalonia.Media.Color.FromRgb(0x11, 0x12, 0x17));
	private static readonly SolidColorBrush InactiveButtonFg = new(Avalonia.Media.Color.FromRgb(0x9D, 0xA5, 0xB4));

	// Validated colorblind-safe categorical ramp (dark surface), in fixed CVD
	// order — shared with the Query Store Overview database palette so the two
	// Query Store views read as one system.
	private static readonly ScottPlot.Color[] PlanColors =
	{
		ScottPlot.Color.FromHex("#3987E5"),
		ScottPlot.Color.FromHex("#199E70"),
		ScottPlot.Color.FromHex("#C98500"),
		ScottPlot.Color.FromHex("#008300"),
		ScottPlot.Color.FromHex("#9085E9"),
		ScottPlot.Color.FromHex("#E66767"),
		ScottPlot.Color.FromHex("#D55181"),
		ScottPlot.Color.FromHex("#D95926"),
	};

	// Map grid orderBy tags to history metric tags
	private static readonly Dictionary<string, string> OrderByToMetricTag = new()
	{
		["cpu"]              = "TotalCpuMs",
		["avg-cpu"]          = "AvgCpuMs",
		["duration"]         = "TotalDurationMs",
		["avg-duration"]     = "AvgDurationMs",
		["reads"]            = "TotalLogicalReads",
		["avg-reads"]        = "AvgLogicalReads",
		["writes"]           = "TotalLogicalWrites",
		["avg-writes"]       = "AvgLogicalWrites",
		["physical-reads"]   = "TotalPhysicalReads",
		["avg-physical-reads"] = "AvgPhysicalReads",
		["memory"]           = "TotalMemoryMb",
		["avg-memory"]       = "AvgMemoryMb",
		["executions"]       = "CountExecutions",
	};

	/// <summary>
	/// Gets the query hash displayed by this control (used for tab labels).
	/// </summary>
	public string QueryHash => _queryHash;

	/// <summary>
	/// The heading the control shows over its chart, with the full hash. The tab header carries a
	/// shortened hash; a window that holds this control takes its title from here so the hash is
	/// not cut.
	/// </summary>
	public string HeadingText => $"Query Store History: {_queryHash} in [{_database}]";

	/// <summary>
	/// Gets the database name displayed by this control.
	/// </summary>
	public string Database => _database;

	/// <summary>
	/// Raised when the user requests to load a plan from the context menu.
	/// </summary>
	public event EventHandler<HistoryPlanLoadEventArgs>? PlanLoadRequested;

	/// <summary>
	/// Parameterless constructor required by Avalonia designer.
	/// </summary>
	public QueryStoreHistoryControl()
	{
		_connectionString = "";
		_queryHash = "";
		_database = "";
		_queryText = "";
		_serverOffset = new ServerUtcOffset();
		InitializeComponent();
	}

	public QueryStoreHistoryControl(string connectionString, string queryHash,
		string queryText, string database, ServerUtcOffset serverOffset,
		string initialMetricTag = "AvgCpuMs",
		DateTime? slicerStartUtc = null, DateTime? slicerEndUtc = null,
		int slicerDaysBack = 30)
	{
		_connectionString = connectionString;
		_queryHash = queryHash;
		_database = database;
		_queryText = queryText;
		_serverOffset = serverOffset;
		_slicerStartUtc = slicerStartUtc;
		_slicerEndUtc = slicerEndUtc;
		_maxHoursBack = slicerDaysBack * 24;
		InitializeComponent();
		LongStatus.Follow(StatusText, StatusSlot, () => Helpers.FocusReturn.FocusWhole(this));

		Helpers.DataGridBehaviors.Attach(HistoryDataGrid);
		Helpers.DataGridBehaviors.AttachCopyGuard(HistoryDataGrid,
			item => item is QueryStoreHistoryRow row ? FormatRowForClipboard(row) : null);

		QueryIdentifierText.Text = HeadingText;
		QueryTextBox.Text = queryText;

		// The XAML headers say Local, which is wrong before the first load when the mode is not.
		ApplyTimeZoneHeaders();
		Helpers.TimeDisplayFollower.Follow(this, ShowTimeDisplayMode);

		// Select initial metric in the combo box
		var metricTag = initialMetricTag;
		foreach (var entry in MetricSelector.Items)
		{
			if (entry is ComboBoxItem item && item.Tag?.ToString() == metricTag)
			{
				MetricSelector.SelectedItem = item;
				break;
			}
		}

		// Default to range period mode when slicer range is available
		_useFullHistory = !(_slicerStartUtc.HasValue && _slicerEndUtc.HasValue);
		UpdateRangeButtons();

		// Build hover tooltip
		_tooltipText = new TextBlock
		{
			Foreground = new SolidColorBrush(Avalonia.Media.Color.FromRgb(0xE0, 0xE0, 0xE0)),
			FontSize = 13
		};
		_tooltip = new Popup
		{
			PlacementTarget = HistoryChart,
			Placement = PlacementMode.Pointer,
			IsHitTestVisible = false,
			IsLightDismissEnabled = false,
			Child = new Border
			{
				Background = new SolidColorBrush(Avalonia.Media.Color.FromRgb(0x33, 0x33, 0x33)),
				BorderBrush = new SolidColorBrush(Avalonia.Media.Color.FromRgb(0x55, 0x55, 0x55)),
				BorderThickness = new Thickness(1),
				CornerRadius = new CornerRadius(3),
				Padding = new Thickness(8, 4, 8, 4),
				Child = _tooltipText
			}
		};
		((Grid)Content!).Children.Add(_tooltip);

		HistoryChart.PointerMoved += OnChartPointerMoved;
		HistoryChart.PointerExited += (_, _) => { if (_tooltip != null) _tooltip.IsOpen = false; };
		HistoryChart.PointerPressed += OnChartPointerPressed;
		HistoryChart.PointerReleased += OnChartPointerReleased;

		// Disable ScottPlot's built-in left-click-drag pan so our box selection works
		HistoryChart.UserInputProcessor.LeftClickDragPan(enable: false);

		BuildContextMenu();

		/* A load cancelled by a detach is remembered, so coming back reloads it: the rows on screen
		   may belong to the other range button, and "no data yet" alone would not catch that. */
		AttachedToVisualTree += async (_, _) =>
		{
			var reload = _reloadOnAttach;
			_reloadOnAttach = false;
			if (reload || _historyData.Count == 0)
				await LoadHistoryAsync();
		};

		DetachedFromVisualTree += (_, _) =>
		{
			_reloadOnAttach = _runningLoad != null;
			_runningLoad = null;
			CancelFetch();
		};
	}

	/// <summary>
	/// Shows the Close button in the footer (used when hosted in a detached window).
	/// </summary>
	public void ShowCloseButton(bool visible = true)
	{
		FooterPanel.IsVisible = visible;
	}

	/// <summary>
	/// Cancels any pending data fetch.
	/// </summary>
	public void CancelFetch()
	{
		_fetchCts?.Cancel();
		_fetchCts?.Dispose();
		_fetchCts = null;
	}

	private void Cancel_Click(object? sender, RoutedEventArgs e)
	{
		CancelFetch();
	}

	/// <summary>
	/// Maps a grid orderBy tag (e.g. "cpu", "avg-duration") to the history metric tag.
	/// </summary>
	public static string MapOrderByToMetricTag(string orderBy)
	{
		return OrderByToMetricTag.TryGetValue(orderBy.ToLowerInvariant(), out var tag)
			? tag
			: "AvgCpuMs";
	}

	private static double GetMetricValue(QueryStoreHistoryRow row, string tag) => tag switch
	{
		"AvgCpuMs"           => row.AvgCpuMs,
		"AvgDurationMs"      => row.AvgDurationMs,
		"AvgLogicalReads"    => row.AvgLogicalReads,
		"AvgLogicalWrites"   => row.AvgLogicalWrites,
		"AvgPhysicalReads"   => row.AvgPhysicalReads,
		"AvgMemoryMb"        => row.AvgMemoryMb,
		"AvgRowcount"        => row.AvgRowcount,
		"TotalCpuMs"         => row.TotalCpuMs,
		"TotalDurationMs"    => row.TotalDurationMs,
		"TotalLogicalReads"  => row.TotalLogicalReads,
		"TotalLogicalWrites" => row.TotalLogicalWrites,
		"TotalPhysicalReads" => row.TotalPhysicalReads,
		"TotalMemoryMb"      => row.TotalMemoryMb,
		"CountExecutions"    => row.CountExecutions,
		_                    => row.AvgCpuMs,
	};

	private void ApplyDarkTheme()
	{
		var fig = ScottPlot.Color.FromHex("#22252b");
		var data = ScottPlot.Color.FromHex("#111217");
		var text = ScottPlot.Color.FromHex("#E4E6EB");
		var grid = ScottPlot.Colors.White.WithAlpha(40);

		HistoryChart.Plot.FigureBackground.Color = fig;
		HistoryChart.Plot.DataBackground.Color = data;
		HistoryChart.Plot.Axes.Color(text);
		HistoryChart.Plot.Grid.MajorLineColor = grid;
		HistoryChart.Plot.Axes.Bottom.TickLabelStyle.ForeColor = text;
		HistoryChart.Plot.Axes.Left.TickLabelStyle.ForeColor = text;
	}

	private void UpdateRangeButtons()
	{
		if (_useFullHistory)
		{
			FullHistoryButton.Background = ActiveButtonBg;
			FullHistoryButton.Foreground = ActiveButtonFg;
			RangePeriodButton.Background = Brushes.Transparent;
			RangePeriodButton.Foreground = InactiveButtonFg;
		}
		else
		{
			RangePeriodButton.Background = ActiveButtonBg;
			RangePeriodButton.Foreground = ActiveButtonFg;
			FullHistoryButton.Background = Brushes.Transparent;
			FullHistoryButton.Foreground = InactiveButtonFg;
		}
	}

	private async void RangePeriod_Click(object? sender, RoutedEventArgs e)
	{
		if (!_useFullHistory) return;
		_useFullHistory = false;
		UpdateRangeButtons();
		await LoadHistoryAsync();
	}

	private async void FullHistory_Click(object? sender, RoutedEventArgs e)
	{
		if (_useFullHistory) return;
		_useFullHistory = true;
		UpdateRangeButtons();
		await LoadHistoryAsync();
	}

	private void MetricSelector_SelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		if (IsVisible && _historyData.Count > 0)
		{
			UpdateChart();
			// The selection outlives the metric: its grid rows stay lit, so its dots do too.
			HighlightDotsOnChart(_selectedRowIndices);
		}
	}

	private async void CopyQuery_Click(object? sender, RoutedEventArgs e)
	{
		if (string.IsNullOrEmpty(_queryText)) return;
		await ClipboardHelper.TrySetTextAsync(this, _queryText);
	}

	/// <summary>One history row as a tab-separated line matching the grid's column order.</summary>
	private static string FormatRowForClipboard(QueryStoreHistoryRow row) =>
		string.Join("\t",
			row.QueryPlanHash,
			row.IntervalStartLocal,
			row.CountExecutionsDisplay,
			row.AvgDurationMsDisplay,
			row.AvgCpuMsDisplay,
			row.AvgLogicalReadsDisplay,
			row.AvgLogicalWritesDisplay,
			row.AvgPhysicalReadsDisplay,
			row.AvgMemoryMbDisplay,
			row.AvgRowcountDisplay,
			row.TotalDurationMsDisplay,
			row.TotalCpuMsDisplay,
			row.TotalLogicalReadsDisplay,
			row.TotalLogicalWritesDisplay,
			row.TotalPhysicalReadsDisplay,
			row.TotalMemoryMbDisplay,
			row.MinDop,
			row.MaxDop,
			row.LastExecutionLocal,
			row.ExecutionTypeDesc);

	private void Close_Click(object? sender, RoutedEventArgs e)
	{
		// When in a detached window, close it (this destroys the history view)
		CancelFetch();
		var window = TopLevel.GetTopLevel(this) as Window;
		if (window != null && window is not PlanViewer.App.MainWindow)
			window.Close();
	}

}
