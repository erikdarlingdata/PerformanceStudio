using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Helpers;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App;

public partial class MainWindow : Window
{
    /// <summary>The name and the tooltip of the chevron on a plan file's toolbar.</summary>
    private const string MoreCommands = "More commands";

    /// <summary>How long "Copied!" stays on Copy Repro. A test holds it for as long as it
    /// looks.</summary>
    internal Func<Task> CopiedShown { get; set; } = () => Task.Delay(1500);

    /// <summary>The row of commands in a plan tab's content, inside the scroller its overflow
    /// needs.</summary>
    internal static StackPanel? PlanToolbarRow(DockPanel content) =>
        content.Children.OfType<DockPanel>()
            .SelectMany(bar => bar.Children.OfType<ScrollViewer>())
            .Select(scroll => scroll.Content)
            .OfType<StackPanel>()
            .FirstOrDefault();

    /// <summary>
    /// Wraps a loaded plan in the toolbar a window-level plan tab shows above it.
    ///
    /// <para>Internal so a test can reproduce what Run Repro does to a file tab — build this
    /// and assign it over a tab that was holding a spinner — without executing anything (#447).</para>
    /// </summary>
    internal DockPanel CreatePlanTabContent(PlanViewerControl viewer)
    {
        var humanBtn = new Button
        {
            Content = AppIcons.MakeContent(AppIcons.HumanAdvice, "Human Advice"),
            Height = 28,
            Padding = new Avalonia.Thickness(10, 0),
            FontSize = 12,
            Margin = new Avalonia.Thickness(0, 0, 6, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Theme = (Avalonia.Styling.ControlTheme)this.FindResource("AppButton")!
        };

        var robotBtn = new Button
        {
            Content = AppIcons.MakeContent(AppIcons.RobotAdvice, "Robot Advice"),
            Height = 28,
            Padding = new Avalonia.Thickness(10, 0),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Theme = (Avalonia.Styling.ControlTheme)this.FindResource("AppButton")!
        };

        Action showHumanAdvice = () =>
        {
            if (viewer.LoadedPlan == null)
            {
                if (viewer.LastLoadError != null) ShowError(PlanViewerControl.NoAdviceText, WindowOf(viewer));
                return;
            }
            var analysis = ResultMapper.Map(viewer.LoadedPlan, "file", viewer.Metadata, viewer.QueryText);
            AdviceWindowHelper.Show(WindowOf(viewer), "Human Advice",
                TextFormatter.Format(analysis, System.Globalization.CultureInfo.CurrentCulture), analysis, viewer);
        };

        Action showRobotAdvice = () =>
        {
            if (viewer.LoadedPlan == null)
            {
                if (viewer.LastLoadError != null) ShowError(PlanViewerControl.NoAdviceText, WindowOf(viewer));
                return;
            }
            var analysis = ResultMapper.Map(viewer.LoadedPlan, "file", viewer.Metadata, viewer.QueryText);
            string json;
            try
            {
                json = AnalysisJson.Serialize(analysis, AnalysisJson.Indented);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                /* #430: the same unguarded-click-handler crash as QuerySessionControl's Robot Advice
                   button — this entry point builds the payload independently, so it needed the same
                   depth ceiling and the same guard. */
                ShowError(ex is JsonException
                    ? $"Could not build robot advice for this plan. {AnalysisJson.TooDeepMessage}"
                    : $"Could not build robot advice for this plan: {ex.Message}", WindowOf(viewer));
                return;
            }

            AdviceWindowHelper.Show(WindowOf(viewer), "Robot Advice", json);
        };

        humanBtn.Click += (_, _) => showHumanAdvice();
        robotBtn.Click += (_, _) => showRobotAdvice();

        var compareBtn = new Button
        {
            /* Named so RefreshComparePlanAvailability can find it again. This toolbar is built
               fresh for every plan tab and for every detached plan window, so there is no field
               to hold them in, and whether Compare is available is a fact about the whole
               window that changes long after the button was made. */
            Name = Helpers.ComparePlansButtonState.Name,
            Content = AppIcons.MakeContent(AppIcons.Compare, "Compare Plans"),
            Height = 28,
            Padding = new Avalonia.Thickness(10, 0),
            FontSize = 12,
            Margin = new Avalonia.Thickness(6, 0, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Theme = (Avalonia.Styling.ControlTheme)this.FindResource("AppButton")!
        };

        /* Born with the honest answer rather than enabled: this toolbar is often built by the
           very call that makes the second plan exist (LoadPlanFile assigns the tab's content
           after this returns), so the watcher's refresh may have already run for a window that
           did not yet contain this plan. */
        Helpers.ComparePlansButtonState.Apply(compareBtn, CollectAllPlanTabs().Count >= 2);

        compareBtn.Click += (_, _) => ShowCompareDialog(viewer);

        /* The same gap on both sides of this row's dividers, as between its buttons. */
        var dividerMargin = new Avalonia.Thickness(6, 3);
        var separator1 = new Border { Classes = { "separator" }, Margin = dividerMargin };

        /* The label is held separately because the click handler below swaps the button's text for
           confirmation and then swaps it back. It used to reassign Content wholesale, which with an
           icon in there would throw the icon away with the old text. */
        var copyReproLabel = new TextBlock
        {
            Text = "Copy Repro",
            VerticalAlignment = VerticalAlignment.Center
        };

        var copyReproBtn = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = AppIcons.IconLabelGap,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { AppIcons.MakeIcon(AppIcons.CopyRepro), copyReproLabel }
            },
            Height = 28,
            Padding = new Avalonia.Thickness(10, 0),
            FontSize = 12,
            Margin = new Avalonia.Thickness(0, 0, 6, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Theme = (Avalonia.Styling.ControlTheme)this.FindResource("AppButton")!
        };

        /* What the button says, said under the chevron when the button has gone into its menu
           (#954): the label is not on screen then. */
        var copyReproNote = new TextBlock { FontSize = 12 };
        var copyReproPopup = new Popup
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            Child = new Border
            {
                Padding = new Avalonia.Thickness(10, 6),
                BorderThickness = new Avalonia.Thickness(1),
                BorderBrush = (IBrush)this.FindResource("BorderBrush")!,
                Background = (IBrush)this.FindResource("BackgroundDarkBrush")!,
                Child = copyReproNote
            }
        };
        var copies = 0;

        /* The same overflow as the session's and the viewer's rows: what does not fit moves into
           the chevron menu (#944). The chevron is docked outside the scroller. */
        var chevron = new Button
        {
            Content = AppIcons.MakeIcon(AppIcons.More),
            IsVisible = false,
            Width = 28,
            Height = 28,
            Padding = new Avalonia.Thickness(0),
            Margin = new Avalonia.Thickness(4, 0, 0, 0),
            Theme = (Avalonia.Styling.ControlTheme)this.FindResource("AppButton")!
        };
        AutomationProperties.SetName(chevron, MoreCommands);
        ToolTip.SetTip(chevron, MoreCommands);
        DockPanel.SetDock(chevron, Dock.Right);

        Func<Control, System.Threading.Tasks.Task> copyRepro = async saidOn =>
        {
            if (viewer.CurrentPlan == null) return;
            var repro = ReproSource.Of(viewer);

            var reproScript = ReproScriptBuilder.BuildReproScript(
                repro.Query.Text, repro.Database.Name, repro.PlanXml,
                isolationLevel: null, source: "Performance Studio",
                isAzureSqlDb: viewer.CapturedOnAzureSqlDatabase, databaseNote: repro.Database.Note,
                textNote: repro.Query.Warnings, batchValues: repro.Query.Values);

            var said = await ClipboardHelper.TrySetTextAsync(this, reproScript)
                ? "Copied!"
                : "Clipboard busy";
            // A second copy's word is not taken down by the first one's timer.
            var copy = ++copies;
            copyReproLabel.Text = copyReproNote.Text = said;
            copyReproPopup.IsOpen = !copyReproBtn.IsVisible;
            ScreenReader.Say(saidOn, said);
            await CopiedShown();
            if (copy != copies)
                return;

            copyReproLabel.Text = "Copy Repro";
            copyReproPopup.IsOpen = false;
            // All three: a copy made another way while the word was up cut its timer short.
            ScreenReader.Restore(copyReproBtn);
            ScreenReader.Restore(chevron, MoreCommands);
            ScreenReader.Restore(viewer, PlanViewerControl.ScreenReaderName);
        };

        // In the overflow menu the button cannot be heard, so the chevron says it.
        copyReproBtn.Click += async (_, _) => await copyRepro(copyReproBtn.IsVisible ? copyReproBtn : chevron);

        // Wire up context menu events from PlanViewerControl
        viewer.HumanAdviceRequested += (_, _) => showHumanAdvice();
        viewer.RobotAdviceRequested += (_, _) => showRobotAdvice();
        // The plan's own menu closes as it is used, and the keyboard goes back to the plan.
        viewer.CopyReproRequested += async (_, _) => await copyRepro(viewer);
        viewer.OpenInEditorRequested += (_, queryText) =>
        {
            _queryCounter++;
            var session = new QuerySessionControl(_credentialService, _connectionStore);
            session.QueryEditor.Text = queryText;
            var tab = CreateTab($"Query {_queryCounter}", session);
            MainTabControl.Items.Add(tab);
            MainTabControl.SelectedItem = tab;
            UpdateEmptyOverlay();
            // The plan can be in a window of its own.
            SurfaceWindow();
        };

        var getActualPlanBtn = new Button
        {
            Content = AppIcons.MakeContent(AppIcons.RunRepro, "Run Repro"),
            Height = 28,
            Padding = new Avalonia.Thickness(10, 0),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Theme = (Avalonia.Styling.ControlTheme)this.FindResource("AppButton")!
        };

        getActualPlanBtn.Click += async (_, _) =>
        {
            if (viewer.CurrentPlan == null) return;
            await GetActualPlanFromFile(viewer);
        };

        /* A plan whose query text is not whole is not run (#1043). The tab can load a newer copy of its file. */
        ParsedPlan? readPlan = null;
        void ShowWhetherReproRuns()
        {
            if (ReferenceEquals(viewer.CurrentPlan, readPlan)) return;
            readPlan = viewer.CurrentPlan;
            if (readPlan == null) return;

            /* The values are checked here only when they are already read. A tab with a text of its own
               gets that check at the click, because it reads the whole plan again. */
            var query = viewer.RunText ?? PlanQueryText.For(viewer.QueryText, readPlan);
            var problem = query.Problem
                ?? (query.Values == null ? null : ActualPlanExecutor.RunValues(query.Text, null, query.Values).Problem);
            getActualPlanBtn.IsEnabled = problem == null;
            ToolTip.SetTip(getActualPlanBtn, problem);
        }
        ToolTip.SetShowOnDisabled(getActualPlanBtn, true);
        viewer.PlanShown += ShowWhetherReproRuns;
        ShowWhetherReproRuns();

        var separator2 = new Border { Classes = { "separator" }, Margin = dividerMargin };

        var queryStoreBtn = new Button
        {
            Content = AppIcons.MakeContent(AppIcons.QueryStore, "Query Store"),
            Height = 28,
            Padding = new Avalonia.Thickness(10, 0),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Theme = (Avalonia.Styling.ControlTheme)this.FindResource("AppButton")!
        };
        ToolTip.SetTip(queryStoreBtn, "Open a Query Store session");
        queryStoreBtn.Click += async (_, _) => await OpenQueryStoreForPlanAsync(viewer);

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { humanBtn, robotBtn, compareBtn, separator1, copyReproBtn, getActualPlanBtn, separator2, queryStoreBtn }
        };

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = toolbar
        };

        copyReproPopup.PlacementTarget = chevron;
        var bar = new DockPanel
        {
            Margin = new Avalonia.Thickness(8, 6),
            // The popup takes no room, and the scroller has to stay last to fill the row.
            Children = { copyReproPopup, chevron, scroll }
        };

        // In the order they leave the row: the end of it first.
        ToolbarOverflow.Attach(scroll, chevron, new MenuFlyout(),
        [
            new(queryStoreBtn, AppIcons.QueryStore, "Query Store", separator2),
            new(getActualPlanBtn, AppIcons.RunRepro, "Run Repro"),
            new(copyReproBtn, AppIcons.CopyRepro, "Copy Repro", separator1),
            new(compareBtn, AppIcons.Compare, "Compare Plans"),
            new(robotBtn, AppIcons.RobotAdvice, "Robot Advice"),
            new(humanBtn, AppIcons.HumanAdvice, "Human Advice")
        ]);

        var panel = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        panel.Children.Add(viewer);

        return panel;
    }

    /// <summary>
    /// Sees the query tab Query Store makes for a plan before it connects. A test uses it to
    /// replace the tab's fetchers, so that no server is needed.
    /// </summary>
    internal Action<QuerySessionControl>? PlanQueryStoreSessionCreated { get; set; }

    /// <summary>
    /// Opens Query Store from a plan tab: asks for the connection first, and adds the query tab
    /// that holds it only when there is one, so that Cancel leaves nothing behind.
    /// </summary>
    private async Task OpenQueryStoreForPlanAsync(PlanViewerControl viewer)
    {
        // The dialog and the new tab are in this window, and the plan can be in one of its own.
        SurfaceWindow();

        // The plan's own database is the default, as it is for Run Repro.
        var planDatabase = ReproSource.Of(viewer).Database.Name;
        var dialog = new Dialogs.ConnectionDialog(
            viewer.PlanCredentials ?? _credentialService, _connectionStore, planDatabase,
            currentConnection: viewer.PlanConnection);
        var result = await dialog.ShowDialog<bool?>(this);
        if (result != true || dialog.ResultConnection == null)
            return;

        _queryCounter++;
        var session = new QuerySessionControl(_credentialService, _connectionStore);
        PlanQueryStoreSessionCreated?.Invoke(session);
        var tab = CreateTab($"Query {_queryCounter}", session);
        MainTabControl.Items.Add(tab);
        MainTabControl.SelectedItem = tab;
        UpdateEmptyOverlay();

        // A login that cannot be read leaves the tab with the reason on its status line.
        if (await session.UseConnectionAsync(dialog.ResultConnection, dialog.ResultDatabase,
                dialog.ResultDatabases, dialog.ResultCredentials))
            session.TriggerQueryStore();
    }

    /// <summary>The window that holds a plan: this one, or the plan's own when it is detached.</summary>
    private Window WindowOf(PlanViewerControl viewer) => viewer.FindLogicalAncestorOfType<Window>() ?? this;

    /// <param name="from">The plan of the tab Compare Plans was opened from, picked as Plan A.</param>
    internal void ShowCompareDialog(PlanViewerControl? from = null)
    {
        var planTabs = Helpers.PlanPickerLabels.Distinguish(CollectAllPlanTabs());
        if (planTabs.Count < 2)
        {
            /* Belt and braces: every Compare button in the window is disabled while this is
               true (see RefreshComparePlanAvailability), so no click can reach here. It used to
               be the only thing standing between a click and a dialog, which is exactly how the
               button came to answer a click with nothing at all. */
            return;
        }

        // Compare can come from a plan in a window of its own.
        SurfaceWindow();

        var items = planTabs.Select(t => t.label).ToList();
        var first = Math.Max(0, planTabs.FindIndex(t => t.viewer == from));

        var comboA = new ComboBox
        {
            ItemsSource = items,
            SelectedIndex = first,
            Height = 28,
            FontSize = 12
        };

        var comboB = new ComboBox
        {
            ItemsSource = items,
            SelectedIndex = first == 0 ? 1 : 0,
            Height = 28,
            FontSize = 12
        };

        var compareBtn = new Button
        {
            Content = "Compare Plans",
            Height = 32,
            Padding = new Avalonia.Thickness(16, 0),
            FontSize = 12,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Theme = (Avalonia.Styling.ControlTheme)this.FindResource("AppPrimaryButton")!
        };

        var cancelBtn = new Button
        {
            Content = "Cancel",
            Height = 32,
            Padding = new Avalonia.Thickness(16, 0),
            FontSize = 12,
            Margin = new Avalonia.Thickness(8, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Theme = (Avalonia.Styling.ControlTheme)this.FindResource("AppButton")!
        };

        void UpdateCompareEnabled()
        {
            compareBtn.IsEnabled = comboA.SelectedIndex >= 0 && comboB.SelectedIndex >= 0
                && comboA.SelectedIndex != comboB.SelectedIndex;
        }

        comboA.SelectionChanged += (_, _) => UpdateCompareEnabled();
        comboB.SelectionChanged += (_, _) => UpdateCompareEnabled();
        UpdateCompareEnabled();

        var rowA = Dialogs.PlanPickerRow.Create("Plan A:", comboA);
        rowA.Margin = new Avalonia.Thickness(0, 0, 0, 8);
        var rowB = Dialogs.PlanPickerRow.Create("Plan B:", comboB);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Avalonia.Thickness(0, 16, 0, 0),
            Children = { compareBtn, cancelBtn }
        };

        var content = new StackPanel
        {
            Margin = new Avalonia.Thickness(20),
            Children =
            {
                rowA,
                rowB,
                buttonPanel
            }
        };

        var dialog = new Window
        {
            Title = "Compare Plans",
            Width = 520,
            MinWidth = 420,
            Icon = this.Icon,
            Background = (IBrush)this.FindResource("BackgroundBrush")!,
            Foreground = (IBrush)this.FindResource("ForegroundBrush")!,
            Content = content,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        Dialogs.DialogHeight.FitContent(dialog);

        compareBtn.Click += (_, _) =>
        {
            var idxA = comboA.SelectedIndex;
            var idxB = comboB.SelectedIndex;
            if (idxA < 0 || idxB < 0 || idxA == idxB) return;

            var (labelA, viewerA) = planTabs[idxA];
            var (labelB, viewerB) = planTabs[idxB];

            var analysisA = ResultMapper.Map(viewerA.CurrentPlan!, "file", viewerA.Metadata, viewerA.QueryText);
            var analysisB = ResultMapper.Map(viewerB.CurrentPlan!, "file", viewerB.Metadata, viewerB.QueryText);

            dialog.Close();
            Dialogs.ComparisonWindow.Show(this, analysisA, analysisB, labelA, labelB);
        };

        cancelBtn.Click += (_, _) => dialog.Close();
        compareBtn.IsDefault = true;
        cancelBtn.IsCancel = true;

        dialog.ShowDialog(this);
    }

    /// <summary>
    /// What the Run Repro confirmation says the query will run against: always the database,
    /// the plan's own when that is a different one, and that the plan's own is a guess or not known.
    /// </summary>
    internal static string GetActualPlanTarget(string server, string? database, PlanDatabaseChoice planDatabase)
    {
        var target = string.IsNullOrEmpty(database) ? server : $"{server}, database [{database}]";
        if (!planDatabase.IsKnown)
        {
            const string unknown = "The plan does not say which database it ran in.";
            return planDatabase.Name == null
                ? $"{target}\n\n{unknown}"
                : $"{target}\n\n{unknown} [{planDatabase.Name}] is a guess from the tables in the plan.";
        }

        return string.IsNullOrEmpty(database) || planDatabase.Name!.Equals(database, StringComparison.OrdinalIgnoreCase)
            ? target
            : $"{target}\n\nThe plan came from database [{planDatabase.Name}].";
    }

    /// <summary>
    /// What Copy Repro and Run Repro take from a plan tab, all read at the click: the tab can load a
    /// newer copy of its file while a dialog or the server is waited for (#1044).
    /// </summary>
    internal sealed record ReproSource(PlanQueryText Query, string? PlanXml, PlanDatabaseChoice Database)
    {
        internal static ReproSource Of(PlanViewerControl viewer)
        {
            var query = viewer.RunText ?? PlanQueryText.For(viewer.QueryText, viewer.CurrentPlan);
            var planXml = viewer.RawXml;
            return new ReproSource(query, planXml, PlanDatabase.Choose(viewer.CapturedDatabase, planXml, query.Text));
        }
    }

    /// <summary>A confirmation's text with what the user should know about the query and its values.</summary>
    internal static string WithNotes(string text, params string?[] notes) =>
        string.Join("\n\n", notes.Where(note => note != null).Prepend(text));

    /// <summary>
    /// The check of both Run Repro buttons, before they ask: why the query must not run, or what the
    /// question has to say about the query and its values.
    /// </summary>
    internal static (string? Problem, string? Note) CheckRepro(PlanQueryText query, string? planXml)
    {
        if (query.Problem != null)
            return (query.Problem, null);

        var (problem, note) = ActualPlanExecutor.RunValues(query.Text, planXml, query.Values);
        if (problem != null)
            return (problem, null);

        var notes = string.Join("\n\n", new[] { query.Note, note }.Where(n => n != null));
        return (null, notes.Length == 0 ? null : notes);
    }

    /// <summary>What Run Repro asks before it runs the query of a plan file.</summary>
    internal static string GetActualPlanConfirmation(string target, string queryText) =>
        $"This will execute the query stored in this plan file against:\n\n{target}\n\n" +
        "The query text comes from the plan file, not from you. Review it first if the file did not originate on this machine.\n\n" +
        $"It runs with SET STATISTICS XML ON. {RunWarning.For(queryText)}";

    /// <summary>
    /// The box a plan file tab shows before it runs the query. Internal so a test can open it
    /// without a connection dialog in front.
    /// </summary>
    internal Task<bool> AskBeforeRunRepro(string target, string queryText) =>
        Dialogs.ConfirmationDialog.ShowAsync(
            this,
            Dialogs.ConfirmationDialog.RunReproTitle,
            GetActualPlanConfirmation(target, queryText),
            Dialogs.ConfirmationDialog.RunReproButton);

    /// <summary>
    /// Prompts for a connection, then executes the query from the plan to get an actual plan.
    /// </summary>
    private async Task GetActualPlanFromFile(PlanViewerControl viewer)
    {
        // The dialogs and the new tab are in this window, and the plan can be in one of its own.
        SurfaceWindow();

        var repro = ReproSource.Of(viewer);
        if (string.IsNullOrEmpty(repro.Query.Text))
        {
            ShowError("No query text available in this plan.");
            return;
        }

        var (problem, note) = CheckRepro(repro.Query, repro.PlanXml);
        if (problem != null)
        {
            ShowError(problem);
            return;
        }

        // Show connection dialog
        /* The plan's own database is the dialog's default (#810). The dialog always returns a
           database, so a fallback after it closed never applied and the query ran in master. */
        var dialog = new Dialogs.ConnectionDialog(
            viewer.PlanCredentials ?? _credentialService, _connectionStore, repro.Database.Name,
            currentConnection: viewer.PlanConnection);
        var result = await dialog.ShowDialog<bool?>(this);
        if (result != true || dialog.ResultConnection == null)
            return;

        var database = dialog.ResultDatabase;

        /* Confirm before running it. The query session asks first; this path did
           not, and it is the riskier of the two: the SQL comes out of a .sqlplan
           the user opened rather than something they typed, and plan files get
           emailed around. Name the target so "which server was that?" is answered
           before the query runs, not after. */
        var target = WithNotes(GetActualPlanTarget(dialog.ResultConnection.ServerName, database, repro.Database), note);

        if (!await AskBeforeRunRepro(target, repro.Query.Text)) return;

        string connectionString;
        try
        {
            connectionString = dialog.ResultConnection.GetConnectionString(dialog.ResultCredentials, database);
        }
        catch (Exception ex)
        {
            // The login cannot be read. This runs in an event handler, so nothing above catches.
            ShowError(ex.Message);
            return;
        }

        await RunReproAsync(repro.Query, repro.PlanXml, dialog.ResultConnection, dialog.ResultCredentials,
            database, dialog.ResultDatabases, connectionString);
    }

    /// <summary>How Run Repro reads the server's facts. A seam for tests, which have no server.</summary>
    internal Func<string, Task<ServerMetadata?>> ReproFactsFetcher { get; set; } = FetchReproFactsAsync;

    /// <summary>How Run Repro runs the query for its actual plan. A seam for tests.</summary>
    internal ReproCapture CaptureRepro { get; set; } =
        (connectionString, database, query, planXml, isAzureSqlDb, leftOpen, connected, ct) =>
            ActualPlanExecutor.ExecuteForActualPlanAsync(
                connectionString, database, query.Text, planXml, isolationLevel: null,
                isAzureSqlDb: isAzureSqlDb, timeoutSeconds: 0, ct,
                transactionLeftOpen: leftOpen, connected: connected, batchValues: query.Values);

    internal delegate Task<string?> ReproCapture(string connectionString, string? database, PlanQueryText query,
        string? planXml, bool isAzureSqlDb, Action leftOpen, Action connected,
        System.Threading.CancellationToken cancellationToken);

    /* The server's facts, for advice and Plan Insights and to say whether it can USE another
       database. Non-fatal: advice will just lack server context. */
    private static async Task<ServerMetadata?> FetchReproFactsAsync(string connectionString)
    {
        ServerMetadata? metadata = null;
        try
        {
            metadata = await ServerMetadataService.FetchServerMetadataAsync(connectionString);
            metadata.Database = await ServerMetadataService.FetchDatabaseMetadataAsync(
                connectionString, metadata);
        }
        catch { }

        return metadata;
    }

    /// <summary>Run Repro, from the point where the connection is chosen and the run confirmed.</summary>
    internal async Task RunReproAsync(PlanQueryText query, string? planXml, ServerConnection connection,
        ICredentialService credentials, string? database, IReadOnlyList<string> databases, string connectionString)
    {
        var cts = new System.Threading.CancellationTokenSource();

        // Create a loading placeholder tab immediately
        var progress = new CaptureProgressPanel(this, "Executing query...", cts);
        var tab = AddLoadingTab("Actual Plan", progress.Root, cts);

        /* Whether the run had its connection: from there a cancel can leave changes behind. */
        var ran = false;
        try
        {
            var metadata = await ReproFactsFetcher(connectionString);

            progress.StatusLabel.Text = "Capturing actual plan...";

            var isAzureSqlDb = AzureSql.IsAzureSqlDatabase(metadata?.EngineEdition, connection.ServerName);

            var sw = System.Diagnostics.Stopwatch.StartNew();

            var leftOpen = false;
            string? actualPlanXml, failure = null;
            try
            {
                actualPlanXml = await CaptureRepro(connectionString, database, query, planXml,
                    isAzureSqlDb, () => leftOpen = true, () => ran = true, cts.Token);
            }
            catch (CaptureFailedException ex) when (ex.PlanXml != null && !cts.IsCancellationRequested)
            {
                (actualPlanXml, failure) = (ex.PlanXml, ex.Message);
            }

            sw.Stop();

            /* Closing the tab cancels this run, but the answer can already be on its way back.
               Building a viewer for a tab nobody can see would register a plan that nothing is
               left to unregister. */
            cts.Token.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(actualPlanXml))
            {
                progress.ShowOutcome($"No actual plan returned ({sw.Elapsed.TotalSeconds:F1}s)."
                    + (leftOpen ? " " + ActualPlanExecutor.OpenTransactionRollsBack : ""));
                return;
            }

            // Replace loading content with the actual plan
            var actualViewer = new PlanViewerControl();
            actualViewer.Metadata = metadata;
            // Inherit the connection used to run the repro so schema lookups
            // (Show Indexes, Show Table Definition) remain available on the
            // new plan tab.
            actualViewer.ConnectionString = connectionString;
            actualViewer.SetConnectionServices(credentials, _connectionStore);
            /* Adopt, not just paint: this tab's toolbar is visible, and status alone left the
               database picker disabled and empty under a green server label. The dialog already
               enumerated the databases this login can see. */
            actualViewer.AdoptConnection(connection, database, databases);
            actualViewer.PlanSource = "executed";
            actualViewer.RunDatabase = database;
            actualViewer.RunServer = connection.ServerName;
            actualViewer.CapturedAt = DateTime.Now;
            actualViewer.RunText = query;
            actualViewer.LoadPlan(actualPlanXml, "Actual Plan", query.Text);
            if (failure != null)
                actualViewer.ShowRunMessage(failure, isError: true);
            else if (leftOpen)
                actualViewer.ShowRunMessage(ActualPlanExecutor.OpenTransactionRollsBack, isError: false);

            tab.Content = CreatePlanTabContent(actualViewer);
        }
        catch (Exception ex) when (CancellationHelper.IsCancellation(ex, cts.Token))
        {
            await EndCancelledCaptureAsync(tab, ran);
        }
        catch (Exception ex)
        {
            progress.ShowFailure(ex.Message);
        }
    }

    /// <summary>
    /// Ends a Run Repro that the user cancelled, the way the query session ends a cancelled
    /// capture: the user stopped the run with Cancel, Escape or by closing the tab, and the spinner
    /// tab going away says so.
    ///
    /// <para>The cancel used to fall through to the error handler and show up as an error. The
    /// caller decides by the run's token, not the exception type, because SqlClient reports a
    /// cancel that lands while the query is running as a SqlException ("Operation cancelled by
    /// user.").</para>
    ///
    /// <para>A tab closed by hand has already left the strip, and its panel with it, so there is
    /// nothing left to end. #627: closing is now the only way a tab leaves the strip while its run
    /// is going. Detaching it was the other, and it needed a second branch here that told the
    /// detached window's panel "Cancelled."; a running capture cannot be detached any more, so the
    /// branch is gone.</para>
    ///
    /// <para>A query that had started also says what stays, because the tab that would have said
    /// it is gone. <paramref name="ran"/> is false when nothing was sent.</para>
    ///
    /// <para>Internal so a test can cancel a capture without a server to run one against.</para>
    /// </summary>
    internal async Task EndCancelledCaptureAsync(TabItem tab, bool ran = false)
    {
        if (MainTabControl.Items.Contains(tab))
            await TryCloseTabAsync(tab);

        /* Not while the window is closing: there is nobody to tell. */
        if (ran && IsVisible)
            ShowError(ActualPlanExecutor.CancelledRun);
    }
}
