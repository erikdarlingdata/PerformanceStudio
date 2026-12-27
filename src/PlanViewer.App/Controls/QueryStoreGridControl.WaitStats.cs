using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class QueryStoreGridControl : UserControl
{
    private async System.Threading.Tasks.Task LoadTimeSlicerDataAsync(
        string metric, CancellationToken ct,
        DateTime? preserveStart = null, DateTime? preserveEnd = null)
    {
        try
        {
            var sliceData = await FetchTimeSlicesAsync(metric, ct);
            if (ct.IsCancellationRequested) return;
            if (sliceData.Count > 0)
            {
                _loadingSlicer = true;
                try { TimeRangeSlicer.LoadData(sliceData, metric, preserveStart, preserveEnd); }
                finally { _loadingSlicer = false; }
            }
            else
                ShowNoTimeSlices();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            /* The caller's cancel path decides what a cancel looks like ("Cancelled." in
               Fetch_Click), so a cancel has to reach it as an OperationCanceledException. SqlClient
               reports one that lands while the server is still running the query as a SqlException,
               which the handler below would show as "Slicer: A severe error occurred..." (#628). */
            throw new OperationCanceledException(ex.Message, ex, ct);
        }
        catch (Exception ex)
        {
            // #452's mirror: full message out, the status tooltip carries what the strip clips.
            StatusText.Text = $"Slicer: {ex.Message}";
        }
    }

    /// <summary>No range to fetch plans for, so no rows: the grid says why, as the strip does. The server
    /// filters take no part in this read, so their note would mislead here.</summary>
    private void ShowNoTimeSlices()
    {
        StatusText.Text = "No time-slicer data available.";
        ShowGridMessage(StatusText.Text);
    }

    private System.Threading.Tasks.Task<List<QueryStoreTimeSlice>> FetchTimeSlicesAsync(
        string metric, CancellationToken ct) =>
        TimeSliceFetcher?.Invoke(_connectionString, ct)
            ?? QueryStoreService.FetchTimeSliceDataAsync(_connectionString, metric, _slicerDaysBack, ct);

    private System.Threading.Tasks.Task<List<(long PlanId, WaitCategoryTotal Wait)>> FetchPlanWaitsAsync(
        DateTime startUtc, DateTime endUtc, IReadOnlyList<long> planIds,
        IDictionary<long, double>? planDurationsMs, CancellationToken ct) =>
        PlanWaitsFetcher?.Invoke(planIds, planDurationsMs, WaitExecutionTypes, ct)
            ?? QueryStoreService.FetchPlanWaitStatsAsync(
                _connectionString, startUtc, endUtc, planIds, ct, planDurationsMs, WaitExecutionTypes);

    /// <summary>The execution types the rows on screen were fetched for. Null is every type. The waits,
    /// those of the chart too, cover the same ones.</summary>
    internal string[]? WaitExecutionTypes { get; private set; }

    /// <summary>The range and execution types the chart is for.</summary>
    private (DateTime? Start, DateTime? End, string Types) _chartScope;

    /// <summary>
    /// Called when a fetch begins. A chart of another range or of other execution types goes now, not
    /// when the new one lands: that read can fail. A refresh of the same ones keeps it until then.
    /// </summary>
    private void TakeWaitScope(QueryStoreFilter? filter)
    {
        WaitExecutionTypes = filter?.ExecutionTypeDescs;
        var scope = (_slicerStartUtc, _slicerEndUtc, string.Join(",", WaitExecutionTypes ?? []));
        if (scope == _chartScope) return;

        _chartScope = scope;
        WaitStatsProfile.SetBarProfile(null);
        ClearRibbon();
    }

    private void ClearRibbon() => WaitStatsProfile.SetRibbonData(new List<WaitCategoryTimeSlice>());

    /// <summary>
    /// Fetches global bar + ribbon wait stats (independent of grid plan IDs).
    /// Shows loading indicator on the wait stats panel.
    /// </summary>
    private async System.Threading.Tasks.Task FetchGlobalWaitStatsOnlyAsync(
        DateTime startUtc, DateTime endUtc, CancellationToken ct)
    {
        var read = ++_chartWaitReads;
        WaitStatsProfile.SetLoading(true);
        var barRead = false;
        // One time for both charts, so that they give one rate.
        var buckets = SlicerBucketsIn(startUtc, endUtc);
        var covered = WaitRate.TimeCovered(buckets, startUtc, endUtc, TimeRangeSlicer.ServerUtcNow());
        try
        {
            // Global (bar)
            var globalWaits = await (GlobalWaitsFetcher?.Invoke(_connectionString, WaitExecutionTypes, ct)
                ?? QueryStoreService.FetchGlobalWaitStatsAsync(
                    _connectionString, startUtc, endUtc, ct, WaitExecutionTypes));
            if (ct.IsCancellationRequested) { return; }
            foreach (var wait in globalWaits)
                wait.WaitRatio = WaitRate.Average(wait.WaitSeconds, covered.Start, covered.End);
            var globalProfile = QueryStoreService.BuildWaitProfile(globalWaits);
            WaitStatsProfile.SetBarProfile(globalProfile);
            barRead = true;
            ReapplyOthers();

            // Global (ribbon) — fetched lazily, data ready for toggle
            var ribbonData = await (RibbonFetcher?.Invoke(_connectionString, WaitExecutionTypes, ct)
                ?? QueryStoreService.FetchGlobalWaitStatsRibbonAsync(
                    _connectionString, startUtc, endUtc, ct, WaitExecutionTypes));
            if (ct.IsCancellationRequested) { return; }
            WaitStatsProfile.SetRibbonData(ribbonData, buckets, covered);
            ReapplyOthers();
            if (read == _chartWaitReads) AddToStatus(ChartWaitsRead, null);
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, ct)) { }
        catch (Exception ex)
        {
            if (read == _chartWaitReads)
            {
                if (!barRead) WaitStatsProfile.SetBarProfile(null);
                ClearRibbon();
                ReapplyOthers();
                AddToStatus(ChartWaitsRead, ex.Message);
            }
        }
        finally
        {
            // The loading state belongs to the newest fetch (see FetchPlansForRangeAsync).
            if (IsCurrentFetch(ct))
                WaitStatsProfile.SetLoading(false);
        }
    }

    /// <summary>
    /// The slicer's buckets that a range overlaps, whole and the quiet ones too, for the ribbon's axis
    /// and the time that the waits are divided by.
    /// </summary>
    private List<(DateTime Start, TimeSpan Length)> SlicerBucketsIn(DateTime startUtc, DateTime endUtc)
    {
        var buckets = new List<(DateTime Start, TimeSpan Length)>();
        if (TimeRangeSlicer.StepAt is not { } stepAt)
            return buckets;

        // The bucket after the range is read too: it can end the last one early.
        var starts = TimeRangeSlicer.BucketStartsIn(DateTime.MinValue, DateTime.MaxValue).ToList();
        var first = starts.Count - TimeRangeSlicer.BucketStartsIn(startUtc, DateTime.MaxValue).Count();
        /* After a change of the interval length, the bucket before can hold an interval that ends in
           the range's first hour. The wait queries read that interval whole. */
        if (first > 0 && first < starts.Count
            && starts[first - 1] + QueryStoreTimeline.Coverage(TimeRangeSlicer.BucketMinutesAt(starts[first - 1])) > startUtc)
            first--;
        for (var i = first; i < starts.Count && starts[i] < endUtc; i++)
            buckets.Add((starts[i], QueryStoreTimeline.BucketLength(starts[i],
                i + 1 < starts.Count ? starts[i + 1] : null, stepAt, TimeRangeSlicer.BucketMinutesAt(starts[i]))));
        return buckets;
    }

    /// <summary>
    /// Fetches per-plan wait stats for the plan IDs currently in the grid.
    /// </summary>
    private async System.Threading.Tasks.Task FetchPerPlanWaitStatsAsync(
        DateTime startUtc, DateTime endUtc, CancellationToken ct)
    {
        var read = ++_planWaitReads;
        var reading = PlanWaitsRead;
        try
        {
            var visiblePlanIds = _rows.Select(r => r.PlanId).ToList();
            var planWaits = await FetchPlanWaitsAsync(startUtc, endUtc, visiblePlanIds, null, ct);
            if (ct.IsCancellationRequested) { return; }

            reading = WaitProfilesBuild;
            var byPlan = planWaits
                .GroupBy(x => x.PlanId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Wait).ToList());

            foreach (var row in _rows)
            {
                if (byPlan.TryGetValue(row.PlanId, out var waits))
                    row.WaitProfile = QueryStoreService.BuildWaitProfile(waits);
                else
                    row.WaitProfile = null;
            }
            UpdateWaitBarMode();
            ResortForWaits();
            if (read == _planWaitReads)
            {
                AddToStatus(PlanWaitsRead, null);
                AddToStatus(WaitProfilesBuild, null);
            }
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, ct)) { }
        catch (Exception ex)
        {
            if (read == _planWaitReads) AddToStatus(reading, ex.Message);
        }
    }

    /// <summary>
    /// Full wait stats fetch (global + ribbon + per-plan). Used when re-expanding the wait stats panel.
    /// </summary>
    private async System.Threading.Tasks.Task FetchWaitStatsAsync(
        DateTime startUtc, DateTime endUtc, CancellationToken ct)
    {
        await FetchGlobalWaitStatsOnlyAsync(startUtc, endUtc, ct);
        if (_groupByMode != QueryStoreGroupBy.None)
            await FetchGroupedWaitStatsAsync(startUtc, endUtc, ct);
        else
            await FetchPerPlanWaitStatsAsync(startUtc, endUtc, ct);
    }

    private void OnWaitCategoryClicked(object? sender, string category)
    {
        // Toggle highlight: click same category again → clear
        if (_waitHighlightCategory == category)
            _waitHighlightCategory = null;
        else
            _waitHighlightCategory = category;

        ApplyWaitHighlight();
    }

    private void OnWaitCategoryDoubleClicked(object? sender, string category)
    {
        _waitHighlightCategory = category;
        ApplyWaitHighlight();

        // Clear column sort indicators since we're using custom sort
        _sortedColumnTag = null;
        UpdateSortIndicators(null);

        // Kept, so that waits which arrive later, and a column filter, sort by it too.
        _waitSortCategory = category;
        ShowRows(SortedRows());
        UpdateBarRatios();
    }

    /// <summary>
    /// How much of a row's wait time is in one wait category (0 when it has none). The bar names only
    /// a row's top three categories, so this reads the ratios of all of them. "Others" is not a
    /// category of its own: it is every category the double-clicked chart does not name, or the row's own
    /// segment for the rest while the chart is empty.
    /// </summary>
    private double WaitRatioOf(QueryStoreRow row, string category)
    {
        if (row.WaitProfile is not { } profile)
            return 0;
        if (category == "Others" && WaitStatsProfile.SortNames is { Count: > 0 } named)
            return profile.CategoryRatios.Where(c => !named.Contains(c.Key)).Sum(c => c.Value);
        return profile.CategoryRatios.TryGetValue(category, out var ratio)
            ? ratio
            : profile.Segments.Where(s => s.Category == category).Sum(s => s.WaitRatio);
    }

    private void ApplyWaitHighlight()
    {
        WaitStatsProfile.SetHighlight(_waitHighlightCategory);
        var named = WaitStatsProfile.HighlightNames;
        foreach (var row in _rows)
        {
            row.WaitChartCategories = named;
            row.WaitHighlightCategory = _waitHighlightCategory;
        }
    }

    /// <summary>What "Others" covers changes with the chart, so its highlight and sort are applied again.</summary>
    private void ReapplyOthers()
    {
        if (_waitHighlightCategory == "Others") ApplyWaitHighlight();
        if (_waitSortCategory == "Others") ResortForWaits();
    }

    private void OnWaitStatsCollapsedChanged(object? sender, bool collapsed)
    {
        _waitStatsEnabled = !collapsed;

        var waitProfileCol = ResultsGrid.Columns
            .FirstOrDefault(c => c.SortMemberPath == "WaitGrandTotalSort");
        if (waitProfileCol != null)
            waitProfileCol.IsVisible = !collapsed;

        /* Only with a slicer on screen: after a database switch it is empty until the next fetch,
           and the range kept for that fetch is not yet this database's. */
        if (!collapsed && _waitStatsSupported && TimeRangeSlicer.SelectionStart != null
            && _slicerStartUtc.HasValue && _slicerEndUtc.HasValue)
        {
            // Re-fetch wait stats when expanding — reuse the shared CTS
            var ct = _fetchCts.Token;
            _ = FetchWaitStatsAsync(_slicerStartUtc.Value, _slicerEndUtc.Value, ct);
        }
    }

    private void WaitStatsChevron_Click(object? sender, RoutedEventArgs e)
    {
        _waitPanelClosedByUser = !WaitStatsProfile.IsCollapsed;
        SetWaitPanelOpen(!_waitPanelClosedByUser);
    }

    /// <summary>The user closed the panel, which a switch to another database must not undo.</summary>
    private bool _waitPanelClosedByUser;

    private void SetWaitPanelOpen(bool open)
    {
        if (open)
        {
            WaitStatsProfile.Expand();
            WaitStatsChevronButton.Content = "»";
            SlicerRow.ColumnDefinitions[0].Width = new GridLength(2, GridUnitType.Star);
            SlicerRow.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            WaitStatsProfile.Collapse();
            WaitStatsChevronButton.Content = "«";
            SlicerRow.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            SlicerRow.ColumnDefinitions[2].Width = new GridLength(0);
        }
    }

    /// <summary>
    /// Shows or hides the wait panel, its chevron and the wait column for the database shown:
    /// all of them hidden where wait stats are not captured.
    /// </summary>
    private void ShowWaitStatsSupport()
    {
        WaitStatsChevronButton.IsVisible = _waitStatsSupported;
        WaitStatsSplitter.IsVisible = _waitStatsSupported;
        // Opening or closing the panel sets the column through OnWaitStatsCollapsedChanged.
        SetWaitPanelOpen(_waitStatsSupported && !_waitPanelClosedByUser);
        if (!_waitStatsSupported)
            SlicerRow.ColumnDefinitions[0].Width = new GridLength(2, GridUnitType.Star);
    }

    private void WaitModeToggle_Click(object? sender, RoutedEventArgs e)
    {
        _waitPercentMode = !_waitPercentMode;
        if (sender is Button btn)
            btn.Content = _waitPercentMode ? "%" : "v";
        UpdateWaitBarMode();
    }

    private void UpdateWaitBarMode()
    {
        var maxGrand = _filteredRows.Count > 0
            ? _filteredRows.Max(r => r.WaitProfile?.GrandTotalRatio ?? 0)
            : 1.0;
        if (maxGrand <= 0) maxGrand = 1.0;
        foreach (var row in _filteredRows)
        {
            row.WaitPercentMode = _waitPercentMode;
            row.WaitMaxGrandTotal = maxGrand;
        }
    }
}
