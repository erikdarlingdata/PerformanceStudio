using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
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
    /* ── The Select All / Select None button ────────────────────────────────
       Select All ticks the rows in view. Select None unticks every row, those a filter or a
       collapsed group hides too (#907). The click and the text go by the same test: there is a tick
       somewhere and no row in view is left to tick. Ticks change by hand, by the click and by a
       fetch, and the rows in view by a fetch, a filter, a sort, an expanded group and a database
       switch. Both are watched here rather than named at each of those places. */

    private bool _selectToggleTextQueued;

    private bool NextClickUnticks => _rows.Any(r => r.IsSelected) && _filteredRows.All(r => r.IsSelected);

    private void WatchSelection()
    {
        _filteredRows.CollectionChanged += (_, _) => QueueSelectToggleText();
        // Every row, in view or not, comes in through _rows.
        _rows.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is null) return;
            foreach (QueryStoreRow row in e.NewItems)
                row.PropertyChanged += OnRowPropertyChanged;
        };
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QueryStoreRow.IsSelected))
            QueueSelectToggleText();
    }

    /// <summary>Asks for one look at the rows, however many ticks or rows change before it runs.</summary>
    private void QueueSelectToggleText()
    {
        if (_selectToggleTextQueued) return;
        _selectToggleTextQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(UpdateSelectToggleText);
    }

    private void UpdateSelectToggleText()
    {
        _selectToggleTextQueued = false;
        SelectToggleButton.Content = NextClickUnticks ? "Select None" : "Select All";
    }

    private void SelectToggle_Click(object? sender, RoutedEventArgs e)
    {
        var untick = NextClickUnticks;
        foreach (var row in untick ? _rows : _filteredRows)
            row.IsSelected = !untick;
    }

    private void LoadSelected_Click(object? sender, RoutedEventArgs e)
    {
        List<QueryStorePlan> selected;
        if (_groupByMode != QueryStoreGroupBy.None)
        {
            // In grouped mode, expand selected grouped rows to their leaf plans
            selected = _filteredRows
                .Where(r => r.IsSelected)
                .SelectMany(r => r.HasChildren ? CollectLeafPlans(r) : (r.PlanId > 0 && r.QueryId > 0 ? [r.Plan] : []))
                .ToList();
        }
        else
        {
            selected = _filteredRows.Where(r => r.IsSelected).Select(r => r.Plan).ToList();
        }
        selected = DistinctByPlanId(selected);
        if (selected.Count > 0)
            PlansSelected?.Invoke(this, selected);
    }

    /// <summary>
    /// One entry per plan id. A ticked parent expands to its leaf plans, and a ticked child under it
    /// (Select All ticks both) adds the same plan again, so the same plan was opened in several tabs.
    /// Plans with no id (0) are not collapsed into each other.
    /// </summary>
    private static List<QueryStorePlan> DistinctByPlanId(List<QueryStorePlan> plans)
    {
        var seen = new HashSet<long>();
        var distinct = new List<QueryStorePlan>(plans.Count);
        foreach (var plan in plans)
        {
            if (plan.PlanId > 0 && !seen.Add(plan.PlanId))
                continue;
            distinct.Add(plan);
        }
        return distinct;
    }

    private void LoadHighlightedPlan_Click(object? sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is not QueryStoreRow row) return;

        // In grouped mode, load all descendant leaf plans with real IDs
        if (_groupByMode != QueryStoreGroupBy.None && row.HasChildren)
        {
            var leafPlans = CollectLeafPlans(row);
            if (leafPlans.Count > 0)
                PlansSelected?.Invoke(this, leafPlans);
        }
        else if (row.PlanId > 0 && row.QueryId > 0)
        {
            PlansSelected?.Invoke(this, new List<QueryStorePlan> { row.Plan });
        }
    }

    /// <summary>
    /// Recursively collects all leaf-level plans (PlanId > 0 and QueryId > 0) from a grouped row and its descendants.
    /// </summary>
    private static List<QueryStorePlan> CollectLeafPlans(QueryStoreRow row)
    {
        var plans = new List<QueryStorePlan>();
        if (row.Children.Count == 0)
        {
            if (row.PlanId > 0 && row.QueryId > 0)
                plans.Add(row.Plan);
        }
        else
        {
            foreach (var child in row.Children)
                plans.AddRange(CollectLeafPlans(child));
        }
        return plans;
    }

    private void ViewHistory_Click(object? sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is not QueryStoreRow row) return;
        if (string.IsNullOrEmpty(row.QueryHash)) return;

        var metricTag = QueryStoreHistoryWindow.MapOrderByToMetricTag(_lastFetchedOrderBy);

        /* The grid's own holder, not the session's current one: this History reads the grid's
           server, and the session may have reconnected somewhere else since the grid opened (E5). */
        var control = new QueryStoreHistoryControl(
            _connectionString,
            row.QueryHash,
            row.FullQueryText,
            _database,
            _serverOffset,
            initialMetricTag: metricTag,
            slicerStartUtc: _slicerStartUtc,
            slicerEndUtc: _slicerEndUtc,
            slicerDaysBack: _slicerDaysBack);
        control.Origin = Origin; // a plan loaded from it runs where this grid reads (#819)

        var shortHash = row.QueryHash.Length > 8 ? row.QueryHash[..8] + "…" : row.QueryHash;

        // Walk up the visual tree to find the parent QuerySessionControl
        var session = this.FindAncestorOfType<QuerySessionControl>();
        if (session != null)
        {
            session.AddHistorySubTab($"History: {shortHash}", control);
        }
        else
        {
            // Fallback: open as standalone window
            var window = new QueryStoreHistoryWindow(
                _connectionString,
                row.QueryHash,
                row.FullQueryText,
                _database,
                _serverOffset,
                initialMetricTag: metricTag,
                slicerStartUtc: _slicerStartUtc,
                slicerEndUtc: _slicerEndUtc,
                slicerDaysBack: _slicerDaysBack);
            window.Show();
        }
    }

    private void ContextMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var row = ResultsGrid.SelectedItem as QueryStoreRow;
        var hasRow = row != null;

        // A module row has no query hash, and a History is one query hash's.
        ViewHistoryItem.IsEnabled = hasRow && !string.IsNullOrEmpty(row!.QueryHash);
        // Grouped parent rows have no id of their own, so there is nothing to copy — same
        // rule the hash and module items already follow when their value is missing.
        CopyQueryIdItem.IsEnabled = hasRow && row!.QueryId > 0;
        CopyPlanIdItem.IsEnabled = hasRow && row!.PlanId > 0;
        CopyQueryHashItem.IsEnabled = hasRow && !string.IsNullOrEmpty(row!.QueryHash);
        CopyPlanHashItem.IsEnabled = hasRow && !string.IsNullOrEmpty(row!.QueryPlanHash);
        CopyModuleItem.IsEnabled = hasRow && !string.IsNullOrEmpty(row!.ModuleName) && row.CoveredModules is null;
        CopyQueryTextItem.IsEnabled = hasRow;
        CopyRowItem.IsEnabled = hasRow;

        // Wire click handlers (clear first to avoid stacking)
        CopyQueryIdItem.Click -= CopyMenuItem_Click;
        CopyPlanIdItem.Click -= CopyMenuItem_Click;
        CopyQueryHashItem.Click -= CopyMenuItem_Click;
        CopyPlanHashItem.Click -= CopyMenuItem_Click;
        CopyModuleItem.Click -= CopyMenuItem_Click;
        CopyQueryTextItem.Click -= CopyMenuItem_Click;
        CopyRowItem.Click -= CopyMenuItem_Click;

        if (!hasRow) return;

        CopyQueryIdItem.Tag = row!.QueryIdDisplay;
        CopyPlanIdItem.Tag = row.PlanIdDisplay;
        CopyQueryHashItem.Tag = row.QueryHash;
        CopyPlanHashItem.Tag = row.QueryPlanHash;
        CopyModuleItem.Tag = row.ModuleName;
        CopyQueryTextItem.Tag = row.FullQueryText;
        CopyRowItem.Tag = FormatRowForClipboard(row);

        CopyQueryIdItem.Click += CopyMenuItem_Click;
        CopyPlanIdItem.Click += CopyMenuItem_Click;
        CopyQueryHashItem.Click += CopyMenuItem_Click;
        CopyPlanHashItem.Click += CopyMenuItem_Click;
        CopyModuleItem.Click += CopyMenuItem_Click;
        CopyQueryTextItem.Click += CopyMenuItem_Click;
        CopyRowItem.Click += CopyMenuItem_Click;
    }

    private async void CopyMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string text)
            await SetClipboardTextAsync(text);
    }

    /// <summary>
    /// A row's text for each grid column, by the column's place in the XAML, so there is one entry
    /// per column. Null for the expand, tick and wait columns, which hold no text.
    /// </summary>
    private static string?[] ClipboardCells(QueryStoreRow row) =>
    [
        null, null, row.QueryIdDisplay, row.PlanIdDisplay, row.QueryHash, row.QueryPlanHash, row.ModuleName,
        null, row.LastExecutedLocal, row.ExecsDisplay, row.TotalCpuDisplay, row.AvgCpuDisplay,
        row.TotalDurDisplay, row.AvgDurDisplay, row.TotalReadsDisplay, row.AvgReadsDisplay,
        row.TotalWritesDisplay, row.AvgWritesDisplay, row.TotalPhysReadsDisplay, row.AvgPhysReadsDisplay,
        row.TotalMemDisplay, row.AvgMemDisplay, row.FullQueryText, row.ExecutionTypeDesc,
    ];

    /// <summary>
    /// One results row as a tab-separated line, shared by Copy Row and Ctrl+C, with the columns in
    /// the order on screen: a grouped view and a dragged header move them (#970).
    /// </summary>
    private string FormatRowForClipboard(QueryStoreRow row)
    {
        return string.Join('\t', ClipboardCells(row)
            .Select((cell, i) => (Cell: cell, Order: ResultsGrid.Columns[i].DisplayIndex))
            .Where(c => c.Cell != null)
            .OrderBy(c => c.Order)
            .Select(c => QuoteForClipboard(c.Cell!)));
    }

    /// <summary>
    /// A tab or a line break inside a value would start a new cell or row where it is pasted. Such a
    /// value, and one with a double quote, is wrapped in quotes with its own quotes doubled, as a
    /// CSV or TSV file has it.
    /// </summary>
    private static string QuoteForClipboard(string value)
    {
        var cell = KeepAsText(value);
        return cell.IndexOfAny(['\t', '\r', '\n', '"']) < 0 ? cell : $"\"{cell.Replace("\"", "\"\"")}\"";
    }

    /// <summary>
    /// A spreadsheet reads a pasted cell that starts with one of <c>= + - @</c> as a formula, and
    /// looks past leading white space, control characters and a byte order mark. Query text often
    /// starts with a comment, so such a cell gets the apostrophe that marks text there. A number
    /// stays a number.
    /// </summary>
    private static string KeepAsText(string value)
    {
        var skipped = 0;
        while (skipped < value.Length
            && (char.IsWhiteSpace(value[skipped]) || char.IsControl(value[skipped]) || value[skipped] == '\uFEFF'))
            skipped++;

        var start = value.AsSpan(skipped);
        return start.Length > 0 && start[0] is '=' or '+' or '-' or '@'
            && !double.TryParse(start, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out _)
                ? "'" + value
                : value;
    }

    private System.Threading.Tasks.Task SetClipboardTextAsync(string text)
        => ClipboardHelper.TrySetTextAsync(this, text);
}
