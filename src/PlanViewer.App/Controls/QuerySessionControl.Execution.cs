using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.TextMate;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using TextMateSharp.Grammars;

namespace PlanViewer.App.Controls;

public partial class QuerySessionControl : UserControl
{
    private async void Execute_Click(object? sender, RoutedEventArgs e)
    {
        await CaptureAndShowPlan(estimated: false);
    }

    private async void ExecuteEstimated_Click(object? sender, RoutedEventArgs e)
    {
        await CaptureAndShowPlan(estimated: true);
    }

    /// <summary>
    /// Starts a run: cancels the one before it, and hands back the source the new one runs on.
    /// </summary>
    /// <remarks>
    /// Cancelled, never disposed. The loading tab a run opens keeps a Cancel button and an Escape
    /// handler that close over this source, and they outlive the run — a failed capture leaves its
    /// tab on screen. Cancel on a disposed source throws, so a later run disposing this one would
    /// turn that tab's Escape into an exception. Same rule as
    /// <see cref="FetchDatabaseMetadataAsync"/> and the Overview's refresh.
    /// </remarks>
    private CancellationTokenSource BeginRun()
    {
        _executionCts?.Cancel();
        var run = new CancellationTokenSource();
        _executionCts = run;
        return run;
    }

    /// <summary>
    /// Whether an Escape pressed right now is about the session's current run: the editor is what
    /// is showing, which is where the run was started from, or the document showing is the tab
    /// that owns it. Escape anywhere else belongs to whatever is there.
    /// </summary>
    private bool EscapeBelongsToCurrentRun() =>
        _surface == SessionSurface.Editor
        || (SelectedDocument is { } document
            && _tabRuns.TryGetValue(document, out var run)
            && ReferenceEquals(run, _executionCts));

    private async Task CaptureAndShowPlan(bool estimated, string? queryTextOverride = null)
    {
        if (_serverConnection == null || _selectedDatabase == null)
        {
            SetErrorStatus("Connect to a server first");
            return;
        }

        // Always rebuild connection string from current database selection
        // to guarantee the picker state is reflected at execution time
        var connectionString = TryBuildConnectionString(_serverConnection, _selectedDatabase);
        if (connectionString == null) return;
        _connectionString = connectionString;

        // Taken now: the run belongs to this connection even if the session moves before it ends.
        var origin = CurrentOrigin(_selectedDatabase)!;

        var queryText = queryTextOverride?.Trim()
                        ?? GetSelectedTextOrNull()?.Trim()
                        ?? QueryEditor.Text?.Trim();
        if (string.IsNullOrEmpty(queryText))
        {
            SetErrorStatus("Enter a query");
            return;
        }

        var runCts = BeginRun();
        var ct = runCts.Token;

        var planType = estimated ? "Estimated" : "Actual";
        using var runShown = ShowRunInEditor(runCts, $"Capturing {planType.ToLower()} plan...");

        // Create loading tab with cancel button
        var progress = new Helpers.CaptureProgressPanel(this, $"Capturing {planType.ToLower()} plan...", runCts);

        // Add loading tab and switch to it
        _planCounter++;
        var tabLabel = estimated ? $"Est Plan {_planCounter}" : $"Plan {_planCounter}";
        var loadingTab = NewPlanTab(tabLabel, progress.Root);
        _tabRuns.AddOrUpdate(loadingTab, runCts);

        AddDocument(loadingTab);
        SelectDocument(loadingTab);
        // The panel is not in the tree until layout runs, and Focus does nothing before that.
        UpdateLayout();
        progress.Root.Focus();

        try
        {
            var sw = Stopwatch.StartNew();

            var (planXml, failure) = await CaptureOrFailureAsync(connectionString, origin.Database!, queryText,
                planXml: null, estimated, IsAzureSqlDatabase(origin), ct);

            sw.Stop();

            /* The result can arrive after the run was cancelled: the tab was closed, or the next
               query superseded this one, while the answer was already on its way back. Showing it
               would put a plan viewer into a tab that is no longer in the strip, and it would stay
               registered with the MCP session manager with nothing left to close it. */
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(planXml))
            {
                EndInPanel(progress, () => progress.ShowOutcome($"No plan returned ({sw.Elapsed.TotalSeconds:F1}s)."
                    + (_openTransactionRuns.Remove(ct) ? " " + ActualPlanExecutor.OpenTransactionRollsBack : "")));
                return;
            }

            // Replace loading content with the plan viewer
            var shown = ShowCapturedPlan(loadingTab, planXml, tabLabel, queryText, origin: origin, estimated: estimated);
            ReportRun(shown, planType, sw.Elapsed, failure, ct);
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, ct))
        {
            /* The user cancelled this themselves — Escape, the Cancel button, or by starting the
               next query — so the spinner tab goes, and it is not an error. An actual run may have
               changed data before it stopped, so that one also says what stays. It says it after
               the removal, because removing the selected tab empties the strip.

               The token decides, not the exception type. A cancel that lands while the query is
               running comes back from SqlClient as a SqlException ("Operation cancelled by
               user."), not an OperationCanceledException, so it used to fall through to the
               failure below and leave the cancelled run on screen as a red error (#625). */
            RemoveDocument(loadingTab);
            if (!estimated)
                ReportCancelled(runCts);
        }
        catch (Exception ex)
        {
            EndInPanel(progress, () => progress.ShowFailure(ex.Message));
        }
        finally
        {
            ForgetRun(ct);
        }
    }

    /// <summary>
    /// Puts a captured plan into the tab that has been showing the progress spinner for it.
    ///
    /// <para>Both execution paths end here — the estimated/actual capture and Run Repro — and
    /// this is the moment a plan appears in a session, so it is the moment Compare Plans has to be
    /// re-decided. That happens through the sub-tab
    /// <see cref="Helpers.TabContentWatcher"/> rather than a call added below, because the assignment
    /// on the last line is what it is watching for (#447).</para>
    ///
    /// <para>Internal so a test can drive the plan landing with XML it already has, rather than
    /// needing a SQL Server to produce some. The half of these paths that reaches out to a server
    /// is above this; everything that decides what the user ends up looking at is here.</para>
    /// </summary>
    internal PlanViewerControl ShowCapturedPlan(TabItem planTab, string planXml, string tabLabel, string queryText,
        string? sourceDatabase = null, PlanOrigin? origin = null, bool estimated = false)
    {
        var viewer = new PlanViewerControl();
        // Sub-tab of this session: the session's toolbar above it owns the connection (#U5).
        viewer.HostedInSession = true;
        ConnectViewer(viewer, sourceDatabase, origin ?? CurrentOrigin(sourceDatabase ?? _selectedDatabase));
        AttachPlanMetadata(viewer);
        viewer.OpenInEditorRequested += OnOpenInEditorRequested;
        HearPlanMenu(viewer);
        viewer.PlanSource = estimated ? "estimated" : "executed";
        viewer.CapturedAt = DateTime.Now;
        viewer.LoadPlan(planXml, tabLabel, queryText);
        var held = (planTab.Content as InputElement)?.IsKeyboardFocusWithin == true;
        planTab.Content = viewer;
        RefocusAfter(held);

        /* The content swap above changes no selection, so SelectionChanged never fires and the
           button row never hears that a plan arrived: Copy Repro and Run Repro stayed dead after
           every execute until the user clicked away and back. This call is the ONLY correct
           answer — manual IsEnabled writes at the call sites used to paper over half of it, and
           because they ran unconditionally AFTER this refresh they re-lit Advice on a view
           surface, where pressing it opened advice for a document the user was not looking at.
           On a view the refresh reads a null SelectedDocument and keeps everything disabled;
           that is the Q2 gate and nothing may write these buttons around it. */
        UpdatePlanTabButtonState();
        return viewer;
    }

    /// <summary>
    /// Resolves which database and connection string Run Repro should run
    /// <paramref name="viewer"/>'s query against: the ones its plan came from
    /// (<see cref="PlanViewerControl.Origin"/>, #819). A viewer with no origin takes its
    /// <see cref="PlanViewerControl.SourceDatabase"/> or the toolbar's database on the
    /// session's connection.
    ///
    /// <para>Internal so a test can pin the choice directly rather than by executing a query to
    /// observe which database it landed in.</para>
    /// </summary>
    internal (string? Database, string? ConnectionString) ResolveExecutionTarget(PlanViewerControl viewer)
    {
        if (viewer.Origin is { } origin)
            return (origin.Database,
                origin.Connection.GetConnectionString(origin.Credentials, origin.Database));

        if (viewer.SourceDatabase != null)
            return (viewer.SourceDatabase,
                _serverConnection?.GetConnectionString(_sessionCredentials, viewer.SourceDatabase));

        return (_selectedDatabase, _connectionString);
    }

    private async void GetActualPlan_Click(object? sender, RoutedEventArgs e)
    {
        var viewer = GetSelectedPlanViewer();
        if (viewer == null)
        {
            SetErrorStatus("Select a plan tab first");
            return;
        }

        if (viewer.Origin == null && (_connectionString == null || _selectedDatabase == null))
        {
            SetErrorStatus("Connect to a server first");
            return;
        }

        var queryText = viewer.QueryText ?? "";
        var planXml = viewer.RawXml;

        if (string.IsNullOrEmpty(queryText))
        {
            SetErrorStatus("No query text available for this plan");
            return;
        }

        string? database, connectionString;
        try
        {
            (database, connectionString) = ResolveExecutionTarget(viewer);
        }
        catch (Exception ex)
        {
            SetStatusFromException(ex);
            return;
        }

        // Taken before the dialog, so what it names is what runs.
        var origin = viewer.Origin ?? CurrentOrigin(database);
        if (origin == null || database == null || connectionString == null)
        {
            SetErrorStatus("Connect to a server first");
            return;
        }

        var (valuesProblem, valuesNote) = ActualPlanExecutor.RunValues(queryText, planXml);
        if (valuesProblem != null)
        {
            SetErrorStatus(valuesProblem);
            return;
        }

        /* Show confirmation dialog */
        var confirmed = await (ConfirmRun ?? ((title, message) =>
            ShowConfirmationDialog(title, message, Dialogs.ConfirmationDialog.RunReproButton)))(
            Dialogs.ConfirmationDialog.RunReproTitle,
            MainWindow.WithNotes(
                $"The query will execute in [{database}] on {origin.Connection.ServerName} with SET STATISTICS XML ON to capture the actual plan.",
                valuesNote, RunWarning.For(queryText)));

        if (!confirmed) return;

        var runCts = BeginRun();
        var ct = runCts.Token;
        using var runShown = ShowRunInEditor(runCts, "Capturing actual plan...");

        // Create loading tab with cancel button
        var progress = new Helpers.CaptureProgressPanel(this, "Capturing actual plan...", runCts);

        _planCounter++;
        var tabLabel = $"Plan {_planCounter}";
        var loadingTab = NewPlanTab(tabLabel, progress.Root);
        _tabRuns.AddOrUpdate(loadingTab, runCts);

        AddDocument(loadingTab);
        SelectDocument(loadingTab);
        // The panel is not in the tree until layout runs, and Focus does nothing before that.
        UpdateLayout();
        progress.Root.Focus();

        try
        {
            var sw = Stopwatch.StartNew();
            var (actualPlanXml, failure) = await CaptureOrFailureAsync(connectionString, database, queryText,
                planXml, estimated: false, IsAzureSqlDatabase(origin), ct);

            sw.Stop();

            // Same as the capture path above: a cancelled run does not put its plan on screen.
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(actualPlanXml))
            {
                EndInPanel(progress, () => progress.ShowOutcome($"No actual plan returned ({sw.Elapsed.TotalSeconds:F1}s)."
                    + (_openTransactionRuns.Remove(ct) ? " " + ActualPlanExecutor.OpenTransactionRollsBack : "")));
                return;
            }

            // Carry the origin forward, so a second Run Repro on THIS tab (the one just
            // captured) still runs where the first one did (E1, #819).
            var shown = ShowCapturedPlan(loadingTab, actualPlanXml, tabLabel, queryText, viewer.SourceDatabase, origin);
            ReportRun(shown, "Actual", sw.Elapsed, failure, ct);
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, ct))
        {
            // Same as the capture path above: the cancel was the user's own, the tab goes, and the
            // strip says what stays. See that catch for why the token decides rather than the
            // exception type.
            RemoveDocument(loadingTab);
            ReportCancelled(runCts);
        }
        catch (Exception ex)
        {
            EndInPanel(progress, () => progress.ShowFailure(ex.Message));
        }
        finally
        {
            ForgetRun(ct);
            UpdatePlanTabButtonState();
        }
    }

    /// <summary>How a run gets its plan XML from the server. A seam for tests.</summary>
    /// <param name="connected">An actual run calls it when its connection is open. Until then
    /// its cancel has nothing to say.</param>
    internal delegate Task<string?> PlanCapture(string connectionString, string database, string queryText,
        string? planXml, bool estimated, bool isAzureSqlDb, Action connected,
        CancellationToken cancellationToken);

    private PlanCapture? _capturePlan;

    internal PlanCapture CapturePlan
    {
        get => _capturePlan ??= CaptureFromServerAsync;
        set => _capturePlan = value;
    }

    private async Task<string?> CaptureFromServerAsync(string connectionString, string database,
        string queryText, string? planXml, bool estimated, bool isAzureSqlDb, Action connected,
        CancellationToken cancellationToken)
    {
        if (estimated)
            return await EstimatedPlanExecutor.GetEstimatedPlanAsync(
                connectionString, database, queryText, timeoutSeconds: 0, cancellationToken);

        return await ActualPlanExecutor.ExecuteForActualPlanAsync(
            connectionString, database, queryText, planXml, isolationLevel: null,
            isAzureSqlDb: isAzureSqlDb, timeoutSeconds: 0, cancellationToken,
            transactionLeftOpen: () => NoteOpenTransaction(cancellationToken),
            connected: connected);
    }

    /* A run that failed after plans came back still shows them, with the failure over them. One
       with no plan to show throws on, to the loading tab. */
    private async Task<(string? PlanXml, string? Failure)> CaptureOrFailureAsync(string connectionString,
        string database, string queryText, string? planXml, bool estimated, bool isAzureSqlDb,
        CancellationToken cancellationToken)
    {
        if (!estimated)
            _connectingRuns.Add(cancellationToken);
        try
        {
            return (await CapturePlan(connectionString, database, queryText, planXml, estimated,
                isAzureSqlDb, () => _connectingRuns.Remove(cancellationToken), cancellationToken), null);
        }
        catch (CaptureFailedException ex) when (ex.PlanXml != null && !cancellationToken.IsCancellationRequested)
        {
            return (ex.PlanXml, ex.Message);
        }
    }

    /* Every touch of the two sets below is on the UI thread, so neither has a lock: runs start
       there, and no await here or in ActualPlanExecutor drops the context, so the executor's
       callbacks come back to it. A ConfigureAwait(false) on either path would make them race. */

    /* The runs whose script left a transaction open, by their tokens, so that only such a run
       reports it, and a run that ends late does not take the note from a newer one. */
    private readonly HashSet<CancellationToken> _openTransactionRuns = new();

    /* The actual plan runs that have no connection yet. Such a run has changed nothing, so its
       cancel has nothing to say. */
    private readonly HashSet<CancellationToken> _connectingRuns = new();

    internal void NoteOpenTransaction(CancellationToken run) => _openTransactionRuns.Add(run);

    /// <summary>How many notes are held for runs. None is, once every run has ended.</summary>
    internal int HeldRunNotes => _openTransactionRuns.Count + _connectingRuns.Count;

    /* A run can end with nothing having taken its notes: a login that fails, a script of blank
       lines and GO, a plan that came back and could not be shown. */
    private void ForgetRun(CancellationToken run)
    {
        _openTransactionRuns.Remove(run);
        _connectingRuns.Remove(run);
    }

    /* A run that a newer one replaced can end after the newer one has reported. What the strip
       says by then stays. */
    private void ReportCancelled(CancellationTokenSource run)
    {
        if (_connectingRuns.Contains(run.Token))
            return;

        if (!ReferenceEquals(_executionCts, run) && !string.IsNullOrEmpty(StatusText.Text))
            return;

        ShowStatus(ActualPlanExecutor.CancelledRun, isError: false, ErrorStatusClearDelay);
    }

    /* What became of the user's changes goes over the plan, where it stays. The strip clears. */
    private void ReportRun(PlanViewerControl shown, string planType, TimeSpan elapsed, string? failure,
        CancellationToken run)
    {
        if (failure != null)
        {
            SetErrorStatus($"{planType} plan run failed ({elapsed.TotalSeconds:F1}s)");
            shown.ShowRunMessage(failure, isError: true);
            return;
        }

        /* The tab gives the reason and keeps the XML. */
        if (shown.LastLoadError != null)
            SetErrorStatus($"{planType} plan could not be loaded ({elapsed.TotalSeconds:F1}s)");
        else
            SetStatus($"{planType} plan captured ({elapsed.TotalSeconds:F1}s)");
        if (_openTransactionRuns.Remove(run))
            shown.ShowRunMessage(ActualPlanExecutor.OpenTransactionRollsBack, isError: false);
    }

    /// <summary>
    /// Stands in for the Run Repro confirmation, so a test can read what it says. Null in
    /// the app.
    /// </summary>
    internal Func<string, string, Task<bool>>? ConfirmRun { get; set; }

    /// <summary>
    /// Shows a modal confirmation dialog and returns true if the user confirmed.
    /// </summary>
    private Task<bool> ShowConfirmationDialog(string title, string message, string confirmCaption = "OK",
        bool destructive = false)
        => Dialogs.ConfirmationDialog.ShowAsync(GetParentWindow(), title, message, confirmCaption, destructive);

    private Window GetParentWindow()
    {
        /* GetTopLevel rather than VisualRoot because Avalonia 12 hosts a Window inside a
           TopLevelHost, so the visual root is no longer the Window and casting it to one always
           misses — silently, since VisualRoot still compiles and still returns something. */
        var parent = TopLevel.GetTopLevel(this);
        return parent as Window ?? throw new InvalidOperationException("No parent window");
    }
}
