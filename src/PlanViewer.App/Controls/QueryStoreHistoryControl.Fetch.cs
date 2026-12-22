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
using PlanViewer.App.Helpers;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using ScottPlot;

namespace PlanViewer.App.Controls;

public partial class QueryStoreHistoryControl : UserControl
{
	/// <summary>F5: reads the range on screen again, unless a load is running.</summary>
	internal void Refresh()
	{
		if (_runningLoad == null)
			_ = LoadHistoryAsync();
	}

	/// <summary>F5 for a window that holds this control alone, with no session to hear the key.</summary>
	internal void OnWindowKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Key != Key.F5 || e.KeyModifiers != KeyModifiers.None)
			return;

		Refresh();
		e.Handled = true;
	}

	private async System.Threading.Tasks.Task LoadHistoryAsync()
	{
		// Cleared first: the load being replaced must not take its cancel for the user's.
		_runningLoad = null;
		_fetchCts?.Cancel();
		_fetchCts?.Dispose();
		var thisLoad = new CancellationTokenSource();
		_fetchCts = thisLoad;
		_runningLoad = thisLoad;
		var ct = thisLoad.Token;

		StatusText.Text = "Loading...";
		LoadingPanel.IsVisible = true;

		try
		{
			List<QueryStoreHistoryRow> rows;
			if (HistoryFetcher != null)
			{
				rows = await HistoryFetcher(ct);
			}
			else if (HistoryRange() is { } range)
			{
				rows = await (RangeFetcher?.Invoke(range.Start, range.End, ct)
					?? QueryStoreService.FetchAggregateHistoryAsync(
						_connectionString, _queryHash, ct: ct,
						startUtc: range.Start, endUtc: range.End));
			}
			else
			{
				rows = await QueryStoreService.FetchAggregateHistoryAsync(
					_connectionString, _queryHash, _maxHoursBack, ct);
			}

			// A result that arrives after its load was replaced or cancelled is not put on screen.
			ct.ThrowIfCancellationRequested();
			_historyData = rows;
			ShowLoadedHistory();
		}
		catch (Exception ex) when (CancellationHelper.IsCancellation(ex, ct))
		{
			/* The token decides, not the exception type: SqlClient reports a cancel that lands while
			   the server is still running the query as a SqlException, which used to fall through to
			   the failure below and put "Operation cancelled by user" in the strip as an error (#628). */
			/* A load that a newer one replaced was cancelled by that load, which has its own status
			   to show: writing "Cancelled." here would cover it. A cancel with nothing newer behind
			   it (the Cancel button, a detach) leaves no other load, so it is still reported. */
			if (!IsSupersededLoad(thisLoad))
				StatusText.Text = "Cancelled.";
			ReturnToShownRange(thisLoad);
		}
		catch (Exception ex)
		{
			StatusText.Text = ex.Message;
			ReturnToShownRange(thisLoad);
		}
		finally
		{
			if (ReferenceEquals(_runningLoad, thisLoad))
				_runningLoad = null;
			// The newer load owns the panel until it ends.
			if (!IsSupersededLoad(thisLoad))
				LoadingPanel.IsVisible = false;
		}
	}

	/// <summary>A range that every Query Store interval overlaps.</summary>
	private static readonly (DateTime Start, DateTime End) AllTime = (
		new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc),
		new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc));

	/// <summary>
	/// The range the selected segment asks for. Full History is all the store keeps, not the slicer's
	/// default history length. Null is Range Period with no slicer range to take, which reads that
	/// length.
	/// </summary>
	internal (DateTime Start, DateTime End)? HistoryRange()
	{
		if (_useFullHistory)
			return AllTime;
		if (_slicerStartUtc is { } start && _slicerEndUtc is { } end)
			return (start, end);
		return null;
	}

	/// <summary>
	/// After a load that did not finish, selects the segment of the range still on screen, which also
	/// lets the user choose the other one again. Only the running load does this: one that a newer
	/// load replaced, or that a detach cut off, leaves the range the user asked for.
	/// </summary>
	private void ReturnToShownRange(CancellationTokenSource load)
	{
		if (!ReferenceEquals(_runningLoad, load) || _shownFullHistory is not { } shown)
			return;

		_useFullHistory = shown;
		ShowChosenRange();
	}

	/// <summary>
	/// Puts the freshly fetched <see cref="_historyData"/> on screen. The chart selection goes first:
	/// its indices are positions in the series that was just replaced, so keeping them pointed the
	/// highlight, and the chart menu's plan, at whatever row now sits at that position.
	/// </summary>
	private void ShowLoadedHistory()
	{
		/* The rows come back from Core, which knows nothing about connections. Each one is given
		   this control's holder here, before anything binds them, so its own time columns read
		   the server it was fetched from (E5). */
		foreach (var row in _historyData)
			row.ServerOffset = _serverOffset;

		_shownFullHistory = _useFullHistory;
		ApplyTimeZoneHeaders();
		ClearChartSelection();

		BuildColorMap();
		HistoryDataGrid.ItemsSource = _historyData;
		ApplyColorIndicators();

		if (_historyData.Count > 0)
		{
			_dataSummaryText = SummarizeHistory();
			StatusText.Text = _dataSummaryText;
		}
		else
		{
			StatusText.Text = "No history data found for this query.";
		}

		UpdateChart();
		PopulateLegendPanel();
	}

	/// <summary>The status strip's summary of the rows on screen, in the current display mode.</summary>
	private string SummarizeHistory()
	{
		// There is one row for each plan and interval, so the rows are not the intervals.
		var intervalCount = _historyData.Select(r => r.IntervalStartUtc).Distinct().Count();
		var planCount = _historyData.Select(r => r.QueryPlanHash).Distinct().Count();
		var totalExec = _historyData.Sum(r => r.CountExecutions);
		var first = TimeDisplayHelper.ConvertForDisplay(_historyData.Min(r => r.IntervalStartUtc), _serverOffset);
		var last = TimeDisplayHelper.ConvertForDisplay(_historyData.Max(r => r.IntervalStartUtc), _serverOffset);
		// The zone is named for UTC and Server, as the time slicer names it. Local carries none.
		return FormatHistoryStatus(intervalCount, planCount, totalExec, first, last) + TimeDisplayHelper.Suffix;
	}

	/// <summary>
	/// Brings an open History to a new display mode without fetching again: the headers, the rows,
	/// the status summary and the chart's time axis. The rows stay bound, so a sort and the scroll
	/// position stay, and the chart selection is drawn again at its new times.
	/// </summary>
	private void ShowTimeDisplayMode()
	{
		ApplyTimeZoneHeaders();
		if (_historyData.Count == 0)
			return;

		foreach (var row in _historyData)
			row.NotifyTimeDisplayChanged();

		// A progress or error message on the strip is left alone.
		var showingSummary = StatusText.Text == _dataSummaryText;
		_dataSummaryText = SummarizeHistory();
		if (showingSummary)
			StatusText.Text = _dataSummaryText;

		if (_tooltip != null)
			_tooltip.IsOpen = false;

		UpdateChart();
		HighlightDotsOnChart(_selectedRowIndices);
	}

	/// <summary>
	/// The word a time column's header carries for a display mode, the same word the main grid's
	/// "Last Executed (Local)" header uses for Local.
	/// </summary>
	internal static string TimeZoneWord(TimeDisplayMode mode) => mode switch
	{
		TimeDisplayMode.Utc => "UTC",
		TimeDisplayMode.Server => "Server",
		_ => "Local"
	};

	/// <summary>
	/// Names the zone on the two time columns. The cells, the chart and the status strip all go
	/// through <see cref="TimeDisplayHelper"/>, so they follow the one display setting, and the
	/// header says which setting the rows were formatted with.
	/// </summary>
	private void ApplyTimeZoneHeaders()
	{
		var word = TimeZoneWord(TimeDisplayHelper.Current);
		foreach (var column in HistoryDataGrid.Columns)
		{
			if (column.Header is not string header)
				continue;
			if (header.StartsWith("Interval Start", StringComparison.Ordinal))
				column.Header = $"Interval Start ({word})";
			else if (header.StartsWith("Last Execution", StringComparison.Ordinal))
				column.Header = $"Last Execution ({word})";
		}
	}

	/// <summary>
	/// True when another load has taken this one's place. CancelFetch leaves the field null, so a
	/// plain cancel is not "superseded" and still hides the panel.
	/// </summary>
	private bool IsSupersededLoad(CancellationTokenSource load) =>
		_fetchCts != null && !ReferenceEquals(_fetchCts, load);

	/// <summary>
	/// The status strip's summary of a fetched history: each count agrees with its noun, so one
	/// interval, one plan and one execution read "1 interval, 1 plan, 1 total execution".
	/// </summary>
	internal static string FormatHistoryStatus(int intervals, int plans, long totalExecutions, DateTime first, DateTime last) =>
		$"{intervals} {(intervals == 1 ? "interval" : "intervals")}, {plans} {(plans == 1 ? "plan" : "plans")}, " +
		$"{totalExecutions:N0} total {(totalExecutions == 1 ? "execution" : "executions")} " +
		$"from {first.ToString("MM/dd HH:mm", TimeDisplayHelper.Culture)} to {last.ToString("MM/dd HH:mm", TimeDisplayHelper.Culture)}";

}
