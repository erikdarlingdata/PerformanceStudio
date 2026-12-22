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

namespace PlanViewer.Core.Services;

/// <summary>
/// The @names a batch needs from outside: the ones it uses and does not declare (#829). Only
/// those can be parameters of an <c>sp_executesql</c> wrapper. Uses come from the scan that
/// <see cref="ParameterSubstitution"/> already does, so strings, comments and brackets do not
/// count; declarations are read from ScriptDom's tokens, which skip the same things.
/// </summary>
internal static class ExternalVariables
{
    /// <summary>The names, in order of first use.</summary>
    public static List<string> Find(string text)
    {
        var tokens = Tokenize(text);

        /* The @names in a procedure's or function's definition are its own. */
        if (IsModuleDefinition(tokens)) return new List<string>();

        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].TokenType == TSqlTokenType.Declare)
                AddDeclared(tokens, i + 1, declared);
        }

        /* The variable that takes the return code has to be declared, so it is a use here. */
        return ParameterSubstitution.FindVariableNames(BlankExecNames(text, tokens, returnCodeToo: false))
            .Where(name => !declared.Contains(name))
            .ToList();
    }

    /// <summary>
    /// <paramref name="text"/> with every @name that stands directly in front of "=" in an EXECUTE statement blanked: an
    /// argument's name, or the variable that takes the return code. The plan viewer's Parameters card reads the rest as
    /// the statement's local variables.
    /// </summary>
    public static string BlankExecAssignmentTargets(string text) =>
        BlankExecNames(text, Tokenize(text), returnCodeToo: true);

    private static List<TSqlParserToken> Tokenize(string text) =>
        new TSql170Parser(initialQuotedIdentifiers: true)
            .GetTokenStream(new StringReader(text), out _)
            .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile))
            .ToList();

    private static string BlankExecNames(string text, List<TSqlParserToken> tokens, bool returnCodeToo)
    {
        var blanked = new StringBuilder(text);
        for (var i = 0; i < tokens.Count; i++)
        {
            /* "EXEC p @id = 5" names p's parameter; it does not read a variable. A batch that
               starts with a name is an EXEC without the word. */
            var isExec = tokens[i].TokenType is TSqlTokenType.Exec or TSqlTokenType.Execute
                || (i == 0 && tokens[i].TokenType is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier);
            if (!isExec) continue;

            for (var j = i + 1; j < tokens.Count && !EndsStatement(tokens[j]); j++)
            {
                /* The variable right after EXEC takes the return code. */
                if ((returnCodeToo || j > i + 1) && tokens[j].TokenType == TSqlTokenType.Variable
                    && j + 1 < tokens.Count && tokens[j + 1].TokenType == TSqlTokenType.EqualsSign)
                {
                    for (var c = 0; c < tokens[j].Text.Length; c++)
                        blanked[tokens[j].Offset + c] = ' ';
                }
            }
        }

        return blanked.ToString();
    }

    /// <summary>Adds every name of the DECLARE list that starts at <paramref name="start"/>.</summary>
    private static void AddDeclared(List<TSqlParserToken> tokens, int start, HashSet<string> declared)
    {
        if (start >= tokens.Count || tokens[start].TokenType != TSqlTokenType.Variable) return;
        declared.Add(tokens[start].Text);

        var parentheses = 0;
        var cases = 0;
        for (var i = start + 1; i < tokens.Count; i++)
        {
            var type = tokens[i].TokenType;
            if (type == TSqlTokenType.LeftParenthesis) parentheses++;
            else if (type == TSqlTokenType.RightParenthesis) parentheses--;
            if (parentheses > 0) continue;

            if (type == TSqlTokenType.Case) cases++;
            else if (type == TSqlTokenType.End && cases > 0) cases--;
            else if (cases > 0) continue;
            else if (EndsStatement(tokens[i])) return;
            else if (type == TSqlTokenType.Comma && i + 1 < tokens.Count
                && tokens[i + 1].TokenType == TSqlTokenType.Variable)
            {
                declared.Add(tokens[++i].Text);
            }
        }
    }

    /* A statement needs no semicolon, so the words that can start the next one end it too. */
    private static bool EndsStatement(TSqlParserToken token) =>
        token.TokenType is TSqlTokenType.Semicolon or TSqlTokenType.Declare or TSqlTokenType.Select
            or TSqlTokenType.Insert or TSqlTokenType.Update or TSqlTokenType.Delete
            or TSqlTokenType.Merge or TSqlTokenType.With or TSqlTokenType.Set or TSqlTokenType.If
            or TSqlTokenType.Else or TSqlTokenType.While or TSqlTokenType.Begin or TSqlTokenType.End
            or TSqlTokenType.Exec or TSqlTokenType.Execute or TSqlTokenType.Print
            or TSqlTokenType.Raiserror or TSqlTokenType.Return or TSqlTokenType.Create
            or TSqlTokenType.Alter or TSqlTokenType.Drop or TSqlTokenType.Fetch;

    private static bool IsModuleDefinition(List<TSqlParserToken> tokens)
    {
        if (tokens.Count < 2 || tokens[0].TokenType is not (TSqlTokenType.Create or TSqlTokenType.Alter))
            return false;

        var kind = tokens[1].TokenType == TSqlTokenType.Or && tokens.Count > 3 ? tokens[3] : tokens[1];
        return kind.TokenType is TSqlTokenType.Proc or TSqlTokenType.Procedure or TSqlTokenType.Function
            or TSqlTokenType.Trigger;
    }
}
