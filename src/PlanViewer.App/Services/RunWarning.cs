using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Services;

/// <summary>
/// What the Run Repro confirmations say about running the query: its rows are not shown, and,
/// for anything that is not plainly a read, that it runs for real. A batch with a GO count is
/// named with the number of times it runs.
/// </summary>
internal static class RunWarning
{
    /* The confirmation waits for the parse, so a text past ScriptDomStack.MaxParsedLengthOnUiThread
       or this much nesting is not read, and gets the cautious wording. */
    internal const long MaxNesting = 500_000_000;

    /* A script can repeat hundreds of batches, and the box has to fit the screen. */
    private const int MaxRepeatsNamed = 10;

    public static string For(string queryText) => WhatRuns(queryText) + Repeats(queryText);

    private static string Repeats(string queryText)
    {
        /* Numbered as the failure message of a run numbers them. */
        var batches = SqlBatchSplitter.Split(queryText);
        if (batches is [{ Repeat: > 1 } only])
            return $"\n\nThe query runs {only.Repeat:N0} times, as its GO line says.";

        var repeated = batches
            .Select((batch, index) => (batch.Repeat, Number: index + 1))
            .Where(b => b.Repeat > 1)
            .ToList();
        if (repeated.Count == 0) return "";

        var lines = repeated.Take(MaxRepeatsNamed)
            .Select(b => $"Batch {b.Number} of {batches.Count} runs {b.Repeat:N0} times.");
        var left = repeated.Count - MaxRepeatsNamed;
        if (left > 0)
            lines = lines.Append($"{left:N0} more {(left == 1 ? "batch runs" : "batches run")} more than once.");
        return "\n\n" + string.Join("\n", lines);
    }

    private static string WhatRuns(string queryText)
    {
        var readable = queryText.Length <= ScriptDomStack.MaxParsedLengthOnUiThread;
        if (readable && IsPlainSelect(queryText))
            return "The rows it returns are not shown.";

        // A plan of a procedure's own statements starts with the header, and running that makes the procedure.
        var header = readable && ExternalVariables.OpensWithModuleHeader(queryText)
            ? " The query text starts with a procedure, function or trigger header, so it creates or changes that object."
            : "";
        return "The rows it returns are not shown. The statement runs for real and its changes stay." + header;
    }

    private static bool IsPlainSelect(string queryText)
    {
        /* A text that the parser fails on gets the cautious wording */
        try
        {
            return ScriptDomStack.TryRun(queryText, () => TextOnlyReads(queryText), out var onlyReads,
                MaxNesting) && onlyReads;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /* SELECT without INTO, with the DECLARE and SET around it. Everything else, and everything
       that does not parse, counts as able to change data. */
    private static bool TextOnlyReads(string queryText)
    {
        /* A plan's query text from sp_executesql starts with its parameter list, which is not T-SQL. */
        var batches = SqlBatchSplitter.Split(ReproScriptBuilder.StripParameterPrefix(queryText));
        return batches.All(batch =>
        {
            /* Judged without a PLAN PER VALUE hint, as it runs: ScriptDom rejects the hint. */
            var parsed = new TSql170Parser(initialQuotedIdentifiers: true)
                .Parse(new StringReader(PlanPerValueHint.Remove(batch.Text)), out var errors);
            return errors.Count == 0
                && parsed is TSqlScript script
                && script.Batches.SelectMany(b => b.Statements).All(OnlyReads)
                && !ChangesFromInside(script.ScriptTokenStream);
        });
    }

    /* What a statement that reads can still change: NEXT VALUE FOR uses up a sequence number,
       which a rollback does not give back, and the text that OPENQUERY or OPENROWSET passes on
       can be anything. OPENROWSET(BULK ...) reads a file. Looked for in the tokens, so that no
       walk of the tree is needed. */
    private static bool ChangesFromInside(IList<TSqlParserToken> tokens)
    {
        var words = tokens
            .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile))
            .Select(t => t.Text)
            .ToList();

        bool Is(int i, string word) => i < words.Count && words[i].Equals(word, StringComparison.OrdinalIgnoreCase);

        return Enumerable.Range(0, words.Count).Any(i =>
            (Is(i, "NEXT") && Is(i + 1, "VALUE") && Is(i + 2, "FOR"))
            || Is(i, "OPENQUERY")
            || (Is(i, "OPENROWSET") && !Is(i + 2, "BULK")));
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
