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
    /// <summary>
    /// Set once the grid's tab has been closed. One-way: nothing re-docks a grid, so a grid that
    /// has been told to stop is finished, and no later fetch may start on it.
    /// </summary>
    private bool _abandoned;

    /// <summary>
    /// Stops everything this grid has running against the server, and keeps it from starting more.
    /// Called when its tab closes. Without the cancel a fetch would run on the server to its end,
    /// for a grid nobody can see. The History document does the same when it closes.
    /// </summary>
    /// <remarks>
    /// Cancelled, never disposed — the opposite of History's, on purpose. Every fetch here reads
    /// its own token when it wakes, and <see cref="OnWaitStatsCollapsedChanged"/> reads
    /// <c>_fetchCts.Token</c> fresh at the moment it runs; Token on a disposed source throws, and
    /// nothing in those callers is catching it. A cancelled source hands out a cancelled token,
    /// which is exactly what a caller arriving late should get.
    ///
    /// <para>The latch is for the fetch that has not started yet: the constructor posts the first
    /// fetch to run after layout, and a tab closed before that lands would otherwise start it on a
    /// grid that is already gone.</para>
    /// </remarks>
    public void CancelFetch()
    {
        _abandoned = true;
        _fetchCts.Cancel();
        _databaseCheckCts?.Cancel();
    }

    /// <summary>F5: what pressing Fetch does, and nothing while that button is disabled.</summary>
    internal void Refresh()
    {
        if (FetchButton.IsEnabled)
            Fetch_Click(null, new RoutedEventArgs());
    }

    private async void Fetch_Click(object? sender, RoutedEventArgs e)
    {
        if (_abandoned)
            return;

        // Commit any pending toolbar "Search by" entry into the server-filter state first,
        // then refresh the chip strip, before running the fetch. An entry that does not parse
        // stops here with its message in the status strip: a fetch would overwrite the message
        // and show rows the user had asked to narrow.
        if (!CommitSearchByCriterion())
        {
            /* With no rows to keep (a Group By change takes them) the grid says why as well. Not while
               a fetch runs: its rows would land under the message. */
            if (_rows.Count == 0 && FetchButton.IsEnabled)
                ShowGridMessage(StatusText.Text ?? "");
            return;
        }
        RebuildChips();

        _refusedPickReason = null;
        await FetchWithSlicerAsync();
    }

    /// <summary>
    /// What Fetch does once the "Search by" entry is committed: loads the time slicer, and the range
    /// change that raises loads the plans.
    /// </summary>
    private async System.Threading.Tasks.Task FetchWithSlicerAsync()
    {
        if (_abandoned)
            return;

        var thisFetch = BeginFetch();
        var ct = thisFetch.Token;

        var orderBy = (OrderByBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "cpu";
        _lastFetchedOrderBy = orderBy;

        FetchButton.IsEnabled = false;
        StatusText.Text = "Loading time slicer...";
        GridEmptyMessage.IsVisible = false;
        ClearRows();
        TakeWaitScope(_serverFilterState.BuildFilter());

        try
        {
            // Load slicer data, preserving the current selection if one exists.
            // Without this, LoadData defaults to last 24h and the user's range is lost.
            await LoadTimeSlicerDataAsync(orderBy, ct, _slicerStartUtc, _slicerEndUtc);
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, ct))
        {
            /* The token decides, not the exception type: SqlClient reports a cancel that lands while
               the server is still running the query as a SqlException, which the handler below would
               show as an error (#628).

               A fetch that a newer one replaced says nothing. The newer fetch has already written
               its own status, and "Cancelled." would cover it while that fetch is still running. */
            if (ReferenceEquals(_fetchCts, thisFetch))
                StatusText.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            /* #452's mirror: pre-cutting to 80 characters threw away text the strip would have
               shown and the tooltip (wired in the constructor) would have recovered. The full
               message goes out; where it gets clipped is the display's business. */
            StatusText.Text = ex.Message;
        }
        finally
        {
            /* A fetch a newer one replaced leaves the button to that one, whose plans query is
               still running. Still ours when the slicer load found no data or failed, since nothing
               replaced it. */
            if (ReferenceEquals(_fetchCts, thisFetch))
            {
                // The overlay of a range fetch this one replaced is still up if no rows were asked for.
                GridLoadingOverlay.IsVisible = false;
                FetchButton.IsEnabled = true;
                ShowRefusedPickAgain();
            }
        }
    }

    /// <summary>
    /// The fetch behind a range or filter change the user made. Like any fetch the user starts, it
    /// leaves behind the reason of a pick refused before it.
    /// </summary>
    private System.Threading.Tasks.Task FetchForUserChangeAsync()
    {
        _refusedPickReason = null;
        /* A database switch empties the slicer. Rows for the kept range under a blank one would show
           no range, and offer no way to change it, so this loads the slicer too, as Fetch does. */
        return TimeRangeSlicer.SelectionStart == null
            ? FetchWithSlicerAsync()
            : FetchPlansForRangeAsync();
    }

    /// <summary>
    /// Takes every row off the grid. The rows belong to the mode and metric they were fetched in, so
    /// they also go when the Group By or Order by box changes, before anything is read for the new one.
    /// The sort stays: a fetch of the same view shows its rows in it.
    /// </summary>
    private void ClearRows()
    {
        _rows.Clear();
        _filteredRows.Clear();
        _groupedRootRows.Clear();
        LoadButton.IsEnabled = false;
    }

    private async System.Threading.Tasks.Task FetchPlansForRangeAsync()
    {
        var thisFetch = BeginFetch();
        var ct = thisFetch.Token;

        var topN = (int)(TopNBox.Value ?? 25);
        var orderBy = _lastFetchedOrderBy;
        var filter = _serverFilterState.BuildFilter();

        FetchButton.IsEnabled = false;
        StatusText.Text = "Fetching plans...";
        GridLoadingOverlay.IsVisible = true;
        GridLoadingText.Text = "Fetching plans...";
        GridEmptyMessage.IsVisible = false;
        ClearRows();
        TakeWaitScope(filter);

        /* A range change replaces the slicer read of a new Order by. The buckets it has hold every
           metric, so it only has to be told which one the grid is ranked by. */
        if (TimeRangeSlicer.Metric != orderBy)
            TimeRangeSlicer.SetMetric(orderBy);

        // Start global + ribbon wait stats early (they don't depend on plan results)
        if (_waitStatsSupported && _waitStatsEnabled && _slicerStartUtc.HasValue && _slicerEndUtc.HasValue)
            _ = FetchGlobalWaitStatsOnlyAsync(_slicerStartUtc.Value, _slicerEndUtc.Value, ct);

        try
        {
            if (_groupByMode == QueryStoreGroupBy.None)
            {
                await FetchFlatPlansAsync(topN, orderBy, filter, ct);
            }
            else
            {
                await FetchGroupedPlansAsync(topN, orderBy, filter, ct);
            }
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, ct))
        {
            /* Same as Fetch_Click above: the token decides, not the exception type (#628), and a
               fetch that a newer one replaced leaves the strip to the newer one. */
            if (ReferenceEquals(_fetchCts, thisFetch))
                StatusText.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            // Same #452 mirror as Fetch_Click above: full message out, tooltip carries the rest.
            StatusText.Text = ex.Message;
        }
        finally
        {
            /* The overlay, the Fetch button and the wait panel belong to the newest fetch. A fetch
               that a newer one replaced wakes up after the newer one has shown them for itself,
               and must leave them: the newer query still runs. */
            if (ReferenceEquals(_fetchCts, thisFetch))
            {
                GridLoadingOverlay.IsVisible = false;
                FetchButton.IsEnabled = true;
                ShowRefusedPickAgain();
                ShowFailedWaitReadsAgain();
            }
        }
    }

    /// <summary>A pick refused while the fetch ran keeps its reason in front of what the fetch found.</summary>
    private void ShowRefusedPickAgain()
    {
        if (_refusedPickReason is not { } reason)
            return;
        _refusedPickReason = null;
        var parts = PartsOf(StatusText.Text ?? "");
        parts.Insert(0, reason);
        StatusText.Text = JoinStatus(parts);
    }

    /* The parts of the last status made here: what was found, a refused pick's reason, the notes of
       failed wait reads. Kept apart so that a note can be taken out again. */
    private List<string> _statusParts = new();

    /// <summary>The parts of <paramref name="said"/>. A status written over the joined one is a single part.</summary>
    private List<string> PartsOf(string said) =>
        said.Length == 0 ? new()
        : said == StatusLine.Sentences(_statusParts) ? new(_statusParts)
        : new() { said };

    private string JoinStatus(List<string> parts)
    {
        _statusParts = parts;
        return StatusLine.Sentences(parts);
    }

    /// <summary>
    /// Whether <paramref name="ct"/> belongs to the fetch the grid is running now. A cancelled
    /// token that no newer fetch replaced is still the current one, so a cancel with no successor
    /// (a closed tab) still lets its fetch clean up after itself.
    /// </summary>
    private bool IsCurrentFetch(CancellationToken ct) => _fetchCts.Token == ct;

    private async System.Threading.Tasks.Task FetchFlatPlansAsync(
        int topN, string orderBy, QueryStoreFilter? filter, CancellationToken ct)
    {
        var plans = await (TopPlansFetcher?.Invoke(_connectionString, ct)
            ?? QueryStoreService.FetchTopPlansAsync(
                _connectionString, topN, orderBy, filter: filter, ct: ct,
                startUtc: _slicerStartUtc, endUtc: _slicerEndUtc));
        /* A query can finish just before its cancel lands: a range drag, a metric change or a
           database switch right at the end of the query. The method then returns normally, and
           a fetch that is already cancelled must stop here: its rows belong to another range or
           database, and the grid is the newer fetch's now. The slicer and wait-stats loaders make
           the same check after each query. */
        if (ct.IsCancellationRequested) return;

        GridLoadingOverlay.IsVisible = false;

        if (plans.Count == 0)
        {
            ShowEmptyResult("No Query Store data found for the selected range.");
            return;
        }

        foreach (var plan in plans)
            _rows.Add(new QueryStoreRow(plan, _serverOffset));

        // The chart keeps its highlighted category across a fetch, so the new rows take it too.
        ApplyWaitHighlight();
        ApplyFilters();
        ReapplyTopNSelection();
        LoadButton.IsEnabled = true;

        // Fetch per-plan wait stats after grid is populated (needs plan IDs)
        if (_waitStatsSupported && _waitStatsEnabled && _slicerStartUtc.HasValue && _slicerEndUtc.HasValue)
            _ = FetchPerPlanWaitStatsAsync(_slicerStartUtc.Value, _slicerEndUtc.Value, ct);
    }

    /// <summary>What a grouped fetch that found nothing shows: the Module view has its own empty-grid
    /// message, and both views say so in the strip, over "Fetching plans...".</summary>
    private void ShowEmptyGroupedResult()
    {
        if (_groupByMode == QueryStoreGroupBy.Module)
        {
            GridEmptyMessageText.Text = "No module found in the selected period";
            GridEmptyMessage.IsVisible = true;
            StatusText.Text = "No module found in the selected period.";
        }
        else
        {
            ShowEmptyResult("No Query Store data found for the selected range.");
        }
    }

    /// <summary>
    /// A fetch that found nothing says so in the grid area as well as in the toolbar strip: the strip
    /// is one line of small text, and a blank grid with only that reads as nothing having happened.
    /// When server filters are active the grid names them as the likely reason.
    /// </summary>
    private void ShowEmptyResult(string message)
    {
        StatusText.Text = message;
        ShowGridMessage(_serverFilterState.IsEmpty
            ? message
            : message + "\nA server filter is active: remove a chip above to widen the search.");
    }

    private void ShowGridMessage(string message)
    {
        GridEmptyMessageText.Text = message;
        GridEmptyMessage.IsVisible = true;
    }

    private async System.Threading.Tasks.Task FetchGroupedPlansAsync(
        int topN, string orderBy, QueryStoreFilter? filter, CancellationToken ct)
    {
        /* The plans behind the groups are only read for their waits, so a database without wait stats
           is not asked for them. A collapsed wait panel is: opening it asks for their waits. */
        var planKeys = _waitStatsSupported;
        var grouped = await (GroupedFetcher?.Invoke(_connectionString, planKeys, ct)
            ?? (_groupByMode == QueryStoreGroupBy.QueryHash
                ? QueryStoreService.FetchGroupedByQueryHashAsync(
                    _connectionString, topN, orderBy, filter, ct, _slicerStartUtc, _slicerEndUtc, planKeys)
                : QueryStoreService.FetchGroupedByModuleAsync(
                    _connectionString, topN, orderBy, filter, ct, _slicerStartUtc, _slicerEndUtc, planKeys)));
        // Same late-cancel stop as FetchFlatPlansAsync.
        if (ct.IsCancellationRequested) return;

        GridLoadingOverlay.IsVisible = false;
        GridEmptyMessage.IsVisible = false;

        if (grouped.IntermediateRows.Count == 0)
        {
            ShowEmptyGroupedResult();
            return;
        }

        var rootRows = BuildGroupedRows(grouped);

        // Sort root rows by consolidated metric descending
        var metricAccessor = GetMetricAccessor(orderBy);
        rootRows = rootRows.OrderByDescending(r => metricAccessor(r)).ToList();
        _groupedRootRows = rootRows;

        // Flatten to _rows (all levels) and show only top-level in _filteredRows
        foreach (var root in rootRows)
        {
            _rows.Add(root);
            foreach (var mid in root.Children)
            {
                _rows.Add(mid);
                foreach (var leaf in mid.Children)
                    _rows.Add(leaf);
            }
        }

        ApplyWaitHighlight();
        /* Shows the root rows, collapsed, in the order the header arrow names (with no arrow, the
           metric order above), less what the column filters typed before the fetch hide. */
        ApplySortAndFiltersGrouped();

        LoadButton.IsEnabled = true;

        // Fetch per-plan wait stats for leaf rows, then consolidate upward
        if (_waitStatsSupported && _waitStatsEnabled && _slicerStartUtc.HasValue && _slicerEndUtc.HasValue)
            _ = FetchGroupedWaitStatsAsync(_slicerStartUtc.Value, _slicerEndUtc.Value, ct);
    }

    /// <summary>
    /// Fetches the wait stats of a grouped view in two calls. The leaf rows' plans come first, and each
    /// leaf shows its own plan's waits. The other plans behind the group rows' totals come second, since
    /// there can be very many of them, and then intermediate and root rows get theirs. When a call fails
    /// the strip says what could not be read, and no group profile is built from a part of its plans.
    /// </summary>
    private async System.Threading.Tasks.Task FetchGroupedWaitStatsAsync(
        DateTime startUtc, DateTime endUtc, CancellationToken ct)
    {
        var read = ++_planWaitReads;
        var reading = PlanWaitsRead;
        try
        {
            var leafPlanIds = _rows.Where(r => r.PlanId > 0).Select(r => r.PlanId).Distinct().ToList();
            var otherPlanIds = _rows.SelectMany(r => r.PlanIdsBehindTotals).Except(leafPlanIds).ToList();

            var planDurationsMs = new Dictionary<long, double>();
            var byPlan = new Dictionary<long, List<WaitCategoryTotal>>();

            async System.Threading.Tasks.Task ReadWaitsOfAsync(List<long> planIds)
            {
                if (planIds.Count == 0) return;
                var planWaits = await FetchPlanWaitsAsync(startUtc, endUtc, planIds, planDurationsMs, ct);
                foreach (var plan in planWaits.GroupBy(x => x.PlanId))
                    byPlan[plan.Key] = plan.Select(x => x.Wait).ToList();
            }

            await ReadWaitsOfAsync(leafPlanIds);
            if (ct.IsCancellationRequested) return;
            if (read == _planWaitReads) AddToStatus(reading, null);

            // 1. Profiles of the rows with a real PlanId
            reading = WaitProfilesBuild;
            foreach (var row in _rows)
            {
                if (row.PlanId > 0 && byPlan.TryGetValue(row.PlanId, out var waits))
                    row.WaitProfile = QueryStoreService.BuildWaitProfile(waits);
            }
            UpdateWaitBarMode();

            reading = GroupWaitsRead;
            await ReadWaitsOfAsync(otherPlanIds);
            if (ct.IsCancellationRequested) return;
            if (read == _planWaitReads) AddToStatus(reading, null);

            // 2. Profiles of the rows above them
            reading = WaitProfilesBuild;
            foreach (var root in _groupedRootRows)
                ConsolidateWaitProfileUpward(root, planDurationsMs, byPlan);
            UpdateWaitBarMode();
            ResortForWaits();
            if (read == _planWaitReads) AddToStatus(reading, null);
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, ct)) { }
        catch (Exception ex)
        {
            if (read == _planWaitReads) AddToStatus(reading, ex.Message);
        }
    }

    /* What the status strip calls each wait read. */
    private const string PlanWaitsRead = "Wait stats";
    private const string GroupWaitsRead = "The waits of the groups";
    private const string ChartWaitsRead = "The wait stats chart";

    /* Not a read: the step that makes the rows' profiles out of what was read. */
    private const string WaitProfilesBuild = "The wait profiles";

    /* The wait reads of the current fetch that failed, with the error of each. A later read of the
       same kind takes its own entry out, and a new fetch empties it. */
    private readonly Dictionary<string, string> _failedWaitReads = new();

    /* How many reads of each kind have started. Only the newest of a kind says how it ended: opening
       the wait panel reads again under the same fetch, while the earlier read may still be out. */
    private int _planWaitReads;
    private int _chartWaitReads;

    /// <summary>
    /// Puts the note of a failed wait read after what the status strip says, in place of an earlier note
    /// of the same read. A null <paramref name="failure"/> only takes the earlier one out, and leaves the
    /// rest of the strip. A database check in progress owns the strip, so the change then goes to the
    /// text a called-off pick puts back.
    /// </summary>
    private void AddToStatus(string reading, string? failure)
    {
        static string Note(string reading, string failure) =>
            $"{reading} could not be {(reading == WaitProfilesBuild ? "built" : "read")}: {failure}";

        var checking = StatusText.Text == CheckingStatus;
        var parts = PartsOf((checking ? _statusBeforeCheck : StatusText.Text) ?? "");

        if (_failedWaitReads.Remove(reading, out var earlier))
            parts.Remove(Note(reading, earlier));

        if (failure is not null)
        {
            _failedWaitReads[reading] = failure;
            var note = Note(reading, failure);
            if (!parts.Contains(note))
                parts.Add(note);
        }

        var said = JoinStatus(parts);
        if (checking)
            _statusBeforeCheck = said;
        else
            StatusText.Text = said;
    }

    /// <summary>
    /// The chart's waits are read beside the plans and can fail before the fetch has said what it found,
    /// which writes over the note. So the notes go back after that.
    /// </summary>
    private void ShowFailedWaitReadsAgain()
    {
        foreach (var (reading, failure) in _failedWaitReads.ToList())
            AddToStatus(reading, failure);
    }

    /// <summary>
    /// Gives each group row the wait profile of the plans behind its totals: per category, their
    /// summed wait time over their summed duration. A plan's ratio has that plan's duration
    /// underneath, so the ratios cannot be added: each is turned back into wait time with that
    /// duration first. A plan that never waited has no categories, and its duration still counts.
    /// Both figures cover the same execution types, as the wait query does.
    /// </summary>
    private static void ConsolidateWaitProfileUpward(
        QueryStoreRow parent, IReadOnlyDictionary<long, double> planDurationsMs,
        IReadOnlyDictionary<long, List<WaitCategoryTotal>> planWaits)
    {
        if (parent.Children.Count == 0) return;

        foreach (var child in parent.Children)
            ConsolidateWaitProfileUpward(child, planDurationsMs, planWaits);

        var planIds = parent.PlanIdsBehindTotals.Count > 0
            ? parent.PlanIdsBehindTotals
            : PlanRowsUnder(parent).Select(r => r.PlanId).Distinct().ToList();
        var durationMs = planIds.Sum(id => planDurationsMs.GetValueOrDefault(id));
        if (durationMs <= 0) return;

        var merged = planIds
            .SelectMany(id => planWaits.GetValueOrDefault(id) ?? [], (id, w) =>
                (Wait: w, WaitMs: w.WaitRatio * planDurationsMs.GetValueOrDefault(id)))
            .GroupBy(x => new { x.Wait.WaitCategory, x.Wait.WaitCategoryDesc })
            .Select(g => new WaitCategoryTotal
            {
                WaitCategory = g.Key.WaitCategory,
                WaitCategoryDesc = g.Key.WaitCategoryDesc,
                WaitRatio = g.Sum(x => x.WaitMs) / durationMs,
            })
            .ToList();

        if (merged.Count > 0)
        {
            parent.WaitProfile = QueryStoreService.BuildWaitProfile(merged);
        }
    }

    private static IEnumerable<QueryStoreRow> PlanRowsUnder(QueryStoreRow row) =>
        row.Children.Count == 0 ? [row] : row.Children.SelectMany(PlanRowsUnder);

    /// <summary>Maps an orderBy metric string to a Func that extracts the sort value from a QueryStoreRow.</summary>
    private static Func<QueryStoreRow, double> GetMetricAccessor(string orderBy) => orderBy.ToLowerInvariant() switch
    {
        "cpu"              => r => r.TotalCpuSort,
        "avg-cpu"          => r => r.AvgCpuSort,
        "duration"         => r => r.TotalDurSort,
        "avg-duration"     => r => r.AvgDurSort,
        "reads"            => r => r.TotalReadsSort,
        "avg-reads"        => r => r.AvgReadsSort,
        "writes"           => r => r.TotalWritesSort,
        "avg-writes"       => r => r.AvgWritesSort,
        "physical-reads"   => r => r.TotalPhysReadsSort,
        "avg-physical-reads" => r => r.AvgPhysReadsSort,
        "memory"           => r => r.TotalMemSort,
        "avg-memory"       => r => r.AvgMemSort,
        "executions"       => r => r.ExecsSort,
        _                  => r => r.TotalCpuSort,
    };

    private List<QueryStoreRow> BuildGroupedRows(QueryStoreGroupedResult grouped)
    {
        var roots = new List<QueryStoreRow>();
        var metricAccessor = GetMetricAccessor(_lastFetchedOrderBy);

        /* Ordinal: a case-sensitive database can hold two modules that differ only in case. */
        var groupTotals = new Dictionary<string, QueryStoreGroupedPlanRow>(StringComparer.Ordinal);
        foreach (var total in grouped.GroupRows)
            groupTotals.TryAdd(_groupByMode == QueryStoreGroupBy.QueryHash ? total.QueryHash : total.ModuleName, total);
        var plansOfGroup = grouped.PlanKeys.ToLookup(
            k => _groupByMode == QueryStoreGroupBy.QueryHash ? k.QueryHash : k.ModuleName, k => k.PlanId);
        var plansOfChild = grouped.PlanKeys.ToLookup(
            k => (k.ModuleName, k.QueryHash, k.QueryPlanHash), k => k.PlanId);

        if (_groupByMode == QueryStoreGroupBy.QueryHash)
        {
            var modulesOfHash = grouped.PlanKeys.ToLookup(k => k.QueryHash, k => k.ModuleName);

            // Level 0: QueryHash groups
            var queryHashGroups = grouped.IntermediateRows
                .GroupBy(r => r.QueryHash)
                .ToList();

            foreach (var qhGroup in queryHashGroups)
            {
                var qhKey = qhGroup.Key;
                var intermediateRows = qhGroup.ToList();

                // Build level-1 children (PlanHash)
                var midChildren = new List<QueryStoreRow>();
                foreach (var mid in intermediateRows)
                {
                    // Build level-2 children (QueryId/PlanId)
                    var leafChildren = new List<QueryStoreRow>();
                    var leaves = grouped.LeafRows
                        .Where(l => l.QueryHash == mid.QueryHash && l.QueryPlanHash == mid.QueryPlanHash
                            && l.ModuleName == mid.ModuleName)
                        .ToList();
                    foreach (var leaf in leaves)
                    {
                        var leafPlan = GroupedRowToPlan(leaf);
                        leafChildren.Add(new QueryStoreRow(leafPlan, 2, new List<QueryStoreRow>(), _serverOffset)
                        {
                            IsTopPlan = leaf.IsTopRepresentative,
                        });
                    }

                    // Sort leaf children by metric descending
                    leafChildren = leafChildren.OrderByDescending(r => metricAccessor(r)).ToList();

                    var midPlan = GroupedRowToPlan(mid);
                    // Populate QueryText from the top representative leaf for this plan hash
                    var topLeafForMid = leaves.FirstOrDefault(l => l.IsTopRepresentative) ?? leaves.FirstOrDefault();
                    if (topLeafForMid != null && !string.IsNullOrEmpty(topLeafForMid.QueryText))
                        midPlan.QueryText = topLeafForMid.QueryText;
                    midChildren.Add(new QueryStoreRow(midPlan, 1, leafChildren, _serverOffset)
                    {
                        ChildTotal = mid.PlanCount,
                        PlanIdsBehindTotals = plansOfChild[(mid.ModuleName, mid.QueryHash, mid.QueryPlanHash)].ToList(),
                    });
                }

                // Sort mid children by metric descending
                midChildren = midChildren.OrderByDescending(r => metricAccessor(r)).ToList();

                // QueryHash level: the server's totals over every plan hash, not only the children
                var total = groupTotals.GetValueOrDefault(qhKey)
                    ?? SumOfLeaves(grouped.LeafRows.Where(l => l.QueryHash == qhKey).ToList());
                var modules = ModulesOfHash(total, intermediateRows, modulesOfHash[qhKey].ToList());
                var aggPlan = AggregateGroupedRows(total, qhKey, modules.Label);
                aggPlan.QueryText = TextOfTopChild(midChildren);
                roots.Add(new QueryStoreRow(aggPlan, 0, midChildren, _serverOffset)
                {
                    GroupedBy = QueryStoreGroupBy.QueryHash,
                    ChildTotal = intermediateRows.Max(r => r.GroupChildCount),
                    PlanIdsBehindTotals = plansOfGroup[qhKey].ToList(),
                    CoveredModules = modules.Covered,
                    CoveredModulesTip = modules.Tip,
                    ModuleNamed = modules.Named,
                });
            }
        }
        else // Module
        {
            // Level 0: Module groups
            var moduleGroups = grouped.IntermediateRows
                .GroupBy(r => r.ModuleName)
                .ToList();

            foreach (var modGroup in moduleGroups)
            {
                var modKey = modGroup.Key;
                var intermediateRows = modGroup.ToList();

                // Build level-1 children (QueryHash)
                var midChildren = new List<QueryStoreRow>();
                foreach (var mid in intermediateRows)
                {
                    // Build level-2 children (QueryId/PlanId)
                    var leafChildren = new List<QueryStoreRow>();
                    var leaves = grouped.LeafRows
                        .Where(l => l.ModuleName == mid.ModuleName && l.QueryHash == mid.QueryHash)
                        .ToList();
                    foreach (var leaf in leaves)
                    {
                        var leafPlan = GroupedRowToPlan(leaf);
                        leafChildren.Add(new QueryStoreRow(leafPlan, 2, new List<QueryStoreRow>(), _serverOffset)
                        {
                            IsTopPlan = leaf.IsTopRepresentative,
                        });
                    }

                    // Sort leaf children by metric descending
                    leafChildren = leafChildren.OrderByDescending(r => metricAccessor(r)).ToList();

                    var midPlan = GroupedRowToPlan(mid);
                    // Populate QueryText from the top representative leaf for this query hash
                    var topLeafForMid = leaves.FirstOrDefault(l => l.IsTopRepresentative) ?? leaves.FirstOrDefault();
                    if (topLeafForMid != null && !string.IsNullOrEmpty(topLeafForMid.QueryText))
                        midPlan.QueryText = topLeafForMid.QueryText;
                    midChildren.Add(new QueryStoreRow(midPlan, 1, leafChildren, _serverOffset)
                    {
                        ChildTotal = mid.PlanCount,
                        PlanIdsBehindTotals = plansOfChild[(mid.ModuleName, mid.QueryHash, mid.QueryPlanHash)].ToList(),
                    });
                }

                // Sort mid children by metric descending
                midChildren = midChildren.OrderByDescending(r => metricAccessor(r)).ToList();

                // Module level: the server's totals over every query hash, not only the children
                var total = groupTotals.GetValueOrDefault(modKey)
                    ?? SumOfLeaves(grouped.LeafRows.Where(l => l.ModuleName == modKey).ToList());
                var aggPlan = AggregateGroupedRows(total, "", modKey);
                aggPlan.QueryText = TextOfTopChild(midChildren);
                roots.Add(new QueryStoreRow(aggPlan, 0, midChildren, _serverOffset)
                {
                    GroupedBy = QueryStoreGroupBy.Module,
                    ChildTotal = intermediateRows.Max(r => r.GroupChildCount),
                    PlanIdsBehindTotals = plansOfGroup[modKey].ToList(),
                });
            }
        }

        return roots;
    }

    /// <summary>A group row's text: that of its first child, which leads it by the ranking metric.</summary>
    private static string TextOfTopChild(List<QueryStoreRow> children) =>
        children.Select(c => c.FullQueryText).FirstOrDefault(t => t.Length > 0) ?? "";

    /// <summary>How many module names the Module cell's tooltip lists, so that it fits the screen.</summary>
    private const int ModulesInTip = 20;

    /// <summary>
    /// What a query hash's group row says in its Module cell: the name when its totals are all of one
    /// module, else how many modules they cover. The server counts them, since only the top 5 children
    /// are sent. In the second case the names known come back too, for the Module filter. A module that
    /// was dropped has no name: beside one that has, the label gives the name and counts the others.
    /// </summary>
    private static (string Label, IReadOnlyList<string>? Covered, string? Tip, string? Named) ModulesOfHash(
        QueryStoreGroupedPlanRow total, List<QueryStoreGroupedPlanRow> children, List<string> planModules)
    {
        var known = children.Select(c => c.ModuleName).Union(planModules, StringComparer.Ordinal).ToList();
        var names = known.Where(m => m.Length > 0).ToList();
        var count = total.ModuleCount ?? names.Count;
        var adHoc = total.ModuleCount is null ? names.Count < known.Count : total.CoversAdHoc;

        if (count == 0 || (count == 1 && !adHoc))
            return (names.FirstOrDefault() ?? "", null, null, null);

        // Every name is here when the plans were read, or when no child was left out.
        var allRead = planModules.Count > 0 || children.Count >= children.Max(c => c.GroupChildCount);
        var unnamed = Math.Max(0, count - names.Count);
        var tip = names.Take(ModulesInTip).ToList();
        if (names.Count > ModulesInTip) tip.Add($"{names.Count - ModulesInTip:N0} more");
        if (unnamed > 0) tip.Add(allRead ? $"{unnamed:N0} not found" : $"{unnamed:N0} more");
        if (adHoc) tip.Add("ad hoc");

        var oneFound = allRead && names.Count == 1 && unnamed > 0;
        var label = oneFound
            ? $"{names[0]} and {unnamed:N0} not found"
            : $"{count:N0} {(count == 1 ? "module" : "modules")}";
        return (label + (adHoc ? " and ad hoc" : ""), known, string.Join("\n", tip), oneFound ? names[0] : null);
    }

    private static QueryStorePlan GroupedRowToPlan(QueryStoreGroupedPlanRow row)
    {
        var totalExecs = row.CountExecutions > 0 ? row.CountExecutions : 1;
        return new QueryStorePlan
        {
            QueryId = row.QueryId,
            PlanId = row.PlanId,
            QueryHash = row.QueryHash,
            QueryPlanHash = row.QueryPlanHash,
            ModuleName = row.ModuleName,
            QueryText = row.QueryText,
            PlanXml = row.PlanXml,
            CountExecutions = row.CountExecutions,
            ExecutionTypeDesc = row.ExecutionTypeDesc,
            TotalCpuTimeUs = row.TotalCpuTimeUs,
            TotalDurationUs = row.TotalDurationUs,
            TotalLogicalIoReads = row.TotalLogicalIoReads,
            TotalLogicalIoWrites = row.TotalLogicalIoWrites,
            TotalPhysicalIoReads = row.TotalPhysicalIoReads,
            TotalMemoryGrantPages = row.TotalMemoryGrantPages,
            AvgCpuTimeUs = (double)row.TotalCpuTimeUs / totalExecs,
            AvgDurationUs = (double)row.TotalDurationUs / totalExecs,
            AvgLogicalIoReads = (double)row.TotalLogicalIoReads / totalExecs,
            AvgLogicalIoWrites = (double)row.TotalLogicalIoWrites / totalExecs,
            AvgPhysicalIoReads = (double)row.TotalPhysicalIoReads / totalExecs,
            AvgMemoryGrantPages = (double)row.TotalMemoryGrantPages / totalExecs,
            LastExecutedUtc = row.LastExecutedUtc,
        };
    }

    /// <summary>
    /// What stands in for a group's totals when the server sent no row for it: the sum of the leaf
    /// plans shown under it.
    /// </summary>
    private static QueryStoreGroupedPlanRow SumOfLeaves(IReadOnlyCollection<QueryStoreGroupedPlanRow> leaves)
    {
        var latest = leaves.MaxBy(l => l.LastExecutedUtc);
        return new QueryStoreGroupedPlanRow
        {
            CountExecutions = leaves.Sum(l => l.CountExecutions),
            TotalCpuTimeUs = leaves.Sum(l => l.TotalCpuTimeUs),
            TotalDurationUs = leaves.Sum(l => l.TotalDurationUs),
            TotalLogicalIoReads = leaves.Sum(l => l.TotalLogicalIoReads),
            TotalLogicalIoWrites = leaves.Sum(l => l.TotalLogicalIoWrites),
            TotalPhysicalIoReads = leaves.Sum(l => l.TotalPhysicalIoReads),
            TotalMemoryGrantPages = leaves.Sum(l => l.TotalMemoryGrantPages),
            LastExecutedUtc = latest?.LastExecutedUtc ?? default,
            ExecutionTypeDesc = latest?.ExecutionTypeDesc ?? "",
        };
    }

    /// <summary>
    /// The synthetic plan behind a group row. <paramref name="group"/> holds the server's totals over
    /// the whole group: the child rows are only its top 5, so they are not summed here.
    /// </summary>
    private static QueryStorePlan AggregateGroupedRows(QueryStoreGroupedPlanRow group, string queryHash, string moduleName)
    {
        var plan = GroupedRowToPlan(group);
        plan.QueryHash = queryHash;
        plan.ModuleName = moduleName;
        return plan;
    }
}
