using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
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
/// The database is the one the plan names, as get_repro_script has it, then the one it ran in.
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
        "logical_reads", "physical_reads", "read_aheads",
        "lob_logical_reads", "lob_physical_reads", "lob_read_aheads",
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
    public void ReadAheadsAreListedBesidePhysicalReads()
    {
        var operators = ExpensiveOperators("memory_grant_wait_plan.sqlplan");

        Assert.Contains(operators, op => op.GetProperty("read_aheads") is { ValueKind: JsonValueKind.Number } reads
            && reads.GetInt64() > 0);
    }

    [Fact]
    public void APlanFileSaysFileAndNoServer()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            window.LoadPlanFile(PlanPath(Estimated));
            Dispatcher.UIThread.RunJobs();
            var viewer = ViewerIn((TabItem)window.MainTabControl.SelectedItem!);

            AssertListed(viewer, "file", Estimated, server: null, database: "TestDB");
        }));
    }

    [Fact]
    public void PlansFromTwoQueryTabsAreToldApartAndFollowARename()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (firstSession, first) = Run(window, "SalesDb", Estimated, "ExecuteEstButton", NamesNoDatabase);
            var (secondSession, second) = Run(window, "OtherDb", Estimated, "ExecuteEstButton", NamesNoDatabase);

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
            AssertListed(rerun, "executed", Header((TabItem)window.MainTabControl.SelectedItem!) + " > Plan 2", Server, "StackOverflow2013");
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

            AssertListed(viewer, "query-store", Header((TabItem)window.MainTabControl.SelectedItem!) + " > QS 1 / 1", Server, "TestDB");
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

            AssertListed(viewer, "pasted", "Pasted Plan", server: null, database: "TestDB");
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
            HeadlessUi.WaitFor(call);

            Assert.Contains("\"Renamed\"", call.Result);
        }));
    }

    [Fact]
    public void APlanThatNamesAnotherDatabaseIsListedUnderItsOwnAsTheReproScriptsHaveIt()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (session, viewer) = Run(window, "Toolbar", Estimated, "ExecuteEstButton",
                xml => xml.Replace("[TestDB]", "[Sales]"));

            Assert.Equal("Toolbar", Listed(viewer).GetProperty("database").GetString());
            Assert.Contains("USE [Toolbar]", McpPlanTools.GetReproScript(PlanSessionManager.Instance, Id(viewer)));

            HeadlessUi.WaitFor(window.Clipboard!.ClearAsync());
            session.FindControl<Button>("CopyReproButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessUi.WaitUntil(() =>
            {
                var read = PlanViewer.App.Services.ClipboardHelper.TryGetTextAsync(window);
                HeadlessUi.WaitFor(read);
                return read.Result?.Contains("USE [Toolbar]") == true;
            }, "the copied script does not use the database of the capture");
        }));
    }

    [Fact]
    public void APlanThatNamesSeveralDatabasesHasTheOneItWasCapturedIn()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (_, viewer) = Run(window, "Toolbar", Estimated, "ExecuteEstButton",
                xml => new Regex(Regex.Escape("[TestDB]")).Replace(xml, "[Sales]", 1));

            Assert.Equal("Toolbar", Listed(viewer).GetProperty("database").GetString());
            Assert.Contains("USE [Toolbar]", McpPlanTools.GetReproScript(PlanSessionManager.Instance, Id(viewer)));
        }));
    }

    [Fact]
    public void ATabNeverListedGivesItsFullNameWhenTheUiThreadDoesNotAnswer()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (session, viewer) = Run(window, "SalesDb", Estimated, "ExecuteEstButton");
            var expected = Header(TabOf(window, session)) + " > Est Plan 1";

            Assert.Equal(expected, WithNoWait(() => ListedOffThread(viewer)));
        }));
    }

    [Fact]
    public void ATimeoutGivesTheLastNameRead()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (tab, viewer) = LoadFile(window);
            SetHeader(tab, "Read once");
            Assert.Equal("Read once", Listed(viewer).GetProperty("Label").GetString());
            SetHeader(tab, "Not read yet");

            Assert.Equal("Read once", WithNoWait(() => ListedOffThread(viewer)));
        }));
    }

    [Fact]
    public void ADetachedViewerKeepsTheLastNameRead()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (tab, viewer) = LoadFile(window);
            SetHeader(tab, "Renamed");
            Assert.Equal("Renamed", Listed(viewer).GetProperty("Label").GetString());
            var session = PlanSessionManager.Instance.GetSession(Id(viewer))!;

            /* A call that has the session in hand when the tab goes. */
            var call = Task.Run(() => McpPlanTools.ListPlans(PlanSessionManager.Instance));
            window.MainTabControl.Items.Remove(tab);
            tab.Content = null;
            HeadlessUi.WaitFor(call);

            Assert.Contains("\"Renamed\"", call.Result);
            Assert.Equal("Renamed", Listed(viewer).GetProperty("Label").GetString());

            viewer.Clear();
            Assert.Equal("Renamed", session.Label);
        }));
    }

    [Fact]
    public void OneTabThatCannotBeReadDoesNotFailTheList()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (badTab, bad) = LoadFile(window);
            var (goodTab, good) = LoadFile(window, Actual);
            Assert.NotSame(bad, good);
            SetHeader(badTab, "Bad before");
            Assert.Equal("Bad before", Listed(bad).GetProperty("Label").GetString());
            SetHeader(badTab, "Bad after");
            SetHeader(goodTab, "Good after");
            var reader = bad.PickerLabelReader;
            bad.PickerLabelReader = _ => throw new System.InvalidOperationException("no tab");

            try
            {
                Assert.Equal("Bad before", Listed(bad).GetProperty("Label").GetString());
                Assert.Equal("Good after", Listed(good).GetProperty("Label").GetString());
                var call = Task.Run(() => McpPlanTools.ListPlans(PlanSessionManager.Instance));
                HeadlessUi.WaitFor(call);
                Assert.Contains("\"Good after\"", call.Result);
                Assert.Contains("\"Bad before\"", call.Result);
            }
            finally
            {
                bad.PickerLabelReader = reader;
            }
        }));
    }

    /* Each read posts a job. Read in one visit to the UI thread, no read sees an earlier one's job
       done, and a call that visits once waits at most once. */
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACallReadsItsTabNamesInOneVisitToTheUiThread(bool compare)
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var viewers = new[] { LoadFile(window).Viewer, LoadFile(window, Actual).Viewer };
            Assert.NotSame(viewers[0], viewers[1]);
            var reads = 0;
            var jobRan = false;
            var readAfterAJob = false;
            foreach (var viewer in viewers)
            {
                var reader = viewer.PickerLabelReader;
                viewer.PickerLabelReader = v =>
                {
                    reads++;
                    readAfterAJob |= jobRan;
                    Dispatcher.UIThread.Post(() => jobRan = true, DispatcherPriority.Send);
                    return reader(v);
                };
            }

            var ids = viewers.Select(Id).ToArray();
            var call = Task.Run(() => compare
                ? McpPlanTools.ComparePlans(PlanSessionManager.Instance, ids[0], ids[1])
                : McpPlanTools.ListPlans(PlanSessionManager.Instance));
            HeadlessUi.WaitFor(call);

            Assert.Equal(2, reads);
            Assert.False(readAfterAJob);
        }));
    }

    /* The budget counts the sessions under its lock. It must not ask the UI thread for names there. */
    [Fact]
    public void CountingThePlansForRoomReadsNoTabName()
    {
        HeadlessUi.Run(() => WithWindow(window =>
        {
            var (_, viewer) = LoadFile(window);
            var reads = 0;
            var reader = viewer.PickerLabelReader;
            viewer.PickerLabelReader = v => { reads++; return reader(v); };
            /* A catalog of its own: the app's holds what other tests left, up to the session limit. */
            var manager = new PlanSessionManager();
            manager.Register(PlanSessionManager.Instance.GetSession(Id(viewer))!);
            var operations = new PlanOperations(manager);
            var id = System.Guid.NewGuid().ToString("N");

            McpQueryStoreTools.AdmitMcpSession(manager, operations,
                new PlanSession
                {
                    SessionId = id, Label = id, Source = "query-store", Plan = new ParsedPlan(),
                    Analysis = new PlanViewer.Core.Output.AnalysisResult { PlanSource = "query-store" }
                },
                0, manager.BeginMcpCall(), new System.Collections.Generic.List<string>(), CancellationToken.None);
            operations.Close(id);

            Assert.Equal(0, reads);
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

    private static JsonElement Listed(PlanViewerControl viewer) =>
        Listed(McpPlanTools.ListPlans(PlanSessionManager.Instance), Id(viewer));

    private static JsonElement Listed(string json, string id)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("plans").EnumerateArray()
            .Single(p => p.GetProperty("SessionId").GetString() == id).Clone();
    }

    /* The label list_plans gives from a thread of its own while the UI thread is held here. */
    private static string ListedOffThread(PlanViewerControl viewer)
    {
        var json = "";
        var thread = new Thread(() => json = McpPlanTools.ListPlans(PlanSessionManager.Instance));
        thread.Start();
        Assert.True(thread.Join(System.TimeSpan.FromSeconds(60)));
        return Listed(json, Id(viewer)).GetProperty("Label").GetString()!;
    }

    [Fact]
    public void AReadThatFailsOnTheUiThreadSaysSoWithoutThrowing()
    {
        HeadlessUi.Run(() => Assert.False(UiThreadRead.TryRead<int>(
            () => throw new System.InvalidOperationException("no tab"), out _)));
    }

    /* list_plans reads the database from the whole plan, get_repro_script from the statement it writes */
    [Fact]
    public void APlanWhoseStatementsNameTwoDatabasesIsListedWithNone()
    {
        var xml = System.IO.File.ReadAllText(PlanPath(Estimated))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        var start = xml.IndexOf("<StmtSimple", System.StringComparison.Ordinal);
        var end = xml.IndexOf("</StmtSimple>", System.StringComparison.Ordinal) + "</StmtSimple>".Length;
        xml = xml.Insert(end, xml[start..end].Replace("[TestDB]", "[Sales]"));
        var manager = new PlanSessionManager();
        manager.Register(new PlanSession
        {
            SessionId = "two", Label = "two", Source = "file", RawPlanXml = xml,
            Plan = PlanViewer.Core.Services.ShowPlanParser.Parse(xml)
        });

        Assert.Equal(JsonValueKind.Null,
            Listed(McpPlanTools.ListPlans(manager), "two").GetProperty("database").ValueKind);
        Assert.Contains("USE [TestDB]", McpPlanTools.GetReproScript(manager, "two", 1));
        Assert.Contains("USE [Sales]", McpPlanTools.GetReproScript(manager, "two", 2));
    }

    /* The databases are read side by side, which wraps an error in an AggregateException */
    [Fact]
    public void AnErrorWhileTheDatabasesAreReadIsGivenAsItIs()
    {
        var manager = new PlanSessionManager();
        manager.Register(new PlanSession { SessionId = "none", Label = "none", Source = "file", Plan = null! });

        Assert.Throws<System.NullReferenceException>(() => manager.GetAllSessions());
    }

    private static T WithNoWait<T>(System.Func<T> call)
    {
        var wait = UiThreadRead.WaitOverride.Value;
        UiThreadRead.WaitOverride.Value = System.TimeSpan.Zero;
        try
        {
            return call();
        }
        finally
        {
            UiThreadRead.WaitOverride.Value = wait;
        }
    }

    /* Two calls in one test name two files: a file that is already open is not opened again. */
    private static (TabItem Tab, PlanViewerControl Viewer) LoadFile(MainWindow window, string fixture = Estimated)
    {
        window.LoadPlanFile(PlanPath(fixture));
        Dispatcher.UIThread.RunJobs();
        var tab = (TabItem)window.MainTabControl.SelectedItem!;
        return (tab, ViewerIn(tab));
    }

    /* A plan whose object references name no database. */
    private static string NamesNoDatabase(string xml) => xml.Replace(" Database=\"[TestDB]\"", "");

    private static void AssertListed(PlanViewerControl viewer, string source, string label, string? server, string? database)
    {
        var plan = Listed(viewer);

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
        MainWindow window, string database, string fixture, string button, System.Func<string, string>? edit = null)
    {
        var session = NewSession(window);
        SessionHarness.PretendConnected(session, database);
        var xml = System.IO.File.ReadAllText(PlanPath(fixture))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        xml = edit?.Invoke(xml) ?? xml;
        session.CapturePlan = (_, _, _, _, _, _, _, _) => Task.FromResult<string?>(xml);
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
