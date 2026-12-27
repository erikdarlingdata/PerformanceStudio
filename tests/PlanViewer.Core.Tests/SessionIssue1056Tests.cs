using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>The session's part of #1056: repeat counts, plans that do not load, and closing tabs.</summary>
public partial class SessionPlanOriginTests
{
    [Theory]
    [InlineData("DELETE dbo.T\nGO 5\nSELECT 2", 5)]
    [InlineData("DELETE dbo.T\nGO\nSELECT 2", 1)]
    [InlineData("DELETE dbo.T\nGO 0\nSELECT 2", 0)]
    public void ExecuteCurrentBatchRunsItAsOftenAsTheScriptSays(string script, int times)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var ran = new List<string>();
            session.CapturePlan = (_, _, text, _, _, _, _, _) =>
            {
                ran.Add(text);
                return Task.FromResult<string?>(SessionHarness.SamplePlanXml());
            };
            session.QueryEditor.Text = script;
            session.QueryEditor.CaretOffset = 0;

            Choose(session.QueryEditor.TextArea.ContextMenu!, "Execute Current Batch");

            var batches = ran.SelectMany(text => SqlBatchSplitter.Split(text)).ToList();
            Assert.Equal(times, batches.Sum(b => b.Repeat));
            Assert.All(batches, b => Assert.Equal("DELETE dbo.T", b.Text));
        });
    }

    [Fact]
    public void ACapturedPlanThatDoesNotLoadIsNotReportedAsCaptured()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            const string broken = "<ShowPlanXML><unclosed>";
            var next = SessionHarness.SamplePlanXml();
            session.CapturePlan = (_, _, _, _, _, _, _, _) => Task.FromResult<string?>(next);
            session.QueryEditor.Text = "select 1;";
            Click(session, "ExecuteButton");
            Assert.True(session.FindControl<Button>("HumanAdviceButton")!.IsEnabled);

            next = broken;
            Click(session, "ExecuteButton");

            var viewer = SelectedViewer(session);
            Assert.NotNull(viewer.LastLoadError);
            Assert.Equal(broken, viewer.RawXml);
            Assert.DoesNotContain("captured", session.FindControl<TextBlock>("StatusText")!.Text);
            Assert.False(session.FindControl<Button>("HumanAdviceButton")!.IsEnabled);
            Assert.False(session.FindControl<Button>("RobotAdviceButton")!.IsEnabled);
            // The plan's own menu asks here too, and the good plan beside it must not answer for it.
            Assert.Null(session.GetCurrentAnalysisWithViewer().Analysis);
            Assert.Single(session.GetPlanTabs());

            foreach (var command in new[] { "HumanAdvice_Click", "RobotAdvice_Click" })
            {
                session.FindControl<TextBlock>("StatusText")!.Text = "";
                typeof(QuerySessionControl).GetMethod(command, BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(session, [viewer, new RoutedEventArgs()]);
                Assert.Contains("could not be loaded", session.FindControl<TextBlock>("StatusText")!.Text);
            }
        });
    }

    [Theory]
    [InlineData("Close All Tabs")]
    [InlineData("Close Other Tabs")]
    public void ABulkCloseTakesCaptureTabsAndCancelsTheRun(string command)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var plan = SessionHarness.OpenPlanDocuments(session)[0];

            // One capture that ended with no plan, then one that is still running.
            session.CapturePlan = (_, _, _, _, _, _, _, _) => Task.FromResult<string?>(null);
            session.QueryEditor.Text = "select 1;";
            Click(session, "ExecuteButton");
            var running = new TaskCompletionSource<string?>();
            var token = default(System.Threading.CancellationToken);
            session.CapturePlan = (_, _, _, _, _, _, connected, run) =>
            {
                connected();
                token = run;
                return running.Task;
            };
            Click(session, "ExecuteButton");
            Assert.Equal(3, SessionHarness.Documents(session).Count);

            Choose(((StackPanel)plan.Header!).ContextMenu!, command);

            Assert.True(token.IsCancellationRequested);
            var left = command == "Close All Tabs" ? new List<TabItem>() : [plan];
            Assert.Equal(left, SessionHarness.Documents(session));

            running.SetCanceled(token);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(left, SessionHarness.Documents(session));
            Assert.Equal(ActualPlanExecutor.CancelledRun, session.FindControl<TextBlock>("StatusText")!.Text);
        });
    }

    [Fact]
    public void ABulkCloseLeavesASchemaTab()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var plan = SessionHarness.OpenPlanDocuments(session)[0];
            session.AddSchemaTab("Table x", "SELECT 1", isSql: false);

            Choose(((StackPanel)plan.Header!).ContextMenu!, "Close All Tabs");

            Assert.DoesNotContain(plan, SessionHarness.Documents(session));
            Assert.Single(SessionHarness.Documents(session));
        });
    }

    [Theory]
    [InlineData("dbo.Orders", "[Reporting].[dbo].[Orders]")]
    [InlineData("Orders", "[Reporting]..[Orders]")]
    [InlineData("Sales.dbo.Orders", "[Sales].[dbo].[Orders]")]
    public void TheSchemaMenuNamesTheDatabaseOfTheUse(string table, string shown)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            Assert.Equal(["Show Indexes for " + shown, "Show Table Definition for " + shown],
                SchemaMenu(session, $"USE Reporting;\nGO\nSELECT * FROM {table};"));
        });
    }

    /// <summary>Azure SQL Database refuses a USE of another database, so the script never reads there.
    /// A Managed Instance follows it.</summary>
    [Theory]
    [InlineData("made-up.database.windows.net", 5, "[dbo].[Orders]")]
    [InlineData("made-up.database.windows.net", null, "[dbo].[Orders]")]
    [InlineData("mi.a1b2c3.database.windows.net", 8, "[Reporting].[dbo].[Orders]")]
    public void TheSchemaMenuFollowsAUseOnlyWhereTheServerDoes(string server, int? edition, string shown)
    {
        WithSession(session =>
        {
            ConnectTo(session, server, edition);
            Assert.Equal(["Show Indexes for " + shown, "Show Table Definition for " + shown],
                SchemaMenu(session, "USE Reporting;\nGO\nSELECT * FROM dbo.Orders;"));
        });
    }

    /// <summary>
    /// The two Execute items name the database they run in when the lookups beside them read
    /// another one. The part from the cursor on leaves out a USE before it.
    /// </summary>
    [Theory]
    [InlineData("SELECT * FROM dbo.Orders;", null, null)]
    [InlineData("USE Reporting;\nGO\nSELECT * FROM dbo.Orders;", "my_db", "my_db")]
    [InlineData("SELECT * FROM Reporting.dbo.Orders;", "my_db", "my_db")]
    [InlineData("USE my_db;\nGO\nSELECT * FROM dbo.Orders;", null, null)]
    [InlineData("USE Reporting;\nSELECT * FROM dbo.Orders;", null, "my_db")]
    [InlineData("USE Sales;\nGO\nUSE Reporting;\nSELECT * FROM Sales.dbo.Orders;", "Reporting", "my_db")]
    [InlineData("SELECT * FROM Remote.Reporting.dbo.Orders;", null, null)]
    [InlineData("USE [a]]b];\nSELECT * FROM Sales.dbo.Orders;", "a]]b", "my_db")]
    [InlineData("USE reporting;\nSELECT * FROM Reporting.dbo.Orders;", "reporting", "my_db")]
    public void TheExecuteItemsNameTheirDatabaseWhenTheLookupsReadAnother(string script, string? batch, string? cursor)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            typeof(QuerySessionControl).GetField("_selectedDatabase", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(session, "my_db");
            // The first menu leaves its name behind unless each opening writes the items again.
            SchemaMenu(session, "USE Other;\nGO\nSELECT * FROM dbo.Orders;");
            SchemaMenu(session, script);

            void Names(string item, string? database)
            {
                var header = session.QueryEditor.TextArea.ContextMenu!.Items.OfType<MenuItem>()
                    .Select(i => i.Header?.ToString()).Single(h => h?.StartsWith(item) == true)!;
                // An underscore in a header is an access key unless it is doubled.
                if (database == null) Assert.Equal(item, header);
                else Assert.Contains($"[{database.Replace("_", "__")}]", header);
            }

            Names("Execute Current Batch", batch);
            Names("Execute from Cursor", cursor);
        });
    }

    /// <summary>The lookups the editor's menu offers with the caret on Orders.</summary>
    private static List<string?> SchemaMenu(QuerySessionControl session, string script)
    {
        session.QueryEditor.Text = script;
        session.QueryEditor.CaretOffset = script.IndexOf("Orders", StringComparison.Ordinal);

        typeof(QuerySessionControl)
            .GetMethod("OnContextMenuOpening", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, [null, new CancelEventArgs()]);

        return session.QueryEditor.TextArea.ContextMenu!.Items.OfType<MenuItem>()
            .Where(item => item.IsVisible && item.Header?.ToString()?.StartsWith("Show ") == true)
            .Select(item => item.Header!.ToString())
            .ToList();
    }

    /// <summary>Run Repro of a repeated batch asks with the count in it.</summary>
    [Fact]
    public void RunReproSaysHowOftenARepeatedBatchRuns()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            session.CapturePlan = (_, _, _, _, _, _, _, _) =>
                Task.FromResult<string?>(SessionHarness.SamplePlanXml());
            session.QueryEditor.Text = "DELETE dbo.T\nGO 7\nSELECT 2";
            session.QueryEditor.CaretOffset = 0;
            Choose(session.QueryEditor.TextArea.ContextMenu!, "Execute Current Batch");
            var asked = new List<string>();
            session.ConfirmRun = (_, message) =>
            {
                asked.Add(message);
                return Task.FromResult(false);
            };

            Click(session, "GetActualPlanButton");

            Assert.Contains("7 times", Assert.Single(asked));
        });
    }

    private static void Choose(ContextMenu menu, string header)
    {
        menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
}
