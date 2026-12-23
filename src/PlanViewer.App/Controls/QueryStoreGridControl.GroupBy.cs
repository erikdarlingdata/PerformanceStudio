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
    private void GroupBy_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialOrderByLoaded) return;
        var newMode = GroupByInBox();
        if (newMode == _groupByMode) return;
        _groupByMode = newMode;

        /* The rows belong to the old mode, and Fetch below can refuse the "Search by" entry and read
           nothing. So they go now, along with a fetch of the old mode that is still running. */
        DropFetch();
        ClearRows();
        _waitSortCategory = null;
        GridEmptyMessage.IsVisible = false;

        // A column filter on a column the group rows have no value for would hide every group.
        foreach (var colId in _activeFilters.Keys.Where(IsBlankOnGroupRows).ToList())
            _activeFilters.Remove(colId);
        UpdateFilterButtonStyles();

        // Show/hide the expand column (first column in the grid)
        ResultsGrid.Columns[0].IsVisible = _groupByMode != QueryStoreGroupBy.None;

        // Reorder columns: move the group key column right after expand+checkbox
        ReorderColumnsForGroupBy();

        // Re-fetch with new grouping
        Fetch_Click(null, new RoutedEventArgs());
    }

    private const int ModuleColumnIndex = 6;

    /// <summary>Room for an ordinary schema.procedure name.</summary>
    private const double ModuleGroupWidth = 220;

    /// <summary>The Module column's width from before grouping by module widened it, else null.</summary>
    private DataGridLength? _widthBeforeModuleGroup;

    /// <summary>The width the XAML gives the Module column, read before anything changes it.</summary>
    private DataGridLength? _moduleColumnOwnWidth;

    /// <summary>
    /// Widens the Module column while the grid is grouped by module, and puts it back after. A width
    /// the user gave the column is theirs and stays.
    /// </summary>
    private void SizeModuleColumn()
    {
        var column = ResultsGrid.Columns[ModuleColumnIndex];
        _moduleColumnOwnWidth ??= column.Width;

        if (_groupByMode == QueryStoreGroupBy.Module)
        {
            if (_widthBeforeModuleGroup == null && column.Width.Value == _moduleColumnOwnWidth.Value.Value)
            {
                _widthBeforeModuleGroup = column.Width;
                column.Width = new DataGridLength(ModuleGroupWidth);
            }
        }
        else if (_widthBeforeModuleGroup is { } before)
        {
            if (column.Width.Value == ModuleGroupWidth)
                column.Width = before;
            _widthBeforeModuleGroup = null;
        }
    }

    private void ReorderColumnsForGroupBy()
    {
        var cols = ResultsGrid.Columns;
        SizeModuleColumn();

        if (_groupByMode == QueryStoreGroupBy.None)
        {
            // Restore original column order
            if (_savedColumnDisplayIndices != null)
            {
                for (int i = 0; i < cols.Count && i < _savedColumnDisplayIndices.Length; i++)
                    cols[i].DisplayIndex = _savedColumnDisplayIndices[i];
                _savedColumnDisplayIndices = null;
            }
            return;
        }

        // Save original order if not yet saved
        _savedColumnDisplayIndices ??= cols.Select(c => c.DisplayIndex).ToArray();

        // Column definition indices (AXAML order):
        //   0=Expand, 1=Checkbox, 2=QueryId, 3=PlanId, 4=QueryHash, 5=PlanHash, 6=Module
        if (_groupByMode == QueryStoreGroupBy.QueryHash)
        {
            // Order: Expand, Checkbox, QueryHash, PlanHash, QueryId, PlanId, ...
            cols[4].DisplayIndex = 2;  // QueryHash → 2
            cols[5].DisplayIndex = 3;  // PlanHash → 3
            cols[2].DisplayIndex = 4;  // QueryId → 4
            cols[3].DisplayIndex = 5;  // PlanId → 5
        }
        else // Module
        {
            // Order: Expand, Checkbox, Module, QueryHash, QueryId, PlanId, ...
            cols[ModuleColumnIndex].DisplayIndex = 2;  // Module → 2
            cols[4].DisplayIndex = 3;  // QueryHash → 3
            cols[2].DisplayIndex = 4;  // QueryId → 4
            cols[3].DisplayIndex = 5;  // PlanId → 5
        }
    }

    private void ExpandRow_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        if (btn.DataContext is not QueryStoreRow row) return;
        ToggleRowExpansion(row);
    }

    private void ResultsGrid_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual v) return;
        // Buttons handle their own double-click: the expand chevron and the select checkbox
        // (CheckBox derives from Button). includeSelf, so a press on the button itself counts.
        if (v.FindAncestorOfType<Button>(includeSelf: true) != null) return;
        if (v.FindAncestorOfType<DataGridRow>() == null) return;
        if (ResultsGrid.SelectedItem is not QueryStoreRow row) return;

        // A grouped header row has no plan of its own, so it keeps expanding and collapsing.
        if (row.HasChildren)
        {
            ToggleRowExpansion(row);
            return;
        }

        // Every other row loads exactly what the context menu's "Load Plan" would load.
        LoadHighlightedPlan_Click(sender, e);
    }

    private void ToggleRowExpansion(QueryStoreRow row)
    {
        if (!row.HasChildren) return;

        row.IsExpanded = !row.IsExpanded;

        if (row.IsExpanded)
        {
            // Insert children after this row in _filteredRows
            var idx = _filteredRows.IndexOf(row);
            if (idx < 0) return;
            var insertAt = idx + 1;
            foreach (var child in row.Children)
            {
                _filteredRows.Insert(insertAt, child);
                insertAt++;
            }

            // Scroll the first child into view so the expansion is visible
            if (row.Children.Count > 0)
                ResultsGrid.ScrollIntoView(row.Children[0], null);
        }
        else
        {
            // Remove children (and their expanded children) recursively
            CollapseRowChildren(row);
        }

        UpdateStatusText();
        UpdateBarRatios();
    }

    private void CollapseRowChildren(QueryStoreRow parent)
    {
        foreach (var child in parent.Children)
        {
            if (child.IsExpanded)
            {
                child.IsExpanded = false;
                CollapseRowChildren(child);
            }
            _filteredRows.Remove(child);
        }
    }

    private static void AddExpandedChildren(QueryStoreRow parent, List<QueryStoreRow> rows)
    {
        foreach (var child in parent.Children)
        {
            rows.Add(child);
            if (child.IsExpanded)
                AddExpandedChildren(child, rows);
        }
    }
}
