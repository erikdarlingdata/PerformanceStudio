using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// To SQL Server a backslash before a line break inside '...' removes both (before a lone CR, the
/// backslash only). The rule was read off SQL Server 2022, and the written forms were sent there.
/// </summary>
public class BackslashLiteralTests
{
    /* The plan XML holds a value's line break as character references, which keep it as it was. */
    private static string Plan(string nl) =>
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><ParameterList>" +
        "<ColumnReference Column=\"@p\" ParameterDataType=\"nvarchar(50)\" ParameterCompiledValue=\"N'a\\" +
        nl.Replace("\r", "&#xd;").Replace("\n", "&#xa;") + "b'\"/></ParameterList></ShowPlanXML>";

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\r")]
    public void TheWrappedQueryArrivesAsItWasWritten(string nl)
    {
        var query = string.Join(nl,
            "DELETE dbo.t", "WHERE a = @p", "-- load from \\\\share\\in\\", "AND b = 'x\\", "y' -- two\\\\", "", "-- end C:\\");

        var script = ReproScriptBuilder.BuildReproScript(query, "db", Plan(nl), null);
        var sent = ReproScriptBuilder.BuildExecutionScripts(query, "db", Plan(nl), null, false).Query;

        foreach (var text in new[] { script[script.IndexOf("EXECUTE", StringComparison.Ordinal)..], sent })
        {
            var literals = Literals(text);
            Assert.Equal(query, AsTheServerReadsIt(literals[0]));
            Assert.Equal("a\\" + nl + "b", AsTheServerReadsIt(literals[^1]));
        }
    }

    [Theory]
    [InlineData("\r\n", "\r\n\r\n")]
    [InlineData("\n", "\n\n")]
    [InlineData("\r", "\r\n\r")]
    public void AValueWrittenIntoAStatementReadsAsThePlanRecordedIt(string nl, string breaks)
    {
        var parameter = new PlanParameter { Name = "@p", CompiledValue = "N'a\\" + nl + "b'" };

        var result = ParameterSubstitution.Apply("SELECT @p", [parameter]);

        Assert.Equal("SELECT N'a\\\\" + breaks + "b'", result.Text);
        Assert.Equal("a\\" + nl + "b", AsTheServerReadsIt(Assert.Single(Literals(result.Text))));
    }

    private static List<string> Literals(string sql) =>
        new TSql160Parser(true).GetTokenStream(new StringReader(sql), out _)
            .Where(t => t.TokenType is TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral)
            .Select(t => t.Text[(t.Text.IndexOf('\'') + 1)..^1].Replace("''", "'"))
            .ToList();

    private static string AsTheServerReadsIt(string contents) =>
        System.Text.RegularExpressions.Regex.Replace(contents, @"\\(\r\n|\n|(?=\r))", "");
}
