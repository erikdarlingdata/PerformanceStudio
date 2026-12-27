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

    [Fact]
    public void TheSchemaMenuNamesTheDatabaseOfTheUse()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            session.QueryEditor.Text = "USE Reporting;\nGO\nSELECT * FROM dbo.Orders;";
            session.QueryEditor.CaretOffset = session.QueryEditor.Text.IndexOf("Orders", StringComparison.Ordinal);

            typeof(QuerySessionControl)
                .GetMethod("OnContextMenuOpening", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(session, [null, new CancelEventArgs()]);

            Assert.Contains(session.QueryEditor.TextArea.ContextMenu!.Items.OfType<MenuItem>(),
                item => item.IsVisible && item.Header?.ToString()?.EndsWith("[Reporting].[dbo].[Orders]") == true);
        });
    }

    private static void Choose(ContextMenu menu, string header)
    {
        menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
}
