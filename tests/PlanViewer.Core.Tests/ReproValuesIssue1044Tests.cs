using System;
using System.IO;
using System.Linq;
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
