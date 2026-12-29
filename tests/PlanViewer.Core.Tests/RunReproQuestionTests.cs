using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Run Repro on a plan file, from the click to the run: the values are checked first, and the question
/// names them. The connection dialog saves its server, so this is serial with the tests that write
/// the same file.
/// </summary>
[Collection("SettingsFileStore serial")]
public class RunReproQuestionTests
{
    private const string Query = "DELETE dbo.t WHERE a = @p";

    private static string Statement(int compiled, int runtime) =>
        $"<StmtSimple StatementText=\"{Query}\" StatementCompId=\"2\" StatementId=\"1\" StatementType=\"DELETE\"><QueryPlan>" +
        "<RelOp NodeId=\"0\" PhysicalOp=\"Table Scan\" LogicalOp=\"Table Scan\"><TableScan /></RelOp><ParameterList>" +
        $"<ColumnReference Column=\"@p\" ParameterDataType=\"int\" ParameterCompiledValue=\"({compiled})\" ParameterRuntimeValue=\"({runtime})\" />" +
        "</ParameterList></QueryPlan></StmtSimple>";

    private static string Plan(params string[] statements) =>
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence>" +
        string.Concat(statements.Select(s => $"<Batch><Statements>{s}</Statements></Batch>")) +
        "</BatchSequence></ShowPlanXML>";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheQuestionNamesTheValueAndOnlyAYesRuns(bool yes)
    {
        WithPlanFile(Plan(Statement(compiled: 4321, runtime: 1234)), (window, _, click, runs) =>
        {
            click();
            var connect = Assert.Single(window.OwnedWindows.OfType<ConnectionDialog>());
            connect.ListDatabasesAsync = _ => Task.FromResult(new List<string> { "master", "Sales" });
            connect.OpenDatabaseAsync = _ => Task.FromResult("Sales");
            connect.FindControl<TextBox>("ServerNameBox")!.Text = "srv";
            Press(connect.FindControl<Button>("ConnectButton")!);

            Window? question = null;
            HeadlessUi.WaitUntil(
                () => (question = window.OwnedWindows.SingleOrDefault(w => w.Title == ConfirmationDialog.RunReproTitle)) != null,
                "Run Repro did not ask");
            Assert.Contains(Texts(question!), t => t.Contains("srv") && t.Contains("@p runs with 1234") && t.Contains("4321")
                && t.Contains(PlanQueryText.StatementsBefore));
            Assert.Empty(runs);

            Press(question!.GetLogicalDescendants().OfType<Button>()
                .Single(b => b.Content as string == (yes ? ConfirmationDialog.RunReproButton : "Cancel")));
            if (yes)
                HeadlessUi.WaitUntil(() => runs.Count > 0, "a confirmed query did not run");
            Assert.Equal(yes ? [Query] : [], runs);
        });
    }

    /* A tab with a text of its own keeps the button on, so the click is the only check before the dialogs. */
    [Fact]
    public void ValuesThatCannotRunAreRefusedBeforeAnyQuestion()
    {
        WithPlanFile(Plan(Statement(1, 1)), (window, viewer, click, runs) =>
        {
            viewer.LoadPlan(Plan(Statement(1, 1), Statement(1, 2)), "two values", Query);
            Dispatcher.UIThread.RunJobs();

            click();

            var shown = Assert.Single(window.OwnedWindows);
            Assert.IsNotType<ConnectionDialog>(shown);
            Assert.Contains(Texts(shown), t => t.Contains("@p"));
            Assert.Empty(runs);
        });
    }

    private static List<string> Texts(Window window) =>
        window.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();

    private static void Press(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void WithPlanFile(string planXml, Action<MainWindow, PlanViewerControl, Action, List<string>> test)
    {
        var path = Path.Combine(Path.GetTempPath(), $"repro-question-{Guid.NewGuid():N}.sqlplan");
        File.WriteAllText(path, planXml);
        try
        {
            HeadlessUi.Run(() =>
            {
                var (window, _) = SessionHarness.NewSession();
                try
                {
                    window.LoadPlanFile(path);
                    Dispatcher.UIThread.RunJobs();
                    var content = (DockPanel)((TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!).Content!;
                    var runRepro = MainWindow.PlanToolbarRow(content)!.Children.OfType<Button>()
                        .Single(b => b.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "Run Repro"));

                    var runs = new List<string>();
                    window.ReproFactsFetcher = _ => Task.FromResult<ServerMetadata?>(null);
                    window.CaptureRepro = (_, _, query, _, _, _, _, _) =>
                    {
                        runs.Add(query.Text);
                        return Task.FromResult<string?>(SessionHarness.SamplePlanXml());
                    };

                    test(window, content.Children.OfType<PlanViewerControl>().Single(), () => Press(runRepro), runs);
                }
                finally
                {
                    foreach (var dialog in window.OwnedWindows.ToList())
                        dialog.Close();
                    ChromeTestCleanup.PutAway(window);
                    new ConnectionStore().Save([]);
                }
            });
        }
        finally
        {
            File.Delete(path);
        }
    }
}
