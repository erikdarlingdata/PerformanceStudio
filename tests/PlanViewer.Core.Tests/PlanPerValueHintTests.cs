using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #948: SQL Server adds PLAN PER VALUE to the text of a plan variant, and a query that holds the
/// hint fails with "Incorrect syntax near 'PLAN'". Repro scripts, actual and estimated plan runs
/// take it out, and nothing else.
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
            .Select(b => b.Script)
            .ToArray();

    [Theory]
    [InlineData($"{Query}\r\n    OPTION( {Range})", $"{Query}\r\n")]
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
    /* Two entries in one list, which share the comma between them. */
    [InlineData($"{Query} OPTION ({Range}, {Optional})", Query)]
    [InlineData($"{Query} OPTION (MAXDOP 1, {Range}, {Optional})", $"{Query} OPTION (MAXDOP 1)")]
    [InlineData($"{Query} OPTION ({Range}, {Optional}, MAXDOP 1)", $"{Query} OPTION (MAXDOP 1)")]
    [InlineData($"{Query} OPTION ({Range}, MAXDOP 1, {Optional});", $"{Query} OPTION (MAXDOP 1);")]
    /* Odd spacing, a line break and a comment between the words. */
    [InlineData($"{Query} option(plan  /* a */ Per\r\n\tVALUE (ObjectID = 1, QueryVariantID = 1))", $"{Query}\r\n")]
    [InlineData(
        $"{Query} OPTION ( PLAN -- b\r\n PER VALUE (ObjectID = 1) , MAXDOP 1)",
        $"{Query} OPTION ( \r\n MAXDOP 1)")]
    /* Hints with parentheses of their own, before and after it. */
    [InlineData(
        $"{Query} OPTION (OPTIMIZE FOR (@p = 1), {Range})",
        $"{Query} OPTION (OPTIMIZE FOR (@p = 1))")]
    [InlineData(
        $"{Query} OPTION ({Range}, USE HINT('DISABLE_PARAMETER_SNIFFING'))",
        $"{Query} OPTION (USE HINT('DISABLE_PARAMETER_SNIFFING'))")]
    public void TheHintIsTakenOutOfWhatIsSent(string text, string expected) =>
        Assert.Equal(expected, Assert.Single(Sent(text)));

    [Theory]
    /* Inside a string literal, a comment or a quoted name. */
    [InlineData($"SELECT 'OPTION ({Range})' AS a")]
    [InlineData($"SELECT 1 AS a /* OPTION ({Range}) */")]
    [InlineData($"SELECT 1 AS a -- OPTION ({Range})")]
    [InlineData("SELECT 1 AS [OPTION (PLAN PER VALUE(x))]")]
    /* VALUES, or a name with VALUE in it, and an OPTION clause without the hint. */
    [InlineData("INSERT INTO dbo.t (a)  VALUES (@value)  OPTION ( MAXDOP 1 )")]
    [InlineData("SELECT v.a FROM (VALUES (1)) AS v (a) WHERE v.a = @value OPTION (RECOMPILE, MAXDOP 1);")]
    /* Cut off, as showplan cuts a long statement: in the hint, after it, and in a string. */
    [InlineData($"{Query} OPTION( PLAN PER VALUE(ObjectID = 1, QueryVariantID = 3, predicate_range([a] = @p, 100.0")]
    [InlineData($"{Query} OPTION( {Range}")]
    [InlineData($"{Query} OPTION( {Range}, MAXD")]
    [InlineData($"{Query} AND t.b = 'x OPTION( {Range})")]
    /* The three words of the hint, and no hint. */
    [InlineData("SELECT a AS plan_per_value FROM dbo.t WHERE a = @value")]
    public void OtherTextIsLeftAsItIs(string text)
    {
        Assert.Equal(text, Assert.Single(Sent(text)));
        Assert.Same(text, PlanPerValueHint.Remove(text));
    }

    /* The server counts lines from the start of the batch it was sent. */
    [Fact]
    public void EveryBatchKeepsItsLineNumbers()
    {
        const string hint = "PLAN PER VALUE(ObjectID = 1,\r\n QueryVariantID = 1)";
        var text = $"{Query}\r\n OPTION (MAXDOP 1,\r\n {hint});\r\nSELECT 1 AS first_batch;\r\nGO\r\n"
            + $"{Query}\r\n OPTION ({hint});\r\nSELECT 2 AS later_batch;";

        var sent = ActualPlanExecutor.BuildBatchScripts(text, "db", null, null, false, out _);

        Assert.Equal(2, sent.Count);
        foreach (var ((batch, script), marker) in sent.Zip(new[] { "first_batch", "later_batch" }))
        {
            Assert.DoesNotContain("PLAN PER VALUE", script);
            Assert.Equal(LineOf(text, marker), batch.StartLine - 1 + LineOf(script, marker));
        }

        static int LineOf(string script, string marker) =>
            script[..script.IndexOf(marker, System.StringComparison.Ordinal)].Count(c => c == '\n') + 1;
    }

    /* The list on a line of its own is not sent, but its line is. */
    [Theory]
    [InlineData("SELECT a FROM dbo.t", "SELECT a FROM dbo.t")]
    [InlineData("SELECT @p", "N'\r\nSELECT @p'")]
    public void AParameterListLeavesItsLineBreak(string body, string expected)
    {
        const string plan = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
              <ParameterList><ColumnReference Column="@p" ParameterDataType="int" ParameterCompiledValue="(1)" /></ParameterList>
            </ShowPlanXML>
            """;

        var script = Assert.Single(
            ActualPlanExecutor.BuildBatchScripts($"(@p int)\r\n{body}", "db", plan, null, false, out _)).Script;

        Assert.Contains(expected, script);
        if (!script.StartsWith("EXECUTE", System.StringComparison.Ordinal))
            Assert.Equal($"\r\n{body}", script);
    }

    [Fact]
    public void ALaterBatchLosesTheHintToo() =>
        Assert.Equal(
            new[] { "SELECT 1 AS a;", $"{Query};" },
            Sent($"SELECT 1 AS a;\r\nGO\r\n{Query} OPTION ({Range});"));

    /* The confirmation judges the text that runs, which no longer has the hint. */
    [Theory]
    [InlineData($"{Query} OPTION ({Range})")]
    [InlineData($"(@p int){Query} OPTION (RECOMPILE, {Range})")]
    [InlineData($"SELECT 1 AS a;\r\nGO\r\n{Query} OPTION ({Optional});")]
    public void AReadWithTheHintIsConfirmedAsARead(string text) =>
        Assert.Equal("The rows it returns are not shown.", RunWarning.For(text));

    /* The server's error messages give line numbers, so the removal keeps every line. */
    [Theory]
    [InlineData(
        $"{Query}\r\n    OPTION ({Range});\r\nSELECT 2 AS b;",
        $"{Query}\r\n;\r\nSELECT 2 AS b;")]
    [InlineData(
        $"{Query} OPTION (MAXDOP 1,\r\n PLAN PER VALUE(ObjectID = 1,\r\n QueryVariantID = 1));\r\nSELECT 2 AS b;",
        $"{Query} OPTION (MAXDOP 1\r\n\r\n);\r\nSELECT 2 AS b;")]
    public async Task AnEstimatedPlanIsAskedForWithoutTheHint(string script, string expected)
    {
        var sent = new List<string>();

        await EstimatedPlanExecutor.PlanBatchesAsync(
            SqlBatchSplitter.Split(script),
            batch =>
            {
                sent.Add(batch);
                return Task.FromResult<IReadOnlyList<string>>(new[] { "<ShowPlanXML />" });
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "SET SHOWPLAN_XML ON", "SELECT 1;", expected }, sent);
    }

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
        Assert.Contains("@owner_id = 1;", script);
    }
}
