using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A plan tab describes the database its plan came from, not whatever the session's toolbar shows
/// now. Two paths used to lose that: a plan opened from a Query Store History control was opened
/// without its database, and every tab read the session's single <see cref="ServerMetadata"/>,
/// whose <c>Database</c> follows the toolbar, for its Server Context card, its advice and its
/// text output.
/// </summary>
public class PlanDatabaseContextTests
{
    private static ServerMetadata ServerFacts(string database, int compat) => new()
    {
        ServerName = "unit-test",
        ProductVersion = "16.0.1000.6",
        Edition = "Developer Edition (64-bit)",
        Database = DatabaseFacts(database, compat),
    };

    private static DatabaseMetadata DatabaseFacts(string name, int compat) => new()
    {
        Name = name,
        CompatibilityLevel = compat,
        CollationName = "SQL_Latin1_General_CP1_CI_AS",
    };

    private static QueryStorePlan SamplePlan() => new()
    {
        QueryId = 7,
        PlanId = 9,
        QueryText = "select 1;",
        PlanXml = SessionHarness.SamplePlanXml(),
    };

    /// <summary>
    /// A plan picked in a History control opens against the History control's database, the way a
    /// plan picked in the grid does: Run Repro and the schema lookups follow it, not the toolbar.
    /// </summary>
    [Fact]
    public void AHistoryPlanOpensAgainstTheHistoryControlsDatabase()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                SessionHarness.PretendConnected(session, database: "Toolbar");
                var history = SessionHarness.NewHistory(); // built on "master"

                session.OnHistoryPlanLoadRequested(history, new HistoryPlanLoadEventArgs(SamplePlan()));

                var viewer = (PlanViewerControl)SessionHarness.Documents(session).Single().Content!;
                Assert.Equal("master", viewer.SourceDatabase);
                Assert.Equal("master", new SqlConnectionStringBuilder(viewer.ConnectionString).InitialCatalog);
                Assert.Equal("master", session.ResolveExecutionTarget(viewer).Database);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    /// <summary>
    /// A plan from the toolbar's database keeps that database's facts when the toolbar moves on:
    /// the session replaces <c>Database</c> on its own instance, and the tab holds a copy.
    /// </summary>
    [Fact]
    public void ATabKeepsTheDatabaseFactsItOpenedWithWhenTheToolbarMovesOn()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                SessionHarness.PretendConnected(session, database: "A");
                var sessionFacts = ServerFacts("A", 130);
                SessionHarness.SetServerMetadata(session, sessionFacts);

                SessionHarness.OpenPlanDocuments(session);

                // The toolbar picks another database: what FetchDatabaseMetadataAsync does.
                sessionFacts.Database = DatabaseFacts("C", 160);

                var (analysis, viewer) = session.GetCurrentAnalysisWithViewer();
                Assert.NotNull(viewer);
                Assert.Equal("A", viewer!.Metadata!.Database!.Name);
                Assert.Equal("A", analysis!.ServerContext!.Database!.Name);
                Assert.Equal(130, analysis.ServerContext.Database.CompatibilityLevel);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    /// <summary>
    /// A plan captured from database B, in a session whose toolbar is on A, gives Advice B's facts:
    /// none at all until B's facts arrive (never A's), then B's.
    /// </summary>
    [Fact]
    public void AdviceForAPlanFromAnotherDatabaseGetsThatDatabasesFacts()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                SessionHarness.PretendConnected(session, database: "A");
                SessionHarness.SetServerMetadata(session, ServerFacts("A", 130));

                var fetched = new List<string>();
                var landing = new TaskCompletionSource<DatabaseMetadata>();
                session.DatabaseMetadataFetcher = (connectionString, _, _) =>
                {
                    fetched.Add(new SqlConnectionStringBuilder(connectionString).InitialCatalog);
                    return landing.Task;
                };

                var history = new QueryStoreHistoryControl(connectionString: "", queryHash: "0xABC",
                    queryText: "select 1;", database: "B", serverOffset: new ServerUtcOffset());
                session.OnHistoryPlanLoadRequested(history, new HistoryPlanLoadEventArgs(SamplePlan()));

                // B's facts were asked for on a connection to B, and A's are not shown meanwhile.
                Assert.Equal(new[] { "B" }, fetched);
                var (before, _) = session.GetCurrentAnalysisWithViewer();
                Assert.Null(before!.ServerContext!.Database);

                landing.SetResult(DatabaseFacts("B", 160));
                Dispatcher.UIThread.RunJobs(); // the fetch resumes on the UI thread

                var (after, viewer) = session.GetCurrentAnalysisWithViewer();
                Assert.Equal("B", after!.ServerContext!.Database!.Name);
                Assert.Equal(160, after.ServerContext.Database.CompatibilityLevel);
                // The session's own facts are still A's.
                Assert.Equal("A", SessionServerFacts(session).Database!.Name);
                Assert.Equal("B", viewer!.Metadata!.Database!.Name);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    /// <summary>A case-sensitive server can hold both Sales and sales, with facts of their own.</summary>
    [Fact]
    public void APlanFromADatabaseThatDiffersInCaseGetsItsOwnFacts()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                SessionHarness.PretendConnected(session, database: "Sales");
                SessionHarness.SetServerMetadata(session, ServerFacts("Sales", 130));
                session.DatabaseMetadataFetcher = (_, _, _) => Task.FromResult(DatabaseFacts("sales", 160));

                var history = new QueryStoreHistoryControl(connectionString: "", queryHash: "0xABC",
                    queryText: "select 1;", database: "sales", serverOffset: new ServerUtcOffset());
                session.OnHistoryPlanLoadRequested(history, new HistoryPlanLoadEventArgs(SamplePlan()));
                Dispatcher.UIThread.RunJobs();

                var (analysis, _) = session.GetCurrentAnalysisWithViewer();
                Assert.Equal(160, analysis!.ServerContext!.Database!.CompatibilityLevel);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    /// <summary>
    /// A plan whose source database is the toolbar's own costs no extra fetch.
    /// </summary>
    [Fact]
    public void APlanFromTheToolbarsDatabaseFetchesNothing()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                SessionHarness.PretendConnected(session, database: "A");
                SessionHarness.SetServerMetadata(session, ServerFacts("A", 130));

                var calls = 0;
                session.DatabaseMetadataFetcher = (_, _, _) =>
                {
                    calls++;
                    return Task.FromResult(DatabaseFacts("A", 130));
                };

                var history = new QueryStoreHistoryControl(connectionString: "", queryHash: "0xABC",
                    queryText: "select 1;", database: "A", serverOffset: new ServerUtcOffset());
                session.OnHistoryPlanLoadRequested(history, new HistoryPlanLoadEventArgs(SamplePlan()));

                Assert.Equal(0, calls);
                var (analysis, _) = session.GetCurrentAnalysisWithViewer();
                Assert.Equal("A", analysis!.ServerContext!.Database!.Name);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    /// <summary>
    /// A viewer with no metadata of its own (a plan opened from a file) falls back to the
    /// session's; one that has its own never does.
    /// </summary>
    [Fact]
    public void ThePlansOwnMetadataWinsAndTheSessionsIsTheFallback()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                var sessionFacts = ServerFacts("A", 130);
                SessionHarness.SetServerMetadata(session, sessionFacts);

                var bare = new PlanViewerControl();
                Assert.Same(sessionFacts, session.MetadataFor(bare));

                var own = ServerFacts("B", 160);
                var withOwn = new PlanViewerControl { Metadata = own };
                Assert.Same(own, session.MetadataFor(withOwn));
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    private static ServerMetadata SessionServerFacts(QuerySessionControl session) =>
        (ServerMetadata)typeof(QuerySessionControl)
            .GetField("_serverMetadata", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(session)!;
}
