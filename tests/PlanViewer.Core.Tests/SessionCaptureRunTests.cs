using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>What the session shows when a run fails after plans, or leaves a transaction open (#894).</summary>
public partial class SessionPlanOriginTests
{
    private const string Failure = "Batch 2 of 2 failed. 1 batch ran before it.";

    [Fact]
    public void ARunThatFailsAfterPlansShowsThemUnderTheFailure()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            FailAfterPlans(session);
            session.FindControl<TextEditor>("QueryEditor")!.Text = "select 1;";

            Click(session, "ExecuteButton");

            AssertShowsTheFailure(session);
        });
    }

    [Fact]
    public void AGetActualPlanThatFailsAfterPlansShowsThemUnderTheFailure()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            session.OnQueryStorePlansSelected(grid, [SamplePlan()]);
            var before = SelectedViewer(session);
            FailAfterPlans(session);
            session.ConfirmRun = (_, _) => Task.FromResult(true);

            Click(session, "GetActualPlanButton");

            Assert.NotSame(before, SelectedViewer(session));
            AssertShowsTheFailure(session);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARolledBackTransactionIsSaidInTheTabOfTheRun(bool hasPlan)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            session.CapturePlan = (_, _, _, _, _, _, run) =>
            {
                session.NoteRolledBack(run);
                return Task.FromResult(hasPlan ? SessionHarness.SamplePlanXml() : null);
            };
            session.FindControl<TextEditor>("QueryEditor")!.Text = "begin tran;";

            Click(session, "ExecuteButton");

            if (hasPlan)
            {
                var viewer = SelectedViewer(session);
                Assert.True(viewer.FindControl<Border>("RunMessageBanner")!.IsVisible);
                Assert.Equal(ActualPlanExecutor.OpenTransactionRolledBack,
                    viewer.FindControl<SelectableTextBlock>("RunMessageText")!.Text);
            }
            else
            {
                Assert.Contains(session.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text?.EndsWith(ActualPlanExecutor.OpenTransactionRolledBack) == true);
            }
        });
    }

    [Fact]
    public void TheConfirmationForAChangeSaysItStays()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            var plan = SamplePlan();
            plan.QueryText = "update dbo.t set a = 1;";
            session.OnQueryStorePlansSelected(grid, [plan]);
            var asked = "";
            session.ConfirmRun = (_, message) =>
            {
                asked = message;
                return Task.FromResult(false);
            };

            Click(session, "GetActualPlanButton");

            Assert.Contains("The rows it returns are not shown.", asked);
            Assert.Contains("The statement runs for real and its changes stay.", asked);
        });
    }

    [Fact]
    public void TheLongestConfirmationKeepsItsButtonsInTheDialog()
    {
        WithSession(session =>
        {
            var owner = (Window)TopLevel.GetTopLevel(session)!;
            var target = PlanViewer.App.MainWindow.GetActualPlanTarget(
                "a-rather-long-server-name.example.internal", "TheDatabaseYouPicked", "TheDatabaseOfThePlan");
            _ = ConfirmationDialog.ShowAsync(owner, "Get Actual Plan",
                PlanViewer.App.MainWindow.GetActualPlanConfirmation(target, "delete dbo.t;"));
            Dispatcher.UIThread.RunJobs();
            var dialog = owner.OwnedWindows.Single();
            try
            {
                dialog.UpdateLayout();

                var cancel = dialog.GetVisualDescendants().OfType<Button>().Last();
                var bottom = cancel.TranslatePoint(new Point(0, cancel.Bounds.Height), dialog)!.Value.Y;

                Assert.True(bottom <= dialog.ClientSize.Height,
                    $"the buttons end at {bottom} in a dialog {dialog.ClientSize.Height} high");
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    private static void FailAfterPlans(QuerySessionControl session) =>
        session.CapturePlan = (_, _, _, _, _, _, _) => Task.FromException<string?>(new CaptureFailedException(
            Failure, SessionHarness.SamplePlanXml(), new System.InvalidOperationException()));

    private static void AssertShowsTheFailure(QuerySessionControl session)
    {
        Assert.Contains("run failed", session.FindControl<TextBlock>("StatusText")!.Text);
        var viewer = SelectedViewer(session);
        Assert.True(viewer.FindControl<Border>("RunMessageBanner")!.IsVisible);
        Assert.Equal(Failure, viewer.FindControl<SelectableTextBlock>("RunMessageText")!.Text);
    }
}
