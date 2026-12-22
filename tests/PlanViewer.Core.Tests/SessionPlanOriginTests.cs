using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A plan in a query session belongs to the server, login, database and server facts it came from,
/// not to whatever the session is connected to now (#819). Nothing here dials anything: the
/// connect and capture steps are answered by the session's seams.
/// </summary>
public partial class SessionPlanOriginTests
{
    private const string ServerA = "tcp:127.0.0.1,1";
    private const string ServerB = "tcp:127.0.0.1,2";

    [Fact]
    public void AGridOpenedBeforeAReconnectKeepsItsServer()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            Connect(session, ServerB, "loginB");

            session.OnQueryStorePlansSelected(grid, [SamplePlan()]);

            var viewer = SelectedViewer(session);
            AssertRunsOn(viewer.ConnectionString, ServerA, "loginA", "Sales");
            AssertRunsOn(session.ResolveExecutionTarget(viewer).ConnectionString, ServerA, "loginA", "Sales");
            Assert.Equal(ServerA, Label(viewer));
            Assert.Equal(ServerA, session.MetadataFor(viewer)!.ServerName);
            Assert.Equal("Sales", session.MetadataFor(viewer)!.Database!.Name);
        });
    }

    [Fact]
    public void AHistoryOpenedBeforeAReconnectKeepsItsServer()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            session.AddQueryStoreDocument(grid, "Sales");
            Dispatcher.UIThread.RunJobs();

            var row = new QueryStoreRow(
                new QueryStorePlan { QueryId = 1, PlanId = 1, QueryHash = "0xABCDEF", QueryText = "select 1;" },
                new ServerUtcOffset());
            var results = grid.FindControl<DataGrid>("ResultsGrid")!;
            results.ItemsSource = new[] { row };
            results.SelectedItem = row;
            typeof(QueryStoreGridControl)
                .GetMethod("ViewHistory_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(grid, [null, new RoutedEventArgs()]);
            var history = SessionHarness.Documents(session)
                .Select(t => t.Content).OfType<QueryStoreHistoryControl>().Single();

            Connect(session, ServerB, "loginB");
            session.OnHistoryPlanLoadRequested(history, new HistoryPlanLoadEventArgs(SamplePlan()));

            var viewer = SelectedViewer(session);
            AssertRunsOn(viewer.ConnectionString, ServerA, "loginA", "Sales");
            AssertRunsOn(session.ResolveExecutionTarget(viewer).ConnectionString, ServerA, "loginA", "Sales");
            Assert.Equal(ServerA, session.MetadataFor(viewer)!.ServerName);
        });
    }

    [Fact]
    public void TheConfirmationNamesTheServerAndTheDatabaseThePlanWillRunOn()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            Connect(session, ServerB, "loginB");
            session.OnQueryStorePlansSelected(grid, [SamplePlan()]);

            var asked = new List<string>();
            session.ConfirmRun = (_, message) =>
            {
                asked.Add(message);
                return Task.FromResult(false);
            };
            Click(session, "GetActualPlanButton");

            var message = Assert.Single(asked);
            Assert.Contains("[Sales]", message);
            Assert.Contains(ServerA, message);
            Assert.DoesNotContain(ServerB, message);
        });
    }

    [Fact]
    public void APlanCapturedWhileAnotherDatabaseIsPickedKeepsTheRunsDatabase()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var answer = HoldCapture(session, out var ran);
            Capture(session);

            session.FindControl<ComboBox>("DatabaseBox")!.SelectedItem = "Sales";
            Land(answer);

            var viewer = SelectedViewer(session);
            AssertRunsOn(Assert.Single(ran), ServerA, "loginA", "master");
            AssertRunsOn(viewer.ConnectionString, ServerA, "loginA", "master");
            AssertRunsOn(session.ResolveExecutionTarget(viewer).ConnectionString, ServerA, "loginA", "master");
            Assert.Equal("master", session.MetadataFor(viewer)!.Database!.Name);
        });
    }

    [Fact]
    public void APlanCapturedDuringAReconnectKeepsTheRunsServer()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var answer = HoldCapture(session, out _);
            Capture(session);

            Connect(session, ServerB, "loginB");
            Land(answer);

            var viewer = SelectedViewer(session);
            AssertRunsOn(viewer.ConnectionString, ServerA, "loginA", "master");
            AssertRunsOn(session.ResolveExecutionTarget(viewer).ConnectionString, ServerA, "loginA", "master");
            Assert.Equal(ServerA, Label(viewer));
            Assert.Equal(ServerA, session.MetadataFor(viewer)!.ServerName);
        });
    }

    [Fact]
    public void AnActualPlanThatLandsAfterAReconnectKeepsItsServer()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            session.OnQueryStorePlansSelected(grid, [SamplePlan()]);

            var answer = HoldCapture(session, out var ran);
            session.ConfirmRun = (_, _) => Task.FromResult(true);
            Click(session, "GetActualPlanButton");

            Connect(session, ServerB, "loginB");
            Land(answer);

            AssertRunsOn(Assert.Single(ran), ServerA, "loginA", "Sales");
            var viewer = SelectedViewer(session);
            AssertRunsOn(viewer.ConnectionString, ServerA, "loginA", "Sales");
            Assert.Equal(ServerA, session.MetadataFor(viewer)!.ServerName);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheOldDatabasesFactsAreGoneWhileTheNewOnesAreNotThere(bool fails)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            Assert.Equal("master", SessionFacts(session)!.Database!.Name);

            var answer = new TaskCompletionSource<DatabaseMetadata>();
            session.DatabaseMetadataFetcher = (_, _, _) => answer.Task;
            session.FindControl<ComboBox>("DatabaseBox")!.SelectedItem = "Sales";
            if (fails)
            {
                answer.SetException(new System.InvalidOperationException("no"));
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Null(SessionFacts(session)!.Database);
        });
    }

    [Fact]
    public void AnOlderDatabaseFetchDoesNotLandAfterAPickWhoseLoginCannotBeRead()
    {
        WithSession(session =>
        {
            var store = new InMemoryCredentialService();
            store.SaveCredential(ServerA, "loginA", "password");
            Connect(session, ServerA, "loginA", store);

            var older = new TaskCompletionSource<DatabaseMetadata>();
            session.DatabaseMetadataFetcher = (_, _, _) => older.Task;
            var picker = session.FindControl<ComboBox>("DatabaseBox")!;
            picker.SelectedItem = "Sales";
            store.DeleteCredential(ServerA);
            picker.SelectedItem = "Other";

            older.SetResult(Facts("Sales"));
            Dispatcher.UIThread.RunJobs();

            Assert.Null(SessionFacts(session)!.Database);
        });
    }

    [Fact]
    public void TheOldServersFactsAreGoneWhileTheNewServersAreBeingRead()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            SetSeams(session);
            var answer = new TaskCompletionSource<ServerMetadata>();
            session.ServerMetadataFetcher = (_, _) => answer.Task;

            var connect = StartConnect(session, ServerB, "loginB");

            Assert.Null(SessionFacts(session));
            answer.SetResult(ServerFacts(ServerB));
            Pump(connect);
        });
    }

    /// <summary>Execute stays enabled during a reconnect, so a plan can land before the new
    /// server's facts do. It gets them when they arrive.</summary>
    [Fact]
    public void APlanThatLandsBeforeItsServersFactsGetsThemWhenTheyArrive()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var older = HoldCapture(session, out _);
            Capture(session);
            Land(older);
            var planOfA = SelectedViewer(session);

            var facts = new TaskCompletionSource<ServerMetadata>();
            session.ServerMetadataFetcher = (_, _) => facts.Task;
            var connect = StartConnect(session, ServerB, "loginB");
            var answer = HoldCapture(session, out _);
            Capture(session);
            Land(answer);
            var planOfB = SelectedViewer(session);
            Assert.Null(session.MetadataFor(planOfB));

            facts.SetResult(ServerFacts(ServerB));
            Pump(connect);

            Assert.Equal(ServerB, session.MetadataFor(planOfB)!.ServerName);
            Assert.Equal("master", session.MetadataFor(planOfB)!.Database!.Name);
            Assert.Equal(ServerA, session.MetadataFor(planOfA)!.ServerName);
        });
    }

    /// <summary>The plan's own connection decides, not the picker's: a pick whose login cannot be
    /// read leaves the session without a connection string.</summary>
    [Fact]
    public void RunReproStaysEnabledOnAPlanThatHasItsOwnConnection()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            var store = new InMemoryCredentialService();
            store.SaveCredential(ServerB, "loginB", "password");
            Connect(session, ServerB, "loginB", store);
            store.DeleteCredential(ServerB);
            session.FindControl<ComboBox>("DatabaseBox")!.SelectedItem = "Other";

            session.OnQueryStorePlansSelected(grid, [SamplePlan()]);

            Assert.True(session.FindControl<Button>("GetActualPlanButton")!.IsEnabled);
        });
    }

    [Fact]
    public void ASupersededConnectDoesNotStoreItsServerFacts()
    {
        WithSession(session =>
        {
            SetSeams(session);
            var older = new TaskCompletionSource<ServerMetadata>();
            session.ServerMetadataFetcher = (_, _) => older.Task;
            var first = StartConnect(session, ServerA, "loginA");

            Connect(session, ServerB, "loginB");
            older.SetResult(ServerFacts(ServerA));
            Pump(first);

            Assert.Equal(ServerB, SessionFacts(session)!.ServerName);
        });
    }

    [Fact]
    public void AFailedReconnectKeepsTheStandaloneTabOnItsServer()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = ConnectedViewer(out var store);

            viewer.UsePlanConnection(Sql(ServerB), "master", ["master"], new InMemoryCredentialService());

            AssertRunsOn(viewer.ConnectionString, ServerA, "loginA", "master");
            var label = viewer.FindControl<TextBlock>("PlanServerLabel")!;
            Assert.StartsWith(ServerA, label.Text);
            Assert.Contains("credentials are missing", (string)ToolTip.GetTip(label)!);

            // The login that went with the old connection is still the one the picker uses.
            viewer.FindControl<ComboBox>("PlanDatabaseBox")!.SelectedItem = "Other";
            AssertRunsOn(viewer.ConnectionString, ServerA, "loginA", "Other");
            Assert.Equal(ServerA, label.Text);
        });
    }

    [Fact]
    public void AStandaloneTabWithNoConnectionStringDoesNotClaimOne()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = ConnectedViewer(out var store);
            store.DeleteCredential(ServerA);

            viewer.FindControl<ComboBox>("PlanDatabaseBox")!.SelectedItem = "Other";

            Assert.Null(viewer.ConnectionString);
            var label = viewer.FindControl<TextBlock>("PlanServerLabel")!;
            Assert.StartsWith(ServerA, label.Text);
            Assert.Contains("credentials are missing", label.Text);
        });
    }

    private static PlanViewerControl ConnectedViewer(out InMemoryCredentialService store)
    {
        store = new InMemoryCredentialService();
        store.SaveCredential(ServerA, "loginA", "password");
        var viewer = new PlanViewerControl();
        viewer.SetConnectionServices(store, new ConnectionStore());
        viewer.UsePlanConnection(Sql(ServerA), "master", ["master", "Other"], store);
        AssertRunsOn(viewer.ConnectionString, ServerA, "loginA", "master");
        return viewer;
    }

    private static void WithSession(System.Action<QuerySessionControl> body)
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                body(session);
            }
            finally
            {
                SessionHarness.CancelExecution(session);
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    private static ServerConnection Sql(string server) => new()
    {
        Id = server,
        ServerName = server,
        DisplayName = server,
        AuthenticationType = AuthenticationTypes.SqlServer,
    };

    private static ServerMetadata ServerFacts(string server) => new()
    {
        ServerName = server,
        ProductVersion = "16.0.1000.6",
        Edition = "Developer Edition (64-bit)",
    };

    private static DatabaseMetadata Facts(string database) => new()
    {
        Name = database,
        CompatibilityLevel = 160,
        CollationName = "SQL_Latin1_General_CP1_CI_AS",
    };

    private static void SetSeams(QuerySessionControl session)
    {
        session.ServerMetadataFetcher = (text, _) =>
            Task.FromResult(ServerFacts(new SqlConnectionStringBuilder(text).DataSource));
        session.DatabaseMetadataFetcher = (text, _, _) =>
            Task.FromResult(Facts(new SqlConnectionStringBuilder(text).InitialCatalog));
        session.ServerUtcOffsetFetcher = (_, _) => Task.CompletedTask;
    }

    /// <summary>Starts a connect with its own login, the way the dialog hands one over.</summary>
    private static Task<bool> StartConnect(QuerySessionControl session, string server, string login,
        ICredentialService? credentials = null) =>
        session.UseConnectionAsync(Sql(server), "master", ["master", "Sales", "Other"],
            credentials ?? new SessionCredentialService(new InMemoryCredentialService(), server, (login, "password")));

    private static void Connect(QuerySessionControl session, string server, string login,
        ICredentialService? credentials = null)
    {
        SetSeams(session);
        Pump(StartConnect(session, server, login, credentials));
    }

    private static void Pump(Task<bool> connect)
    {
        for (var i = 0; i < 100 && !connect.IsCompleted; i++)
            Dispatcher.UIThread.RunJobs();
        Assert.True(connect.IsCompleted, "the connect did not finish: a server fact, offset or database fetch is still out");
        Assert.True(connect.Result, "the connect was refused: its login could not be read");
    }

    /// <summary>Holds the next capture until <see cref="Land"/>, noting the connection strings asked for.</summary>
    private static TaskCompletionSource<string?> HoldCapture(QuerySessionControl session, out List<string> ran)
    {
        var answer = new TaskCompletionSource<string?>();
        var asked = new List<string>();
        session.CapturePlan = (text, _, _, _, _, _, _, _) =>
        {
            asked.Add(text);
            return answer.Task;
        };
        ran = asked;
        return answer;
    }

    private static void Capture(QuerySessionControl session)
    {
        session.FindControl<TextEditor>("QueryEditor")!.Text = "select 1;";
        Click(session, "ExecuteEstButton");
    }

    private static void Land(TaskCompletionSource<string?> answer)
    {
        answer.SetResult(SessionHarness.SamplePlanXml());
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(QuerySessionControl session, string button)
    {
        var target = session.FindControl<Button>(button)!;
        // A raised event reaches a disabled button too, which a user's click does not.
        Assert.True(target.IsEnabled, $"{button} is disabled");
        target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static QueryStorePlan SamplePlan() => new()
    {
        QueryId = 7,
        PlanId = 9,
        QueryText = "select 1;",
        PlanXml = SessionHarness.SamplePlanXml(),
    };

    private static PlanViewerControl SelectedViewer(QuerySessionControl session) =>
        (PlanViewerControl)((TabItem)SessionHarness.Strip(session).SelectedItem!).Content!;

    /// <summary>The session's own server facts: a viewer with nothing of its own reads them.</summary>
    private static ServerMetadata? SessionFacts(QuerySessionControl session) =>
        session.MetadataFor(new PlanViewerControl());

    private static string? Label(PlanViewerControl viewer) =>
        viewer.FindControl<TextBlock>("PlanServerLabel")!.Text;

    private static void AssertRunsOn(string? connectionString, string server, string login, string database)
    {
        var parsed = new SqlConnectionStringBuilder(connectionString);
        Assert.Equal((server, login, database), (parsed.DataSource, parsed.UserID, parsed.InitialCatalog));
    }
}
