using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Services;

/// <summary>
/// What the Get Actual Plan confirmations say about running the query: its rows are not shown, and,
/// for anything that is not plainly a read, that it runs for real.
/// </summary>
internal static class RunWarning
{
    public static string For(string queryText) =>
        IsPlainSelect(queryText)
            ? "The rows it returns are not shown."
            : "The rows it returns are not shown. The statement runs for real and its changes stay.";

    /* SELECT without INTO, with the DECLARE and SET around it. Everything else, and everything
       that does not parse, counts as able to change data. */
    private static bool IsPlainSelect(string queryText)
    {
        /* A plan's query text from sp_executesql starts with its parameter list, which is not T-SQL. */
        var batches = SqlBatchSplitter.Split(ReproScriptBuilder.StripParameterPrefix(queryText));
        return batches.All(batch =>
        {
            /* Judged without a PLAN PER VALUE hint, as it runs: the parser rejects the hint. */
            var parsed = new TSql170Parser(initialQuotedIdentifiers: true)
                .Parse(new StringReader(PlanPerValueHint.Remove(batch.Text)), out var errors);
            return errors.Count == 0
                && parsed is TSqlScript script
                && script.Batches.SelectMany(b => b.Statements).All(OnlyReads);
        });
    }

    private static bool OnlyReads(TSqlStatement statement) => statement is
        SelectStatement { Into: null }
        or DeclareVariableStatement
        or SetVariableStatement
        or PredicateSetStatement
        or SetStatisticsStatement
        or SetTransactionIsolationLevelStatement
        or SetRowCountStatement
        or SetCommandStatement;
}
