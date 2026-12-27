using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;

namespace PlanViewer.App.Controls;

public partial class QueryStoreGridControl : UserControl
{
    /// <summary>
    /// Server-side Query Store filter, accumulated from the filter panel, the toolbar
    /// "Search by" box, and promoted column filters. Projected to chips for display and to
    /// a <see cref="QueryStoreFilter"/> for fetching.
    /// </summary>
    private readonly QueryStoreServerFilterState _serverFilterState = new();

    /// <summary>
    /// Commits every panel input to the filter state as one transaction, then re-fetches.
    /// All four id boxes are parsed first; if any is malformed the state is left untouched
    /// and no fetch happens, so a typo never partially applies.
    /// </summary>
    private async void ApplyServerFilters_Click(object? sender, RoutedEventArgs e)
    {
        long[]? includeQueryIds, ignoreQueryIds, includePlanIds, ignorePlanIds;
        try
        {
            includeQueryIds = QueryStoreFilter.ParseIdList(IncludeQueryIdsBox.Text);
            ignoreQueryIds  = QueryStoreFilter.ParseIdList(IgnoreQueryIdsBox.Text);
            includePlanIds  = QueryStoreFilter.ParseIdList(IncludePlanIdsBox.Text);
            ignorePlanIds   = QueryStoreFilter.ParseIdList(IgnorePlanIdsBox.Text);
        }
        catch (ArgumentException ex)
        {
            StatusText.Text = ex.Message;
            return;
        }

        /* The three boxes show whole numbers ("0" format) but hold what was typed: 2.5 showed "3" while
           a cast sent 2, and 0.5 showed "1" while the cast sent 0, which is no filter at all. The
           whole number the box shows is what is filtered on, and it goes back into the box so the
           box, the chip and the query read the same. */
        var minExecutions = QueryStoreServerFilterState.WholeThreshold(MinExecBox.Value);
        var minCpuMs = QueryStoreServerFilterState.WholeThreshold(MinCpuBox.Value);
        var minDurationMs = QueryStoreServerFilterState.WholeThreshold(MinDurBox.Value);
        MinExecBox.Value = minExecutions;
        MinCpuBox.Value = minCpuMs;
        MinDurBox.Value = minDurationMs;
        /* A promoted column filter goes with its threshold: once the box is empty, or says another
           number, it would hide rows nothing on screen explains. */
        if (!KeepsPromotedColumnFilter("Executions", minExecutions))
            _serverFilterState.SetMinExecutions(minExecutions);
        if (!KeepsPromotedColumnFilter("AvgCpu", minCpuMs))
            _serverFilterState.SetMinCpuMs(minCpuMs);
        if (!KeepsPromotedColumnFilter("AvgDuration", minDurationMs))
            _serverFilterState.SetMinDurationMs(minDurationMs);
        /* The box shows a "Search server" value as it was typed. Left unchanged, it is still that
           search, with no wildcards in it. Anything else in the box is read as a pattern. */
        if ((TextSearchBox.Text ?? "").Trim() != (_serverFilterState.QueryTextSearch ?? "").Trim())
            _serverFilterState.SetQueryTextSearch(TextSearchBox.Text);
        _serverFilterState.SetQueryTextSearchNot(TextExcludeBox.Text);
        _serverFilterState.SetEscapeBrackets(EscapeBracketsBox.IsChecked == true);
        _serverFilterState.SetIncludeQueryIds(includeQueryIds);
        _serverFilterState.SetIgnoreQueryIds(ignoreQueryIds);
        _serverFilterState.SetIncludePlanIds(includePlanIds);
        _serverFilterState.SetIgnorePlanIds(ignorePlanIds);

        RebuildChips();
        await FetchForUserChangeAsync();
    }

    /// <summary>Clears all server filters, resets the panel inputs, and re-fetches.</summary>
    private async void ClearServerFilters_Click(object? sender, RoutedEventArgs e)
    {
        _serverFilterState.Clear();
        ResetServerFilterPanelInputs();
        DropPromotedColumnFilters();
        RebuildChips();
        await FetchForUserChangeAsync();
    }

    /// <summary>Removes the single criterion behind the clicked chip, clears its matching panel input, and re-fetches.</summary>
    private async void ChipRemove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is ServerFilterKind kind)
        {
            _serverFilterState.Remove(kind);
            ResetPanelInputForKind(kind);
            if (ColumnForPromotedKind(kind) is { } columnId)
                DropPromotedColumnFilter(columnId);
            RebuildChips();
            await FetchForUserChangeAsync();
        }
    }

    /// <summary>
    /// The column whose typed filter a promotion to this criterion keeps on the grid (the inverse of
    /// <see cref="MapColumnToServerKind"/>, for the numeric thresholds only).
    /// </summary>
    private static string? ColumnForPromotedKind(ServerFilterKind kind) => kind switch
    {
        ServerFilterKind.MinExecutions => "Executions",
        ServerFilterKind.MinCpuMs => "AvgCpu",
        ServerFilterKind.MinDurationMs => "AvgDuration",
        _ => null,
    };

    /// <summary>
    /// Removes the column filter a promotion kept, so closing the chip does not leave rows hidden with
    /// nothing to explain it. Only the very filter the promotion kept goes: one the user has since set
    /// by hand on that column, or on any other column, stays.
    /// </summary>
    private void DropPromotedColumnFilter(string columnId)
    {
        if (!_promotedColumnFilters.Remove(columnId, out var promoted))
            return;
        if (_activeFilters.TryGetValue(columnId, out var current) && ReferenceEquals(current, promoted))
        {
            _activeFilters.Remove(columnId);
            UpdateFilterButtonStyles();
        }
    }

    private void DropPromotedColumnFilters()
    {
        foreach (var columnId in _promotedColumnFilters.Keys.ToList())
            DropPromotedColumnFilter(columnId);
    }

    /// <summary>Whether the box still holds what the promotion on this column left in it, so the exact
    /// condition stays. Otherwise the promoted column filter goes, and the box is what counts.</summary>
    private bool KeepsPromotedColumnFilter(string columnId, long? boxValue)
    {
        if (!_promotedColumnFilters.TryGetValue(columnId, out var promoted))
            return false;
        if (ColumnFilterValue.TryReadNumber(promoted.Value, out var typed)
            && boxValue == BoxValueFor(promoted.Operator, typed))
            return true;
        DropPromotedColumnFilter(columnId);
        return false;
    }

    /// <summary>What a "Min" box shows for a promoted condition: the whole number under a lower limit
    /// ("&gt; 0.5" is 0), and nothing for the conditions that are no minimum.</summary>
    private static long? BoxValueFor(FilterOperator op, double value) =>
        op is FilterOperator.GreaterThan or FilterOperator.GreaterThanOrEqual
            ? QueryStoreServerFilterState.FloorThreshold(value)
            : null;

    /// <summary>Reprojects the active criteria to chips and shows the strip only when at least one is active.</summary>
    private void RebuildChips()
    {
        var chips = _serverFilterState.GetActiveChips();
        ChipItems.ItemsSource = chips;
        ChipStrip.IsVisible = chips.Count > 0;
    }

    /// <summary>
    /// Persists the panel's expanded/collapsed state whenever the user toggles it.
    ///
    /// <para>Mutates the live cached instance and saves it in place, the same way MainWindow
    /// itself persists AppSettings elsewhere (SaveOpenPlans, AddRecentPlan, ...). This used to
    /// Clone() first, which handed AppSettingsService a second, independent AppSettings object:
    /// it cached that clone, but MainWindow kept its own older _appSettings reference, and
    /// MainWindow's next save — closing a tab, opening a plan — wrote that older object straight
    /// back over the clone, silently reverting the panel's expanded state.</para>
    /// </summary>
    private void ServerFilterExpander_StateChanged(object? sender, RoutedEventArgs e)
    {
        var s = AppSettingsService.Load();
        s.QueryStoreFilterPanelExpanded = ServerFilterExpander.IsExpanded;
        AppSettingsService.Save(s);
    }

    private static void SetMinBox(NumericUpDown box, long? value)
    {
        box.Value = value;
        NumberBoxInput.TakeDownNote(box);
    }

    /// <summary>Resets every input in the server-filter panel to its empty state.</summary>
    private void ResetServerFilterPanelInputs()
    {
        SetMinBox(MinExecBox, null);
        SetMinBox(MinCpuBox, null);
        SetMinBox(MinDurBox, null);
        TextSearchBox.Text = "";
        TextExcludeBox.Text = "";
        EscapeBracketsBox.IsChecked = false;
        IncludeQueryIdsBox.Text = "";
        IgnoreQueryIdsBox.Text = "";
        IncludePlanIdsBox.Text = "";
        IgnorePlanIdsBox.Text = "";
    }

    /// <summary>Resets the single panel input backing a criterion. Search-by-only kinds have no panel input and are skipped.</summary>
    private void ResetPanelInputForKind(ServerFilterKind kind)
    {
        switch (kind)
        {
            case ServerFilterKind.MinExecutions: SetMinBox(MinExecBox, null); break;
            case ServerFilterKind.MinCpuMs: SetMinBox(MinCpuBox, null); break;
            case ServerFilterKind.MinDurationMs: SetMinBox(MinDurBox, null); break;
            case ServerFilterKind.QueryTextSearch: TextSearchBox.Text = ""; break;
            case ServerFilterKind.QueryTextSearchNot: TextExcludeBox.Text = ""; break;
            case ServerFilterKind.IncludeQueryIds: IncludeQueryIdsBox.Text = ""; break;
            case ServerFilterKind.IgnoreQueryIds: IgnoreQueryIdsBox.Text = ""; break;
            case ServerFilterKind.IncludePlanIds: IncludePlanIdsBox.Text = ""; break;
            case ServerFilterKind.IgnorePlanIds: IgnorePlanIdsBox.Text = ""; break;
            // QueryId, PlanId, QueryHash, QueryPlanHash, Module, ExecutionType are
            // search-by-only criteria with no dedicated panel input — nothing to reset.
        }
    }

    /// <summary>
    /// Maps a grid column id to the server-filter criterion it can be promoted to, or null
    /// when the column has no server equivalent. Total CPU/Duration are intentionally not
    /// mapped: a total must never promote onto an average threshold.
    /// </summary>
    private static ServerFilterKind? MapColumnToServerKind(string columnId) => columnId switch
    {
        "Executions"  => ServerFilterKind.MinExecutions,
        "AvgCpu"      => ServerFilterKind.MinCpuMs,
        "AvgDuration" => ServerFilterKind.MinDurationMs,
        "QueryId"     => ServerFilterKind.QueryId,
        "PlanId"      => ServerFilterKind.PlanId,
        "QueryHash"   => ServerFilterKind.QueryHash,
        "PlanHash"    => ServerFilterKind.QueryPlanHash,
        "ModuleName"  => ServerFilterKind.Module,
        "QueryText"   => ServerFilterKind.QueryTextSearch,
        _             => null,
    };

    /// <summary>
    /// Promotes a client-side column filter to the matching server criterion when the
    /// filter's operator is compatible with that criterion's class. On an incompatible
    /// operator the state is left untouched and the user is told why; on success the
    /// criterion is committed and the grid re-fetched.
    /// </summary>
    private async void PromoteColumnFilterToServer(string columnId, ColumnFilterState state)
    {
        if (MapColumnToServerKind(columnId) is not { } kind)
            return;

        const string incompatibleMessage =
            "This filter's operator can't be used to search the server for this column";

        switch (kind)
        {
            // Numbers: every comparison, sent as it was typed.
            case ServerFilterKind.MinExecutions:
            case ServerFilterKind.MinCpuMs:
            case ServerFilterKind.MinDurationMs:
                if (!ColumnFilterValue.IsComparison(state.Operator))
                {
                    StatusText.Text = incompatibleMessage;
                    return;
                }
                if (!ColumnFilterValue.TryReadNumber(state.Value, out var value))
                    return;
                // The number formats of the three cells (see QueryStoreRow).
                var condition = ColumnFilterValue.ToServerFilter(state.Operator, value,
                    n => kind == ServerFilterKind.MinExecutions ? n.ToString("N0") : QueryStoreMetricFormat.FormatCell(n, 1));
                /* The box shows what it can of the condition. While it is unchanged, "Apply & Fetch"
                   keeps the exact one. */
                var box = BoxValueFor(state.Operator, value);
                switch (kind)
                {
                    case ServerFilterKind.MinExecutions: _serverFilterState.SetExecutions(condition); SetMinBox(MinExecBox, box); break;
                    case ServerFilterKind.MinCpuMs: _serverFilterState.SetAvgCpuMs(condition); SetMinBox(MinCpuBox, box); break;
                    case ServerFilterKind.MinDurationMs: _serverFilterState.SetAvgDurationMs(condition); SetMinBox(MinDurBox, box); break;
                }
                // The filter also stays on the column, whose button shows it. The chip takes both off.
                _activeFilters[columnId] = state;
                _promotedColumnFilters[columnId] = state;
                UpdateFilterButtonStyles();
                break;

            // Ids: only equality.
            case ServerFilterKind.QueryId:
            case ServerFilterKind.PlanId:
                if (state.Operator is not FilterOperator.Equals)
                {
                    StatusText.Text = incompatibleMessage;
                    return;
                }
                if (!long.TryParse(state.Value, out var id))
                    return;
                if (kind == ServerFilterKind.QueryId) _serverFilterState.SetQueryId(id);
                else _serverFilterState.SetPlanId(id);
                DropColumnFilterReplacedBySearch(columnId);
                break;

            // Hashes, module, and query text: equality or contains.
            case ServerFilterKind.QueryHash:
            case ServerFilterKind.QueryPlanHash:
            case ServerFilterKind.Module:
            case ServerFilterKind.QueryTextSearch:
                if (state.Operator is not (FilterOperator.Equals or FilterOperator.Contains))
                {
                    StatusText.Text = incompatibleMessage;
                    return;
                }
                switch (kind)
                {
                    /* The server compares a hash for equality (CONVERT to binary(8)), so a partial
                       hash returned nothing or a conversion error. Only a whole hash is sent, and
                       "Contains" a whole hash is the same thing as "Equals". */
                    case ServerFilterKind.QueryHash:
                    case ServerFilterKind.QueryPlanHash:
                        var hash = state.Value.Trim();
                        if (!QueryStoreServerFilterState.IsFullHash(hash))
                        {
                            StatusText.Text = "A hash search needs the whole hash: 0x followed by 16 hex digits";
                            return;
                        }
                        if (kind == ServerFilterKind.QueryHash) _serverFilterState.SetQueryHash(hash);
                        else _serverFilterState.SetQueryPlanHash(hash);
                        break;
                    case ServerFilterKind.Module:
                        if (state.Operator == FilterOperator.Equals)
                            _serverFilterState.SetExactModule(ModuleSearchValue(state));
                        else
                            _serverFilterState.SetModule(ModuleSearchValue(state));
                        break;
                    case ServerFilterKind.QueryTextSearch: SetColumnTextSearch(state); break;
                }
                DropColumnFilterReplacedBySearch(columnId);
                break;

            default:
                return;
        }

        RebuildChips();
        await FetchForUserChangeAsync();
    }

    /// <summary>
    /// A column filter sent to the server as an id, hash, module or text search replaces the filter on
    /// that column. The one applied earlier held another value, and hid the rows the search returned.
    /// </summary>
    private void DropColumnFilterReplacedBySearch(string columnId)
    {
        if (_activeFilters.Remove(columnId))
            UpdateFilterButtonStyles();
    }

    /// <summary>
    /// Commits a query text search from "Search by" or "Search server". The search lives in
    /// <see cref="_serverFilterState"/> and the panel's box shows it, so a later "Apply &amp; Fetch"
    /// sends it again. "Search by" text is a LIKE pattern.
    /// </summary>
    private void SetTextSearch(string text)
    {
        _serverFilterState.SetQueryTextSearch(text);
        TextSearchBox.Text = _serverFilterState.QueryTextSearch ?? "";
    }

    /// <summary>
    /// Commits a query text column filter the same way. Its value matched the grid with no wildcards,
    /// anywhere in the text or as the whole of it, and the server matches it like that.
    /// </summary>
    private void SetColumnTextSearch(ColumnFilterState state)
    {
        if (state.Operator == FilterOperator.Equals)
            _serverFilterState.SetExactQueryTextSearch(state.Value);
        else
            _serverFilterState.SetPlainQueryTextSearch(state.Value);
        TextSearchBox.Text = _serverFilterState.QueryTextSearch ?? "";
    }

    /// <summary>
    /// What the server gets for a module search. "Contains" has to send the value wrapped in % (and no schema default: a
    /// "dbo." in front turned a contains into a match on one schema). "Equals" keeps the dbo default
    /// the toolbar search uses.
    ///
    /// <para>"Contains" is a LIKE with no ESCAPE clause, and the grid matched its value with no
    /// wildcards. Square brackets around [, _ and % make each one match only itself. The bracket goes
    /// first: the brackets of the other two must not be escaped again.</para>
    /// </summary>
    internal static string ModuleSearchValue(ColumnFilterState state)
    {
        var value = state.Value.Trim();
        if (state.Operator == FilterOperator.Contains)
        {
            value = value.Replace("[", "[[]").Replace("_", "[_]").Replace("%", "[%]");
            return $"%{value}%";
        }
        return value.Contains('.') ? value : $"dbo.{value}";
    }

    /// <summary>Closes the column-filter popup and promotes its filter to a server criterion.</summary>
    private void OnSearchServerRequested(object? sender, FilterAppliedEventArgs e)
    {
        _filterPopup!.IsOpen = false;
        PromoteColumnFilterToServer(e.FilterState.ColumnName, e.FilterState);
    }
}
