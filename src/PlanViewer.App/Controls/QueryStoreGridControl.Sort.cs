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
        // Gone now, not when the new ones land: the slicer read below can fail or find nothing.
        ClearRows();
        // The new metric's rows come in its own order, not the old one's wait category.
        _waitSortCategory = null;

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
                ShowNoTimeSlices();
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

        _waitSortCategory = null;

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

        ShowRows(SortedRows());

        /* No top-row tick here: a sort or a column filter only reorders rows the user may already
           have ticked. The top row is ticked once, when a fetch brings new rows in. */
        UpdateStatusText();
        UpdateBarRatios();
    }

    private void ApplySortAndFiltersGrouped()
    {
        ShowRows(SortedRows());
        UpdateStatusText();
        UpdateBarRatios();
    }

    /// <summary>
    /// The rows to show, in the order they go: those the column filters let through (or those
    /// <paramref name="shows"/> picks), sorted by the wait category that was double-clicked or else by
    /// the column with the arrow. Grouped, that is the root rows, each expanded one followed by its
    /// children.
    /// </summary>
    private List<QueryStoreRow> SortedRows(Func<QueryStoreRow, bool>? shows = null)
    {
        var grouped = _groupByMode != QueryStoreGroupBy.None;
        IEnumerable<QueryStoreRow> source = grouped ? _groupedRootRows : _rows;
        source = source.Where(shows ?? RowMatchesAllFilters);

        if (_waitSortCategory is { } category)
        {
            source = source.OrderByDescending(r => WaitRatioOf(r, category));
        }
        else if (_sortedColumnTag is { } tag)
        {
            source = _sortAscending
                ? source.OrderBy(r => GetSortKey(tag, r))
                : source.OrderByDescending(r => GetSortKey(tag, r));
        }

        if (!grouped)
            return source.ToList();

        var rows = new List<QueryStoreRow>();
        foreach (var root in source)
        {
            rows.Add(root);
            if (root.IsExpanded)
                AddExpandedChildren(root, rows);
        }
        return rows;
    }

    private void ShowRows(List<QueryStoreRow> rows)
    {
        _filteredRows.Clear();
        foreach (var row in rows)
            _filteredRows.Add(row);
    }

    /// <summary>
    /// The waits arrive after the rows were sorted, so a sort that reads them is applied again. The
    /// user may be reading the rows by then: the selected row and the place scrolled to stay, and the
    /// status strip, which may hold the note of a failed read, is left alone.
    /// </summary>
    private void ResortForWaits()
    {
        if (_sortedColumnTag != "WaitGrandTotalSort" && _waitSortCategory == null)
            return;

        /* Only the order changes: which rows show is the column filters' business. A grid in a background
           tab applies them again after a Time Display change when it comes back, and filtering here would
           cut the list short under the place it was scrolled to. */
        var rows = SortedRows(_filteredRows.ToHashSet().Contains);
        if (rows.SequenceEqual(_filteredRows))
            return;

        var selected = ResultsGrid.SelectedItem;
        var top = FirstRowInView();
        var across = FirstColumnInView();

        ShowRows(rows);
        ResultsGrid.SelectedItem = selected;

        if (top >= 0)
        {
            /* The grid starts again at the top. Going to the last row first means the row that was
               first comes back into view at the top edge, not at the bottom one. */
            ResultsGrid.UpdateLayout();
            ResultsGrid.ScrollIntoView(_filteredRows[^1], across);
            ResultsGrid.UpdateLayout();
            ResultsGrid.ScrollIntoView(_filteredRows[top], across);
        }
    }

    /// <summary>The position in the list of the first row on screen, or -1 when none is.</summary>
    private int FirstRowInView()
    {
        var first = ResultsGrid.GetVisualDescendants()
            .OfType<DataGridRow>()
            .Where(r => r.IsVisible && r.Bounds.Bottom > 1)
            .MinBy(r => r.Bounds.Y);
        return first?.DataContext is QueryStoreRow row ? _filteredRows.IndexOf(row) : -1;
    }

    /// <summary>
    /// The leftmost column that is on screen from its left edge. Scrolling a row into view names a
    /// column too, and naming one already in view leaves the grid where it is across.
    /// </summary>
    private DataGridColumn? FirstColumnInView() =>
        ResultsGrid.GetVisualDescendants()
            .OfType<DataGridColumnHeader>()
            .Where(h => h.IsVisible && h.Content is Control)
            .Select(h => (h.Content, Left: h.TranslatePoint(default, ResultsGrid)?.X ?? -1))
            .Where(h => h.Left >= 0)
            .OrderBy(h => h.Left)
            .Select(h => ResultsGrid.Columns.FirstOrDefault(c => ReferenceEquals(c.Header, h.Content)))
            .FirstOrDefault(c => c != null);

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
