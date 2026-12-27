using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace PlanViewer.Core.Services;

/// <summary>The database a plan's query is taken to have run in.</summary>
/// <param name="Name">The database, or null when nothing says which.</param>
/// <param name="IsKnown">Whether the app knows it from the capture, rather than from the plan's table references.</param>
/// <param name="Note">What a repro script says about it. Null for a known one.</param>
public sealed record PlanDatabaseChoice(string? Name, bool IsKnown, string? Note);

/// <summary>
/// The database a plan came from (#810). Showplan XML has no database context attribute: the name
/// is only on the object and column references.
/// </summary>
public static class PlanDatabase
{
    /// <summary>
    /// The database the plan was captured in when the app knows it. Otherwise the one database that
    /// the plan's object and column references name, which is a guess, and no evidence at all when
    /// <paramref name="queryText"/> names that database itself. tempdb and the resource database are
    /// never the database a query ran in, so they are left out.
    /// </summary>
    public static PlanDatabaseChoice Choose(string? capturedIn, string? planXml, string? queryText)
    {
        if (!string.IsNullOrEmpty(capturedIn))
            return new PlanDatabaseChoice(capturedIn, IsKnown: true, null);

        var names = Names(planXml);
        return names.Count switch
        {
            1 when TextNames(queryText, names[0]) => Unknown(
                $"The plan does not say which database it ran in. The query text names {names[0]} itself, so there is no USE statement. Add one before executing."),
            1 => new PlanDatabaseChoice(names[0], IsKnown: false,
                $"The plan does not say which database it ran in. {names[0]} is a guess from the tables in the plan. Check it before executing."),
            0 => Unknown("The plan does not name a database, so there is no USE statement. Add one before executing."),
            _ => Unknown($"The plan names several databases ({string.Join(", ", names)}), so there is no USE statement. Add one before executing."),
        };

        static PlanDatabaseChoice Unknown(string note) => new(null, IsKnown: false, note);
    }

    internal static List<string> Names(string? planXml)
    {
        if (string.IsNullOrEmpty(planXml)) return new List<string>();

        try
        {
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            return PlanXml.Parse(planXml).Descendants()
                .Where(e => e.Name == ns + "Object" || e.Name == ns + "ColumnReference")
                .Select(e => Unquote(e.Attribute("Database")?.Value))
                .Where(n => n.Length > 0
                    && !n.Equals("tempdb", StringComparison.OrdinalIgnoreCase)
                    && !n.Equals("mssqlsystemresource", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException or ArgumentException)
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Whether <paramref name="queryText"/> has a name such as Sales.dbo.t or Sales..t for
    /// <paramref name="database"/>.
    /// </summary>
    private static bool TextNames(string? queryText, string database) =>
        !string.IsNullOrEmpty(queryText)
        // The UI thread waits for this. A longer text keeps the guess, which its note says is one.
        && queryText.Length <= ScriptDomStack.MaxParsedLengthOnUiThread
        && queryText.Contains('.')
        && SqlBatchSplitter.Split(ReproScriptBuilder.StripParameterPrefix(queryText.Trim()))
            .Any(batch => ParsedNames(batch.Text, database) ?? TokensName(batch.Text, database));

    /// <summary>Whether the text changes the database with USE. The USE of a query hint does not.</summary>
    internal static bool ChangesDatabase(string? queryText)
    {
        if (queryText?.Contains("USE", StringComparison.OrdinalIgnoreCase) != true)
            return false;

        var tokens = SignificantTokens(queryText);
        return Enumerable.Range(0, Math.Max(0, tokens.Count - 1)).Any(i => tokens[i].TokenType == TSqlTokenType.Use
            && tokens[i + 1].TokenType != TSqlTokenType.Plan
            && !tokens[i + 1].Text.Equals("HINT", StringComparison.OrdinalIgnoreCase));
    }

    private static List<TSqlParserToken> SignificantTokens(string sql) =>
        new TSql170Parser(initialQuotedIdentifiers: true)
            .GetTokenStream(new StringReader(sql), out _)
            .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile))
            .ToList();

    /* Null for text that the parser cannot read. */
    private static bool? ParsedNames(string sql, string database)
    {
        try
        {
            var read = ScriptDomStack.TryRun(sql, () =>
            {
                var parsed = new TSql170Parser(initialQuotedIdentifiers: true)
                    .Parse(new StringReader(sql), out var errors);
                if (errors.Count > 0)
                    return (bool?)null;

                var visitor = new DatabaseVisitor();
                parsed.Accept(visitor);
                return visitor.Names.Contains(database);
            }, out var named, ScriptDomStack.MaxNestingOnUiThread);

            return read ? named : null;
        }
        catch (Exception)
        {
            // ScriptDom can fail on text it cannot read, and the tokens still answer.
            return null;
        }
    }

    private sealed class DatabaseVisitor : TSqlFragmentVisitor
    {
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        public override void Visit(SchemaObjectName node)
        {
            // A name with a server in front is on another server.
            if (node.DatabaseIdentifier is { } name && node.ServerIdentifier == null)
                Names.Add(name.Value);
        }

        public override void Visit(FunctionCall node)
        {
            if (node.CallTarget is MultiPartIdentifierCallTarget { MultiPartIdentifier.Identifiers: { Count: 2 } parts })
                Names.Add(parts[0].Value);
        }
    }

    /* A part of a batch, such as "ELSE DELETE ...", does not parse. A schema.table.column that starts
       with the same word counts here too, which only leaves the guess out. */
    private static bool TokensName(string sql, string database)
    {
        var tokens = SignificantTokens(sql);

        return Enumerable.Range(0, tokens.Count).Any(i =>
            IsName(i) && !IsDot(i - 1) && IsDot(i + 1)
            && Identifier.DecodeIdentifier(tokens[i].Text, out _).Equals(database, StringComparison.OrdinalIgnoreCase)
            && (IsDot(i + 2) || (IsName(i + 2) && IsDot(i + 3))));

        bool IsDot(int at) => at >= 0 && at < tokens.Count && tokens[at].TokenType == TSqlTokenType.Dot;
        bool IsName(int at) => at < tokens.Count
            && tokens[at].TokenType is (TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier);
    }

    private static string Unquote(string? name) =>
        name is ['[', .., ']'] ? name[1..^1].Replace("]]", "]") : name ?? "";
}
