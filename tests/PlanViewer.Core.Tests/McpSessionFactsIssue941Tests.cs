using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using AvaloniaEdit;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Mcp;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #941: what the MCP server says about a plan. Numbers the plan did not measure are null, and
/// each plan opened in the app carries its source, its Compare Plans name, server and database.
/// </summary>
[Collection("SettingsFileStore serial")]
public class McpSessionFactsIssue941Tests
{
    private const string Estimated = "row_goal_plan.sqlplan";
    private const string Actual = "key_lookup_plan.sqlplan";
    private const string Server = "tcp:127.0.0.1,1";

    private static readonly string[] ActualNumbers =
    [
        "actual_rows", "actual_elapsed_ms", "actual_cpu_ms", "own_elapsed_ms", "own_cpu_ms",
        "logical_reads", "physical_reads",
    ];

    [Fact]
    public void AnEstimatedPlanHasNullActualNumbersAndNoStatementRows()
    {
        var operators = ExpensiveOperators(Estimated);

        Assert.NotEmpty(operators);
        Assert.All(operators, op =>
        {
            Assert.All(ActualNumbers, name => Assert.Equal(JsonValueKind.Null, op.GetProperty(name).ValueKind));
            Assert.NotEqual(-1, op.GetProperty("node_id").GetInt32());
        });
    }

    [Fact]
    public void AMeasuredZeroStaysZero()
    {
        var operators = ExpensiveOperators(Actual);

        Assert.Contains(operators, op => op.GetProperty("physical_reads") is { ValueKind: JsonValueKind.Number } reads
            && reads.GetInt64() == 0);
    }

    [Fact]
    public void APlanFileSaysFileAndNoServer()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(Estimated));
            Dispatcher.UIThread.RunJobs();
            var viewer = ViewerIn((TabItem)window.MainTabControl.SelectedItem!);

            AssertListed(viewer, "file", Estimated, server: null, database: null);
        }));
    }

    [Fact]
    public void PlansFromTwoQueryTabsAreToldApartAndFollowARename()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (firstSession, first) = Run(window, "SalesDb", Estimated, "ExecuteEstButton");
            var (secondSession, second) = Run(window, "OtherDb", Estimated, "ExecuteEstButton");

            AssertListed(first, "estimated", Header(TabOf(window, firstSession)) + " > Est Plan 1", Server, "SalesDb");
            AssertListed(second, "estimated", Header(TabOf(window, secondSession)) + " > Est Plan 1", Server, "OtherDb");

            SetHeader(TabOf(window, firstSession), "Before");
            SetHeader((TabItem)first.Parent!, "Slow one");

            AssertListed(first, "estimated", "Before > Slow one", Server, "SalesDb");

            var comparison = McpPlanTools.ComparePlans(PlanSessionManager.Instance, Id(first), Id(second));
            Assert.Contains("Before > Slow one", comparison);
            Assert.Contains(Header(TabOf(window, secondSession)) + " > Est Plan 1", comparison);
            Assert.Equal("Before > Slow one", window.CollectAllPlanTabs().First(p => p.viewer == first).label);
        }));
    }

    [Fact]
    public void ARunForAnActualPlanSaysExecuted()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (_, viewer) = Run(window, "SalesDb", Actual, "ExecuteButton");
            var session = (QuerySessionControl)((TabItem)window.MainTabControl.SelectedItem!).Content!;
            session.ConfirmRun = (_, _) => Task.FromResult(true);

            session.FindControl<Button>("GetActualPlanButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var rerun = (PlanViewerControl)session.FindControl<TabControl>("SubTabControl")!.SelectedContent!;

            Assert.NotSame(viewer, rerun);
            AssertListed(rerun, "executed", Header((TabItem)window.MainTabControl.SelectedItem!) + " > Plan 2", Server, "SalesDb");
        }));
    }

    [Fact]
    public void AQueryStorePlanOpenedInTheAppSaysQueryStore()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var session = NewSession(window);
            SessionHarness.PretendConnected(session, "SalesDb");
            var viewer = (PlanViewerControl)SessionHarness.OpenPlanDocuments(session)[0].Content!;

            AssertListed(viewer, "query-store", Header((TabItem)window.MainTabControl.SelectedItem!) + " > QS 1 / 1", Server, "SalesDb");
        }));
    }

    [Fact]
    public void APastedPlanSaysPasted()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.Clipboard!.SetTextAsync(SessionHarness.SamplePlanXml()).GetAwaiter().GetResult();
            var paste = (Task)typeof(MainWindow)
                .GetMethod("PasteXmlAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, null)!;
            Dispatcher.UIThread.RunJobs();
            Assert.True(paste.IsCompleted);
            var viewer = ViewerIn((TabItem)window.MainTabControl.SelectedItem!);

            AssertListed(viewer, "pasted", "Pasted Plan", server: null, database: null);
        }));
    }

    [Fact]
    public void AToolCallOnAnotherThreadReadsTheTabName()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(Estimated));
            Dispatcher.UIThread.RunJobs();
            var tab = (TabItem)window.MainTabControl.SelectedItem!;
            var viewer = ViewerIn(tab);
            SetHeader(tab, "Renamed");

            var call = Task.Run(() => McpPlanTools.ListPlans(PlanSessionManager.Instance));
            while (!call.IsCompleted)
                Dispatcher.UIThread.RunJobs();

            Assert.Contains("\"Renamed\"", call.Result);
        }));
    }

    private static System.Collections.Generic.List<JsonElement> ExpensiveOperators(string fixture)
    {
        var manager = new PlanSessionManager();
        var plan = PlanTestHelper.LoadAndAnalyze(fixture);
        manager.Register(new PlanSession { SessionId = "s", Label = fixture, Source = "file", Plan = plan });
        var json = McpPlanTools.GetExpensiveOperators(manager, new PlanOperations(manager), "s", 100);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("operators").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static void AssertListed(PlanViewerControl viewer, string source, string label, string? server, string? database)
    {
        using var document = JsonDocument.Parse(McpPlanTools.ListPlans(PlanSessionManager.Instance));
        var id = Id(viewer);
        var plan = document.RootElement.GetProperty("plans").EnumerateArray()
            .Single(p => p.GetProperty("SessionId").GetString() == id);

        Assert.Equal(source, plan.GetProperty("Source").GetString());
        Assert.Equal(label, plan.GetProperty("Label").GetString());
        Assert.Equal(server, plan.GetProperty("server").GetString());
        Assert.Equal(database, plan.GetProperty("database").GetString());
    }

    private static string Id(PlanViewerControl viewer) =>
        (string)typeof(PlanViewerControl)
            .GetField("_mcpSessionId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;

    private static void SetHeader(TabItem tab, string text) =>
        ((StackPanel)tab.Header!).Children.OfType<TextBlock>().First().Text = text;

    private static TabItem TabOf(MainWindow window, QuerySessionControl session) =>
        window.MainTabControl.Items.OfType<TabItem>().Single(t => ReferenceEquals(t.Content, session));

    private static string Header(TabItem tab) =>
        ((StackPanel)tab.Header!).Children.OfType<TextBlock>().First().Text!;

    private static QuerySessionControl NewSession(MainWindow window)
    {
        window.NewQuery_Click(window, new RoutedEventArgs());
        Dispatcher.UIThread.RunJobs();
        return (QuerySessionControl)((TabItem)window.MainTabControl.SelectedItem!).Content!;
    }

    private static (QuerySessionControl, PlanViewerControl) Run(
        MainWindow window, string database, string fixture, string button)
    {
        var session = NewSession(window);
        SessionHarness.PretendConnected(session, database);
        var xml = System.IO.File.ReadAllText(PlanPath(fixture))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        session.CapturePlan = (_, _, _, _, _, _, _) => Task.FromResult<string?>(xml);
        session.FindControl<TextEditor>("QueryEditor")!.Text = "select 1;";
        session.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        return (session, (PlanViewerControl)session.FindControl<TabControl>("SubTabControl")!.SelectedContent!);
    }

    private static PlanViewerControl ViewerIn(TabItem tab) =>
        ((Control)tab.Content!).GetLogicalDescendants().OfType<PlanViewerControl>().Single();

    private static string PlanPath(string name) =>
        System.IO.Path.Combine(System.AppContext.BaseDirectory, "Plans", name);

    private static void WithWindow(System.Action<MainWindow> test)
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        try
        {
            window.Show();
            test(window);
        }
        finally
        {
            ChromeTestCleanup.PutAway(window);
        }
    }
}
