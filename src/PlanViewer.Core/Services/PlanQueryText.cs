/*
 * Copyright (c) 2026 Erik Darling, Darling Data LLC
 *
 * This file is part of the SQL Server Performance Monitor.
 *
 * Licensed under the MIT License. See LICENSE file in the project root for full license information.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>The query text of a plan that came with no text of its own, rebuilt from its statements (#1043).</summary>
/// <param name="Text">The statements as the plan records them, with GO between the plan's batches.</param>
/// <param name="Problem">Why the text is not whole, so that it must not be run. Null when nothing shows that.</param>
/// <param name="Note">What may be missing before the first statement. Null when nothing is.</param>
public sealed record PlanQueryText(string Text, string? Problem, string? Note)
{
    internal const string Truncated =
        "SQL Server cut off the text of a statement in this plan, so the query text is not complete.";

    internal const string BrokenBlock =
        "The plan does not hold the whole text of an IF, WHILE or BEGIN block, so the query text is not complete.";

    internal const string StatementsBefore =
        "The plan may not hold every statement that came before this query. An IF, WHILE or SET that is not in the plan can change what the query does.";

    /// <summary>What a viewer's script or run uses: the text it was given, else the plan's own statements.</summary>
    public static PlanQueryText For(string? queryText, ParsedPlan? plan) =>
        !string.IsNullOrEmpty(queryText) ? new PlanQueryText(queryText, null, null)
        : plan == null ? new PlanQueryText("", null, null)
        : Read(plan);

    private static PlanQueryText Read(ParsedPlan plan)
    {
        var text = new StringBuilder();
        string? problem = null, note = null;
        var afterCondition = false;

        foreach (var batch in plan.BatchTexts)
        {
            var pieces = batch.Where(p => p.Text.Length > 0).ToList();
            if (pieces.Count == 0)
                continue;

            var batchText = string.Join(Environment.NewLine, pieces.Select(p => p.Text));

            /* No GO after a condition that stands alone: the statement behind it would then run
               in a batch of its own, with no condition. */
            if (text.Length > 0)
                text.Append(Environment.NewLine).Append(afterCondition ? "" : "GO" + Environment.NewLine);
            text.Append(batchText);
            afterCondition = pieces[^1].IsCondition;

            if (pieces.Any(p => p.Text.Length >= PlanStatement.TruncationLengthThreshold))
                problem ??= Truncated;
            else if (afterCondition || pieces.Any(p => p.IsCondition && !p.HoldsBranches) || !BlocksClose(batchText))
                problem ??= BrokenBlock;

            if (StartsLate(pieces[0]))
                note ??= StatementsBefore;
        }

        return new PlanQueryText(text.ToString(), problem, note);
    }

    /* An actual plan leaves out every statement that has no plan, a plain IF among them, and only the
       statement's number in its batch shows it. A batch that has parameters counts its first statement
       as 2, and a module counts it as 3. */
    private static bool StartsLate(PlanStatementText first) =>
        first.CompId > (first.Text.Contains('@') ? 2 : 1) && !ExternalVariables.OpensWithModuleHeader(first.Text);

    /// <summary>
    /// Whether every BEGIN and CASE has its END. The END that closes the last block of a batch belongs
    /// to no statement, so the plan does not hold it.
    /// </summary>
    private static bool BlocksClose(string sql)
    {
        if (!sql.Contains("BEGIN", StringComparison.OrdinalIgnoreCase))
            return true;

        var tokens = SignificantTokens(sql);
        var open = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].TokenType == TSqlTokenType.Case || OpensBlock(tokens, i))
                open++;
            else if (ClosesBlock(tokens, i))
                open--;
        }

        return open == 0;
    }

    /// <summary>
    /// <paramref name="text"/> without the END, ELSE and BEGIN of the blocks around the statement, which
    /// the plan records in front of it. The text as it is when none is there.
    /// </summary>
    internal static string WithoutBlockWords(string text)
    {
        var tokens = SignificantTokens(text);
        var start = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].TokenType == TSqlTokenType.Semicolon)
                continue;
            if (tokens[i].TokenType != TSqlTokenType.Else && !IsPlainBlockWord(tokens, i))
                break;
            start = i + 1;
        }

        while (start > 0 && start < tokens.Count && tokens[start].TokenType == TSqlTokenType.Semicolon)
            start++;
        return start == 0 || start >= tokens.Count ? text : text[tokens[start].Offset..];
    }

    private static bool IsPlainBlockWord(List<TSqlParserToken> tokens, int at) =>
        (OpensBlock(tokens, at) || ClosesBlock(tokens, at)) && !NextIs(tokens, at, "TRY", "CATCH");

    private static bool OpensBlock(List<TSqlParserToken> tokens, int at) =>
        tokens[at].TokenType == TSqlTokenType.Begin
        && !NextIs(tokens, at, "TRAN", "TRANSACTION", "DISTRIBUTED", "DIALOG", "CONVERSATION");

    private static bool ClosesBlock(List<TSqlParserToken> tokens, int at) =>
        tokens[at].TokenType == TSqlTokenType.End && !NextIs(tokens, at, "CONVERSATION");

    private static bool NextIs(List<TSqlParserToken> tokens, int at, params string[] words) =>
        at + 1 < tokens.Count && words.Contains(tokens[at + 1].Text, StringComparer.OrdinalIgnoreCase);

    private static List<TSqlParserToken> SignificantTokens(string sql) =>
        new TSql170Parser(initialQuotedIdentifiers: true)
            .GetTokenStream(new StringReader(sql), out _)
            .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile))
            .ToList();
}
