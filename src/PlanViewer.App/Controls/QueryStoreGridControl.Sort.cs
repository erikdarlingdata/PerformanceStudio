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
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class QueryStoreGridControl : UserControl
{
    private async void OrderBy_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialOrderByLoaded) return;
        var newOrderBy = (OrderByBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "cpu";
        if (newOrderBy == _lastFetchedOrderBy) return;

        _lastFetchedOrderBy = newOrderBy;

        _refusedPickReason = null;
        var thisFetch = BeginFetch();
        var ct = thisFetch.Token;

        // Capture the current slicer selection so it survives the reload. After a database switch
        // the slicer is empty, and the range the grid last used is the one to keep.
        var selStart = TimeRangeSlicer.SelectionStart ?? _slicerStartUtc;
        var selEnd = TimeRangeSlicer.SelectionEnd ?? _slicerEndUtc;

        FetchButton.IsEnabled = false;
        StatusText.Text = "Refreshing metric...";
        // The grid's own message is about the fetch before this one, or about none at all.
        GridEmptyMessage.IsVisible = false;

        try
        {
            var sliceData = await FetchTimeSlicesAsync(newOrderBy, ct);
            if (ct.IsCancellationRequested) return;

            if (sliceData.Count > 0)
            {
                // Suppress the implicit RangeChanged fetch — we will refresh the grid explicitly below
                _suppressRangeChanged = true;
                try { TimeRangeSlicer.LoadData(sliceData, newOrderBy, selStart, selEnd); }
                finally { _suppressRangeChanged = false; }

                // Explicitly refresh the grid with the new metric and current time range
                await FetchPlansForRangeAsync();
            }
            else
            {
                StatusText.Text = "No time-slicer data available.";
            }
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, ct))
        {
            /* Superseded by a newer fetch, or the grid's tab closed; nothing to say either way.
               The token decides, not the exception type: SqlClient reports a cancel that lands
               while the server is still running the query as a SqlException (#628). */
        }
        catch (Exception ex)
        {
            // #452's mirror: full message out, the status tooltip carries what the strip clips.
            StatusText.Text = ex.Message;
        }
        finally
        {
            // Same rule as Fetch_Click: a newer fetch that replaced this one owns the button.
            if (ReferenceEquals(_fetchCts, thisFetch))
            {
                GridLoadingOverlay.IsVisible = false;
                FetchButton.IsEnabled = true;
                ShowRefusedPickAgain();
            }
        }
    }

    private void TimeDisplay_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        var tag = (TimeDisplayBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (tag == null) return;
        /* This grid redraws the same way every other open view does, through the change event
           (ShowTimeDisplayMode). */
        TimeDisplayHelper.Current = tag switch
        {
            "Utc" => TimeDisplayMode.Utc,
            "Server" => TimeDisplayMode.Server,
            _ => TimeDisplayMode.Local
        };
    }

    /// <summary>
    /// Brings everything here that shows or names a time to the current mode, wherever the change
    /// came from: this grid's box, another grid's, or Settings.
    /// </summary>
    private void ShowTimeDisplayMode()
    {
        SelectComboByTag(TimeDisplayBox, TimeDisplayHelper.Current.ToString());
        RefreshLastExecutedHeader();
        /* Each row tells its cell to read the time again. The list itself is not reassigned, so
           the selected row and the scroll position stay. */
        foreach (var row in _filteredRows)
            row.NotifyTimeDisplayChanged();
        // A filter on Last Executed compares what the column shows, so it is applied again.
        if (_activeFilters.ContainsKey("LastExecuted"))
            ApplySortAndFilters();
        // Refresh slicer labels
        TimeRangeSlicer.Redraw();
        // The wait ribbon's labels and tips name times too, and on its own it redraws them only on a resize
        WaitStatsProfile.RedrawRibbon();
    }

    private void UpdateStatusText()
    {
        if (_rows.Count == 0) return;
        if (_groupByMode != QueryStoreGroupBy.None)
        {
            var rootCount = _groupedRootRows.Count;
            var visibleRoots = _filteredRows.Count(r => r.IndentLevel == 0);
            StatusText.Text = visibleRoots == rootCount
                ? $"{CountOf(rootCount, "group")} ({CountOf(_rows.Count, "total row")})"
                : $"{visibleRoots} / {CountOf(rootCount, "group")} (filtered)";
        }
        else
        {
            StatusText.Text = _filteredRows.Count == _rows.Count
                ? CountOf(_rows.Count, "plan")
                : $"{_filteredRows.Count} / {CountOf(_rows.Count, "plan")} (filtered)";
        }
    }

    /// <summary>A count with its noun in agreement: "1 group", "2 groups", "1 total row".</summary>
    internal static string CountOf(int count, string noun) =>
        count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private void ResultsGrid_Sorting(object? sender, DataGridColumnEventArgs e)
    {
        e.Handled = true;

        var colTag = SortTagOf(e.Column);
        if (colTag == null) return;

        // Toggle: first click on a new column → descending; second click → ascending; third → clear
        if (_sortedColumnTag == colTag)
        {
            if (!_sortAscending)
                _sortAscending = true;   // descending → ascending
            else
            {
                // ascending → clear sort
                _sortedColumnTag = null;
                foreach (var col in ResultsGrid.Columns)
                    col.Tag = col.Tag; // no-op, just reset indicator below
                UpdateSortIndicators(null);
                ApplySortAndFilters();
                return;
            }
        }
        else
        {
            _sortedColumnTag = colTag;
            _sortAscending = false;      // first click → descending
        }

        UpdateSortIndicators(e.Column);
        ApplySortAndFilters();
    }

    /// <summary>The name a column is sorted by, which <see cref="_sortedColumnTag"/> holds.</summary>
    private static string? SortTagOf(DataGridColumn column) => column.Tag as string ?? column.SortMemberPath;

    private void UpdateSortIndicators(DataGridColumn? activeColumn)
    {
        foreach (var col in ResultsGrid.Columns)
        {
            if (col.Header is not StackPanel sp) continue;
            var label = sp.Children.OfType<TextBlock>().LastOrDefault();
            if (label == null) continue;

            if (col == activeColumn)
                label.Text = _sortAscending ? $"{GetColumnLabel(sp)} ▲" : $"{GetColumnLabel(sp)} ▼";
            else
                label.Text = GetColumnLabel(sp);
        }
    }

    private static string GetColumnLabel(StackPanel header)
    {
        var tb = header.Children.OfType<TextBlock>().LastOrDefault();
        if (tb == null) return string.Empty;
        // Strip any existing sort indicator
        return tb.Text?.TrimEnd(' ', '▲', '▼') ?? string.Empty;
    }

    /// <summary>Ticks the top rows of a fresh fetch (and only those). Not for sorts or filters.</summary>
    private void ReapplyTopNSelection()
    {
        if (_filteredRows.Count == 0) return;
        foreach (var r in _rows) r.IsSelected = false;
        foreach (var r in _filteredRows.Take(AutoSelectTopN)) r.IsSelected = true;
    }

    private void ApplySortAndFilters()
    {
        if (_groupByMode != QueryStoreGroupBy.None)
        {
            ApplySortAndFiltersGrouped();
            return;
        }

        IEnumerable<QueryStoreRow> source = _rows.Where(RowMatchesAllFilters);

        if (_sortedColumnTag != null)
        {
            source = _sortAscending
                ? source.OrderBy(r => GetSortKey(_sortedColumnTag, r))
                : source.OrderByDescending(r => GetSortKey(_sortedColumnTag, r));
        }

        _filteredRows.Clear();
        foreach (var row in source)
            _filteredRows.Add(row);

        /* No top-row tick here: a sort or a column filter only reorders rows the user may already
           have ticked. The top row is ticked once, when a fetch brings new rows in. */
        UpdateStatusText();
        UpdateBarRatios();
    }

    /// <summary>
    /// <paramref name="waitCategory"/>: sort the roots by their share of that wait category, highest
    /// first, instead of by the sorted column (the wait ribbon's double-click).
    /// </summary>
    private void ApplySortAndFiltersGrouped(string? waitCategory = null)
    {
        // In grouped mode, sort/filter only root rows and rebuild the visible list
        IEnumerable<QueryStoreRow> source = _groupedRootRows.Where(RowMatchesAllFilters);

        if (waitCategory != null)
        {
            source = source.OrderByDescending(r => WaitRatioOf(r, waitCategory));
        }
        else if (_sortedColumnTag != null)
        {
            source = _sortAscending
                ? source.OrderBy(r => GetSortKey(_sortedColumnTag, r))
                : source.OrderByDescending(r => GetSortKey(_sortedColumnTag, r));
        }

        _filteredRows.Clear();
        foreach (var root in source)
        {
            _filteredRows.Add(root);
            if (root.IsExpanded)
                AddExpandedChildren(root);
        }

        UpdateStatusText();
        UpdateBarRatios();
    }

    private void UpdateBarRatios()
    {
        if (_filteredRows.Count == 0) return;

        var sortedColumnId = _sortedColumnTag != null &&
                             SortTagToColumnId.TryGetValue(_sortedColumnTag, out var sid) ? sid : null;

        foreach (var (columnId, accessor) in BarColumns)
        {
            var max = _filteredRows.Max(r => accessor(r));
            var isSorted = columnId == sortedColumnId;
            foreach (var row in _filteredRows)
            {
                var ratio = max > 0 ? accessor(row) / max : 0.0;
                row.SetBar(columnId, ratio, isSorted);
            }
        }

        UpdateWaitBarMode();
    }

    private static IComparable GetSortKey(string columnTag, QueryStoreRow r) =>
        columnTag switch
        {
            // Columns with no SortMemberPath: Avalonia uses the binding property name as key
            "QueryId"            => (IComparable)r.QueryId,
            "PlanId"             => r.PlanId,
            "QueryHash"          => r.QueryHash,
            "QueryPlanHash"      => r.QueryPlanHash,
            "ModuleName"         => r.ModuleName,
            "LastExecutedLocal"  => r.LastExecutedLocal,
            "ExecutionTypeDesc"  => r.ExecutionTypeDesc,
            // Columns with explicit SortMemberPath
            "ExecsSort"          => r.ExecsSort,
            "TotalCpuSort"       => r.TotalCpuSort,
            "AvgCpuSort"         => r.AvgCpuSort,
            "TotalDurSort"       => r.TotalDurSort,
            "AvgDurSort"         => r.AvgDurSort,
            "TotalReadsSort"     => r.TotalReadsSort,
            "AvgReadsSort"       => r.AvgReadsSort,
            "TotalWritesSort"    => r.TotalWritesSort,
            "AvgWritesSort"      => r.AvgWritesSort,
            "TotalPhysReadsSort" => r.TotalPhysReadsSort,
            "AvgPhysReadsSort"   => r.AvgPhysReadsSort,
            "TotalMemSort"       => r.TotalMemSort,
            "AvgMemSort"         => r.AvgMemSort,
            "WaitGrandTotalSort" => r.WaitGrandTotalSort,
            _                    => r.LastExecutedLocal,
        };
}
