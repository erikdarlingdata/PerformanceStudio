using System;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Helpers;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using CorePlanSession = PlanViewer.Core.Models.PlanSession;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1043 and #1044: the query text, the parameters and the database that a repro script and Run
/// Repro take from a plan. The plans have the shapes SQL Server 2022 writes: the text of a batch
/// is cut between its statements, and the END of its last block is in none of them.
/// </summary>
public class ReproSourceTests
{
    private static string Attribute(string text) =>
        SecurityElement.Escape(text)!.Replace("\r", "&#xd;").Replace("\n", "&#xa;");

    private static string Statement(string text, int id = 1, string? database = null, string type = "DELETE",
        string? parameter = null, int parameterization = 0, string attributes = "") =>
        $"<StmtSimple StatementText=\"{Attribute(text)}\" StatementCompId=\"{id}\" StatementType=\"{type}\" StatementParameterizationType=\"{parameterization}\" {attributes}><QueryPlan>" +
        "<RelOp NodeId=\"0\" PhysicalOp=\"Table Scan\" LogicalOp=\"Table Scan\"><TableScan>" +
        (database == null ? "" : $"<Object Database=\"[{database}]\" Schema=\"[dbo]\" Table=\"[t]\" />") +
        "</TableScan></RelOp>" +
        (parameter == null ? "" : $"<ParameterList><ColumnReference Column=\"{parameter}\" ParameterDataType=\"int\" ParameterCompiledValue=\"(7)\" /></ParameterList>") +
        "</QueryPlan></StmtSimple>";

    private static string NoPlan(string text, int id, string type) =>
        $"<StmtSimple StatementText=\"{Attribute(text)}\" StatementCompId=\"{id}\" StatementType=\"{type}\" />";

    private static string Condition(string text, int id, string then, string? otherwise = null, bool query = false) =>
        $"<StmtCond StatementText=\"{Attribute(text)}\" StatementCompId=\"{id}\" StatementType=\"{(query ? "COND WITH QUERY" : "COND")}\">" +
        (query
            ? "<Condition><QueryPlan><RelOp NodeId=\"0\" PhysicalOp=\"Compute Scalar\" LogicalOp=\"Compute Scalar\" /></QueryPlan></Condition>"
            : "<Condition />") +
        $"<Then><Statements>{then}</Statements></Then>" +
        (otherwise == null ? "" : $"<Else><Statements>{otherwise}</Statements></Else>") + "</StmtCond>";

    private static string Plan(params string[] batches) =>
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence>" +
        string.Concat(batches.Select(b => $"<Batch><Statements>{b}</Statements></Batch>")) +
        "</BatchSequence></ShowPlanXML>";

    private static readonly string PlainIf = Condition("IF DB_NAME() = N'Reporting'", 1,
        Statement("\r\n    DELETE dbo.t WHERE id > 0", 2));

    private static readonly string OpenBlock = Condition("IF DB_NAME() = N'Reporting'", 1,
        Statement("\r\nBEGIN\r\n    DELETE dbo.t WHERE id > 0", 2));

    private static PlanQueryText Read(string planXml) => PlanQueryText.For(null, ShowPlanParser.Parse(planXml));

    private static TSqlScript Parsed(string sql)
    {
        var script = (TSqlScript)new TSql160Parser(true).Parse(new StringReader(sql), out var errors);
        Assert.Empty(errors);
        return script;
    }

    [Fact]
    public void APlainIfKeepsItsConditionAndTheStatementListDoesNotChange()
    {
        var plan = ShowPlanParser.Parse(Plan(PlainIf));

        Assert.Equal("DELETE", Assert.Single(Assert.Single(plan.Batches).Statements).StatementType);
        var query = PlanQueryText.For(null, plan);
        Assert.Null(query.Problem);
        Assert.Null(query.Note);
        var only = Assert.Single(Assert.Single(Parsed(query.Text).Batches).Statements);
        Assert.IsType<DeleteStatement>(Assert.IsType<IfStatement>(only).ThenStatement);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnIfWithAnElseKeepsBothBranches(bool query)
    {
        var read = Read(Plan(Condition(query ? "IF EXISTS (SELECT 1/0 FROM dbo.t)" : "IF DB_NAME() = N'R'", 1,
            Statement("\r\n    DELETE dbo.t WHERE id > 0", 2),
            Statement(";\r\nELSE\r\n    DELETE dbo.t WHERE id < 0", 5), query)));

        Assert.Null(read.Problem);
        var only = Assert.Single(Assert.Single(Parsed(read.Text).Batches).Statements);
        Assert.NotNull(Assert.IsType<IfStatement>(only).ElseStatement);
    }

    [Fact]
    public void AWhileKeepsItsCondition()
    {
        var read = Read(Plan(NoPlan("DECLARE @i int = 0;\r\n", 1, "ASSIGN")
            + Condition("WHILE @i < 3", 2, NoPlan("\r\n    SET @i += 1;\r\n", 3, "ASSIGN"))));

        Assert.Null(read.Problem);
        Assert.IsType<WhileStatement>(Assert.Single(Parsed(read.Text).Batches).Statements[1]);
    }

    [Fact]
    public void ACursorsStatementsAreEachInTheTextOnce()
    {
        static string Cursor(string text, int id, int operations) =>
            $"<StmtCursor StatementText=\"{Attribute(text)}\" StatementCompId=\"{id}\" StatementType=\"CURSOR\"><CursorPlan CursorName=\"c\">" +
            string.Concat(Enumerable.Repeat("<Operation OperationType=\"FetchQuery\"><QueryPlan><RelOp NodeId=\"0\" PhysicalOp=\"Table Scan\" LogicalOp=\"Table Scan\" /></QueryPlan></Operation>", operations)) +
            "</CursorPlan></StmtCursor>";

        var read = Read(Plan(Cursor("DECLARE c CURSOR FOR SELECT id FROM dbo.t", 1, 2) + Cursor(";\r\nOPEN c;", 2, 0)));

        Assert.Equal(2, Assert.Single(Parsed(read.Text).Batches).Statements.Count);
    }

    [Fact]
    public void ABlockWithoutItsEndIsNotWhole() => Assert.NotNull(Read(Plan(OpenBlock)).Problem);

    /* The END of a block is in the text of the statement after it. */
    [Fact]
    public void ABlockWithItsEndIsWhole()
    {
        var read = Read(Plan(OpenBlock + Statement(";\r\nEND;\r\nSELECT 1 AS a", 4, type: "SELECT")));

        Assert.Null(read.Problem);
        Assert.Equal(2, Assert.Single(Parsed(read.Text).Batches).Statements.Count);
    }

    [Theory]
    [InlineData("BEGIN TRANSACTION; DELETE dbo.t; COMMIT")]
    [InlineData("BEGIN TRY DELETE dbo.t; END TRY BEGIN CATCH THROW; END CATCH")]
    [InlineData("BEGIN SELECT CASE WHEN 1 = 1 THEN 1 END; END")]
    [InlineData("SELECT 'BEGIN' AS [begin] -- BEGIN")]
    public void OtherUsesOfTheBlockWordsAreWhole(string text) => Assert.Null(Read(Plan(Statement(text))).Problem);

    [Fact]
    public void ACutStatementIsNotWhole()
    {
        var text = "DELETE dbo.t " + new string(' ', 4000 - 13);

        Assert.NotNull(Read(Plan(Statement(text))).Problem);
        // The text a tab was given is not cut, whatever the plan's own is.
        Assert.Null(PlanQueryText.For(text, ShowPlanParser.Parse(Plan(Statement(text)))).Problem);
    }

    [Fact]
    public void BatchesHaveAGoBetweenThem()
    {
        var read = Read(Plan(Statement("SELECT 1 AS a", type: "SELECT"),
            Statement("WITH c AS (SELECT 1 AS a) SELECT a FROM c", type: "SELECT")));

        Assert.Equal(2, Parsed(read.Text).Batches.Count);
    }

    /* An actual plan has a batch for each statement that ran, and nothing ties the condition to them. */
    [Fact]
    public void AConditionOfAnActualPlanIsNotWholeAndItsStatementGetsNoBatchOfItsOwn()
    {
        var read = Read(Plan(
            Statement("IF EXISTS (SELECT 1/0 FROM dbo.t)", 1, type: "COND WITH QUERY"),
            Statement("DELETE dbo.t WHERE id < 0", 5)));

        Assert.NotNull(read.Problem);
        Assert.Single(SqlBatchSplitter.Split(read.Text));
    }

    /* An actual plan leaves a plain IF out. The number of the statement behind it is what is left of it. */
    [Theory]
    [InlineData("DELETE dbo.t WHERE id = 1", 1, 0, false)]
    [InlineData("DELETE dbo.t WHERE id = 1", 2, 0, true)]
    [InlineData("DELETE dbo.t WHERE id = @p", 2, 1, false)]
    [InlineData("DELETE dbo.t WHERE id = @local", 2, 0, true)]
    [InlineData("DELETE dbo.t WHERE id = @p", 3, 1, true)]
    [InlineData("CREATE PROCEDURE dbo.p @p int AS DELETE dbo.t WHERE id = @p", 3, 0, false)]
    public void AStatementThatIsNotItsBatchsFirstGetsANote(string text, int id, int parameterization, bool noted)
    {
        var plan = Plan(Statement(text, id, parameterization: parameterization));

        Assert.Equal(noted, Read(plan).Note != null);
        Assert.Equal(noted, Script(plan, 1).Contains(PlanQueryText.StatementsBefore));
    }

    /* Actual plans captured on SQL Server 2022, one file for each statement that ran, joined as a capture joins them. */
    private static string Captured(string name) =>
        EstimatedPlanExecutor.MergeShowPlanXmls(Directory
            .GetFiles(Path.Combine(AppContext.BaseDirectory, "Plans", "Repro"), name + "_?.sqlplan")
            .OrderBy(f => f, StringComparer.Ordinal).Select(File.ReadAllText).ToList());

    private static string[] Sent(PlanQueryText query, string plan) =>
        ActualPlanExecutor.BuildBatchScripts(query.Text, "db", plan, null, false, out _, query.Values)
            .Select(s => s.Script).ToArray();

    /* IF DB_NAME() = N'...' DELETE dbo.t WHERE email LIKE '%@old.example' */
    [Fact]
    public void AnActualPlanThatLeftItsIfOutSaysSo()
    {
        var plan = Captured("ifdelete");

        Assert.Equal(PlanQueryText.StatementsBefore, Read(plan).Note);
        Assert.Contains(PlanQueryText.StatementsBefore, Script(plan, null));
    }

    /* sp_executesql: SELECT ... INTO #t WHERE id = @p, then SELECT ... FROM #t. EXEC of a procedure with the same shape. */
    [Theory]
    [InlineData("tworpc", "@p")]
    [InlineData("proc", "@x")]
    public void TheStatementsOfOneClientBatchRunInOneWrapper(string name, string parameter)
    {
        var plan = Captured(name);
        var query = Read(plan);

        Assert.Null(query.Problem);
        Assert.NotNull(query.Note);
        Assert.Equal(2, Assert.Single(Parsed(query.Text).Batches).Statements.Count);
        var sent = Assert.Single(Sent(query, plan));
        Assert.IsType<ExecuteStatement>(Assert.Single(Assert.Single(Parsed(sent).Batches).Statements));
        Assert.Contains($"{parameter} = 2;", sent);
        // The settings and one wrapper.
        Assert.Equal(2, Parsed(ReproScriptBuilder.BuildReproScript(query.Text, "db", plan, null, batchValues: query.Values)).Batches.Count);
    }

    [Fact]
    public void ACteAndAMergeOfOneBatchStayApart()
    {
        var plan = Captured("merge");
        var query = Read(plan);

        Assert.Equal(3, Assert.Single(Parsed(query.Text).Batches).Statements.Count);
        Assert.DoesNotContain(";;", query.Text);
        Assert.Contains("@k = 2;", Assert.Single(Sent(query, plan)));
    }

    /* UPDATE dbo.t SET a = 1 WHERE id = 1, then the same with 2. Both are recorded as @1 and @2, and both have number 1. */
    [Fact]
    public void AutoParameterizedStatementsEachRunWithTheirOwnLiterals()
    {
        var plan = Captured("two");
        var query = Read(plan);
        var sent = string.Join("\n", Sent(query, plan));

        Assert.DoesNotContain("@", query.Text);
        Assert.Matches(@"(?s)a\] = \D*1\D.*id\]=\D*1\D.*a\] = \D*2\D.*id\]=\D*2", sent + ";");
        Assert.DoesNotContain("sp_executesql", sent);
        Assert.NotNull(query.Note);
    }

    /* A loop runs SELECT ... WHERE id = @i with 0 and 1, and the statement behind it has 2. */
    [Fact]
    public void AVariableWithTwoValuesInOneBatchIsNotRun()
    {
        var plan = Captured("loop");
        var query = Read(plan);

        Assert.Equal(2, SqlBatchSplitter.Split(query.Text).Count);
        Assert.Contains("@i", ActualPlanExecutor.RunValues(query.Text, plan, query.Values).Problem);
        Assert.Throws<InvalidOperationException>(() => Sent(query, plan));
        Assert.Matches("different value.*@i",
            ReproScriptBuilder.BuildReproScript(query.Text, "db", plan, null, batchValues: query.Values));
    }

    [Fact]
    public void EachBatchRunsWithItsOwnValues()
    {
        static string Delete(string value) => Statement("DELETE dbo.t WHERE id = @p", 2, parameter: "@p", parameterization: 1)
            .Replace("(7)", value);
        var plan = Plan(Delete("(1)"), Delete("(2)"));
        var query = Read(plan);

        var sent = Sent(query, plan);
        Assert.Contains("@p = 1;", sent[0]);
        Assert.Contains("@p = 2;", sent[1]);
        var copied = ReproScriptBuilder.BuildReproScript(query.Text, "db", plan, null, batchValues: query.Values);
        Assert.True(copied.IndexOf("@p = 1;", StringComparison.Ordinal) < copied.IndexOf("@p = 2;", StringComparison.Ordinal));
        Assert.DoesNotContain("different value", copied);
        // A text that did not come from the plan's statements cannot say which value is whose.
        Assert.Contains("@p", ActualPlanExecutor.RunValues(query.Text, plan).Problem);
    }

    [Theory]
    [InlineData(";\r\nEND;\r\nDELETE dbo.t")]
    [InlineData("END ELSE BEGIN DELETE dbo.t; END")]
    [InlineData("ELSE DELETE dbo.t")]
    public void ALooseEndOrElseIsNotWhole(string text) => Assert.NotNull(Read(Plan(Statement(text))).Problem);

    [Fact]
    public void ATrailingGoIsNotInTheWrapper()
    {
        var script = ReproScriptBuilder.BuildReproScript("SELECT @p\r\nGO", "db", Plan(Statement("SELECT @p", parameter: "@p")), null);

        Assert.IsType<ExecuteStatement>(Assert.Single(Parsed(script).Batches[1].Statements));
        Assert.DoesNotContain("GO", script[script.IndexOf("sp_executesql", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void TheMcpScriptOfAConditionSaysThatItIsOne() =>
        Assert.Contains(ReproStatements.OnlyCondition,
            Script(Plan(Condition("IF EXISTS (SELECT 1/0 FROM dbo.t)", 1, Statement(" DELETE dbo.t", 2), query: true)), 1));

    [Fact]
    public void TheMcpScriptLeavesTryOut() =>
        Assert.IsType<DeleteStatement>(Assert.Single(
            Parsed(Script(Plan(Statement("BEGIN TRY DELETE dbo.t")), 1)).Batches[1].Statements));

    [Theory]
    [InlineData("USE Sales;\r\nGO\r\nSELECT a FROM dbo.t", "", "Sales")]
    [InlineData("EXEC Sales.dbo.p", "ParentObjectId=\"5\"", "Sales")]
    [InlineData("SELECT a FROM dbo.t OPTION (USE HINT ('X'))", "ParentObjectId=\"0\"", "TenantA")]
    public void TheMcpScriptOfAStatementThatMovedDoesNotUseTheCapturesDatabase(string batch, string attributes, string expected)
    {
        var plan = Plan(NoPlan("DECLARE @x int = 1;", 1, "ASSIGN")
            + Statement("SELECT a FROM dbo.t", 2, "Sales", "SELECT", attributes: attributes));

        Assert.Contains($"USE [{expected}];", Script(plan, 1, batch, "TenantA"));
        Assert.Contains("USE [TenantA];", Script(plan, null, batch, "TenantA"));
    }

    [Fact]
    public void EachBatchGetsTheParametersItUses()
    {
        var plan = Plan(Statement("SELECT 1 AS a", type: "SELECT"),
            Statement("SELECT id FROM dbo.t WHERE id = @p", type: "SELECT", parameter: "@p"),
            Statement("DELETE dbo.t WHERE id = @p", parameter: "@p"));
        var text = Read(plan).Text;

        var sent = ActualPlanExecutor.BuildBatchScripts(text, "db", plan, null, false, out _);
        Assert.Equal([false, true, true], sent.Select(s => s.Script.Contains("sp_executesql")));

        var copied = Parsed(ReproScriptBuilder.BuildReproScript(text, "db", plan, null));
        Assert.Equal(4, copied.Batches.Count);
        Assert.IsType<SelectStatement>(Assert.Single(copied.Batches[1].Statements));
        Assert.All(copied.Batches.Skip(2), b => Assert.IsType<ExecuteStatement>(Assert.Single(b.Statements)));
    }

    [Theory]
    [InlineData("SELECT a FROM dbo.t", null, "Sales")]
    [InlineData("SELECT Sales.t.a FROM Sales.t", null, "Sales")]
    [InlineData("SELECT a FROM Sales.dbo.t", null, null)]
    [InlineData("SELECT a FROM [sales]..t", null, null)]
    [InlineData("(@p int)SELECT a FROM Sales.dbo.t WHERE a = @p", null, null)]
    [InlineData(";\r\nELSE\r\n UPDATE Sales.dbo.t SET a = 1", null, null)]
    [InlineData("SELECT a FROM srv.Sales.dbo.t", null, "Sales")]
    [InlineData("SELECT 'Sales.dbo.t' FROM dbo.t -- Sales.dbo.t", null, "Sales")]
    [InlineData("SELECT a FROM Sales.dbo.t", "Admin", "Admin")]
    [InlineData("SELECT a FROM dbo.t", "Admin", "Admin")]
    public void TheDatabaseIsTheKnownOneThenAGuessThenNone(string text, string? capturedIn, string? expected)
    {
        var choice = PlanDatabase.Choose(capturedIn, Plan(Statement(text, database: "Sales")), text);

        Assert.Equal(expected, choice.Name);
        Assert.Equal(capturedIn != null, choice.IsKnown);
        Assert.Equal(capturedIn == null, choice.Note != null);
    }

    [Fact]
    public void TheConfirmationSaysWhenThePlansDatabaseIsAGuess()
    {
        string Target(PlanDatabaseChoice choice) => MainWindow.GetActualPlanTarget("srv", "Sales", choice);

        var known = Target(new PlanDatabaseChoice("Sales", true, null));
        Assert.Equal("srv, database [Sales]", known);
        Assert.Contains("guess", Target(new PlanDatabaseChoice("Sales", false, "note")));
        Assert.NotEqual(known, Target(new PlanDatabaseChoice(null, false, "note")));
    }

    /* SELECT COUNT(*), GO, IF ... DELETE ... LIKE '%x'. The DELETE has number 2, and StatementId starts again at 1. */
    [Fact]
    public void AGoBatchThatLeftItsIfOutIsNotJoinedToTheOneBefore()
    {
        var plan = Captured("gobatch");
        var query = Read(plan);

        Assert.Equal(2, SqlBatchSplitter.Split(query.Text).Count);
        Assert.NotNull(query.Note);
        Assert.Contains(PlanQueryText.StatementsBefore, Script(plan, 2));
        Assert.DoesNotContain(PlanQueryText.StatementsBefore, Script(plan, 1));
    }

    /* Two sp_executesql calls in one batch: numbers 3 and 4, then 5 for a DELETE behind an IF. StatementId is 1 to 3. */
    [Fact]
    public void AStatementOfAnotherCallWithTheNextNumberSaysThatAnIfCanBeMissing()
    {
        Assert.Contains(PlanQueryText.StatementsBefore, Script(Captured("twocalls"), 3));

        var plan = Plan(Statement("SELECT 1 AS a FROM dbo.t", 1, type: "SELECT", attributes: "StatementId=\"1\""),
            Statement("DELETE dbo.t", 2, attributes: "StatementId=\"2\""));
        Assert.NotNull(Read(plan).Note);
        Assert.Contains(PlanQueryText.StatementsBefore, Script(plan, 2));
    }

    /* The second call of sp_executesql on a connection. It starts at StatementId 1. */
    [Fact]
    public void TwoCallsAreTwoBatches()
    {
        var plan = EstimatedPlanExecutor.MergeShowPlanXmls([Captured("tworpc"), Captured("tworpc_real")]);
        var query = Read(plan);

        Assert.Equal(2, SqlBatchSplitter.Split(query.Text).Count);
        Assert.NotNull(query.Note);
        var sent = Sent(query, plan);
        Assert.Equal(2, sent.Length);
        Assert.Contains("@p = 2;", sent[0]);
        Assert.Contains("@p = 99;", sent[1]);
    }

    /* A procedure's last statement, then one of the batch that called it. */
    [Theory]
    [InlineData("5", "0", 2)]
    [InlineData("5", "5", 1)]
    public void AStatementOfAnotherModuleStartsABatch(string first, string second, int batches)
    {
        var read = Read(Plan(
            Statement("SELECT a FROM dbo.t", 1, type: "SELECT", attributes: $"StatementId=\"1\" ParentObjectId=\"{first}\""),
            Statement("SELECT b FROM dbo.t", 2, type: "SELECT", attributes: $"StatementId=\"2\" ParentObjectId=\"{second}\"")));

        Assert.Equal(batches, SqlBatchSplitter.Split(read.Text).Count);
    }

    [Fact]
    public void APlanWithNoStatementIdsIsCutByTheNumbers()
    {
        var read = Read(Plan(Statement("SELECT a INTO #t FROM dbo.t", 1, type: "SELECT INTO"),
            Statement("SELECT a FROM #t", 2, type: "SELECT"), Statement("SELECT b FROM dbo.t", 1, type: "SELECT")));

        Assert.Equal([2, 1], Parsed(read.Text).Batches.Select(b => b.Statements.Count));
    }

    /* Query Store is on, so each statement has the object id of its module. The trigger of trigins reads inserted, the
       one of trigupd updates another table, trigmany has both and an IF, and the one of trignested fires a second
       trigger, runs dynamic SQL and calls a procedure. In insexec the procedure's SELECT comes before the INSERT. */
    [Theory]
    [InlineData("trigins", "dbo.orl", 1)]
    [InlineData("trigupd", "UPDATE", 1)]
    [InlineData("trigmany", "UPDATE", 3)]
    [InlineData("trignested", "inserted", 3)]
    [InlineData("insexec", "SELECT", 1)]
    public void AStatementThatAnotherOneRunsIsNotSentAgain(string name, string absent, int statements)
    {
        var plan = Captured(name);
        var query = Read(plan);

        Assert.Null(query.Problem);
        Assert.NotNull(query.Note);
        Assert.Equal(1, query.Text.Split("INSERT ").Length - 1);
        Assert.DoesNotContain(absent, query.Text);
        Assert.Equal(statements, Parsed(query.Text).Batches.Sum(b => b.Statements.Count));
        Assert.Single(Sent(query, plan), s => s.Contains("INSERT "));
        Assert.Contains(ReproStatements.RanInAnother, Script(plan, name == "insexec" ? 1 : name == "trigmany" ? 4 : 2));
    }

    /* The dynamic SQL of a trigger has no object id, so its UPDATE is named. */
    [Fact]
    public void AWriteThatATriggerMayHaveRunIsNamed()
    {
        Assert.Contains("UPDATE [dbo].[orc]", Read(Captured("trignested")).Note);
        Assert.Contains("UPDATE dbo.orc", Read(Captured("trigupdnoid")).Note);
        Assert.Null(Read(Captured("trigupdnoid")).Problem);
        Assert.DoesNotContain("UPDATE", Read(Captured("trigupd")).Text);
    }

    /* Query Store is on, and dynamic SQL still has the object id of the batch. A trigger that has only dynamic SQL, one
       that reads with it before its UPDATE, and one that calls the procedure that the batch called before. Then the
       INSERT ... EXECUTE of a procedure that returns its rows with dynamic SQL, and of a text. */
    [Theory]
    [InlineData("trigdyn", 2, new[] { 2 })]
    [InlineData("trigdynread", 3, new[] { 3 })]
    [InlineData("trigcallagain", 3, new[] { 2, 3 })]
    [InlineData("insexecdyn", 3, new[] { 1, 3 })]
    [InlineData("insexectext", 3, new[] { 1, 3 })]
    public void AWriteThatDynamicSqlHidesIsNamed(string name, int count, int[] unsure)
    {
        var plan = Captured(name);
        var places = TriggerStatements.Find(ShowPlanParser.Parse(plan).BatchTexts.SelectMany(b => b).ToList());

        Assert.Equal(count, places.Length);
        Assert.Equal(unsure, Enumerable.Range(1, count).Where(i => places[i - 1] == TriggerStatements.Place.Unsure));
        Assert.Matches(@"UPDATE \[?dbo", Read(plan).Note);
        Assert.All(unsure, i => Assert.Contains(ReproStatements.RanInAnother, Script(plan, i)));
    }

    /* INSERT #ids, then EXECUTE dbo.orp, which updates a table. */
    [Fact]
    public void AProcedureAfterAWriteToATemporaryTableStays()
    {
        var plan = Captured("tempcall");
        var query = Read(plan);

        Assert.Contains("UPDATE dbo.orc", query.Text);
        Assert.DoesNotContain("UPDATE", query.Note ?? "");
        Assert.DoesNotContain(ReproStatements.RanInAnother, Script(plan, 2));
    }

    [Theory]
    [InlineData("INSERT #ids (id) SELECT id FROM dbo.t", true)]
    [InlineData("INSERT INTO @ids (id) SELECT id FROM dbo.t", true)]
    [InlineData("BEGIN\r\n    DELETE TOP (5) FROM [#ids] WHERE id > 1", true)]
    [InlineData("WITH c AS (SELECT id FROM dbo.t) MERGE TOP (5) PERCENT INTO #ids AS i USING c ON c.id = i.id WHEN MATCHED THEN DELETE;", true)]
    [InlineData("INSERT dbo.t (id) SELECT id FROM #ids", false)]
    [InlineData("UPDATE t SET a = 1 FROM #ids AS i JOIN dbo.t AS t ON t.id = i.id", false)]
    [InlineData("INSERT #ids (id) SELECT d.id FROM (DELETE dbo.t OUTPUT deleted.id) AS d", false)]
    [InlineData("SELECT id FROM #ids", false)]
    public void OnlyAWriteToATemporaryTableFiresNoTrigger(string text, bool temporary) =>
        Assert.Equal(temporary, TriggerStatements.WritesOnlyTemporary(text));

    /* Without Query Store nothing shows where a trigger ends. */
    [Theory]
    [InlineData("triginsnoid")]
    [InlineData("trigmanynoid")]
    public void APlanThatReadsInsertedAndHasNoObjectIdsIsNotRun(string name)
    {
        var plan = Captured(name);

        Assert.Equal(PlanQueryText.TriggerUnknown, Read(plan).Problem);
        Assert.Contains(PlanQueryText.TriggerUnknown,
            ReproScriptBuilder.BuildReproScript(Read(plan).Text, "db", plan, null, textNote: Read(plan).Problem));
    }

    /* An actual plan has no EXECUTE, so the procedure's own statements are the only record of its work. */
    [Fact]
    public void TheStatementsOfACalledProcedureStay()
    {
        var query = Read(Captured("procmid"));

        Assert.Null(query.Problem);
        Assert.Equal(4, Parsed(query.Text).Batches.Sum(b => b.Statements.Count));
        Assert.Equal(2, query.Text.Split("UPDATE ").Length);
    }

    [Theory]
    [InlineData("INSERT dbo.a (a) SELECT i.a FROM inserted AS i", true)]
    [InlineData("IF NOT EXISTS (SELECT 1/0 FROM Inserted)", true)]
    [InlineData("SELECT 1 FROM dbo.t AS t, [deleted] AS d WHERE t.id = d.id", true)]
    [InlineData("SELECT 1 FROM (dbo.t AS t JOIN deleted AS d ON t.id = d.id)", true)]
    [InlineData("MERGE dbo.t AS t USING inserted AS i ON t.id = i.id WHEN MATCHED THEN DELETE;", true)]
    [InlineData("INSERT dbo.t (a) OUTPUT inserted.a VALUES (1)", false)]
    [InlineData("SELECT id, deleted FROM dbo.t WHERE deleted = 0 ORDER BY id, deleted", false)]
    [InlineData("SELECT f.a FROM dbo.t AS t CROSS APPLY dbo.f(t.id, deleted) AS f", false)]
    [InlineData("SELECT a FROM dbo.inserted -- FROM inserted", false)]
    [InlineData("WITH deleted AS (SELECT a FROM dbo.t) SELECT a FROM deleted", false)]
    public void OnlyTheTablesOfATriggerCount(string text, bool reads) =>
        Assert.Equal(reads, TriggerStatements.ReadsTriggerTable(text));

    /* The plan has no DECLARE and no value for it, so only the server would refuse, after the batch before it ran. */
    [Fact]
    public void ANameWithNoValueAnywhereIsRefusedByName()
    {
        var plan = Plan(Statement("DELETE dbo.t WHERE id = 1"), Statement("DELETE dbo.t WHERE id = @local"));
        var query = Read(plan);

        Assert.Contains("@local", ActualPlanExecutor.RunValues(query.Text, plan, query.Values).Problem);
        Assert.Contains("@local", ActualPlanExecutor.RunValues(query.Text, plan).Problem);
        Assert.Throws<InvalidOperationException>(() => Sent(query, plan));
        // A script with no plan is the user's own.
        Assert.Null(ActualPlanExecutor.RunValues(query.Text, null).Problem);
    }

    [Fact]
    public void AnOmittedParameterIsCountedOnceAndValuesNeedNoPlanXml()
    {
        QueryParameter[] batch = [new() { Name = "@p", DataType = "int", CompiledValue = "1" }, new() { Name = "@x y", DataType = "int" }];
        var script = ReproScriptBuilder.BuildReproScript("SELECT @p\r\nGO\r\nSELECT @p", "db", null, null, batchValues: [batch, batch]);

        Assert.Contains(" - 1 parameter omitted", script);
        Assert.DoesNotContain("XML not available", script);
        Assert.Contains("@p = 1;", script);
    }

    /* The server made @0 or @1 from the literals. A database without Query Store writes no
       StatementParameterizationType, forced parameterization writes 3. */
    [Theory]
    [InlineData("autogo", 1, 2)]
    [InlineData("forced", 11, 12)]
    [InlineData("forcedgo", 1, 2)]
    public void ParametersThatTheServerMadeAreLiteralsAgain(string name, int first, int second)
    {
        var plan = Captured(name);
        var query = Read(plan);

        Assert.NotNull(query.Note);
        Assert.DoesNotContain("@", query.Text);
        Assert.Matches($@"(?s)= \D*{first}\D.*= \D*{second}\D", query.Text);
        Assert.Null(ActualPlanExecutor.RunValues(query.Text, plan, query.Values).Problem);
        Assert.DoesNotContain("sp_executesql", string.Join("\n", Sent(query, plan)));
        Assert.DoesNotContain("No parameter values",
            ReproScriptBuilder.BuildReproScript(query.Text, "db", plan, null, batchValues: query.Values));
        Assert.Contains(PlanQueryText.StatementsBefore, Script(plan, 1));
    }

    /* SELECT with @p = 1, SET @p = -9, DELETE ... WHERE id < @p OPTION (RECOMPILE). The DELETE records no value. */
    [Fact]
    public void AValueTakenFromAnotherStatementIsNamed()
    {
        var plan = Captured("recompile");
        var query = Read(plan);

        var (problem, note) = ActualPlanExecutor.RunValues(query.Text, plan, query.Values);
        Assert.Null(problem);
        Assert.Matches("@p.* 1\\b", note);
        Assert.Matches(@"(?m)^ - .*@p",
            ReproScriptBuilder.BuildReproScript(query.Text, "db", plan, null, batchValues: query.Values));
    }

    [Fact]
    public void AVariableThatAStatementOnlySetsIsNotNamed()
    {
        const string time = "<QueryTimeStats CpuTime=\"0\" ElapsedTime=\"0\" />";
        var plan = Plan(Statement("SELECT @m = MAX(a) FROM dbo.t", 1, type: "SELECT", attributes: "StatementId=\"1\""),
            Statement("SELECT a FROM dbo.t WHERE id = @m", 2, type: "SELECT", parameter: "@m", attributes: "StatementId=\"2\""))
            .Replace("</QueryPlan>", time + "</QueryPlan>");
        var query = Read(plan);

        Assert.Null(ActualPlanExecutor.RunValues(query.Text, plan, query.Values).Note);
    }

    /* Estimated plans of IF ... DELETE ... ELSE DELETE with parameters that the server made: no word is lost. */
    [Fact]
    public void AnEstimatedPlanKeepsElseAndBeginOfAutoParameterizedStatements()
    {
        var one = Read(Captured("autoelse"));
        Assert.Null(one.Problem);
        var simple = Assert.IsType<IfStatement>(Assert.Single(Assert.Single(Parsed(one.Text).Batches).Statements));
        Assert.IsType<DeleteStatement>(simple.ElseStatement);

        var blocks = Read(Captured("autobegin"));
        Assert.Null(blocks.Problem);
        var statements = Assert.Single(Parsed(blocks.Text).Batches).Statements;
        Assert.Equal(2, statements.Count);
        var choice = Assert.IsType<IfStatement>(statements[0]);
        Assert.Equal(2, Assert.IsType<BeginEndBlockStatement>(choice.ThenStatement).StatementList.Statements.Count);
        Assert.Equal(2, Assert.IsType<BeginEndBlockStatement>(choice.ElseStatement).StatementList.Statements.Count);
    }

    /* The tab that a run opens has the script as its own text. */
    [Fact]
    public void TheTabOfARunKeepsWhatIsWrongWithTheText()
    {
        WithPlanFile(Captured("gobatch"), (window, _, viewer, _) =>
        {
            var confirmed = MainWindow.ReproSource.Of(viewer);
            window.ReproFactsFetcher = _ => Task.FromResult<ServerMetadata?>(null);
            window.CaptureRepro = (_, _, _, _, _, _, _, _) => Task.FromResult<string?>(SessionHarness.SamplePlanXml());

            HeadlessUi.WaitFor(window.RunReproAsync(confirmed.Query, confirmed.PlanXml,
                new ServerConnection { ServerName = "srv" }, CredentialServiceFactory.Create(), "Ran", ["Ran"], "Server=unused"));

            var tab = (DockPanel)((TabItem)window.FindControl<TabControl>("MainTabControl")!.Items[^1]!).Content!;
            var ran = tab.Children.OfType<PlanViewerControl>().Single();
            Assert.NotNull(MainWindow.ReproSource.Of(ran).Query.Note);
            Assert.Contains(PlanQueryText.StatementsBefore, CopyRepro(window, tab));
            Assert.Contains(PlanQueryText.StatementsBefore,
                McpPlanTools.GetReproScript(PlanSessionManager.Instance, ran.McpSessionId));
        });
    }

    /* Two GO batches that delete WHERE id = @p, with 1 and with 2. */
    [Fact]
    public void ARunAndTheScriptsOfItsTabGiveEachBatchItsOwnValue()
    {
        static void InOrder(string text) => Assert.Matches("(?s)^(?:(?!@p = 2;).)*@p = 1;(?:(?!@p = 1;).)*@p = 2;", text);
        var plan = Captured("twovalues");

        WithPlanFile(plan, (window, content, viewer, _) =>
        {
            InOrder(CopyRepro(window, content));
            PlanQueryText? ran = null;
            window.ReproFactsFetcher = _ => Task.FromResult<ServerMetadata?>(null);
            window.CaptureRepro = (_, _, query, _, _, _, _, _) =>
            {
                ran = query;
                return Task.FromResult<string?>(plan);
            };
            var confirmed = MainWindow.ReproSource.Of(viewer);
            HeadlessUi.WaitFor(window.RunReproAsync(confirmed.Query, confirmed.PlanXml,
                new ServerConnection { ServerName = "srv" }, CredentialServiceFactory.Create(), "Ran", ["Ran"], "Server=unused"));

            InOrder(string.Join("\n", Sent(ran!, plan)));
            var tab = (DockPanel)((TabItem)window.FindControl<TabControl>("MainTabControl")!.Items[^1]!).Content!;
            InOrder(CopyRepro(window, tab));
            InOrder(McpPlanTools.GetReproScript(PlanSessionManager.Instance,
                tab.Children.OfType<PlanViewerControl>().Single().McpSessionId));
        });
    }

    private static string Script(string planXml, int? statement, string? queryText = null, string? origin = null)
    {
        var manager = new PlanSessionManager();
        manager.Register(new CorePlanSession
        {
            SessionId = "s", Label = "s", Source = "file", Plan = ShowPlanParser.Parse(planXml),
            QueryText = queryText, OriginDatabase = origin
        });
        return McpPlanTools.GetReproScript(manager, "s", TimeProvider.System, statement);
    }

    private static readonly string DeclareThenSelect = Plan(NoPlan("DECLARE @x int = 1;\r\n", 1, "ASSIGN")
        + Statement("SELECT picked FROM dbo.t", 2, type: "SELECT"));

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void TheMcpScriptOfOnePlannedStatementIsNotTheDeclare(int? statement)
    {
        var script = Script(DeclareThenSelect, statement);

        Assert.Contains("SELECT picked", script);
        Assert.DoesNotContain("DECLARE @x", script);
    }

    [Fact]
    public void TheMcpScriptFollowsTheStatementArgumentOfACapturedBatch()
    {
        const string batch = "DECLARE @x int = 1;\r\nSELECT picked FROM dbo.t";

        Assert.DoesNotContain("DECLARE @x", Script(DeclareThenSelect, 1, batch));
        Assert.Contains("DECLARE @x", Script(DeclareThenSelect, null, batch));
        Assert.StartsWith("statement must be from 1 to 1", Script(DeclareThenSelect, 2, batch));
    }

    [Fact]
    public void ADeclareAloneIsNoStatementToScript()
    {
        var plan = Plan(NoPlan("DECLARE @x int = 1;", 1, "ASSIGN"));

        Assert.DoesNotContain("DECLARE", Script(plan, null));
        Assert.DoesNotContain("DECLARE", Script(plan, 1, "DECLARE @x int = 1;"));
        Assert.Contains("DECLARE @x", Script(plan, null, "DECLARE @x int = 1;"));
    }

    [Fact]
    public void TheMcpScriptOfOneStatementLeavesTheBlockWordsOutAndNamesTheCondition()
    {
        var plan = Plan(Condition("IF DB_NAME() = N'R'", 1, Statement("\r\n    DELETE dbo.t WHERE id > 0", 2),
            Statement(";\r\nELSE\r\nBEGIN\r\n    DELETE dbo.t WHERE id < 0", 5)));

        var script = Script(plan, 2);

        Assert.IsType<DeleteStatement>(Assert.Single(Parsed(script).Batches[1].Statements));
        Assert.Contains(ReproStatements.RunsOnCondition, script);
        Assert.DoesNotContain(ReproStatements.RunsOnCondition, Script(Plan(Statement("DELETE dbo.t")), 1));
    }

    [Fact]
    public void TheMcpScriptUsesTheDatabaseThePlanWasCapturedIn()
    {
        var script = Script(Plan(Statement("UPDATE Shared.dbo.t SET a = 1", database: "Shared")), null, origin: "TenantA");

        Assert.Contains("USE [TenantA];", script);
        Assert.DoesNotContain("USE [Shared]", script);
    }

    [Fact]
    public void APlanFilesTabOffersRunReproOnlyForAWholeText()
    {
        WithPlanFile(Plan(OpenBlock), (window, content, viewer, reload) =>
        {
            Assert.False(Button(content, "Run Repro").IsEnabled);
            Assert.Contains(viewer.CurrentPlan!.BatchTexts[0][0].Text, CopyRepro(window, content));
            Assert.Contains(PlanQueryText.BrokenBlock, CopyRepro(window, content));

            reload(Plan(PlainIf));
            Assert.True(Button(content, "Run Repro").IsEnabled);
            var copied = CopyRepro(window, content);
            Assert.DoesNotContain(PlanQueryText.BrokenBlock, copied);
            Assert.IsType<IfStatement>(Assert.Single(Parsed(copied).Batches[1].Statements));

            reload(Plan(OpenBlock));
            Assert.False(Button(content, "Run Repro").IsEnabled);
        });
    }

    /* IF EXISTS (...) INSERT, then EXECUTE dbo.orp. The condition is not whole, and the procedure is left out. */
    [Fact]
    public void ACopiedScriptGivesTheProblemAndWhatIsLeftOut()
    {
        WithPlanFile(Captured("condcall"), (window, content, viewer, _) =>
        {
            var query = MainWindow.ReproSource.Of(viewer).Query;
            Assert.DoesNotContain("UPDATE", query.Text);
            Assert.False(Button(content, "Run Repro").IsEnabled);

            var copied = CopyRepro(window, content);
            Assert.Contains(PlanQueryText.BrokenBlock, copied);
            Assert.Contains("1 statement", query.Note);
            Assert.Contains(query.Note!, copied);
        });
    }

    [Fact]
    public void ARunKeepsThePlanOfItsClickWhenTheFileIsLoadedAgain()
    {
        WithPlanFile(Plan(Statement("DELETE dbo.t WHERE id = @old", parameter: "@old")), (window, _, viewer, reload) =>
        {
            var confirmed = MainWindow.ReproSource.Of(viewer);
            (string Text, string? Xml) ran = default;
            window.ReproFactsFetcher = _ =>
            {
                reload(Plan(Statement("DELETE dbo.t WHERE id = @new", parameter: "@new")));
                return Task.FromResult<ServerMetadata?>(null);
            };
            window.CaptureRepro = (_, _, query, xml, _, _, _, _) =>
            {
                ran = (query.Text, xml);
                return Task.FromResult<string?>(SessionHarness.SamplePlanXml());
            };

            HeadlessUi.WaitFor(window.RunReproAsync(confirmed.Query, confirmed.PlanXml,
                new ServerConnection { ServerName = "srv" }, CredentialServiceFactory.Create(), "Ran", ["Ran"], "Server=unused"));

            Assert.Contains("@new", viewer.RawXml);
            Assert.Contains("@old", ran.Text);
            Assert.Contains("@old", ran.Xml);
            Assert.DoesNotContain("@new", ran.Xml);

            // The plan that came back is known to be from the database the run used.
            var actual = (DockPanel)((TabItem)window.FindControl<TabControl>("MainTabControl")!.Items[^1]!).Content!;
            Assert.Contains("USE [Ran];", CopyRepro(window, actual));
        });
    }

    private static Button Button(DockPanel content, string name) =>
        MainWindow.PlanToolbarRow(content)!.Children.OfType<Button>()
            .Single(b => b.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == name));

    private static string CopyRepro(MainWindow window, DockPanel content)
    {
        HeadlessUi.WaitFor(window.Clipboard!.ClearAsync());
        // The label reads "Copied!" after the first copy, so the button is found by its place.
        var row = MainWindow.PlanToolbarRow(content)!.Children;
        var button = (Button)row[row.IndexOf(Button(content, "Run Repro")) - 1];
        button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        string? copied = null;
        HeadlessUi.WaitUntil(() =>
        {
            var read = ClipboardHelper.TryGetTextAsync(window);
            HeadlessUi.WaitFor(read);
            return (copied = read.Result) != null;
        }, "no repro script was copied");
        return copied!;
    }

    private static void WithPlanFile(string planXml, Action<MainWindow, DockPanel, PlanViewerControl, Action<string>> test)
    {
        var path = Path.Combine(Path.GetTempPath(), $"repro-source-{Guid.NewGuid():N}.sqlplan");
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
                    var viewer = content.Children.OfType<PlanViewerControl>().Single();
                    test(window, content, viewer, xml =>
                    {
                        File.WriteAllText(path, xml);
                        window.LoadPlanFile(path);
                        Dispatcher.UIThread.RunJobs();
                    });
                }
                finally
                {
                    ChromeTestCleanup.PutAway(window);
                }
            });
        }
        finally
        {
            File.Delete(path);
        }
    }
}
