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
    /// </summary>
    public static string Remove(string queryText)
    {
        if (!queryText.Contains("VALUE", StringComparison.OrdinalIgnoreCase)) return queryText;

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

        var removed = new bool[tokens.Count];
        for (var c = 0; c + 3 < code.Count; c++)
        {
            if (!Is(c, "PLAN") || !Is(c + 1, "PER") || !Is(c + 2, "VALUE") || !Is(c + 3, "(")) continue;

            /* The hint has to be an entry of an OPTION list, and both have to be closed. */
            var list = enclosing[c];
            if (list < 1 || !Is(list - 1, "OPTION") || !(c - 1 == list || Is(c - 1, ","))) continue;
            if (!closing.TryGetValue(c + 3, out var end) || !closing.TryGetValue(list, out var listEnd)) continue;

            if (Is(end + 1, ","))
                RemoveComma(end + 1);
            else if (end + 1 != listEnd)
                continue;
            else if (c - 1 != list)
                RemoveComma(c - 1);
            else
                RemoveClause(code[list - 1], code[listEnd]);

            for (var i = code[c]; i <= code[end]; i++) removed[i] = true;
        }

        return string.Concat(tokens.Where((_, i) => !removed[i]).Select(t => t.Text));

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
