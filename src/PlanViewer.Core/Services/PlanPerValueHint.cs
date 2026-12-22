using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace PlanViewer.Core.Services;

/// <summary>
/// Takes the PLAN PER VALUE query hint out of a query text (#948). SQL Server adds it to the text
/// of a Parameter Sensitive Plan variant (and, on SQL Server 2025, of an optional parameter plan),
/// and a query that holds it fails with "Incorrect syntax near 'PLAN'".
/// </summary>
public static class PlanPerValueHint
{
    /// <summary>
    /// <paramref name="queryText"/> without the hint. Other hints of the same OPTION clause stay,
    /// and the clause goes when the hint was all it held. A text that can't be read with certainty
    /// (cut off inside a string or the clause, for example) comes back as it is.
    /// <paramref name="keepLines"/> leaves the line breaks of what is removed, so that a line
    /// number in the server's error message still points at the same line of the text.
    /// </summary>
    public static string Remove(string queryText, bool keepLines = false)
    {
        /* Only a text that holds all three words can hold the hint, and only that one is lexed. */
        if (!queryText.Contains("PLAN", StringComparison.OrdinalIgnoreCase)
            || !queryText.Contains("PER", StringComparison.OrdinalIgnoreCase)
            || !queryText.Contains("VALUE", StringComparison.OrdinalIgnoreCase)) return queryText;

        /* The tokens keep string literals, comments and quoted names whole, so nothing inside one
           can look like the hint or unbalance a parenthesis. */
        var tokens = new TSql160Parser(initialQuotedIdentifiers: true)
            .GetTokenStream(new StringReader(queryText), out var errors);
        if (errors.Count > 0) return queryText;

        var code = Enumerable.Range(0, tokens.Count)
            .Where(i => tokens[i].TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile))
            .ToList();

        bool Is(int c, string word) => string.Equals(tokens[code[c]].Text, word, StringComparison.OrdinalIgnoreCase);

        /* Where each "(" closes. One pass, so a plan with many of them costs no more. */
        var closing = new Dictionary<int, int>();
        var enclosing = new int[code.Count];
        var open = new Stack<int>();
        for (var c = 0; c < code.Count; c++)
        {
            enclosing[c] = open.Count > 0 ? open.Peek() : -1;
            var type = tokens[code[c]].TokenType;
            if (type == TSqlTokenType.LeftParenthesis) open.Push(c);
            else if (type == TSqlTokenType.RightParenthesis && open.Count > 0) closing[open.Pop()] = c;
        }

        /* Every hint first, by its first word, with where its ")" is: what separates them from the
           other entries depends on all the hints of the list. */
        var hints = new Dictionary<int, int>();
        for (var c = 0; c + 3 < code.Count; c++)
        {
            if (!Is(c, "PLAN") || !Is(c + 1, "PER") || !Is(c + 2, "VALUE") || !Is(c + 3, "(")) continue;

            /* The hint has to be an entry of an OPTION list, and both have to be closed. */
            var list = enclosing[c];
            if (list < 1 || !Is(list - 1, "OPTION") || !(c - 1 == list || Is(c - 1, ","))) continue;
            if (!closing.TryGetValue(c + 3, out var end) || !closing.TryGetValue(list, out var listEnd)) continue;

            if (Is(end + 1, ",") || end + 1 == listEnd) hints.Add(c, end);
        }

        if (hints.Count == 0) return queryText;

        /* A hint with an entry to keep after it takes the comma that follows it. One with only
           hints after it takes the comma before it, and the first entry takes the clause. Going
           from the last hint back, the answer for the entry after is already known. */
        var removed = new bool[tokens.Count];
        var nothingKeptFrom = new HashSet<int>();
        foreach (var (c, end) in hints.OrderByDescending(h => h.Key))
        {
            var list = enclosing[c];
            if (end + 1 != closing[list] && !nothingKeptFrom.Contains(end + 2))
                RemoveComma(end + 1);
            else
            {
                nothingKeptFrom.Add(c);
                if (c - 1 != list)
                    RemoveComma(c - 1);
                else
                    RemoveClause(code[list - 1], code[closing[list]]);
            }

            for (var i = code[c]; i <= code[end]; i++) removed[i] = true;
        }

        return string.Concat(tokens.Select((t, i) =>
            !removed[i] ? t.Text : keepLines ? string.Concat(t.Text.Where(ch => ch is '\r' or '\n')) : ""));

        /* The comma and the space after it. */
        void RemoveComma(int c)
        {
            removed[code[c]] = true;
            for (var i = code[c] + 1; tokens[i].TokenType == TSqlTokenType.WhiteSpace; i++) removed[i] = true;
        }

        /* OPTION through its ")". Comments stay, and so does the line break that ends one. */
        void RemoveClause(int first, int last)
        {
            for (var i = first; i <= last; i++)
            {
                if (tokens[i].TokenType == TSqlTokenType.MultilineComment) continue;
                if (tokens[i].TokenType == TSqlTokenType.SingleLineComment) continue;
                if (tokens[i].TokenType == TSqlTokenType.WhiteSpace
                    && tokens[i - 1].TokenType == TSqlTokenType.SingleLineComment) continue;
                removed[i] = true;
            }

            /* The space before the clause goes with it when nothing is left to keep apart. */
            if (tokens[last + 1].TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.Semicolon
                or TSqlTokenType.EndOfFile)) return;
            var start = first;
            while (start > 0 && tokens[start - 1].TokenType == TSqlTokenType.WhiteSpace) start--;
            if (start > 0 && tokens[start - 1].TokenType == TSqlTokenType.SingleLineComment) return;
            for (var i = start; i < first; i++) removed[i] = true;
        }
    }
}
