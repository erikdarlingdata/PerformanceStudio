using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Services;

/// <summary>
/// What the Get Actual Plan confirmations say about running the query: its rows are not shown, and,
/// for anything that is not plainly a read, that it runs for real.
/// </summary>
internal static class RunWarning
{
    /* The longest text that is read to judge it, because the confirmation waits for the parse:
       about 0.1 seconds for this many characters of ordinary SQL, and about 4 seconds when they
       are one expression in parentheses nested as deep as they allow. A longer text gets the
       cautious wording. */
    internal const int MaxParsedLength = 50_000;

    /* ScriptDom calls itself for each level of a long expression (a + a + ..., or nested
       parentheses). On the UI thread's stack a few thousand levels end the app, so the parse has
       a thread with room for every level that fits in MaxParsedLength: up to 2.4 KB a level before
       the code is optimized. The room is reserved, and only what is used is committed. */
    private const int ParserStackBytes = 128 * 1024 * 1024;

    public static string For(string queryText) =>
        queryText.Length <= MaxParsedLength && IsPlainSelect(queryText)
            ? "The rows it returns are not shown."
            : "The rows it returns are not shown. The statement runs for real and its changes stay.";

    private static bool IsPlainSelect(string queryText)
    {
        var plain = false;
        var parse = new Thread(() =>
        {
            /* An exception that leaves this thread ends the app. A text that the parser fails on
               gets the cautious wording. */
            try { plain = TextOnlyReads(queryText); }
            catch (Exception) { plain = false; }
        }, ParserStackBytes) { IsBackground = true };
        /* Start throws when the stack cannot be reserved. */
        try { parse.Start(); }
        catch (OutOfMemoryException) { return false; }
        parse.Join();
        return plain;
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
