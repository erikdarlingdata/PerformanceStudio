using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using PlanViewer.App;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;
using CorePlanSession = PlanViewer.Core.Models.PlanSession;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #810: repro scripts and Run Repro use the database the plan came from, and get_repro_script
/// covers every statement of a plan.
/// </summary>
public class ReproScriptDatabaseTests
{
    private static string Statement(string text, params string[] databases)
    {
        var objects = string.Concat(databases.Select(d =>
            $"<Object Database=\"[{d}]\" Schema=\"[dbo]\" Table=\"[t]\" />"));
        return $"<StmtSimple StatementText=\"{text}\" StatementType=\"SELECT\"><QueryPlan>" +
            $"<RelOp NodeId=\"0\" PhysicalOp=\"Table Scan\" LogicalOp=\"Table Scan\"><TableScan>{objects}</TableScan></RelOp>" +
            "</QueryPlan></StmtSimple>";
    }

    private static string Plan(params string[] statements) =>
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements>" +
        string.Concat(statements) +
        "</Statements></Batch></BatchSequence></ShowPlanXML>";

    private static string Script(string planXml, int? statement = null)
    {
        var parsed = ShowPlanParser.Parse(planXml);
        var manager = new PlanSessionManager();
        manager.Register(new CorePlanSession { SessionId = "s", Label = "s", Source = "file", Plan = parsed });
        return McpPlanTools.GetReproScript(manager, "s", TimeProvider.System, statement);
    }

    [Fact]
    public void TheScriptUsesTheDatabaseTheObjectReferencesName()
    {
        var script = Script(Plan(Statement("SELECT a FROM dbo.t", "Sales]]Db", "tempdb")));

        Assert.Contains("USE [Sales]]Db];", script);
        Assert.DoesNotContain("This plan has", script);
    }

    [Theory]
    [InlineData("does not name a database", "")]
    [InlineData("names several databases (One, Two)", "One,Two")]
    public void WithoutExactlyOneDatabaseThereIsNoUseAndTheHeaderSaysWhy(string reason, string databases)
    {
        var script = Script(Plan(Statement("SELECT a FROM dbo.t",
            databases.Split(',', StringSplitOptions.RemoveEmptyEntries))));

        Assert.DoesNotContain("USE [", script);
        Assert.Contains(reason, script);
    }

    [Fact]
    public void EveryStatementWithAPlanIsScriptedWithItsOwnDatabase()
    {
        var plan = Plan(
            "<StmtSimple StatementText=\"DECLARE @x int\" StatementType=\"DECLARE\" />",
            Statement("SELECT first FROM dbo.t", "One"),
            Statement("SELECT second FROM dbo.t", "Two"));

        var all = Script(plan);
        Assert.Contains("This plan has 3 statements, 2 with a query plan.", all);
        Assert.Contains("SELECT first", all);
        Assert.Contains("SELECT second", all);
        Assert.Contains("USE [One];", all);
        Assert.Contains("USE [Two];", all);
        Assert.Contains("\nGO", all);

        var second = Script(plan, 2);
        Assert.Contains("statement 2 of those", second);
        Assert.Contains("USE [Two];", second);
        Assert.DoesNotContain("SELECT first", second);

        Assert.StartsWith("statement must be from 1 to 2", Script(plan, 3));
    }

    /// <summary>
    /// The dialog's default is the plan's database, and a master the dialog chose itself on a
    /// server without it does not stick.
    /// </summary>
    [Fact]
    public void TheConnectionDialogDefaultsToThePlansDatabase()
    {
        HeadlessUi.Run(() =>
        {
            var dialog = new ConnectionDialog(new InMemoryCredentialService(), new ConnectionStore(), "Sales");
            var box = dialog.FindControl<ListBox>("DatabaseList")!;
            var shown = dialog.FindControl<TextBox>("DatabaseInputBox")!;
            Assert.Equal("Sales", shown.Text);

            Show(new List<string> { "master", "Other" });
            Assert.Equal("master", box.SelectedItem);
            Assert.Equal("", shown.Text);

            Show(new List<string> { "master", "Sales" });
            Assert.Equal("Sales", box.SelectedItem);
            Assert.Equal("Sales", shown.Text);

            void Show(List<string> databases) =>
                dialog.SelectPreferredDatabase(databases, "srv", typedDatabase: null, databaseEntered: false);
        });
    }

    [Fact]
    public void TheGetActualPlanConfirmationNamesTheDatabase()
    {
        var sales = new PlanDatabaseChoice("Sales", IsKnown: true, null);
        Assert.Equal("srv, database [Sales]", MainWindow.GetActualPlanTarget("srv", "Sales", sales));
        Assert.Contains("came from database [Sales]", MainWindow.GetActualPlanTarget("srv", "master", sales));
    }
}
