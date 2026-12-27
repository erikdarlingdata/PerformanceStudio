using System.Data;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlanViewer.App.Controls;
using PlanViewer.App.Mcp;
using PlanViewer.Cli.Commands;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>A Query Store plan whose XML is NULL stays in the list, and each place says so.</summary>
public class QueryStoreNoPlanTests
{
    private static QueryStorePlan NoPlan(string module = "") => new()
    {
        QueryId = 1,
        PlanId = 2,
        QueryHash = "0x1AB2C3D4",
        QueryText = "SELECT 1",
        PlanXml = "",
        ModuleName = module,
        CountExecutions = 7
    };

    [Fact]
    public async Task ARowWithNoStoredPlanKeepsItsNumbers()
    {
        var table = new DataTable();
        object[] row = [1L, 2L, "SELECT 1", DBNull.Value, 1d, 1d, 1d, 1d, 1d, 1d, 7L, 7L, 7L, 7L, 7L, 7L, 7L,
            DateTimeOffset.UnixEpoch, "0x01", "0x02", "", "Regular"];
        for (var i = 0; i < row.Length; i++)
            table.Columns.Add($"c{i}", i == 3 ? typeof(string) : row[i].GetType());
        table.Rows.Add(row);

        var plan = Assert.Single(await QueryStoreService.ReadTopPlansAsync(
            table.CreateDataReader(), TestContext.Current.CancellationToken));

        Assert.Equal("", plan.PlanXml);
        Assert.Equal(7, plan.CountExecutions);
    }

    [Fact]
    public void TheMcpRowSaysNoPlanIsStored_AndOpensNoSession()
    {
        var manager = new PlanSessionManager();

        var row = JsonSerializer.SerializeToElement(McpQueryStoreTools.OpenPlan(
            NoPlan(), "db1", "server", serverMetadata: null, manager, new PlanOperations(manager),
            manager.BeginMcpCall(), new List<string>(), TestContext.Current.CancellationToken));

        Assert.False(row.GetProperty("loaded").GetBoolean());
        Assert.Equal(McpQueryStoreTools.NoStoredPlan, row.GetProperty("load_error").GetString());
        Assert.Equal("", row.GetProperty("session_id").GetString());
        Assert.Equal(7, row.GetProperty("executions").GetInt64());
        Assert.Empty(manager.GetAllSessions());
    }

    [Fact]
    public void AddingATabForItSaysWhy_AndAddsNone()
    {
        HeadlessUi.Run(() =>
        {
            var (_, session) = SessionHarness.NewSession();

            var added = session.AddPlanTab("", "SELECT 1", estimated: true, labelOverride: "QS 1 / 2",
                sourceDatabase: null, origin: null, out var failure);

            Assert.False(added);
            Assert.Equal("Couldn't load QS 1 / 2: no plan stored in Query Store.", failure);
            Assert.Empty(SessionHarness.Documents(session));
        });
    }

    [Fact]
    public async Task TheCliWritesItsSummaryRow_AndNoFailureOrPlanFile()
    {
        var directory = Directory.CreateTempSubdirectory("planview-qs-");
        try
        {
            var log = new StringWriter();

            var failed = await QueryStoreCommand.AnalyzePlansAsync(
                [NoPlan("dbo.usp_orders")], "TestServer", "TestDb", "cpu", hoursBack: 24, directory.FullName, outputFormat: "both",
                compact: false, warningsOnly: false, AnalyzerConfig.Default, serverMetadata: null, log);

            Assert.Equal(0, failed);
            var file = Assert.Single(directory.GetFiles());
            Assert.Equal(QueryStoreCommand.SummaryFileName, file.Name);
            var row = Assert.Single(await File.ReadAllLinesAsync(file.FullName, TestContext.Current.CancellationToken),
                line => line.EndsWith("no plan stored", StringComparison.Ordinal));
            Assert.Contains(" dbo.usp_orders ", row);
            Assert.Contains("no plan stored", log.ToString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void LoadPlanInHistorySaysNoPlanIsStored_AndAsksForNoTab()
    {
        HeadlessUi.Run(() =>
        {
            var history = SessionHarness.NewHistory();
            var rows = new List<QueryStoreHistoryRow>
            {
                new() { QueryPlanHash = "0x000A", IntervalStartUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) }
            };
            history.GetType().GetField("_historyData", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(history, rows);
            var grid = history.FindControl<DataGrid>("HistoryDataGrid")!;
            grid.ItemsSource = rows;
            grid.SelectedIndex = 0;
            history.PlanFetcher = (_, _) => Task.FromResult<QueryStorePlan?>(NoPlan());
            var asked = false;
            history.PlanLoadRequested += (_, _) => asked = true;

            grid.RaiseEvent(new Avalonia.Input.ContextRequestedEventArgs());
            grid.ContextMenu!.Items.OfType<MenuItem>().First()
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            Assert.Equal("No plan stored in Query Store", history.FindControl<TextBlock>("StatusText")!.Text);
            Assert.False(asked);
        });
    }
}
