using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class QueryStoreOverviewControl : UserControl
{
    private readonly ServerConnection _serverConnection;
    private readonly ICredentialService _credentialService;
    /// <summary>
    /// The offset holder of the connection this Overview was built on (E5). A reconnect throws the
    /// Overview away and builds a new one (QuerySessionControl.InvalidateOverviewView), so this is
    /// always the holder of the server whose data is on screen.
    /// </summary>
    private readonly ServerUtcOffset _serverOffset;
    private readonly string _masterConnectionString;
    private readonly int _maxDop;
    private readonly int _topN;
    private readonly bool _supportsWaitStats;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// The token source of the load or refresh that is running right now, or null when nothing is.
    /// Set where <see cref="LoadAsync"/> and <see cref="OnSlicerRangeChanged"/> take the token over,
    /// and cleared in their <c>finally</c> only if it is still theirs — read by the detach handler
    /// so it knows whether cancelling is aborting real work or just tidying up an already-finished
    /// token (<see cref="_cts"/> stays non-null after a load succeeds, so it cannot answer that on
    /// its own).
    ///
    /// <para>By identity rather than a flag because the two can overlap: a range picked while a load
    /// is reading its metrics cancels that load's token and runs the long phase again on a token of
    /// its own, and the cancelled load then unwinds. A flag cleared there would say nothing is
    /// running for the whole of the slowest phase — exactly when a switch away is likeliest.
    /// Only the run named here may clear the loading bar.</para>
    /// </summary>
    private CancellationTokenSource? _runningCts;

    /// <summary>
    /// The token source of the load that has not reached its metrics yet. While it is the current
    /// one, a range change is only recorded: the load reads the range when it gets there.
    /// </summary>
    private CancellationTokenSource? _loadingSlicerCts;

    /// <summary>
    /// Completes when the newest load or refresh has ended. A load that was replaced waits for it,
    /// because its caller takes the load's end as the end of the loading (the session clears its
    /// status strip then).
    /// </summary>
    private Task _newestRun = Task.CompletedTask;

    /// <summary>
    /// The token of the load or refresh that started most recently, or a token that is never
    /// cancelled when none has.
    ///
    /// <para>Read it straight after starting a load, not after awaiting one: <see cref="LoadAsync"/>
    /// takes its token over before its first await, so at that moment it is that load's — and it
    /// stays that load's after a later load replaces the field or a detach nulls it, which is what
    /// lets a caller tell, once the load fails, whether it failed or was cancelled (#628).</para>
    /// </summary>
    internal CancellationToken LoadToken => _cts?.Token ?? default;

    /// <summary>
    /// Set when a detach cancelled a load that was still running — the load the user would have
    /// seen finish if they had not switched away. Consumed by the next attach, which restarts it
    /// with the same time range; a load that had already finished never sets this, so coming back
    /// to a view that is already showing its data does not reload it for nothing (E3).
    /// </summary>
    private bool _reloadOnAttach;

    private List<DatabaseQueryStoreState> _states = new();
    private List<DatabaseMetrics> _metrics = new();
    private List<DatabaseTimeSlice> _timeSlices = new();
    private List<DatabaseWaitAmountTimeSlice> _waitSlices = new();
    /// <summary>The time range <see cref="_waitSlices"/> were read for.</summary>
    private (DateTime Start, DateTime End) _waitRange;
    /// <summary>The time on the server when <see cref="_waitSlices"/> were read, in UTC.</summary>
    private DateTime _waitsReadAt;
    /// <summary>The time on the server now, in UTC, here and in the bar above. A test sets a fixed one.</summary>
    internal Func<DateTime> ServerUtcNow { get; set; }
    /// <summary>The time range <see cref="_metrics"/> were read for. A drill-down from a bar opens this one.</summary>
    private (DateTime Start, DateTime End) _metricsRange;
    private List<string> _activeDbs = new();

    /* Databases the last fetch could not read, by the phase that could not read them. */
    private List<(string Database, string Error)> _unreadMetrics = new();
    private List<(string Database, string Error)> _unreadTimeSlices = new();

    private DateTime _slicerStartUtc;
    private DateTime _slicerEndUtc;
    /// <summary>
    /// The days of history the time slice fetch asks for: Settings, Query Store, "Default history
    /// length (days)", as the grid reads it. Internal for tests.
    /// </summary>
    internal int HistoryDays { get; }

    // Color palette for databases — loaded from user settings
    private readonly Color[] _palette;

    /* Resolved from the theme token; the literal is the token's own value as lookup-miss
       insurance - the same pattern AdviceContentBuilder uses for its status brushes. */
    private static readonly Color OthersColor =
        Avalonia.Application.Current?.TryGetResource("QsOthersColor", null, out var othersColor) == true
            && othersColor is Color qsOthers
            ? qsOthers
            : Color.Parse("#555555");

    /// <summary>
    /// Which half of every metric card is on show. The dashboard used to render both: a Total row
    /// of seven cards and an Avg row of the same seven underneath it, fourteen near-identical
    /// stacks of pills. They are one row now, and this is the switch.
    /// </summary>
    private bool _showAverages;

    public class DrillDownEventArgs(string database, DateTime startUtc, DateTime endUtc) : EventArgs
    {
        public string Database { get; } = database;
        public DateTime StartUtc { get; } = startUtc;
        public DateTime EndUtc { get; } = endUtc;
    }

    public event EventHandler<DrillDownEventArgs>? DrillDownRequested;

    /* Test seams: each stands in for one of the four fetches, so a test can hold a phase open or
       fail a database without a server. */
    internal Func<CancellationToken, Task<List<DatabaseQueryStoreState>>> FetchStates { get; set; }
    internal Func<List<string>, CancellationToken,
        Task<(List<DatabaseTimeSlice> Slices, List<(string Database, string Error)> Errors)>> FetchTimeSlices { get; set; }
    internal Func<List<string>, DateTime, DateTime, CancellationToken,
        Task<(List<DatabaseMetrics> Metrics, List<(string Database, string Error)> Errors)>> FetchMetrics { get; set; }
    internal Func<List<string>, DateTime, DateTime, CancellationToken,
        Task<(List<DatabaseWaitAmountTimeSlice> Slices, List<(string Database, string Error)> Errors)>> FetchWaits { get; set; }

    public QueryStoreOverviewControl(ServerConnection serverConnection,
        ICredentialService credentialService, ServerUtcOffset serverOffset,
        int maxDop = 8, int? topN = null, bool supportsWaitStats = true)
    {
        _serverConnection = serverConnection;
        _credentialService = credentialService;
        _serverOffset = serverOffset;
        _masterConnectionString = serverConnection.GetConnectionString(credentialService, "master");
        _maxDop = maxDop;

        FetchStates = ct => QueryStoreOverviewService.FetchAllStatesAsync(_masterConnectionString, _maxDop, ct);
        FetchTimeSlices = (databases, ct) => QueryStoreOverviewService.FetchAllTimeSlicesAsync(
            _masterConnectionString, databases, HistoryDays, _maxDop, ct);
        FetchMetrics = (databases, start, end, ct) => QueryStoreOverviewService.FetchAllMetricsAsync(
            _masterConnectionString, databases, start, end, _maxDop, ct);
        FetchWaits = (databases, start, end, ct) => QueryStoreOverviewService.FetchAllWaitStatsWithErrorsAsync(
            _masterConnectionString, databases, start, end, _maxDop, ct);

        var userSettings = AppSettingsService.Load();
        HistoryDays = userSettings.QueryStoreSlicerDays;
        _topN = topN ?? userSettings.MultiQsTopDbCount;
        _palette = userSettings.MultiQsTopDbColors
            .Select(hex => { try { return Color.Parse(hex); } catch { return Color.Parse("#555555"); } })
            .ToArray();
        if (_palette.Length == 0)
            _palette = AppSettingsService.DefaultTopDbColors.Select(hex => Color.Parse(hex)).ToArray();

        /* Settings clamp MultiQsTopDbCount at 20 and ship that many colours, but a saved list can
           hold fewer. The top group is then only as large as the list: a colour identifies one
           database, in the shared legend and in all seven cards, so a database with no colour of
           its own is in Others, where the grey means what it says. */
        _topN = Math.Min(_topN, _palette.Length);

        _supportsWaitStats = supportsWaitStats;
        ServerUtcNow = () => serverOffset.UtcNow;
        _slicerEndUtc = ServerUtcNow();
        _slicerStartUtc = _slicerEndUtc.AddHours(-24);

        InitializeComponent();

        // Until the states say how many databases there are: a full set of bars.
        AssumeCardsHeight(_topN + 1);

        // Declared in XAML, so handed the holder here, before any data reaches it.
        OverviewTimeSlicer.ServerOffset = serverOffset;
        OverviewTimeSlicer.ServerUtcNow = () => ServerUtcNow();

        /* Only the wait stats chart is drawn into a Canvas at absolute coordinates, so it is the
           only thing left that has to be redrawn when its cell resizes. The cell, not the control:
           its row also gets higher or lower as the cards and the legend do. The state card and the
           metric cards are laid out by the panels they live in and reflow on their own. */
        WaitStatsBorder.SizeChanged += (_, _) => DrawWaitStatsChart();

        OverviewTimeSlicer.RangeChanged += OnSlicerRangeChanged;

        // The slicer's labels and the wait chart's day labels are in the display mode.
        Helpers.TimeDisplayFollower.Follow(this, () =>
        {
            OverviewTimeSlicer.Redraw();
            DrawWaitStatsChart();
        });

        TotalModeToggle.IsCheckedChanged += OnMetricModeChanged;
        AvgModeToggle.IsCheckedChanged += OnMetricModeChanged;

        /* Cancel, never dispose — see OnSlicerRangeChanged for why. A redock, or a session closing
           while a refresh is in flight, would otherwise dispose a token that refresh still holds,
           and ObjectDisposedException is not what its caller is catching. */
        this.DetachedFromVisualTree += (_, _) =>
        {
            /* A load left running is one the user would have seen land if they had not switched
               away — remembered here so the next attach can pick it back up (E3). The claim is
               dropped along with the token: what is cancelled next is about to unwind, and the
               question for the next detach is only ever about work started since. */
            _reloadOnAttach = _runningCts != null;
            _runningCts = null;
            _cts?.Cancel();
            _cts = null;
            // The runs just cancelled no longer own the bar, so it is put away here.
            LoadingBar.IsIndeterminate = false;
        };

        /* The session detaches this control's whole host when the user switches to another
           top-level tab (QuerySessionControl.axaml.cs) — switching the view's own segment does
           not, ApplySurface only toggles IsVisible, so this never fires from that. Only the
           detach above sets _reloadOnAttach, so an attach after a load that already finished,
           failed, or was cancelled some other way restarts nothing. */
        this.AttachedToVisualTree += async (_, _) =>
        {
            if (!_reloadOnAttach) return;
            _reloadOnAttach = false;

            var load = LoadAsync();
            var run = LoadToken;

            try
            {
                await load;
            }
            catch (Exception ex) when (CancellationHelper.IsCancellation(ex, run))
            {
                /* Superseded by yet another load before this one finished — that one reports — or
                   cancelled by another detach. Either way not a failed refresh. The token decides,
                   not the exception type: SqlClient reports a cancel that lands while the server is
                   still running the query as a SqlException (#628). */
            }
            catch (Exception ex)
            {
                /* Nothing awaits this handler, so an escaped exception here has nowhere to go
                   but the process — same reasoning as ShowOverviewCoreAsync's own catch
                   (QuerySessionControl.Views.cs). The session may not even be looking at this
                   view by the time it lands, which is exactly what this badge is for. */
                ShowRefreshError(ex);
            }
        };
    }

    /// <summary>
    /// Whether a load has ever got as far as putting data on the slicer.
    /// </summary>
    /// <remarks>
    /// Until it has there is no range the user chose for the next load to preserve — including
    /// after a load that failed, which is why a failure retries as a first load rather than
    /// restoring a window nobody picked.
    /// </remarks>
    private bool _loaded;

    /// <summary>Whether a load or a range refresh is running.</summary>
    internal bool IsLoading => _runningCts != null;

    public async Task LoadAsync()
    {
        var previous = _cts;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _runningCts = cts;
        _loadingSlicerCts = cts;
        var ct = cts.Token;
        var done = new TaskCompletionSource();
        _newestRun = done.Task;

        try
        {
            /* Cancelled only now that this run is the registered one: the cancelled run can carry
               on inside Cancel(), and it has to see that it was replaced. Inside the try, because a
               cancel callback that throws must not leave done unfinished. */
            previous?.Cancel();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                LoadingBar.IsIndeterminate = true;
                // A badge left over from the last attempt is not about this one.
                ClearRefreshError();
            });

            // Phase 1: Get states
            var states = await FetchStates(ct);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // States that land after their load was replaced are neither drawn nor kept.
                ct.ThrowIfCancellationRequested();
                ApplyStates(states);

                // Phase 2: Get time slices for active databases (cache the list)
                _activeDbs = _states
                    .Where(s => s.State.HasReadableData())
                    .Select(s => s.DatabaseName).ToList();
            });

            if (_activeDbs.Count == 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    ClearLoadedData();
                });
                return;
            }

            var (timeSlices, unread) = await FetchTimeSlices(_activeDbs, ct);
            ct.ThrowIfCancellationRequested();
            _timeSlices = timeSlices;

            /* Each database can have its own interval length, and can have changed it, so the bar's
               steps come from the databases apart, not from their sum (#920). */
            var stepAt = QueryStoreTimeline.StepAt(_timeSlices
                .GroupBy(s => s.DatabaseName)
                .Select(db => db.Select(s => (s.IntervalStartUtc, s.BucketMinutes))));

            /* Consolidate time slices across databases into QueryStoreTimeSlice for the slicer. A
               daily database's totals are shared over the hours of an hourly axis first (#1012). */
            var consolidated = QueryStoreTimeline
                .Spread(_timeSlices, stepAt, OverviewTimeSlicer.CurrentHourEnd())
                .GroupBy(s => s.IntervalStartUtc)
                .Select(g => new QueryStoreTimeSlice
                {
                    IntervalStartUtc = g.Key,
                    // The longest: a day that a change of interval cut short in one database is whole in the others.
                    BucketMinutes = g.Max(x => x.BucketMinutes),
                    TotalCpu = g.Sum(x => x.TotalCpu),
                    TotalDuration = g.Sum(x => x.TotalDuration),
                    TotalReads = g.Sum(x => x.TotalReads),
                    TotalWrites = g.Sum(x => x.TotalWrites),
                    TotalPhysicalReads = g.Sum(x => x.TotalPhysicalReads),
                    TotalMemory = g.Sum(x => x.TotalMemory),
                    TotalExecutions = g.Sum(x => x.TotalExecutions),
                    HasDailyShare = g.Any(x => x.IsShare),
                })
                .OrderBy(x => x.IntervalStartUtc)
                .ToList();

            /* Captured before LoadData, because LoadData resets the selection and raises
               RangeChanged — and these two fields are what that handler writes. They hold the
               newest range the user picked, one picked while this load was running included.

               Asking for this view always reloads it, which is the only way it ever refreshes: it
               has no timer. So a reload has to keep the range the user dragged to, or coming back
               to the view would quietly throw their window away and show the default again.
               LoadData clamps whatever it is handed into the data it just fetched, so a range that
               has since scrolled off the end comes back as the nearest one that exists. */
            var previousStart = _loaded ? (DateTime?)_slicerStartUtc : null;
            var previousEnd = _loaded ? (DateTime?)_slicerEndUtc : null;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // A newer load can start while this one waits for the UI thread.
                ct.ThrowIfCancellationRequested();
                _unreadTimeSlices = unread;
                UpdateUnreadNotice();
                OverviewTimeSlicer.LoadData(consolidated, "cpu", previousStart, previousEnd, stepAt);
                _loaded = true;
                // From here on a range change replaces this load's last phase.
                if (ReferenceEquals(_loadingSlicerCts, cts)) _loadingSlicerCts = null;
            });

            // Phase 3: Metrics and wait stats for selected time range
            await RefreshMetricsAndWaitStatsAsync(ct);
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, ct))
        {
            /* Not a failure, and not worth a word. The caller puts this control's outcome on the
               session's status strip, where "A task was canceled." says nothing about which task —
               and the thing that cancelled it is a later load or a range change, which reports
               for itself, or a detach.

               The token decides, not the exception type. A cancel that lands while the server is
               still running a query comes back from SqlClient as a SqlException ("Operation
               cancelled by user."), not an OperationCanceledException, so it used to escape to the
               caller and be shown as a failed refresh (#628). */
        }
        finally
        {
            if (ReferenceEquals(_loadingSlicerCts, cts)) _loadingSlicerCts = null;
            done.SetResult();

            // Replaced: this load is not over for its caller until what replaced it is.
            while (!_newestRun.IsCompleted)
                await _newestRun;

            await Dispatcher.UIThread.InvokeAsync(() => EndRun(cts));
        }
    }

    /// <summary>
    /// Takes the last load off the bar, the cards and the wait chart, for when no database has
    /// Query Store data to read. The range the user picked stays for the next load.
    /// </summary>
    private void ClearLoadedData()
    {
        _timeSlices = new();
        _unreadTimeSlices = new();
        _unreadMetrics = new();
        _waitSlices = new();
        UpdateUnreadNotice();
        UpdateWaitStatsWarning(new());
        OverviewTimeSlicer.LoadData(new(), "cpu");
        ApplyMetrics(new());
        DrawWaitStatsChart();
    }

    /// <summary>
    /// Puts the loading bar away for the run that owns it. A run that was replaced owns nothing.
    /// </summary>
    private void EndRun(CancellationTokenSource run)
    {
        if (!ReferenceEquals(_runningCts, run)) return;
        _runningCts = null;
        LoadingBar.IsIndeterminate = false;
    }

    private async Task RefreshMetricsAndWaitStatsAsync(CancellationToken ct)
    {
        if (_activeDbs.Count == 0) return;

        await Dispatcher.UIThread.InvokeAsync(() => LoadingBar.IsIndeterminate = true);

        var range = (Start: _slicerStartUtc, End: _slicerEndUtc);
        var (metrics, unread) = await FetchMetrics(_activeDbs, range.Start, range.End, ct);

        if (_supportsWaitStats)
        {
            var readAt = ServerUtcNow();
            var (slices, errors) = await FetchWaits(_activeDbs, range.Start, range.End, ct);
            ct.ThrowIfCancellationRequested();
            _waitSlices = slices;
            _waitRange = range;
            _waitsReadAt = readAt;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                UpdateWaitStatsWarning(errors);
            });
        }
        else
        {
            _waitSlices.Clear();
            await Dispatcher.UIThread.InvokeAsync(() =>
                UpdateWaitStatsWarning(new List<(string Database, string Error)>()));
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            _unreadMetrics = unread;
            UpdateUnreadNotice();
            _metricsRange = range;
            ApplyMetrics(metrics);
            DrawWaitStatsChart();
        });
    }

    /// <summary>
    /// Names the databases that could not be read. They have no bar and are in no total, so without
    /// this an unread database looks the same as one that did nothing.
    /// </summary>
    private void UpdateUnreadNotice()
    {
        var lines = new List<string>();
        var details = new List<string>();

        void Add(string leftOutOf, List<(string Database, string Error)> unread)
        {
            if (unread.Count == 0) return;
            var ordered = unread.OrderBy(u => u.Database, StringComparer.OrdinalIgnoreCase).ToList();
            lines.Add($"Not read, left out of the {leftOutOf}: {string.Join(", ", ordered.Select(u => u.Database))}");
            details.AddRange(ordered.Select(u => $"[{u.Database}] {u.Error}"));
        }

        Add("cards", _unreadMetrics);
        Add("time slicer totals", _unreadTimeSlices);

        UnreadNotice.Text = string.Join("\n", lines);
        UnreadNotice.IsVisible = lines.Count > 0;
        ToolTip.SetTip(UnreadNotice, lines.Count > 0 ? string.Join("\n", lines.Concat(details)) : null);
    }

    /// <summary>
    /// Takes a fetched set of Query Store states and redraws the state card from it.
    ///
    /// <para>This and <see cref="ApplyMetrics"/> are the two seams between "we asked a server" and
    /// "we drew something". The load path above calls them after each fetch; the tests call them
    /// with hand-built rows, which is the only way to exercise the drawing without standing up a
    /// SQL Server and inheriting its timeouts.</para>
    /// </summary>
    internal void ApplyStates(List<DatabaseQueryStoreState> states)
    {
        _states = states;
        DrawStatesCard();
        if (MetricsGrid.Children.Count == 0)
            AssumeCardsHeight(states.Count(s => s.State.HasReadableData()));
    }

    /// <summary>
    /// Takes a fetched set of per-database metrics and redraws the legend and the metric cards.
    /// </summary>
    internal void ApplyMetrics(List<DatabaseMetrics> metrics)
    {
        _metrics = metrics;
        MetricsGrid.MinHeight = 0;
        DrawBarCards();
    }

    /// <summary>
    /// Both segments raise this — one as it clears, one as it sets — so the guard is what keeps a
    /// single click from rebuilding seven cards twice.
    /// </summary>
    private void OnMetricModeChanged(object? sender, RoutedEventArgs e)
    {
        var showAverages = AvgModeToggle.IsChecked == true;
        if (showAverages == _showAverages) return;

        _showAverages = showAverages;
        DrawBarCards();
    }

    private void UpdateWaitStatsWarning(List<(string Database, string Error)> errors)
    {
        if (errors.Count == 0)
        {
            WaitStatsWarning.IsVisible = false;
            ToolTip.SetTip(WaitStatsWarning, null);
            return;
        }

        var header = errors.Count == 1
            ? "Wait stats incomplete (1 error):"
            : $"Wait stats incomplete ({errors.Count} errors):";
        var msg = string.Join("\n", errors.Select(e => $"[{e.Database}] {e.Error}"));

        ToolTip.SetTip(WaitStatsWarning, $"{header}\n{msg}");
        ToolTip.SetShowDelay(WaitStatsWarning, 200);
        WaitStatsWarning.IsVisible = true;
    }

    // ── Time Slicer (delegates to TimeRangeSlicerControl) ──────────────────

    private async void OnSlicerRangeChanged(object? sender, TimeRangeChangedEventArgs e)
    {
        _slicerStartUtc = e.StartUtc;
        _slicerEndUtc = e.EndUtc;

        /* A load that has not reached its metrics yet uses the range just recorded, the one its own
           slicer load raises included. Cancelling it here would lose its states and time slices. */
        if (_loadingSlicerCts != null && ReferenceEquals(_loadingSlicerCts, _cts)) return;

        // Don't dispose the previous CTS — the in-flight refresh still holds its token.
        // Cancel signals the previous run; GC reclaims the source after both runs unwind.
        // This is the control's rule, not this site's: LoadAsync and the detach handler cancel
        // the same way, because a create-once view means any of the three can be the one that
        // pulls the source out from under a run that is still using it.
        var previous = _cts;
        var newCts = new CancellationTokenSource();
        _cts = newCts;
        _runningCts = newCts;
        var done = new TaskCompletionSource();
        _newestRun = done.Task;

        try
        {
            previous?.Cancel(); // after the lines above and inside the try, as in LoadAsync
            ClearRefreshError();
            await RefreshMetricsAndWaitStatsAsync(newCts.Token);
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, newCts.Token))
        {
            // Superseded or detached: no "Last refresh failed" badge for a cancel (#628).
        }
        catch (Exception ex)
        {
            ShowRefreshError(ex);
        }
        finally
        {
            EndRun(newCts);
            done.SetResult();
        }
    }

    /// <summary>
    /// Puts a failure on the control's own badge rather than on a status strip somewhere above it.
    /// </summary>
    /// <remarks>
    /// Internal because the session needs it too: a load started from the Overview keeps running
    /// after the user has looked at something else, and its failure belongs here — beside the data
    /// it is about, waiting for them to come back — rather than on a strip that is now describing a
    /// completely different view.
    /// </remarks>
    internal void ShowRefreshError(Exception ex)
    {
        ToolTip.SetTip(RefreshErrorBadge, $"Last refresh failed:\n{ex.Message}");
        ToolTip.SetShowDelay(RefreshErrorBadge, 200);
        RefreshErrorBadge.IsVisible = true;
    }

    private void ClearRefreshError()
    {
        RefreshErrorBadge.IsVisible = false;
        ToolTip.SetTip(RefreshErrorBadge, null);
    }

}
