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
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.TextMate;
using Microsoft.Data.SqlClient;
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
    private bool HasQueryStoreTab()
    {
        return DocumentTabs.Any(t => t.Content is QueryStoreGridControl);
    }

    public void TriggerQueryStore() => QueryStore_Click(null, new RoutedEventArgs());

    /// <summary>How the session asks whether Query Store is on. A seam for tests.</summary>
    internal Func<string, Task<(bool Enabled, string? State, bool ReadOnlyReplica)>> QueryStoreEnabledFetcher { get; set; }
        = connectionString => QueryStoreService.CheckEnabledAsync(connectionString);

    /// <summary>How the session asks whether Query Store captures wait stats. A seam for tests.</summary>
    internal Func<string, Task<bool>> WaitStatsCaptureFetcher { get; set; }
        = connectionString => QueryStoreService.IsWaitStatsCaptureEnabledAsync(connectionString);

    /// <summary>
    /// Creates a sub-tab with a standard header (label + optional extra buttons + close button).
    /// Returns the TabItem. The close button closes the document: it gives up what the content
    /// holds (see <see cref="ReleaseDocument"/>) and takes the tab out of the strip.
    /// </summary>
    private TabItem CreateSubTab(string label, Control content, params Button[] extraButtons)
    {
        var headerText = new TextBlock
        {
            Text = label,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            FontSize = 12
        };

        var closeBtn = new Button
        {
            Content = "\u2715",
            MinWidth = 22, MinHeight = 22, Width = 22, Height = 22,
            Padding = new Avalonia.Thickness(0),
            FontSize = 11,
            Margin = new Avalonia.Thickness(2, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Avalonia.Thickness(0),
            Foreground = ForegroundToken,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var header = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Background = Brushes.Transparent
        };
        header.Children.Add(headerText);
        foreach (var btn in extraButtons)
            header.Children.Add(btn);
        header.Children.Add(closeBtn);

        var tab = new TabItem { Header = header, Content = content };
        closeBtn.Tag = tab;
        AutomationProperties.SetName(closeBtn, "Close tab");
        closeBtn.Click += (s, _) =>
        {
            if (s is Button btn && btn.Tag is TabItem t)
                CloseDocument(t);
        };

        return tab;
    }

    /// <summary>Gets the header TextBlock from a sub-tab created via CreateSubTab.</summary>
    private static TextBlock? GetSubTabHeaderText(TabItem tab)
    {
        if (tab.Header is StackPanel sp && sp.Children.Count > 0 && sp.Children[0] is TextBlock tb)
            return tb;
        return null;
    }

    /// <summary>
    /// The toolbar's way in to the Overview. It is a view rather than a document now, so this and
    /// the view bar's Overview segment are the same gesture and share one implementation — two
    /// entry points that could disagree about what "open the Overview" means is exactly the bug
    /// nobody finds.
    /// </summary>
    private async void QueryStoreOverview_Click(object? sender, RoutedEventArgs e)
    {
        await ShowOverviewAsync();
    }

    /// <summary>Internal so a test can open it, with its own answer to the Query Store check.</summary>
    internal async Task OpenQueryStoreForDatabaseAsync(string database, DateTime? initialStartUtc = null, DateTime? initialEndUtc = null)
    {
        var taken = TakeConnection();
        var connStr = TryBuildConnectionString(taken.Server, database, taken.Credentials);
        if (connStr == null) return;

        // Check if Query Store is enabled
        SetStatus($"Checking Query Store on {database}...");
        try
        {
            var (enabled, state, readOnlyReplica) = await QueryStoreEnabledFetcher(connStr);
            if (!enabled)
            {
                SetErrorStatus(Helpers.QueryStoreRefusalText.For(database, state, readOnlyReplica)
                    + (readOnlyReplica ? "; enable it on the primary" : ""));
                return;
            }
        }
        catch (Exception ex)
        {
            SetStatusFromException(ex);
            return;
        }

        ClearStatus();

        // Check if wait stats are supported
        var facts = await FactsOfAsync(taken);
        var supportsWaitStats = facts?.SupportsQueryStoreWaitStats ?? false;
        if (supportsWaitStats)
        {
            try
            {
                supportsWaitStats = await WaitStatsCaptureFetcher(connStr);
            }
            catch { supportsWaitStats = false; }
        }

        // The tab can have been closed while the server was asked.
        if (_closedForGood) return;

        var grid = NewQueryStoreGrid(taken, facts, database, supportsWaitStats);
        if (initialStartUtc.HasValue && initialEndUtc.HasValue)
            grid.SetInitialTimeRange(initialStartUtc.Value, initialEndUtc.Value);

        AddQueryStoreDocument(grid, database);
    }

    /// <summary>
    /// Builds a Query Store grid on the connection the session is on now, which is what gives it
    /// that connection's offset holder to keep (E5). Said once because the toolbar's Query Store
    /// button and the Overview's drill-down both build one, and a second copy of this line is a
    /// second place to forget the holder. Internal so a test can build one without the server
    /// check that comes before it in both callers.
    /// </summary>
    internal QueryStoreGridControl NewQueryStoreGrid(string database, List<string> databases, bool supportsWaitStats) =>
        NewQueryStoreGrid(TakeConnection() with { Databases = databases }, _serverMetadata, database, supportsWaitStats);

    private static QueryStoreGridControl NewQueryStoreGrid(
        TakenConnection taken, ServerMetadata? facts, string database, bool supportsWaitStats) =>
        new(taken.Server, taken.Credentials, taken.Offset, database, taken.Databases, supportsWaitStats)
        {
            ServerFacts = facts?.Clone()
        };

    /// <summary>
    /// The connection a Query Store tab was asked on. Taken before the first await, because the
    /// toolbar stays live while the server is asked: a pick or a reconnect must not move the tab to
    /// a database that was not checked.
    /// </summary>
    private sealed record TakenConnection(
        ServerConnection Server, ICredentialService Credentials, ServerUtcOffset Offset,
        List<string> Databases, Task<ServerMetadata?> Read);

    private TakenConnection TakeConnection() => new(
        _serverConnection!, _sessionCredentials, _serverOffset,
        DatabaseBox.Items.OfType<string>().ToList(), _connectRead);

    /// <summary>
    /// The server facts of <paramref name="taken"/>, once its connect has read them: the session's
    /// own while it is still on that connection, else the ones that connect read. A wait is said on
    /// the status line, as the Overview says it.
    /// </summary>
    private async Task<ServerMetadata?> FactsOfAsync(TakenConnection taken)
    {
        if (!taken.Read.IsCompleted)
        {
            SetStatus("Waiting for the connection...", autoClear: false);
            await taken.Read;
            ClearStatus();
        }

        var read = await taken.Read;
        return ReferenceEquals(taken.Offset, _serverOffset) ? _serverMetadata : read;
    }

    /// <summary>
    /// Puts a Query Store grid into the strip as a document and shows it.
    ///
    /// <para>Said once because the toolbar's Query Store button and the Overview's drill-down both
    /// open one, and the two used to carry the same ten lines. Internal so a test can hand it a grid
    /// it built itself: the paths above fetch from a server before they get this far.</para>
    /// </summary>
    internal void AddQueryStoreDocument(QueryStoreGridControl grid, string database)
    {
        grid.PlansSelected += OnQueryStorePlansSelected;

        var tab = CreateSubTab($"Query Store for {database}", grid);
        // Update tab header when database is changed via the grid's picker
        grid.DatabaseChanged += (_, db) =>
        {
            if (GetSubTabHeaderText(tab) is TextBlock tb)
                tb.Text = $"Query Store for {db}";
        };

        AddDocument(tab);
        SelectDocument(tab);
    }

    private async void QueryStore_Click(object? sender, RoutedEventArgs e)
    {
        /* If a QS tab already exists, always show connection dialog for a fresh tab. Cancel means
           no tab: the session still holds its old connection after a cancel, so checking only
           for a connection opened another Query Store tab on it every time the dialog was
           cancelled. */
        if (HasQueryStoreTab() || _connectionString == null || _selectedDatabase == null)
        {
            if (!await ShowConnectionDialogAsync())
                return;
            if (_connectionString == null || _selectedDatabase == null)
                return;
        }

        // What is checked is what the tab opens on, whatever the toolbar says by then.
        var database = _selectedDatabase;
        var connectionString = _connectionString;
        var taken = TakeConnection();

        // Check if Query Store is enabled
        SetStatus("Checking Query Store...");
        try
        {
            var (enabled, state, readOnlyReplica) = await QueryStoreEnabledFetcher(connectionString);
            if (!enabled)
            {
                SetErrorStatus(Helpers.QueryStoreRefusalText.For(null, state, readOnlyReplica)
                    + (readOnlyReplica ? "; enable it on the primary" : ""));
                return;
            }
        }
        catch (Exception ex)
        {
            /* Was cut to 80 characters here before being handed to a status bar that already does
               TextTrimming="CharacterEllipsis". The trimming is the bar's job and it does it against
               the actual available width; doing it again in code just threw away text the control
               would have kept, and with it the tooltip that now carries the full message. Same
               family as #448. */
            SetStatusFromException(ex);
            return;
        }

        ClearStatus();

        // Check if wait stats are supported (SQL 2017+ / Azure) and capture is enabled
        var facts = await FactsOfAsync(taken);
        var supportsWaitStats = facts?.SupportsQueryStoreWaitStats ?? false;
        if (supportsWaitStats)
        {
            try
            {
                supportsWaitStats = await WaitStatsCaptureFetcher(connectionString);
            }
            catch
            {
                supportsWaitStats = false;
            }
        }

        // The tab can have been closed while the server was asked.
        if (_closedForGood) return;

        // The grid reads the login as it is built.
        if (TryBuildConnectionString(taken.Server, database, taken.Credentials) == null) return;

        var grid = NewQueryStoreGrid(taken, facts, database, supportsWaitStats);

        AddQueryStoreDocument(grid, database);
    }

    /// <summary>
    /// Opens a plan tab for each plan picked out of the Query Store grid.
    ///
    /// <para>Internal so a test can hand it plans it already has. The grid is what fetches them from
    /// a server; nothing below this line needs one, which is what makes the Query Store side of
    /// #447 testable without a live instance.</para>
    /// </summary>
    internal void OnQueryStorePlansSelected(object? sender, List<QueryStorePlan> plans)
    {
        /* The grid has its own database picker, independent of the toolbar's (E1) — remembered
           here, off the sender, so Get Actual Plan can later run a plan from this batch back
           against the database it actually came from rather than whatever the toolbar shows. */
        var grid = sender as QueryStoreGridControl;
        var sourceDatabase = grid?.Database;
        var origin = grid?.Origin;

        int loaded = 0;
        var failures = new List<string>();
        foreach (var qsPlan in plans)
        {
            var tabLabel = $"QS {qsPlan.QueryId} / {qsPlan.PlanId}";
            if (AddPlanTab(qsPlan.PlanXml, qsPlan.QueryText, estimated: true, labelOverride: tabLabel,
                    sourceDatabase: sourceDatabase, origin, out var failure))
                loaded++;
            else if (failure != null)
                failures.Add(failure);
        }

        /* The one status that matters comes after the loop: every successful AddPlanTab selects
           its new tab, and selecting a sub-tab clears the strip — so a failure reported mid-batch
           is wiped by the very next success. Only a message written after the last tab survives. */
        if (failures.Count == 0)
            SetStatus($"{plans.Count} Query Store plans loaded");
        else if (plans.Count == 1)
            SetErrorStatus(failures[0]);
        else
            SetErrorStatus($"Loaded {loaded} of {plans.Count} Query Store plans. {string.Join(" ", failures)}");

        /* No manual button enables here: every successful AddPlanTab above selected its tab,
           whose SelectionChanged already ran UpdatePlanTabButtonState — and when EVERY plan in
           the batch failed, nothing was added or selected and the buttons must stay disabled.
           An unconditional enable at this spot lit Advice with no document at all. */
    }

    /// <summary>
    /// Adds a Query Store History control as a sub-tab in this session.
    /// Supports long-press to detach into a free-floating window.
    /// </summary>
    public void AddHistorySubTab(string label, QueryStoreHistoryControl control)
    {
        // Wire up plan load from context menu (unsubscribe first to prevent leaks on re-dock)
        control.PlanLoadRequested -= OnHistoryPlanLoadRequested;
        control.PlanLoadRequested += OnHistoryPlanLoadRequested;

        var detachBtn = new Button
        {
            Content = "↗",
            MinWidth = 22, MinHeight = 22, Width = 22, Height = 22,
            Padding = new Avalonia.Thickness(0),
            FontSize = 11,
            Margin = new Avalonia.Thickness(4, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Avalonia.Thickness(0),
            Foreground = MutedToken,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        Avalonia.Automation.AutomationProperties.SetName(detachBtn, "Open in a window");
        Avalonia.Controls.ToolTip.SetTip(detachBtn, "Detach to Window");

        var tab = CreateSubTab(label, control, detachBtn);

        detachBtn.Tag = tab;
        detachBtn.Click += (s, _) =>
        {
            if (s is Button btn && btn.Tag is TabItem t)
                DetachHistorySubTabToWindow(t);
        };

        AddDocument(tab);
        SelectDocument(tab);
    }

    /// <summary>
    /// Opens a plan picked in a History control. The History control was built with the Query
    /// Store grid's own database, which the grid's picker can move away from the toolbar's, so
    /// the plan is opened against that database, the same way a plan picked in the grid is
    /// (<see cref="OnQueryStorePlansSelected"/>). Internal so a test can raise it.
    /// </summary>
    internal void OnHistoryPlanLoadRequested(object? sender, HistoryPlanLoadEventArgs e)
    {
        var plan = e.Plan;
        var tabLabel = $"QS {plan.QueryId} / {plan.PlanId}";
        var history = sender as QueryStoreHistoryControl;
        AddPlanTab(plan.PlanXml, plan.QueryText, estimated: true, labelOverride: tabLabel,
            sourceDatabase: history?.Database, history?.Origin, out _);
    }

    /// <summary>
    /// Raised when the session is closed for good (<see cref="ReleaseOnClose"/>), not when it moves
    /// to a window or back. A History window it popped out subscribes while that window is open.
    /// </summary>
    private event Action? ClosedForGood;

    /// <summary>
    /// Detaches a history sub-tab into a standalone free-floating window.
    /// Close = destroy. A Re-dock button allows explicit return to sub-tabs.
    /// </summary>
    internal Window? DetachHistorySubTabToWindow(TabItem tab)
    {
        var content = tab.Content as QueryStoreHistoryControl;
        if (content == null) return null;

        var tabLabel = GetSubTabHeaderText(tab)?.Text ?? "History";

        // Remove from sub-tabs
        RemoveDocument(tab);
        tab.Content = null;

        var mainWindow = Avalonia.Controls.TopLevel.GetTopLevel(this) as Window;

        content.ShowCloseButton(false);

        /* The window's title is the control's own heading, with the full hash. The tab header's
           label is shortened to fit a tab strip and cut the hash in a title bar; it is kept for
           the redock below, where it is a tab header again. */
        var window = DetachedWindowHelper.ShowDetached(
            content,
            title: content.HeadingText,
            icon: mainWindow?.Icon,
            backgroundBrush: (Avalonia.Media.IBrush?)this.FindResource("BackgroundBrush"),
            onRedock: c =>
            {
                /* Shutdown is decided at REDOCK time through the logical tree. The visual
                   answer captured at detach goes stale, is a plain Window for a detached
                   session, and is null for an unrealized background tab - and a redock during
                   shutdown rebuilds a sub-tab inside a session that is being torn down. Null
                   here (a detached session) means no MainWindow shutdown applies; proceed. */
                if (this.FindLogicalAncestorOfType<MainWindow>() is { IsShuttingDown: true })
                    return;
                AddHistorySubTab(tabLabel, (QueryStoreHistoryControl)c);
            },
            onClosing: c =>
            {
                if (c is QueryStoreHistoryControl hc)
                    hc.CancelFetch();
            });

        // Outside the session, so the window has to pass F5 on.
        window.KeyDown += content.OnWindowKeyDown;

        /* With the session gone there is nothing to dock back into, and a plan opened from the
           window would land in a tab nobody can see. The window itself stays. */
        void OnSessionClosed()
        {
            DetachedWindowHelper.RemoveRedock(window);
            content.PlanLoadRequested -= OnHistoryPlanLoadRequested;
            content.DisablePlanLoad();
        }

        ClosedForGood += OnSessionClosed;
        // Closed covers Re-dock as well as the window's own close button.
        window.Closed += (_, _) => ClosedForGood -= OnSessionClosed;

        return window;
    }
}
