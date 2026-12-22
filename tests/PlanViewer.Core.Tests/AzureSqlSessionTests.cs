using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A query session asks the plan's own server whether it can <c>USE</c> another database (#1019):
/// for a capture, for Get Actual Plan, for Copy Repro and for the MCP repro script, also after
/// the toolbar has moved to another server.
/// </summary>
public partial class SessionPlanOriginTests
{
    [Theory]
    // A box server, whatever its name.
    [InlineData("sql2022", 3, true)]
    [InlineData("made-up.database.windows.net", 3, true)]
    // Azure SQL Database, public and sovereign, by its answer and by its name.
    [InlineData("made-up.database.windows.net", 5, false)]
    [InlineData("made-up.database.usgovcloudapi.net", 5, false)]
    [InlineData("made-up.database.chinacloudapi.cn", null, false)]
    [InlineData("sql.contoso.example", 5, false)]
    // Managed Instance.
    [InlineData("mi.a1b2c3.database.windows.net", 8, true)]
    [InlineData("mi.a1b2c3.database.windows.net", null, true)]
    public void APlansScriptsFollowItsOwnServer(string server, int? edition, bool canUse)
    {
        WithSession(session =>
        {
            var captured = new List<bool>();
            int? forTheTimeZone = null;
            ConnectTo(session, server, edition, holder => forTheTimeZone = holder);
            session.CapturePlan = (_, _, _, _, _, isAzureSqlDb, _, _) =>
            {
                captured.Add(isAzureSqlDb);
                return Task.FromResult<string?>(SessionHarness.SamplePlanXml());
            };
            session.ConfirmRun = (_, _) => Task.FromResult(true);
            Capture(session);
            var planTab = SessionHarness.Strip(session).SelectedItem;
            var viewer = SelectedViewer(session);

            // The toolbar moves to a server of the other kind.
            ConnectTo(session, canUse ? "other.database.windows.net" : "other-box", canUse ? 5 : 3);
            SessionHarness.Strip(session).SelectedItem = planTab;
            Dispatcher.UIThread.RunJobs();

            var window = (Window)TopLevel.GetTopLevel(session)!;
            HeadlessUi.WaitFor(window.Clipboard!.ClearAsync());
            Click(session, "CopyReproButton");
            string? copied = null;
            HeadlessUi.WaitUntil(() =>
            {
                var read = ClipboardHelper.TryGetTextAsync(window);
                HeadlessUi.WaitFor(read);
                return (copied = read.Result) != null;
            }, "no repro script was copied");

            var mcpId = (string)typeof(PlanViewerControl)
                .GetField("_mcpSessionId", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)!.GetValue(viewer)!;
            var fromMcp = McpPlanTools.GetReproScript(PlanSessionManager.Instance, mcpId);

            Click(session, "GetActualPlanButton");

            Assert.Equal(canUse, copied!.Contains("USE [TestDB]"));
            Assert.Equal(canUse, fromMcp.Contains("USE [TestDB]"));
            Assert.Equal([!canUse, !canUse], captured);
            // One read of the edition serves the server's facts and the time zone.
            Assert.Equal(edition, forTheTimeZone);
        });
    }

    /// <summary>A plan that get_query_store_top opened follows its server in the same way.</summary>
    [Theory]
    [InlineData("sql2022", 3, true)]
    [InlineData("made-up.database.windows.net", 5, false)]
    [InlineData("made-up.database.windows.net", null, false)]
    [InlineData("sql.contoso.example", 5, false)]
    [InlineData("mi.a1b2c3.database.windows.net", 8, true)]
    public void AQueryStorePlansMcpScriptFollowsItsServer(string server, int? edition, bool canUse)
    {
        var manager = new PlanSessionManager();
        McpQueryStoreTools.OpenPlan(
            new QueryStorePlan { QueryId = 1, PlanId = 2, QueryText = "SELECT 1;", PlanXml = SessionHarness.SamplePlanXml() },
            "TestDB", server, edition == null ? null : new ServerMetadata { EngineEdition = edition },
            manager, new PlanOperations(manager), manager.BeginMcpCall(), [],
            TestContext.Current.CancellationToken);

        var script = McpPlanTools.GetReproScript(manager, Assert.Single(manager.GetAllSessions()).SessionId);

        Assert.Contains("SELECT 1", script);
        Assert.Equal(canUse, script.Contains("USE [TestDB]"));
    }

    /// <summary>Connects to a server that answers with <paramref name="edition"/>, or whose facts
    /// cannot be read when that is null.</summary>
    private static void ConnectTo(QuerySessionControl session, string server, int? edition,
        Action<int?>? offsetAsked = null)
    {
        SetSeams(session);
        session.ServerMetadataFetcher = _ => edition == null
            ? Task.FromException<ServerMetadata>(new InvalidOperationException("no facts"))
            : Task.FromResult(new ServerMetadata
            {
                ServerName = server,
                ProductVersion = "16.0.1000.6",
                EngineEdition = edition,
            });
        session.ServerUtcOffsetFetcher = (_, holder) =>
        {
            offsetAsked?.Invoke(holder.EngineEdition);
            return Task.CompletedTask;
        };
        Pump(StartConnect(session, server, "login"));
    }
}
