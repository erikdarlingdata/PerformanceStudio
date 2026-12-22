using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlanViewer.App.Helpers;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

/* The session's two views, and the bar that switches between them.

   A view is not a document. The editor exists from construction and cannot be closed; the Overview
   is a live look at the whole server rather than something the session opened. Both are held in the
   tree and shown or hidden, where a document is realised only while it is the selected one — and
   that difference is deliberate in both directions. A view rebuilt on every visit would throw away
   the editor's undo history and the Overview's fetched data; a document kept alive off-screen would
   stop a History fetch noticing that the user has navigated away from it. */
public partial class QuerySessionControl : UserControl
{
    /// <summary>
    /// The Overview, once something has asked for it. Built on first use and kept, so switching
    /// away and back does not throw away what it fetched; thrown away when the session connects
    /// somewhere else (see <see cref="InvalidateOverviewView"/>).
    /// </summary>
    private QueryStoreOverviewControl? _overviewView;

    /// <summary>
    /// Up while the surface machine is latching the view bar, so a latch does not come back round
    /// as though the user had pressed a segment.
    /// </summary>
    private bool _latchingViewBar;

    /// <summary>
    /// Bumped by every Overview load request; only the newest request may write the status strip.
    /// A superseded load's cancellation is swallowed inside LoadAsync, so without this its
    /// continuation would run normally and wipe the newer load's message.
    /// </summary>
    private int _overviewLoadGeneration;

    /// <summary>
    /// Wires the view bar's segments up. Called once, from the constructor.
    /// </summary>
    private void SetupViewBar()
    {
        EditorViewSegment.IsCheckedChanged += ViewSegment_IsCheckedChanged;
        OverviewViewSegment.IsCheckedChanged += ViewSegment_IsCheckedChanged;
    }

    /// <summary>
    /// Shows the surface the session is on and latches the segment that matches it.
    /// </summary>
    private void ApplySurface()
    {
        _latchingViewBar = true;
        try
        {
            EditorViewSegment.IsChecked = _surface == SessionSurface.Editor;
            OverviewViewSegment.IsChecked = _surface == SessionSurface.Overview;
        }
        finally
        {
            _latchingViewBar = false;
        }

        EditorView.IsVisible = _surface == SessionSurface.Editor;
        OverviewHost.IsVisible = _surface == SessionSurface.Overview;
        DocumentHost.IsVisible = _surface == SessionSurface.Documents;
    }

    /// <summary>
    /// A segment being switched on is a request for that view. Both segments raise this on every
    /// switch — one clearing, one setting — so only the one going on is the request.
    /// </summary>
    private async void ViewSegment_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_latchingViewBar)
            return;

        if (sender is not RadioButton segment || segment.IsChecked != true)
            return;

        if (ReferenceEquals(segment, EditorViewSegment))
            SelectEditor();
        else
            await ShowOverviewAsync();
    }

    /// <summary>
    /// Shows the Query Store Overview: built the first time it is asked for, refreshed every time.
    /// </summary>
    /// <remarks>
    /// <para>Every time, because the control has no timer of its own — an explicit trigger is the
    /// only thing that ever reloads it, so the alternative is coming back to a view that quietly
    /// shows yesterday's numbers. The refresh keeps whatever range the user had chosen on the
    /// slicer, so asking for the view again cannot silently throw their window away.</para>
    ///
    /// <para>Strict parity with the toolbar button this replaces for a session that has never
    /// connected: the segment is always enabled and asks for a connection rather than sitting
    /// disabled behind an explanation nobody asked for, and cancelling that dialog leaves the user
    /// where they were.</para>
    /// </remarks>
    private async Task ShowOverviewAsync()
    {
        /* Every way in here is fire-and-forget - two async void handlers (the segment and the
           toolbar button) and a discarded task (Ctrl+2) - so an exception that escapes this method
           has nowhere to be caught: on the async void paths it takes the process with it. The catch
           inside covers the load, which is the part that talks to a server; this covers everything
           around it, where a failure is less likely and killing the app over it is worse. */
        try
        {
            await ShowOverviewCoreAsync();
        }
        catch (Exception ex)
        {
            SetStatusFromException(ex);

            // Whatever state the surface machine reached, the bar says what is actually showing.
            ApplySurface();
        }
    }

    private async Task ShowOverviewCoreAsync()
    {
        if (_serverConnection == null || _connectionString == null)
        {
            await ShowConnectionDialogAsync();
            if (_serverConnection == null || _connectionString == null)
            {
                /* The segment latched the moment it was pressed and the surface never moved, so
                   the bar has to be put back to what is actually showing. */
                ApplySurface();
                return;
            }
        }

        /* A connect that is still reading the server's facts: the control asks what the server
           supports as it is built, so it is built after them. The view comes to the front at once,
           and is filled only if the user is still on it. */
        if (!_connectRead.IsCompleted)
        {
            SelectOverview();
            SetStatus("Waiting for the connection...", autoClear: false);
            await _connectRead;

            /* Gone elsewhere, or connected again (which drops this request). */
            if (_surface != SessionSurface.Overview || !_connectRead.IsCompleted)
                return;
        }

        // The tab can have been closed during that wait, or while the dialog's connect ran.
        if (_closedForGood) return;

        if (_overviewView == null)
        {
            _overviewView = BuildOverviewView();
            OverviewHost.Content = _overviewView;
        }

        /* Held locally because a reconnect during the load below throws the field away; the
           capture prevents a null dereference in the paths below, and a superseded load's
           outcome is deliberately suppressed rather than surfaced (the fresh attempt reports
           its own). */
        var overview = _overviewView;

        /* The toolbar's QS Overview button can re-enter here while a load is in flight (the
           segment cannot re-fire, the button always can). The newer call cancels the older
           load's token, but a cancelled LoadAsync swallows the cancellation and returns
           NORMALLY — so without this counter the superseded continuation would run and wipe
           the newer load's "Loading..." off the strip while it is still true. Only the newest
           call may touch the status strip; same pattern as the copy-button generation counter. */
        var generation = ++_overviewLoadGeneration;

        SelectOverview();

        /* After the surface flip, not before: the flip clears the strip, so a "loading" message set
           ahead of it would be wiped by the very switch that made it worth saying. */
        SetStatus("Loading Query Store Overview...");

        /* The load's own token, read the moment it starts: it takes the token over before its first
           await, so this is its token — and stays its token after a later load or a detach moves
           the control on to another. The failure below can then be told from a cancel (#628). */
        var load = overview.LoadAsync();
        var run = overview.LoadToken;

        try
        {
            await load;
            if (generation == _overviewLoadGeneration && _surface == SessionSurface.Overview)
                ClearStatus();
        }
        catch (Exception ex)
        {
            /* A load now outlives the view it was started from — switching away is a hide, not a
               detach, so nothing cancels it. A SUPERSEDED load's failure is suppressed outright:
               the newer attempt cleared the badge on its first line and will report its own
               outcome, and resurfacing the older one would misreport the newer. A current load's
               outcome goes to the session's strip only while the Overview is still what the user
               is looking at; otherwise to the control's own badge, where a failed slicer refresh
               already reports itself. */
            if (generation != _overviewLoadGeneration)
            {
                // superseded: nothing to say
            }
            else if (_surface == SessionSurface.Overview)
                SetStatusFromException(ex, ct: run);
            else if (!CancellationHelper.IsCancellation(ex, run))
                overview.ShowRefreshError(ex); // a cancel is no "Last refresh failed" either (#628)
        }
    }

    private QueryStoreOverviewControl BuildOverviewView()
    {
        var supportsWaitStats = _serverMetadata?.SupportsQueryStoreWaitStats ?? false;
        var overview = new QueryStoreOverviewControl(_serverConnection!, _sessionCredentials, _serverOffset,
            supportsWaitStats: supportsWaitStats);

        overview.DrillDownRequested += async (_, args) =>
        {
            /* The drill-down means switch this session to that database, not just open a tab
               against it — going through the picker keeps DatabaseBox, _selectedDatabase and
               _connectionString in agreement, instead of writing the last two here directly and
               leaving the toolbar showing whatever database the session was on before (E1).
               TrySelectDrilledDatabase runs Database_SelectionChanged exactly as a user's own
               pick would, which is what actually sets both fields and refreshes the metadata. */
            TrySelectDrilledDatabase(args.Database);

            // Found or not, the Query Store tab opens on the drilled database either way — it
            // builds its own connection string from args.Database directly.
            await OpenQueryStoreForDatabaseAsync(args.Database, args.StartUtc, args.EndUtc);
        };

        return overview;
    }

    /// <summary>
    /// Throws the Overview away, because the session has connected somewhere else.
    /// </summary>
    /// <remarks>
    /// <para>The control asks its server what it supports once, at construction, and holds the
    /// answer for good — a wait-stats answer from the old server would be wrong about the new one
    /// for the rest of the session, invisibly. Rebuilding also matches what the toolbar button
    /// always did, which was a fresh control per click.</para>
    ///
    /// <para>Only reconnecting invalidates it. Changing the database picker does not: the Overview
    /// is master-scoped and looks at every database on the server, so the session's current
    /// database says nothing about it. A reconnect to the SAME server does invalidate,
    /// deliberately — reconnect is this app's hard-refresh gesture.</para>
    /// </remarks>
    private void InvalidateOverviewView()
    {
        _overviewView = null;
        OverviewHost.Content = null;

        /* Nothing to show and nothing to rebuild from yet, so the user cannot be left staring at a
           view that is no longer there. */
        if (_surface == SessionSurface.Overview)
            SelectEditor();
    }
}
