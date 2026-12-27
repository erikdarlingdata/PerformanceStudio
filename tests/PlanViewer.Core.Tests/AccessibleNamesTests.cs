using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading; // Dispatcher.UIThread.RunJobs, see HeadlessUi's class doc for why
using Avalonia.VisualTree;
using AvaloniaEdit.Editing;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Every field the user can type in or pick from, and every button, has a name for a screen reader.
/// Each window and control is walked, with the fields that are hidden for now and the template parts
/// that are shown, such as the text box inside a number box. A name of only punctuation or symbols,
/// such as a button that shows ✕, is no name.
/// </summary>
[Collection("SettingsFileStore serial")]
public class AccessibleNamesTests
{
    /// <summary>The windows and controls this class walks, and those with nothing to name.</summary>
    private static readonly Type[] Walked =
    [
        typeof(MainWindow), typeof(QuerySessionControl), typeof(QueryStoreGridControl),
        typeof(QueryStoreHistoryControl), typeof(QueryStoreHistoryWindow), typeof(QueryStoreOverviewControl),
        typeof(PlanViewerControl), typeof(SettingsWindow), typeof(ConnectionDialog), typeof(ColumnFilterPopup),
        typeof(AboutWindow), typeof(TimeRangeSlicerControl), typeof(WaitStatsProfileControl),
        typeof(WaitStatsRibbonControl), typeof(WaitProfileBarControl), typeof(BarChartCell),
    ];

    [Fact]
    public void EveryWindowAndControlOfTheAppIsWalked()
    {
        var types = typeof(MainWindow).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && (t.IsSubclassOf(typeof(Window)) || t.IsSubclassOf(typeof(UserControl))))
            .Except(Walked)
            .Select(t => t.Name)
            .ToList();

        Assert.True(types.Count == 0, "add these to this class: " + string.Join(", ", types));
    }

    [Fact]
    public void TheMainWindowAndAQuerySession()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                SessionHarness.OpenPlanDocuments(session);
                window.LoadPlanFile(Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"));
                window.LoadPlanFile(Path.Combine(AppContext.BaseDirectory, "Plans", "key_lookup_plan.sqlplan"));
                session.AddSchemaTab("Indexes", "-- x", isSql: true);
                Settle(window);

                AssertNamed(window, "MainWindow");

                // Both Compare Plans pickers, and the box that renames a tab. The session's asks from
                // its own tab, which has to be the one shown.
                window.MainTabControl.SelectedItem = window.MainTabControl.Items.OfType<TabItem>()
                    .Single(t => ReferenceEquals(t.Content, session));
                Settle(window);
                window.ShowCompareDialog();
                Invoke(session, "ShowComparePickerDialog", session.GetPlanTabs().Concat(session.GetPlanTabs()).ToList());
                Dispatcher.UIThread.RunJobs();
                var pickers = window.OwnedWindows.ToList();
                Assert.Equal(2, pickers.Count);
                foreach (var picker in pickers)
                {
                    Settle(picker);
                    AssertNamed(picker, "Compare Plans");
                    Assert.Single(picker.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Compare Plans"));
                    picker.Close();
                }

                StartRename(window, window.MainTabControl);
                StartRename(session, SessionHarness.Strip(session));
                Settle(window);
                AssertNamed(window, "MainWindow, renaming");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// The windows built in code, which have no type of their own for
    /// <see cref="EveryWindowAndControlOfTheAppIsWalked"/> to find. The Compare Plans pickers are above.
    /// </summary>
    [Fact]
    public void TheWindowsBuiltInCode()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            var viewer = new PlanViewerControl();
            var viewerWindow = Show(viewer);
            var settings = new SettingsWindow(AppSettingsService.Load());
            settings.Show();
            try
            {
                var empty = new AnalysisResult();
                Check(viewerWindow, "a schema script", () => viewer.ShowSchemaResult("Table", "select 1;"));
                Check(window, "SQL Format Error", () =>
                    _ = session.FormatErrorBox([new ParseError(0, 0, 1, 8, "bad")]).ShowDialog(window));
                Check(window, "Plan Comparison", () => ComparisonWindow.Show(window, empty, empty, "a", "b"));
                Check(window, "a confirmation", () => _ = ConfirmationDialog.ShowAsync(window, "Title", "Message"));
                Check(window, "Unsaved Changes", () => _ = UnsavedChangesDialog.ShowAsync(window, "a tab"));
                Check(settings, "Unsaved Changes in Settings", () => Invoke(settings, "ShowDiscardDialog"));
                Check(window, "an error", () => Invoke(window, "ShowError", "Message", null!));
                Check(window, "a file error", () => Invoke(window, "ShowFileError", "Title", "Headline", "Detail", null!));
                Check(window, "Advice", () => AdviceWindowHelper.Show(window, "Human Advice", "text"));

                var detached = DetachedWindowHelper.ShowDetached(new TextBlock(), "Detached", null, null, _ => { });
                Settle(detached);
                AssertNamed(detached, "a detached window");
                detached.Close();
            }
            finally
            {
                settings.Close();
                viewerWindow.Close();
                window.Close();
            }
        });

        static void Check(Window owner, string where, Action open)
        {
            var before = owner.OwnedWindows.ToList();
            open();
            Dispatcher.UIThread.RunJobs();
            var opened = Assert.Single(owner.OwnedWindows.Except(before));
            Settle(opened);
            AssertNamed(opened, where);
            opened.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [Fact]
    public void APlanWithItsPanelsOpen()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = new PlanViewerControl();
            var window = Show(viewer);
            try
            {
                Assert.True(viewer.LoadPlan(SessionHarness.SamplePlanXml(), "plan"));
                Settle(window);
                Invoke(viewer, "ToggleStatements_Click", null, new RoutedEventArgs());
                Invoke(viewer, "OpenMinimapPanel");
                var node = viewer.NodeBorders.First();
                Invoke(viewer, "SelectNode", node.Key, node.Value);
                Settle(window);

                AssertNamed(window, "PlanViewerControl");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TheQueryStoreGridWithRows()
    {
        HeadlessUi.Run(() =>
        {
            var grid = new QueryStoreGridControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(), new ServerUtcOffset(), initialDatabase: "A", databases: ["A"]);
            Set(grid, "_connectionString", "this is not a connection string");
            Set(grid, "_groupByMode", QueryStoreGroupBy.None);
            Dispatcher.UIThread.RunJobs();
            var window = Show(grid);
            try
            {
                grid.TopPlansFetcher = (_, _) => System.Threading.Tasks.Task.FromResult(new List<QueryStorePlan>
                {
                    new() { QueryId = 1, PlanId = 1, QueryText = "select 1;" },
                });
                _ = Invoke(grid, "FetchPlansForRangeAsync");
                grid.FindControl<Expander>("ServerFilterExpander")!.IsExpanded = true;
                grid.FindControl<NumericUpDown>("MinExecBox")!.Value = 5;
                Invoke(grid, "ApplyServerFilters_Click", null, new RoutedEventArgs());
                Settle(window);

                Assert.NotEmpty(window.GetVisualDescendants().OfType<DataGridRow>());
                AssertNamed(window, "QueryStoreGridControl");
            }
            finally
            {
                grid.CancelFetch();
                window.Close();
            }
        });
    }

    [Fact]
    public void QueryStoreHistoryAndOverview()
    {
        HeadlessUi.Run(() =>
        {
            var history = new QueryStoreHistoryControl();
            var overview = new QueryStoreOverviewControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(), new ServerUtcOffset());
            var historyWindow = new QueryStoreHistoryWindow();
            foreach (var (control, name) in new (Control, string)[]
            {
                (history, "QueryStoreHistoryControl"), (overview, "QueryStoreOverviewControl"),
            })
            {
                var window = Show(control);
                try
                {
                    AssertNamed(window, name);
                }
                finally
                {
                    window.Close();
                }
            }

            historyWindow.Show();
            try
            {
                Settle(historyWindow);
                AssertNamed(historyWindow, "QueryStoreHistoryWindow");
            }
            finally
            {
                historyWindow.Close();
            }
        });
    }

    [Fact]
    public void TheSmallerControls()
    {
        HeadlessUi.Run(() =>
        {
            var slicer = new TimeRangeSlicerControl();
            var filter = new ColumnFilterPopup();
            filter.Initialize("QueryId", "Query ID", null, canSearchServer: true);
            var controls = new Control[]
            {
                slicer, filter, new WaitStatsProfileControl(), new WaitStatsRibbonControl(),
                new WaitProfileBarControl(), new BarChartCell(),
            };
            foreach (var control in controls)
            {
                var window = Show(control);
                try
                {
                    // The date and time boxes are in the popup, and get their parts when it opens.
                    if (control == slicer)
                    {
                        slicer.FindControl<Popup>("DateTimePopup")!.IsOpen = true;
                        Settle(window);
                    }

                    // The ribbon and the two bars are only drawn.
                    AssertNamed(window, control.GetType().Name, control is not (WaitStatsRibbonControl or WaitProfileBarControl or BarChartCell));
                }
                finally
                {
                    window.Close();
                }
            }

            var about = new AboutWindow();
            about.Show();
            try
            {
                Settle(about);
                AssertNamed(about, "AboutWindow");
            }
            finally
            {
                about.Close();
            }
        });
    }

    [Fact]
    public void TheConnectionDialog()
    {
        var store = new ConnectionStore();
        HeadlessUi.Run(() =>
        {
            var dialog = new ConnectionDialog(new NoCredentials(), store, null, null);
            dialog.Show();
            try
            {
                // SQL Server authentication shows the login and password boxes.
                dialog.FindControl<ComboBox>("AuthTypeBox")!.SelectedIndex = 1;
                dialog.FindControl<Popup>("ServerDropdown")!.IsOpen = true;
                Settle(dialog);

                AssertNamed(dialog, "ConnectionDialog");
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Settings(int section)
    {
        HeadlessUi.Run(() =>
        {
            var window = new SettingsWindow(AppSettingsService.Load());
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.FindControl<ListBox>("SectionList")!.SelectedIndex = section;
                Settle(window);

                AssertNamed(window, "SettingsWindow");
            }
            finally
            {
                typeof(SettingsWindow).GetField("_isDirty", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(window, false);
                window.Close();
            }
        });
    }

    private static Window Show(Control content)
    {
        var window = new Window { Content = content, Width = 1600, Height = 900 };
        window.Show();
        Settle(window);
        return window;
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private static object? Invoke(object target, string method, params object?[] args)
    {
        var found = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.True(found != null, $"{target.GetType().Name} has no method {method}");
        return found!.Invoke(target, args);
    }

    private static void Set(object target, string field, object value) =>
        target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    /// <summary>Puts the box that renames a tab in the first tab header that can be renamed.</summary>
    private static void StartRename(object owner, TabControl tabs)
    {
        var tab = tabs.Items.OfType<TabItem>().First(t => t.Header is StackPanel);
        var header = (StackPanel)tab.Header!;
        var text = header.Children.OfType<TextBlock>().First();
        var method = owner.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(m => m.Name == "StartRename");
        method.Invoke(owner, method.GetParameters().Length == 3 ? [tab, header, text] : [header, text]);
        Assert.Contains(header.Children, c => c is TextBox);
    }

    /// <summary>
    /// What a screen reader is told is checked on each field and button under <paramref name="root"/>,
    /// by its automation peer. There has to be one, unless <paramref name="hasFields"/> is false.
    /// </summary>
    private static void AssertNamed(Control root, string where, bool hasFields = true)
    {
        var unnamed = new List<string>();
        var seen = new HashSet<object>();
        var queue = new Queue<object>();
        queue.Enqueue(root);
        var checkedCount = 0;

        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (!seen.Add(node))
                continue;
            // The logical children have what is hidden or in a popup, the visual ones the template parts.
            if (node is ILogical logical)
                foreach (var child in logical.LogicalChildren)
                    queue.Enqueue(child);
            if (node is Visual visual)
                foreach (var child in visual.GetVisualChildren())
                    queue.Enqueue(child);

            // A list takes the focus in its items, and is announced with them.
            if (node is not Control control || !IsFieldOrButton(control) || (!control.Focusable && control is not ListBox))
                continue;
            // A template part that is not shown is not one the user reaches.
            if (control.TemplatedParent != null && !control.IsEffectivelyVisible)
                continue;

            checkedCount++;
            var name = ControlAutomationPeer.CreatePeerForElement(control).GetName();
            if (name == null || !name.Any(char.IsLetterOrDigit))
                unnamed.Add(Describe(control));
        }

        Assert.True(checkedCount > 0 == hasFields, $"{where}: {checkedCount} fields and buttons");
        Assert.True(unnamed.Count == 0,
            $"{where}: no name on {unnamed.Count} of {checkedCount}:\n" + string.Join("\n", unnamed.Distinct()));
    }

    private static bool IsFieldOrButton(Control control) => control
        is TextBox or ComboBox or Button or NumericUpDown or CalendarDatePicker or DatePicker or TimePicker
        or Slider or AutoCompleteBox or ListBox or SplitButton or TextArea;

    private static string Describe(Control control)
    {
        var path = new List<string>();
        for (StyledElement? at = control; at != null && path.Count < 4; at = at.Parent ?? (at as Visual)?.GetVisualParent() as StyledElement)
            path.Add(at.GetType().Name + (string.IsNullOrEmpty(at.Name) ? "" : "#" + at.Name));
        var content = control is ContentControl { Content: { } c } ? $" content '{(c as TextBlock)?.Text ?? c}'" : "";
        var hint = control is TextBox { PlaceholderText: { } p } ? $" hint '{p}'" : "";
        return string.Join(" < ", path) + content + hint;
    }

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
