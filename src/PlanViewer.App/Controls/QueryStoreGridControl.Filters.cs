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
    private void SearchType_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SearchValuePanel is null || ExecutionTypePanel is null)
            return;

        var tag = (SearchTypeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var isExecutionType = tag == "execution-type";
        SearchValuePanel.IsVisible = !isExecutionType;
        ExecutionTypePanel.IsVisible = isExecutionType;

        // An example of what the chosen type takes. Query Text takes anything, so it says what is special.
        SearchValueBox.PlaceholderText = tag switch
        {
            "query-id" or "plan-id" => "12345",
            "query-hash" or "plan-hash" => "0x1A2B3C4D5E6F7A8B",
            "module" => "dbo.MyProc",
            "query-text" => "% _ [ ] are wildcards",
            _ => "",
        };
        ToolTip.SetTip(SearchValueBox, tag == "query-text"
            ? "%, _ and [ ] are LIKE wildcards. To search for [ ] and _ as text, tick \"Treat [ ] _ as literals\" in Server Filters."
            : null);
    }

    /// <summary>
    /// What Fetch commits before it runs: the toolbar "Search by" entry and the panel's literal tick
    /// box, which the toolbar's Query Text tooltip points to. False when the fetch must not go on.
    /// </summary>
    private bool CommitSearchByCriterion()
    {
        if (!CommitSearchByEntry())
            return false;
        _serverFilterState.SetEscapeBrackets(EscapeBracketsBox.IsChecked == true);
        return true;
    }

    /// <summary>
    /// Commits the toolbar "Search by" selection into <see cref="_serverFilterState"/>.
    /// No-ops when no search type is chosen or the value is empty. A value that does not parse
    /// (an id that is not a whole number, a hash that is not 0x and 16 hex digits) is not committed:
    /// StatusText says what is accepted and the method returns false, so the caller does not fetch
    /// (the fetch would write its own status over the message, and show unfiltered rows besides).
    /// The value stays in the box to be corrected. On a successful commit the toolbar inputs are
    /// reset (the criterion now lives as a chip). Returns true when the fetch may go on.
    /// </summary>
    private bool CommitSearchByEntry()
    {
        var searchType = (SearchTypeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();

        if (string.IsNullOrEmpty(searchType))
            return true;

        if (searchType == "execution-type")
        {
            var tag = (ExecutionTypeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            _serverFilterState.SetExecutionType(QueryStoreFilter.ParseExecutionType(tag));
            ResetSearchInputs();
            return true;
        }

        var searchValue = SearchValueBox.Text?.Trim();
        if (string.IsNullOrEmpty(searchValue))
            return true;

        if (QueryStoreServerFilterState.CheckSearchValue(searchType, searchValue) is { } refusal)
        {
            StatusText.Text = refusal;
            return false;
        }

        switch (searchType)
        {
            case "query-id":
                _serverFilterState.SetQueryId(long.Parse(searchValue, NumberStyles.Integer, CultureInfo.InvariantCulture));
                break;
            case "plan-id":
                _serverFilterState.SetPlanId(long.Parse(searchValue, NumberStyles.Integer, CultureInfo.InvariantCulture));
                break;
            case "query-hash":
                _serverFilterState.SetQueryHash(searchValue);
                break;
            case "plan-hash":
                _serverFilterState.SetQueryPlanHash(searchValue);
                break;
            case "module":
                // Default to dbo schema if no schema specified, following sp_QuickieStore pattern
                _serverFilterState.SetModule(searchValue.Contains('.') ? searchValue : $"dbo.{searchValue}");
                break;
            case "query-text":
                SetTextSearch(searchValue);
                break;
            default:
                return true;
        }

        ResetSearchInputs();
        return true;
    }

    /// <summary>Resets the toolbar search inputs after a criterion is committed.</summary>
    private void ResetSearchInputs()
    {
        SearchTypeBox.SelectedIndex = 0;
        SearchValueBox.Text = "";
    }

    private void SearchValue_KeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.Enter)
        {
            Fetch_Click(sender, e);
            e.Handled = true;
        }
    }

    private async void ClearSearch_Click(object? sender, RoutedEventArgs e)
    {
        SearchTypeBox.SelectedIndex = 0;
        SearchValueBox.Text = "";
        // Resetting SearchTypeBox triggers SearchType_SelectionChanged which hides ExecutionTypePanel.
        ExecutionTypeBox.SelectedIndex = 0;

        // Also clear every accumulated server filter and its panel input, then re-fetch.
        _serverFilterState.Clear();
        ResetServerFilterPanelInputs();
        DropPromotedColumnFilters();
        RebuildChips();
        await FetchForUserChangeAsync();
    }

    private void SetupColumnHeaders()
    {
        var cols = ResultsGrid.Columns;
        // cols[0] = Expand column, cols[1] = Checkbox
        SetColumnFilterButton(cols[2],  "QueryId",        "Query ID");
        SetColumnFilterButton(cols[3],  "PlanId",         "Plan ID");
        SetColumnFilterButton(cols[4],  "QueryHash",      "Query Hash");
        SetColumnFilterButton(cols[5],  "PlanHash",       "Plan Hash");
        SetColumnFilterButton(cols[6],  "ModuleName",     "Module");
        // cols[7] = WaitProfile (no filter button)
        SetColumnFilterButton(cols[LastExecutedColumnIndex], "LastExecuted", LastExecutedLabel());
        SetColumnFilterButton(cols[9],  "Executions",     "Executions");
        SetColumnFilterButton(cols[10], "TotalCpu",       "Total CPU (ms)");
        SetColumnFilterButton(cols[11], "AvgCpu",         "Avg CPU (ms)");
        SetColumnFilterButton(cols[12], "TotalDuration",  "Total Duration (ms)");
        SetColumnFilterButton(cols[13], "AvgDuration",    "Avg Duration (ms)");
        SetColumnFilterButton(cols[14], "TotalReads",     "Total Reads");
        SetColumnFilterButton(cols[15], "AvgReads",       "Avg Reads");
        SetColumnFilterButton(cols[16], "TotalWrites",    "Total Writes");
        SetColumnFilterButton(cols[17], "AvgWrites",      "Avg Writes");
        SetColumnFilterButton(cols[18], "TotalPhysReads", "Total Physical Reads");
        SetColumnFilterButton(cols[19], "AvgPhysReads",   "Avg Physical Reads");
        SetColumnFilterButton(cols[20], "TotalMemory",    "Total Memory (MB)");
        SetColumnFilterButton(cols[21], "AvgMemory",      "Avg Memory (MB)");
        SetColumnFilterButton(cols[22], "QueryText",      "Query Text");
        // No filter button, but the sort arrow is written into a header's TextBlock.
        cols[23].Header = new StackPanel { Children = { HeaderLabel("Execution Type") } };
    }

    private const int LastExecutedColumnIndex = 8;

    /// <summary>The Last Executed header names the zone its cells are shown in: Local, UTC or Server.</summary>
    private static string LastExecutedLabel() =>
        $"Last Executed ({QueryStoreHistoryControl.TimeZoneWord(TimeDisplayHelper.Current)})";

    /// <summary>
    /// Rewrites the Last Executed header after the Time Display box changes. The header said
    /// "(Local)" over UTC or server times.
    /// </summary>
    private void RefreshLastExecutedHeader()
    {
        var label = LastExecutedLabel();
        _columnLabels["LastExecuted"] = label;
        if (ResultsGrid.Columns[LastExecutedColumnIndex].Header is StackPanel header
            && header.Children.OfType<TextBlock>().LastOrDefault() is { } text)
        {
            text.Text = label;
            if (header.Children.OfType<Button>().FirstOrDefault() is { } button)
                Avalonia.Automation.AutomationProperties.SetName(button, "Filter " + label);
            // The new text has no arrow. It goes back in through the one method that writes it (#906).
            UpdateSortIndicators(ResultsGrid.Columns.FirstOrDefault(c =>
                _sortedColumnTag != null && SortTagOf(c) == _sortedColumnTag));
        }
    }

    private void SetColumnFilterButton(DataGridColumn col, string columnId, string label)
    {
        _columnLabels[columnId] = label;

        var icon = new TextBlock
        {
            Text = "▽",
            FontSize = 12,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        var btn = new Button
        {
            Content = icon,
            Tag = columnId,
            Width = 16,
            Height = 16,
            Padding = new Avalonia.Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Avalonia.Thickness(0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        btn.Click += ColumnFilter_Click;
        ToolTip.SetTip(btn, "Click to filter");
        Avalonia.Automation.AutomationProperties.SetName(btn, "Filter " + label);

        var text = HeaderLabel(label);

        var header = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
        };
        header.Children.Add(btn);
        header.Children.Add(text);
        col.Header = header;
    }

    private static TextBlock HeaderLabel(string label) => new()
    {
        Text = label,
        FontWeight = FontWeight.Bold,
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        Margin = new Avalonia.Thickness(4, 0, 0, 0),
    };

    private void EnsureFilterPopup()
    {
        if (_filterPopup != null) return;
        _filterPopupContent = new ColumnFilterPopup();
        _filterPopup = new Popup
        {
            Child = _filterPopupContent,
            IsLightDismissEnabled = true,
            Placement = PlacementMode.Bottom,
        };
        // Add to visual tree so DynamicResources resolve inside the popup
        ((Grid)Content!).Children.Add(_filterPopup);
        _filterPopupContent.FilterApplied += OnFilterApplied;
        _filterPopupContent.FilterCleared += OnFilterCleared;
        _filterPopupContent.SearchServerRequested += OnSearchServerRequested;
    }

    private void ColumnFilter_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string columnId) return;
        EnsureFilterPopup();
        _activeFilters.TryGetValue(columnId, out var existing);
        var canSearchServer = MapColumnToServerKind(columnId) is not null;
        // Title the popup with the grid header ("Query Hash"), not the property name ("QueryHash").
        var label = _columnLabels.TryGetValue(columnId, out var header) ? header : columnId;
        _filterPopupContent!.Initialize(columnId, label, existing, canSearchServer);
        _filterPopup!.PlacementTarget = button;
        _filterPopup.IsOpen = true;

        // Posted at Loaded priority so the popup's child has a visual root by the time focus
        // runs; focusing inline here (or inside Initialize) is a silent no-op, and the filter
        // opened with a dead keyboard.
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => _filterPopupContent!.FocusValueBox(),
            Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnFilterApplied(object? sender, FilterAppliedEventArgs e)
    {
        _filterPopup!.IsOpen = false;
        if (e.FilterState.IsActive)
            _activeFilters[e.FilterState.ColumnName] = e.FilterState;
        else
            _activeFilters.Remove(e.FilterState.ColumnName);
        ApplySortAndFilters();
        UpdateFilterButtonStyles();
    }

    private void OnFilterCleared(object? sender, EventArgs e)
    {
        _filterPopup!.IsOpen = false;
    }

    private void UpdateFilterButtonStyles()
    {
        foreach (var col in ResultsGrid.Columns)
        {
            if (col.Header is not StackPanel sp) continue;
            var btn = sp.Children.OfType<Button>().FirstOrDefault();
            if (btn?.Tag is not string colId) continue;
            if (btn.Content is not TextBlock tb) continue;

            /* A group row stands for many plans and carries no value in some columns (Query ID, Plan
               ID, Plan Hash; Query Hash when grouping by module). A client filter there compares
               against that blank and hides every group, so the button is off while grouped. The
               server search does filter before grouping: it is reached through "Search by". */
            var blankOnGroups = IsBlankOnGroupRows(colId);
            btn.IsEnabled = !blankOnGroups;
            if (blankOnGroups)
            {
                var name = _columnLabels.TryGetValue(colId, out var columnLabel) ? columnLabel : colId;
                tb.Text = "▽";
                tb.Classes.Set("filtered", false);
                ToolTip.SetTip(btn, $"Group rows have no {name} to filter on. Use \"Search by\" above to filter on it on the server.");
                continue;
            }

            bool hasFilter = _activeFilters.TryGetValue(colId, out var f) && f.IsActive;
            tb.Text = hasFilter ? "▼" : "▽";
            tb.Classes.Set("filtered", hasFilter);

            ToolTip.SetTip(btn, hasFilter
                ? $"Filter: {f!.DisplayText} (click to modify)"
                : "Click to filter");
        }
    }

    /// <summary>
    /// Whether the group rows of the current grouping carry no value for this column. The synthetic
    /// plan behind a group row never gets a query id, plan id or plan hash; the query hash is
    /// missing when the groups are modules (see AggregateGroupedRows).
    /// </summary>
    private bool IsBlankOnGroupRows(string columnId) => _groupByMode != QueryStoreGroupBy.None && columnId switch
    {
        "QueryId" or "PlanId" or "PlanHash" => true,
        "QueryHash" => _groupByMode == QueryStoreGroupBy.Module,
        _ => false,
    };

    private void ApplyFilters()
    {
        ApplySortAndFilters();
    }

    private bool RowMatchesAllFilters(QueryStoreRow row)
    {
        foreach (var (colId, state) in _activeFilters)
        {
            if (!state.IsActive) continue;
            if (colId == "LastExecuted" && ColumnFilterValue.IsComparison(state.Operator))
            {
                if (!ColumnFilterValue.TryReadDate(state.Value, out var date, out var precision)) continue;
                // To the precision typed: "<= 2026-12-21" takes in the whole of that day.
                var shown = row.LastExecutedShown.Ticks;
                if (!MatchNumeric(shown - shown % precision.Ticks, state.Operator, date.Ticks)) return false;
            }
            else if (colId == "ModuleName")
            {
                // A group over several modules is kept for any that matches, and goes for one that is excluded.
                bool Matches(string module) => MatchText(module, state.Operator, state.Value);
                if (!(state.Operator == FilterOperator.NotEquals
                        ? row.ModulesToFilter.All(Matches)
                        : row.ModulesToFilter.Any(Matches))) return false;
            }
            else if (TextAccessors.TryGetValue(colId, out var textAcc))
            {
                if (!MatchText(textAcc(row), state.Operator, state.Value)) return false;
            }
            else if (NumericAccessors.TryGetValue(colId, out var numAcc))
            {
                var isTextOp = state.Operator is FilterOperator.Contains or FilterOperator.StartsWith
                               or FilterOperator.EndsWith or FilterOperator.IsEmpty or FilterOperator.IsNotEmpty;
                if (isTextOp)
                {
                    if (!MatchShownNumber(ShownNumbers.TryGetValue(colId, out var shownText)
                            ? shownText(row) : numAcc(row).ToString("G"), state.Operator, state.Value)) return false;
                }
                else
                {
                    if (!ColumnFilterValue.TryReadNumber(state.Value, out var numVal)) continue;
                    /* Equals is about the number in the cell: 12.3456 shows as "12.3", and is equal
                       to 12.3. Ranges compare the value itself. */
                    var data = state.Operator is FilterOperator.Equals or FilterOperator.NotEquals
                               && ShownNumbers.TryGetValue(colId, out var cell)
                               && double.TryParse(cell(row), out var shownNumber)
                        ? shownNumber
                        : numAcc(row);
                    if (!MatchNumeric(data, state.Operator, numVal)) return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// The text each number column's cell shows, so its format (decimals and unit) is the cell's own.
    /// The id columns are not here: their value is what they show.
    /// </summary>
    private static readonly Dictionary<string, Func<QueryStoreRow, string>> ShownNumbers = new()
    {
        ["Executions"]     = r => r.ExecsDisplay,
        ["TotalCpu"]       = r => r.TotalCpuDisplay,
        ["AvgCpu"]         = r => r.AvgCpuDisplay,
        ["TotalDuration"]  = r => r.TotalDurDisplay,
        ["AvgDuration"]    = r => r.AvgDurDisplay,
        ["TotalReads"]     = r => r.TotalReadsDisplay,
        ["AvgReads"]       = r => r.AvgReadsDisplay,
        ["TotalWrites"]    = r => r.TotalWritesDisplay,
        ["AvgWrites"]      = r => r.AvgWritesDisplay,
        ["TotalPhysReads"] = r => r.TotalPhysReadsDisplay,
        ["AvgPhysReads"]   = r => r.AvgPhysReadsDisplay,
        ["TotalMemory"]    = r => r.TotalMemDisplay,
        ["AvgMemory"]      = r => r.AvgMemDisplay,
    };

    /// <summary>Matches the cell's text as it is and without its group separators, so "1,000" and
    /// "1000" both find the cell that reads 1,000.</summary>
    private static bool MatchShownNumber(string cell, FilterOperator op, string val)
    {
        var typed = ColumnFilterValue.CultureGroups(val);
        return MatchText(ColumnFilterValue.CultureGroups(cell), op, typed)
            || MatchText(ColumnFilterValue.WithoutGroups(cell), op, typed);
    }

    private static bool MatchText(string data, FilterOperator op, string val) => op switch
    {
        FilterOperator.Contains   => data.Contains(val, StringComparison.OrdinalIgnoreCase),
        FilterOperator.Equals     => data.Equals(val, StringComparison.OrdinalIgnoreCase),
        FilterOperator.NotEquals  => !data.Equals(val, StringComparison.OrdinalIgnoreCase),
        FilterOperator.StartsWith => data.StartsWith(val, StringComparison.OrdinalIgnoreCase),
        FilterOperator.EndsWith   => data.EndsWith(val, StringComparison.OrdinalIgnoreCase),
        FilterOperator.IsEmpty    => string.IsNullOrEmpty(data),
        FilterOperator.IsNotEmpty => !string.IsNullOrEmpty(data),
        _                         => true,
    };

    private static bool MatchNumeric(double data, FilterOperator op, double val) => op switch
    {
        FilterOperator.Equals            => Math.Abs(data - val) < 1e-9,
        FilterOperator.NotEquals         => Math.Abs(data - val) >= 1e-9,
        FilterOperator.GreaterThan       => data > val,
        FilterOperator.GreaterThanOrEqual => data >= val,
        FilterOperator.LessThan          => data < val,
        FilterOperator.LessThanOrEqual   => data <= val,
        _                                => true,
    };
}
