using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Mcp;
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
    public void AnOpenTransactionIsSaidInTheTabOfTheRun(bool hasPlan)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            session.CapturePlan = (_, _, _, _, _, _, _, run) =>
            {
                session.NoteOpenTransaction(run);
                return Task.FromResult(hasPlan ? SessionHarness.SamplePlanXml() : null);
            };
            session.FindControl<TextEditor>("QueryEditor")!.Text = "begin tran;";

            Click(session, "ExecuteButton");

            if (hasPlan)
            {
                var viewer = SelectedViewer(session);
                Assert.True(viewer.FindControl<Border>("RunMessageBanner")!.IsVisible);
                Assert.Equal(ActualPlanExecutor.OpenTransactionRollsBack,
                    viewer.FindControl<SelectableTextBlock>("RunMessageText")!.Text);
            }
            else
            {
                Assert.Contains(session.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text?.EndsWith(ActualPlanExecutor.OpenTransactionRollsBack) == true);
            }
        });
    }

    [Theory]
    [InlineData("ExecuteButton", true, true)]
    [InlineData("ExecuteButton", false, false)]
    [InlineData("ExecuteEstButton", true, false)]
    public void ACancelledActualRunSaysWhatStaysOnceItIsConnected(string button, bool connects, bool says)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var held = HoldRuns(session, connects);
            session.FindControl<TextEditor>("QueryEditor")!.Text = "delete dbo.t;";
            Click(session, button);

            SessionHarness.CancelExecution(session);
            held.Single().TrySetCanceled();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(says ? ActualPlanExecutor.CancelledRun : "",
                session.FindControl<TextBlock>("StatusText")!.Text ?? "");
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACancelledGetActualPlanSaysWhatStaysOnceItIsConnected(bool connects)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            session.OnQueryStorePlansSelected(grid, [SamplePlan()]);
            var held = HoldRuns(session, connects);
            session.ConfirmRun = (_, _) => Task.FromResult(true);
            Click(session, "GetActualPlanButton");

            SessionHarness.CancelExecution(session);
            held.Single().TrySetCanceled();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(connects ? ActualPlanExecutor.CancelledRun : "",
                session.FindControl<TextBlock>("StatusText")!.Text ?? "");
        });
    }

    /* The plan has @p with the runtime values 1 and second for two statements. */
    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public void RunReproChecksTheValuesBeforeItAsks(int second)
    {
        WithSession(session =>
        {
            static string Batch(int value) =>
                "<Batch><Statements><StmtSimple StatementText=\"DELETE dbo.t WHERE a = @p\" StatementCompId=\"1\" StatementId=\"1\" StatementType=\"DELETE\"><QueryPlan>" +
                "<RelOp NodeId=\"0\" PhysicalOp=\"Table Scan\" LogicalOp=\"Table Scan\"><TableScan /></RelOp><ParameterList>" +
                $"<ColumnReference Column=\"@p\" ParameterDataType=\"int\" ParameterCompiledValue=\"(9)\" ParameterRuntimeValue=\"({value})\" />" +
                "</ParameterList></QueryPlan></StmtSimple></Statements></Batch>";
            var plan = "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence>" +
                Batch(1) + Batch(second) + "</BatchSequence></ShowPlanXML>";

            Connect(session, ServerA, "loginA");
            var runs = 0;
            session.CapturePlan = (_, _, _, _, _, _, _, _) => { runs++; return Task.FromResult<string?>(plan); };
            session.FindControl<TextEditor>("QueryEditor")!.Text = "DELETE dbo.t WHERE a = @p";
            Click(session, "ExecuteButton");
            string? asked = null;
            session.ConfirmRun = (_, message) => { asked = message; return Task.FromResult(false); };

            Click(session, "GetActualPlanButton");

            Assert.Equal(1, runs);
            if (second == 1)
            {
                Assert.Matches("@p.*1.*9", asked);
            }
            else
            {
                Assert.Null(asked);
                Assert.Contains("@p", session.FindControl<TextBlock>("StatusText")!.Text);
            }
        });
    }

    /* The second batch does not compile, because @id is a variable of the first. The plan has the first
       batch only, with the value of its variable. */
    [Fact]
    public void RunReproDoesNotGiveABatchTheVariableOfTheBatchBefore()
    {
        const string plan =
            "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements>" +
            "<StmtSimple StatementText=\"DELETE dbo.t WHERE id = @id\" StatementCompId=\"2\" StatementId=\"1\" StatementType=\"DELETE\"><QueryPlan>" +
            "<RelOp NodeId=\"0\" PhysicalOp=\"Table Scan\" LogicalOp=\"Table Scan\"><TableScan /></RelOp><ParameterList>" +
            "<ColumnReference Column=\"@id\" ParameterDataType=\"int\" ParameterRuntimeValue=\"(1)\" />" +
            "</ParameterList></QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";

        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var runs = 0;
            session.CapturePlan = (_, _, _, _, _, _, _, _) =>
            {
                runs++;
                throw new CaptureFailedException(Failure, plan, new InvalidOperationException());
            };
            session.FindControl<TextEditor>("QueryEditor")!.Text =
                "DECLARE @id int = 1; DELETE dbo.t WHERE id = @id\nGO\nDELETE dbo.u WHERE id = @id";
            Click(session, "ExecuteButton");
            var asked = false;
            session.ConfirmRun = (_, _) => { asked = true; return Task.FromResult(true); };

            Click(session, "GetActualPlanButton");

            Assert.False(asked);
            Assert.Equal(1, runs);
            Assert.Contains("@id", session.FindControl<TextBlock>("StatusText")!.Text);

            var viewer = SelectedViewer(session);
            foreach (var script in new[]
                     { CopyRepro(session), McpPlanTools.GetReproScript(PlanSessionManager.Instance, viewer.McpSessionId) })
            {
                Assert.Contains("A batch reads a name that it does not declare: @id.", script);
                Assert.Contains("N'DELETE dbo.u WHERE id = @id'", script);
                Assert.Contains("@id = ?;", script);
                Assert.DoesNotContain("@id = 1;", script[script.IndexOf("sp_executesql", StringComparison.Ordinal)..]);
            }
        });
    }

    [Fact]
    public void ARunThatEndsAfterTheNewerOneLeavesItsMessage()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var held = HoldRuns(session);
            session.FindControl<TextEditor>("QueryEditor")!.Text = "delete dbo.t;";
            Click(session, "ExecuteButton");
            Click(session, "ExecuteButton");
            held[1].SetResult(SessionHarness.SamplePlanXml());
            Dispatcher.UIThread.RunJobs();
            var status = session.FindControl<TextBlock>("StatusText")!;
            Assert.Contains("Actual plan captured", status.Text);

            held[0].TrySetCanceled();
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("Actual plan captured", status.Text);
        });
    }

    [Fact]
    public void ARunThatEndsLateDoesNotTakeTheNoteFromTheNewerOne()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            using var older = new CancellationTokenSource();
            session.CapturePlan = (_, _, _, _, _, _, _, run) =>
            {
                session.NoteOpenTransaction(run);
                session.NoteOpenTransaction(older.Token);
                return Task.FromResult<string?>(SessionHarness.SamplePlanXml());
            };
            session.FindControl<TextEditor>("QueryEditor")!.Text = "begin tran;";

            Click(session, "ExecuteButton");

            Assert.Equal(ActualPlanExecutor.OpenTransactionRollsBack,
                SelectedViewer(session).FindControl<SelectableTextBlock>("RunMessageText")!.Text);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACancelledRunFromAPlanFileSaysWhatStaysOnceItsQueryStarted(bool ran)
    {
        HeadlessUi.Run(() =>
        {
            var (window, _) = SessionHarness.NewSession();
            try
            {
                using var run = new CancellationTokenSource();
                var progress = new PlanViewer.App.Helpers.CaptureProgressPanel(window, "Executing query...", run);
                var tab = window.AddLoadingTab("Actual Plan", progress.Root, run);
                run.Cancel();

                var ended = window.EndCancelledCaptureAsync(tab, ran);
                Dispatcher.UIThread.RunJobs();

                Assert.True(ended.IsCompletedSuccessfully);
                var said = window.OwnedWindows
                    .SelectMany(w => w.GetLogicalDescendants().OfType<TextBlock>())
                    .Any(t => t.Text == ActualPlanExecutor.CancelledRun);
                Assert.Equal(ran, said);
            }
            finally
            {
                foreach (var dialog in window.OwnedWindows.ToList())
                    dialog.Close();
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    [Theory]
    [InlineData("ExecuteButton", true)]
    [InlineData("ExecuteButton", false)]
    [InlineData("GetActualPlanButton", true)]
    [InlineData("GetActualPlanButton", false)]
    public void ARunThatEndsWithNoPlanLeavesNoNoteBehind(string button, bool fails)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            session.OnQueryStorePlansSelected(grid, [SamplePlan()]);
            session.ConfirmRun = (_, _) => Task.FromResult(true);
            session.FindControl<TextEditor>("QueryEditor")!.Text = "select 1;";
            /* A login that fails never connects, and neither does a script with nothing to run. */
            var ran = 0;
            session.CapturePlan = (_, _, _, _, _, _, _, _) =>
            {
                ran++;
                return fails
                    ? Task.FromException<string?>(new System.InvalidOperationException("Login failed."))
                    : Task.FromResult<string?>(null);
            };

            Click(session, button);

            Assert.Equal(1, ran);
            Assert.Equal(0, session.HeldRunNotes);
        });
    }

    /* The executor says that a transaction is open just before it hands the plan back, so a throw
       while the plan goes on screen leaves that note with nothing to take it. */
    [Theory]
    [InlineData("ExecuteButton")]
    [InlineData("GetActualPlanButton")]
    public void ARunWhosePlanCannotBeShownLeavesNoNoteBehind(string button)
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            session.OnQueryStorePlansSelected(grid, [SamplePlan()]);
            session.ConfirmRun = (_, _) => Task.FromResult(true);
            session.FindControl<TextEditor>("QueryEditor")!.Text = "begin tran;";
            TabItem? loading = null;
            var threw = false;
            session.CapturePlan = (_, _, _, _, _, _, connected, run) =>
            {
                connected();
                session.NoteOpenTransaction(run);
                // The run's loading tab, which its plan goes into.
                loading = (TabItem)session.FindControl<TabControl>("SubTabControl")!.SelectedItem!;
                loading.PropertyChanged += (_, e) =>
                {
                    if (!threw && e.Property == ContentControl.ContentProperty && e.NewValue is PlanViewerControl)
                    {
                        threw = true;
                        throw new System.InvalidOperationException("The plan would not show.");
                    }
                };
                return Task.FromResult<string?>(SessionHarness.SamplePlanXml());
            };

            Click(session, button);

            Assert.True(threw, "nothing threw while the plan went on screen");
            // The run's report, which takes the note, was never reached.
            var viewer = Assert.IsType<PlanViewerControl>(loading!.Content);
            Assert.False(viewer.FindControl<Border>("RunMessageBanner")!.IsVisible);
            Assert.Equal(0, session.HeldRunNotes);
        });
    }

    /* Each run waits on its own source, which the test ends. */
    private static List<TaskCompletionSource<string?>> HoldRuns(QuerySessionControl session, bool connects = true)
    {
        var held = new List<TaskCompletionSource<string?>>();
        session.CapturePlan = (_, _, _, _, _, _, connected, _) =>
        {
            if (connects)
                connected();
            held.Add(new TaskCompletionSource<string?>());
            return held[^1].Task;
        };
        return held;
    }

    [Fact]
    public void TheRunReproQuestionNamesItsActionOnItsTitleAndButton()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            var grid = session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false);
            session.OnQueryStorePlansSelected(grid, [SamplePlan()]);
            var owner = (Window)TopLevel.GetTopLevel(session)!;

            Click(session, "GetActualPlanButton");
            Dispatcher.UIThread.RunJobs();

            var dialog = owner.OwnedWindows.Single();
            try
            {
                Assert.Equal("Run Repro", dialog.Title);
                Assert.Equal(["Run Query", "Cancel"], dialog.GetVisualDescendants().OfType<Button>()
                    .Select(button => button.Content as string));
                Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text?.Contains("Continue?") == true);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void AQueryStoreTabNamesItsDatabaseWithoutASeparator()
    {
        WithSession(session =>
        {
            Connect(session, ServerA, "loginA");
            session.AddQueryStoreDocument(
                session.NewQueryStoreGrid("Sales", ["master", "Sales"], supportsWaitStats: false), "Sales");
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(session.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == "Query Store for Sales");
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
                "a-rather-long-server-name.example.internal", "TheDatabaseYouPicked",
                new PlanViewer.Core.Services.PlanDatabaseChoice("TheDatabaseOfThePlan", IsKnown: false, null));
            _ = ConfirmationDialog.ShowAsync(owner, "Run Repro",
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
        session.CapturePlan = (_, _, _, _, _, _, _, _) => Task.FromException<string?>(new CaptureFailedException(
            Failure, SessionHarness.SamplePlanXml(), new System.InvalidOperationException()));

    private static void AssertShowsTheFailure(QuerySessionControl session)
    {
        Assert.Contains("run failed", session.FindControl<TextBlock>("StatusText")!.Text);
        var viewer = SelectedViewer(session);
        Assert.True(viewer.FindControl<Border>("RunMessageBanner")!.IsVisible);
        Assert.Equal(Failure, viewer.FindControl<SelectableTextBlock>("RunMessageText")!.Text);
    }
}
