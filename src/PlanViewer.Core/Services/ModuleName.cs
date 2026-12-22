using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace PlanViewer.Core.Services;

/// <summary>The name a view, procedure, function or trigger definition creates, as its text writes it.</summary>
internal static class ModuleName
{
    /// <summary>
    /// Reads the name after CREATE from the parser's tokens, so comments and a body the parser
    /// cannot read do not matter. Null when no CREATE of a module is found.
    /// </summary>
    public static (string? Schema, string Name)? Read(string definition)
    {
        /* With the module's own QUOTED_IDENTIFIER unknown: ON reads "name" as a name, and OFF
           reads a body whose strings are in double quotes. */
        return Read(definition, quotedIdentifiers: true) ?? Read(definition, quotedIdentifiers: false);
    }

    private static (string? Schema, string Name)? Read(string definition, bool quotedIdentifiers)
    {
        using var reader = new StringReader(definition);
        var tokens = new TSql170Parser(quotedIdentifiers)
            .GetTokenStream(reader, out _)
            .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace
                or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment))
            .ToList();

        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].TokenType != TSqlTokenType.Create)
                continue;

            var next = i + 1;
            if (next + 1 < tokens.Count && tokens[next].TokenType == TSqlTokenType.Or
                && tokens[next + 1].TokenType == TSqlTokenType.Alter)
            {
                next += 2;
            }

            if (next >= tokens.Count || tokens[next].TokenType is not (TSqlTokenType.Procedure
                or TSqlTokenType.Proc or TSqlTokenType.Function or TSqlTokenType.View or TSqlTokenType.Trigger))
            {
                continue;
            }

            var parts = new List<string>();
            for (next++; next < tokens.Count; next += 2)
            {
                var text = tokens[next].Text;
                if (string.IsNullOrEmpty(text) || !(text[0] == '[' || text[0] == '"' || text[0] == '#'
                    || text[0] == '_' || char.IsLetter(text[0])))
                {
                    break;
                }

                parts.Add(Identifier.DecodeIdentifier(text, out _));
                if (next + 1 >= tokens.Count || tokens[next + 1].TokenType != TSqlTokenType.Dot)
                    break;
            }

            if (parts.Count == 0)
                return null;

            return (parts.Count > 1 ? parts[^2] : null, parts[^1]);
        }

        return null;
    }
}
