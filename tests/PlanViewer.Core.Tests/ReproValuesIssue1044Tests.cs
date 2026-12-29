using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1044: a repro and a statement copied with values run with what the recorded execution passed, and the
/// values keep the meaning and the type they had there.
/// </summary>
public class ReproValuesIssue1044Tests
{
    private static string Plan(params string[] parameterLists) =>
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\">"
        + string.Concat(parameterLists.Select(p => $"<ParameterList>{p}</ParameterList>")) + "</ShowPlanXML>";

    private static string Column(string type, string? compiled, string? runtime = null, string name = "@p") =>
        $"<ColumnReference Column=\"{name}\" ParameterDataType=\"{type}\""
        + (compiled == null ? "" : $" ParameterCompiledValue=\"{compiled}\"")
        + (runtime == null ? "" : $" ParameterRuntimeValue=\"{runtime}\"") + "/>";

    /// <summary>The copied script and the one a capture run sends.</summary>
    private static string[] Scripts(string plan, string query = "UPDATE dbo.t SET a = 1 WHERE id = @p")
    {
        var copied = ReproScriptBuilder.BuildReproScript(query, "db", plan, null);
        var sent = ReproScriptBuilder.BuildExecutionScripts(query, "db", plan, null, false).Query;
        foreach (var script in new[] { copied, sent })
        {
            new TSql160Parser(true).Parse(new StringReader(script.Replace("= ?", "= 0")), out var errors);
            Assert.Empty(errors);
        }

        return [copied, sent];
    }

    private const string SharedWarning =
        "A batch reads a name that it does not declare: @id. The plan does not show which batch its value belongs to.";

    /* The plan has the first batch only, or both batches with a value each. Neither says whose value it is. */
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABatchDoesNotGetTheValueOfAnotherBatch(bool twoValues)
    {
        const string text = "DECLARE @id int = 1; DELETE dbo.t WHERE id = @id\nGO\nDELETE dbo.u WHERE id = @id";
        var plan = Plan(twoValues
            ? [Column("int", "(8)", "(1)", "@id"), Column("int", "(9)", "(2)", "@id")]
            : [Column("int", null, "(1)", "@id")]);

        var script = ReproScriptBuilder.BuildReproScript(text, "db", plan, null);

        Assert.Contains("DECLARE @id int = 1; DELETE dbo.t WHERE id = @id", script);
        Assert.EndsWith("@id = ?;", script.TrimEnd());
        // The refusal of a run and the warning are one text.
        var problem = ActualPlanExecutor.RunValues(text, plan).Problem!;
        Assert.StartsWith(SharedWarning, problem);
        Assert.Contains(problem, script);
        // No other warning says that a value was used.
        Assert.DoesNotContain("first usable one", script);
        Assert.DoesNotContain("comes from another statement", script);
    }

    [Fact]
    public void BatchesThatEachDeclareTheNameRunAsTyped()
    {
        const string first = "DECLARE @id int = 1; DELETE dbo.t WHERE id = @id";
        const string second = "DECLARE @id int = 2; DELETE dbo.u WHERE id = @id";
        var text = $"{first}\nGO\n{second}";
        var plan = Plan(Column("int", null, "(1)", "@id"), Column("int", null, "(2)", "@id"));

        Assert.Null(ActualPlanExecutor.RunValues(text, plan).Problem);
        Assert.Equal([first, second],
            ActualPlanExecutor.BuildBatchScripts(text, "db", plan, null, false, out _).Select(s => s.Script.Trim()));
        var script = ReproScriptBuilder.BuildReproScript(text, "db", plan, null);
        Assert.DoesNotContain(SharedWarning, script);
        Assert.DoesNotContain("sp_executesql", script);
    }

    [Fact]
    public void OneBatchAndBatchesWithTheirOwnValuesKeepThem()
    {
        const string query = "DELETE dbo.t WHERE id = @id";
        var plan = Plan(Column("int", null, "(1)", "@id"));
        QueryParameter[] Value(string value) => [new() { Name = "@id", DataType = "int", RuntimeValue = value }];

        var one = ReproScriptBuilder.BuildReproScript(query, "db", plan, null);
        var own = ReproScriptBuilder.BuildReproScript($"{query}\nGO\n{query}", "db", plan, null,
            batchValues: [Value("1"), Value("2")]);

        Assert.EndsWith("@id = 1;", one.TrimEnd());
        Assert.Contains("@id = 1;", own);
        Assert.EndsWith("@id = 2;", own.TrimEnd());
        Assert.All(new[] { one, own }, s => Assert.DoesNotContain(SharedWarning, s));
    }

    private static string Copy(string text, string type, string value, string name = "@p") =>
        ResultMapper.SubstituteParameters(
            text, [new PlanParameter { Name = name, DataType = type, CompiledValue = value }]).Text;

    [Fact]
    public void ARepro_RunsWithTheRuntimeValueAndNamesTheCompiledOne()
    {
        foreach (var script in Scripts(Plan(Column("int", "(1)", "(2)") + Column("int", "(7)", "(7)", "@q")),
            "UPDATE dbo.t SET a = @q WHERE id = @p"))
        {
            Assert.Contains("@p = 2, /*", script);
            Assert.Contains(": 1 */", script);
            Assert.EndsWith("@q = 7;", script.TrimEnd());
        }
    }

    [Fact]
    public void ARepro_WithNoRuntimeValue_RunsWithTheCompiledOne()
    {
        foreach (var script in Scripts(Plan(Column("int", "(1)"))))
            Assert.EndsWith("@p = 1;", script.TrimEnd());
    }

    [Fact]
    public void ARepro_PrefersTheStatementThatRan()
    {
        foreach (var script in Scripts(Plan(Column("int", "(1)"), Column("int", "(1)", "(2)"))))
        {
            Assert.Contains("@p = 2;", script);
            Assert.DoesNotContain("different value", script);
        }
    }

    [Fact]
    public void ARuntimeValueThatIsNoLiteral_IsLeftForTheReaderAndNotReplacedByTheCompiledOne()
    {
        foreach (var script in Scripts(Plan(Column("nvarchar(50)", "N'a'", "N'cut off"))))
            Assert.Contains("@p = ?;", script);
    }

    [Fact]
    public void ACompiledValue_CannotEndItsComment()
    {
        foreach (var script in Scripts(Plan(Column("nvarchar(50)", "N'*/ DROP TABLE dbo.t; --'", "N'a'"))))
        {
            var parsed = (TSqlScript)new TSql160Parser(true).Parse(new StringReader(script), out _);
            Assert.DoesNotContain(parsed.Batches.SelectMany(b => b.Statements), s => s is DropTableStatement);
        }
    }

    [Theory]
    [InlineData("datetime", "'2024-03-04 01:02:03.457'", "'2024-03-04T01:02:03.457'")]
    [InlineData("smalldatetime", "'2024-03-04 01:02:00.000'", "'2024-03-04T01:02:00.000'")]
    [InlineData("datetime2(3)", "'2024-03-04 00:00:00.000'", "'2024-03-04 00:00:00.000'")]
    [InlineData("varchar(30)", "'2024-03-04 00:00:00.000'", "'2024-03-04 00:00:00.000'")]
    public void ALegacyDate_IsWrittenSoThatNoLanguageCanChangeIt(string type, string value, string written)
    {
        foreach (var script in Scripts(Plan(Column(type, value))))
            Assert.Contains($"@p = {written};", script);

        Assert.Contains(written, Copy("SELECT @p", type, value));
    }

    [Theory]
    [InlineData("decimal(10,0)", "(5.)", "5.")]
    [InlineData("money", "($-9.9900)", "$-9.9900")]
    public void ANumberAsThePlanWritesIt_IsAValue(string type, string value, string written)
    {
        foreach (var script in Scripts(Plan(Column(type, value))))
            Assert.Contains($"@p = {written};", script);
    }

    [Theory]
    [InlineData("int", "NULL")]
    [InlineData("sys.hierarchyid", "NULL")]
    [InlineData("bigint", "(5)")]
    [InlineData("tinyint", "(5)")]
    [InlineData("bit", "(1)")]
    [InlineData("decimal(10,2)", "(-10.50)")]
    [InlineData("decimal(10,0)", "(5.)")]
    [InlineData("real", "(1.5000000000000000e+000)")]
    [InlineData("smallmoney", "($9.9900)")]
    [InlineData("date", "'2024-03-04'")]
    [InlineData("time(7)", "'01:02:00.0000000'")]
    [InlineData("datetimeoffset(7)", "'2024-03-04 00:00:00.0000000 +00:00'")]
    [InlineData("nvarchar(50)", "'a'")]
    [InlineData("nvarchar(max)", "N'a'")]
    [InlineData("char(5)", "'a    '")]
    [InlineData("binary(4)", "0x01000000")]
    [InlineData("xml", "N'<a/>'")]
    public void ALiteralOfAnotherType_IsCast(string type, string value)
    {
        Assert.Equal($"SELECT ISNULL(CAST({value.Trim('(', ')')} AS {type}), 2.5)", Copy("SELECT ISNULL(@p, 2.5)", type, value));
    }

    [Theory]
    [InlineData("int", "(5)")]
    [InlineData("int", "(-2147483648)")]
    [InlineData("float", "(1.5000000000000000e+000)")]
    [InlineData("money", "($-9.9900)")]
    [InlineData("decimal(4,2)", "(10.50)")]
    [InlineData("decimal(2,2)", "(0.50)")]
    [InlineData("nvarchar(50)", "N'a'")]
    [InlineData("varchar(50)", "'a'")]
    [InlineData("varbinary(8)", "0x01")]
    [InlineData("dbo.mine", "NULL")]
    [InlineData("int); DROP TABLE dbo.t; --", "NULL")]
    public void ALiteralOfTheSameType_StaysReadable(string type, string value)
    {
        Assert.Equal($"SELECT {value.Trim('(', ')')}", Copy("SELECT @p", type, value));
    }

    [Theory]
    [InlineData("nvarchar(50)", "N''", "CAST(N'' AS nvarchar(50))")]
    [InlineData("nvarchar(2)", "N'it'", "N'it'")]
    public void AStringsLength_IsKeptWhereIsnullReadsIt(string type, string value, string written)
    {
        Assert.Equal($"SELECT ISNULL(NULLIF({written}, N''), N'default')",
            Copy("SELECT ISNULL(NULLIF(@p, N''), N'default')", type, value));
    }

    [Theory]
    [InlineData("SELECT Id, @p AS s INTO #work FROM dbo.t", true)]
    [InlineData("WITH c AS (SELECT a FROM dbo.t) SELECT a, @p AS s INTO #work FROM c", true)]
    [InlineData("SELECT a FROM (SELECT x = @p, y FROM dbo.t) AS t UNPIVOT (a FOR b IN (x, y)) AS u", true)]
    [InlineData("INSERT INTO dbo.t SELECT @p", false)]
    [InlineData("WITH c AS (SELECT a FROM dbo.t) MERGE INTO dbo.t AS t USING c ON t.a = @p WHEN MATCHED THEN DELETE OUTPUT deleted.a INTO dbo.u", false)]
    public void AStringsLength_IsKeptWhereANewColumnTakesIt(string text, bool cast)
    {
        Assert.Contains(cast ? "CAST('new' AS varchar(20))" : " 'new'", Copy(text, "varchar(20)", "'new'"));
        Assert.Equal(cast, Copy(text, "varchar(20)", "'new'").Contains("CAST"));
    }

    [Fact]
    public async Task ARun_WhoseStatementsHaveDifferentValues_IsRefusedByName()
    {
        const string query = "UPDATE dbo.t SET a = @1 WHERE id = @2 UPDATE dbo.t SET a = @1 WHERE id = @2";
        var plan = Plan(
            Column("int", "(7)", "(7)", "@1") + Column("int", "(1)", "(1)", "@2"),
            Column("int", "(7)", "(7)", "@1") + Column("int", "(2)", "(2)", "@2"));

        var problem = ActualPlanExecutor.RunValues(query, plan).Problem;
        Assert.Contains("@2", problem);
        Assert.DoesNotContain("@1", problem);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => ActualPlanExecutor.ExecuteOnAsync(
            _ => throw new NotSupportedException("connected"), "Server=x", "db", query, plan, null, false, 1, default, null));
        Assert.Equal(problem, refused.Message);
    }

    [Fact]
    public void ACachedPlan_WithOneStatementRecompiled_RunsAndNamesTheValue()
    {
        const string query = "SELECT @id; SELECT @id + 1";
        var (problem, note) = ActualPlanExecutor.RunValues(query, Plan(Column("int", "(7)", name: "@id"), Column("int", "(8)", name: "@id")));

        Assert.Null(problem);
        Assert.Matches("@id.*7", note);
        // Names that the server made are two different values, and so are two values of the recorded run.
        Assert.Contains("@1", ActualPlanExecutor.RunValues("SELECT @1; SELECT @1 + 1",
            Plan(Column("int", "(7)", name: "@1"), Column("int", "(8)", name: "@1"))).Problem);
        Assert.Contains("@id", ActualPlanExecutor.RunValues(query,
            Plan(Column("int", "(7)", "(7)", "@id"), Column("int", "(7)", "(8)", "@id"))).Problem);
    }

    [Theory]
    [InlineData("smallint", "(8)")]
    [InlineData("int", null)]
    [InlineData("int", "N'cut")]
    public void ARunThatCannotCompile_IsRefusedByName(string type, string? value)
    {
        var plan = type == "int"
            ? Plan(Column(type, value, name: "@id"))
            : Plan(Column("int", "(7)", name: "@id"), Column(type, value, name: "@id"));

        Assert.Contains("@id", ActualPlanExecutor.RunValues("SELECT @id", plan).Problem);
    }

    [Fact]
    public void TheConfirmation_SaysWhichValueRuns()
    {
        const string query = "UPDATE dbo.t SET a = @q WHERE id = @p";
        var note = ActualPlanExecutor.RunValues(query, Plan(Column("int", "(11)", "(22)") + Column("int", "(33)", "(33)", "@q"))).Note;
        Assert.Matches("@p.*22.*11", note);
        Assert.DoesNotContain("@q", note);
        Assert.Null(ActualPlanExecutor.RunValues(query, Plan(Column("int", "(11)"))).Note);
    }

    [Theory]
    [InlineData("EXEC dbo.p @p, @q = @p", "EXEC dbo.p 5, @q = 5")]
    [InlineData("-- note\nEXEC dbo.p @p = @p", "-- note\nEXEC dbo.p @p = 5")]
    [InlineData("dbo.p @p", "dbo.p 5")]
    [InlineData("INSERT dbo.t EXECUTE dbo.p @p", "INSERT dbo.t EXECUTE dbo.p 5")]
    [InlineData("SET NOCOUNT ON; EXEC dbo.p @p; SELECT @p", "SET NOCOUNT ON; EXEC dbo.p 5; SELECT CAST(5 AS bigint)")]
    [InlineData("SELECT @p FROM dbo.t WHERE CONTAINS(a, @p) AND b = @p", "SELECT CAST(5 AS bigint) FROM dbo.t WHERE CONTAINS(a, 5) AND b = CAST(5 AS bigint)")]
    [InlineData("SELECT 1 FROM CHANGETABLE(CHANGES dbo.t, @p) AS c", "SELECT 1 FROM CHANGETABLE(CHANGES dbo.t, 5) AS c")]
    [InlineData("SELECT STRING_AGG(CONCAT(a, @p), @p) FROM dbo.t", "SELECT STRING_AGG(CONCAT(a, CAST(5 AS bigint)), 5) FROM dbo.t")]
    [InlineData("SELECT 1 FROM dbo.t FOR SYSTEM_TIME AS OF @p WHERE a = @p", "SELECT 1 FROM dbo.t FOR SYSTEM_TIME AS OF 5 WHERE a = CAST(5 AS bigint)")]
    [InlineData("SELECT 1 FROM dbo.t FOR SYSTEM_TIME BETWEEN @p AND @p WHERE a = @p", "SELECT 1 FROM dbo.t FOR SYSTEM_TIME BETWEEN 5 AND 5 WHERE a = CAST(5 AS bigint)")]
    [InlineData("SELECT 1 FROM dbo.t FOR SYSTEM_TIME CONTAINED IN (@p, @p) WHERE a = @p", "SELECT 1 FROM dbo.t FOR SYSTEM_TIME CONTAINED IN (5, 5) WHERE a = CAST(5 AS bigint)")]
    [InlineData("SELECT 1 FROM dbo.t FOR SYSTEM_TIME ALL WHERE @p = a", "SELECT 1 FROM dbo.t FOR SYSTEM_TIME ALL WHERE CAST(5 AS bigint) = a")]
    [InlineData("; RECEIVE TOP (1) a FROM dbo.q WHERE conversation_handle = @p", "; RECEIVE TOP (1) a FROM dbo.q WHERE conversation_handle = 5")]
    [InlineData(";dbo.p @p = @p", ";dbo.p @p = 5")]
    [InlineData("sp_foo @p", "sp_foo 5")]
    [InlineData("sp_foo N'x', @p", "sp_foo N'x', 5")]
    [InlineData("SELECT value FROM OPENJSON(CONCAT(a, @p), @p) WHERE value = @p", "SELECT value FROM OPENJSON(CONCAT(a, CAST(5 AS bigint)), 5) WHERE value = CAST(5 AS bigint)")]
    [InlineData("SELECT value FROM OPENJSON(@p)", "SELECT value FROM OPENJSON(CAST(5 AS bigint))")]
    [InlineData("FETCH ABSOLUTE @p FROM c", "FETCH ABSOLUTE 5 FROM c")]
    [InlineData("SELECT TOP (@p) a FROM dbo.t", "SELECT TOP (CAST(5 AS bigint)) a FROM dbo.t")]
    public void WhereOnlyALiteralIsLegal_ThereIsNoCast(string text, string expected)
    {
        Assert.Equal(expected, Copy(text, "bigint", "(5)"));
    }

    [Theory]
    [InlineData("CREATE PROC dbo.p @id int AS SELECT a FROM dbo.t WHERE id = @id", "SELECT a FROM dbo.t WHERE id = 5")]
    [InlineData("CREATE OR ALTER PROCEDURE dbo.p (@id AS int, @s nvarchar(50) = N'as') WITH EXECUTE AS OWNER AS\n-- lead\nBEGIN\n  /* hi */ SELECT @id", "/* hi */ SELECT 5")]
    [InlineData("CREATE PROC dbo.p @id int AS -- why\nSELECT @id", "-- why\nSELECT 5")]
    [InlineData("CREATE PROC dbo.p @id int, @x int AS SELECT @id OPTION (OPTIMIZE FOR (@x = 1))", "SELECT 5 /* OPTION (OPTIMIZE FOR (@x = 1)) */")]
    [InlineData("CREATE PROC dbo.p @id int AS BEGIN TRY SELECT @id", "SELECT 5")]
    [InlineData("CREATE PROC dbo.p @id int AS BEGIN BEGIN TRAN; SELECT @id", "BEGIN TRAN; SELECT 5")]
    [InlineData("CREATE PROC dbo.p @id int WITH NATIVE_COMPILATION, SCHEMABINDING AS BEGIN ATOMIC WITH (TRANSACTION ISOLATION LEVEL = SNAPSHOT, LANGUAGE = N'x') SELECT @id", "SELECT 5")]
    [InlineData("END ELSE BEGIN UPDATE dbo.t SET a = CASE WHEN b = 1 THEN 2 END WHERE id = @id", "UPDATE dbo.t SET a = CASE WHEN b = 1 THEN 2 END WHERE id = 5")]
    [InlineData("END TRY BEGIN CATCH SELECT @id", "SELECT 5")]
    [InlineData("BEGIN SELECT @id END", "BEGIN SELECT 5 END")]
    public void AProceduresFirstStatement_IsCopiedWithoutItsHeader(string text, string expected)
    {
        Assert.Equal(expected, Copy(text, "int", "(5)", "@id"));
    }

    [Theory]
    [InlineData("CREATE PROC dbo.p @id int AS SELECT a FROM dbo.t")]
    [InlineData("CREATE PROC dbo.p @id int, @more nvarch")]
    [InlineData("CREATE FUNCTION dbo.f (@id int) RETURNS int AS BEGIN RETURN (SELECT a FROM dbo.t WHERE id = @id)")]
    public void AHeaderWithNoStatementToRun_IsLeftAsItWas(string text)
    {
        var result = ResultMapper.SubstituteParameters(
            text, [new PlanParameter { Name = "@id", DataType = "int", CompiledValue = "(5)" }]);

        Assert.Equal((text, 0), (result.Text, result.SubstitutionCount));
    }

    [Fact]
    public void TheHeaderOfAProcedureThatRunsAsItsOwner_KeepsItsNames()
    {
        Assert.Equal(["@a", "@b"], ExternalVariables.HeaderDeclaredNames(
            "CREATE PROCEDURE dbo.p @a AS int, @b int WITH EXECUTE AS OWNER AS SELECT @c"));
    }
}
