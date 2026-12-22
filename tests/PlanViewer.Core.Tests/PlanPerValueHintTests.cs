using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #948: SQL Server adds PLAN PER VALUE to the text of a plan variant, and a query that holds the
/// hint fails with "Incorrect syntax near 'PLAN'". Copy Repro, Run Repro, Get Actual Plan and the
/// MCP repro script take it out, and nothing else.
/// </summary>
public class PlanPerValueHintTests
{
    private const string Query = "SELECT a FROM dbo.t AS t WHERE t.a = @p";

    private const string Range =
        "PLAN PER VALUE(ObjectID = 949578421, QueryVariantID = 3, predicate_range([db].[dbo].[t].[a] = @p, 100.0, 1000000.0))";

    private const string Optional =
        "PLAN PER VALUE(ObjectID = 901578250, QueryVariantID = 1, optional_predicate(@p IS NULL))";

    private static string[] Sent(string text) =>
        ActualPlanExecutor.BuildBatchScripts(text, "db", null, null, false, out _)
            .Select(b => b.Script.Trim())
            .ToArray();

    [Theory]
    [InlineData($"{Query}\r\n    OPTION( {Range})", Query)]
    [InlineData($"{Query} option ({Range});", $"{Query};")]
    [InlineData($"{Query} OPTION ({Optional})", Query)]
    [InlineData($"{Query}\r\n    OPTION( {Range}, MAXDOP 1)", $"{Query}\r\n    OPTION( MAXDOP 1)")]
    [InlineData($"{Query} OPTION (RECOMPILE, {Range})", $"{Query} OPTION (RECOMPILE)")]
    [InlineData($"{Query} OPTION (RECOMPILE, {Optional}, MAXDOP 1)", $"{Query} OPTION (RECOMPILE, MAXDOP 1)")]
    [InlineData(
        $"{Query} OPTION (PLAN PER VALUE(ObjectID = 1, QueryVariantID = 1, predicate_range([d].[s].[t].[a)(] = N'))(', 100.0, 1000.0)))",
        Query)]
    [InlineData($"{Query} OPTION ({Range});\r\n{Query} OPTION ({Range}, RECOMPILE);", $"{Query};\r\n{Query} OPTION (RECOMPILE);")]
    [InlineData($"{Query} -- why\r\nOPTION ({Range});", $"{Query} -- why\r\n;")]
    [InlineData($"{Query} OPTION (RECOMPILE, -- why\r\n{Range})", $"{Query} OPTION (RECOMPILE-- why\r\n)")]
    public void TheHintIsTakenOutOfWhatIsSent(string text, string expected) =>
        Assert.Equal(expected, Assert.Single(Sent(text)));

    [Theory]
    /* Inside a string literal, a comment or a quoted name. */
    [InlineData($"SELECT 'OPTION ({Range})' AS a")]
    [InlineData($"SELECT 1 AS a /* OPTION ({Range}) */")]
    [InlineData($"SELECT 1 AS a -- OPTION ({Range})")]
    [InlineData("SELECT 1 AS [OPTION (PLAN PER VALUE(x))]")]
    /* Cut off, as showplan cuts a long statement: in the hint, after it, and in a string. */
    [InlineData($"{Query} OPTION( PLAN PER VALUE(ObjectID = 1, QueryVariantID = 3, predicate_range([a] = @p, 100.0")]
    [InlineData($"{Query} OPTION( {Range}")]
    [InlineData($"{Query} OPTION( {Range}, MAXD")]
    [InlineData($"{Query} AND t.b = 'x OPTION( {Range})")]
    public void OtherTextIsLeftAsItIs(string text) =>
        Assert.Equal(text, Assert.Single(Sent(text)));

    [Fact]
    public void ALaterBatchLosesTheHintToo() =>
        Assert.Equal(
            new[] { "SELECT 1 AS a;", $"{Query};" },
            Sent($"SELECT 1 AS a;\r\nGO\r\n{Query} OPTION ({Range});"));

    /// <summary>The text and plan are what SQL Server 2022 puts in Query Store for a variant.</summary>
    [Fact]
    public void TheReproScriptOfAVariantHasNoHint()
    {
        const string text =
            "(@owner_id int)SELECT\r\n" +
            "        rows_found = COUNT_BIG(*),\r\n" +
            "        longest = MAX(LEN(s.filler))\r\n" +
            "    FROM dbo.skewed AS s\r\n" +
            "    WHERE s.owner_id = @owner_id\r\n" +
            "    AND   s.filler <> 'a)b('\r\n" +
            "    OPTION( PLAN PER VALUE(ObjectID = 949578421, QueryVariantID = 3, predicate_range([StudioFix_psp].[dbo].[skewed].[owner_id] = @owner_id, 100.0, 1000000.0)), MAXDOP 1)";
        const string plan = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
              <BatchSequence><Batch><Statements><StmtSimple><QueryPlan>
                <ParameterList>
                  <ColumnReference Column="@owner_id" ParameterDataType="int" ParameterCompiledValue="(1)" />
                </ParameterList>
              </QueryPlan>
              <StatementSetOptions QUOTED_IDENTIFIER="true" ARITHABORT="false" CONCAT_NULL_YIELDS_NULL="true" ANSI_NULLS="true" ANSI_PADDING="true" ANSI_WARNINGS="true" NUMERIC_ROUNDABORT="false" />
              </StmtSimple></Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;

        var script = ReproScriptBuilder.BuildReproScript(text, "StudioFix_psp", plan, null, "Query Store");
        TestContext.Current.TestOutputHelper?.WriteLine(script);

        Assert.DoesNotContain("PLAN PER VALUE", script);
        Assert.Contains("OPTION( MAXDOP 1)'", script);
        Assert.Contains("@owner_id = (1);", script);
    }
}
