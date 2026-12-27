using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace PlanViewer.Core.Services;

/// <summary>
/// The kind of SQL object found at a cursor position.
/// </summary>
public enum SqlObjectKind
{
    Table,
    View,
    Function,
    Procedure,
    Unknown
}

/// <summary>
/// Represents a resolved SQL object at a specific cursor position.
/// </summary>
public sealed class ResolvedSqlObject
{
    /// <summary>
    /// The server part of a four-part name as written, or empty when the name has none. A name
    /// with a server part is on a linked server, so the schema lookups must not run for it.
    /// </summary>
    public string ServerName { get; init; } = "";

    /// <summary>
    /// The database part of the name, unquoted. For a name without one, <see cref="SqlObjectResolver.Resolve(string, int)"/>
    /// gives the database of the last USE before it. Empty when there is neither.
    /// </summary>
    public string DatabaseName { get; init; } = "";
    public required string SchemaName { get; init; }
    public required string ObjectName { get; init; }
    public required SqlObjectKind Kind { get; init; }

    /// <summary>
    /// The name with each part bracketed: [server].[database].[schema].[object], leaving out the
    /// parts there are none of. A database with no schema keeps both dots: [database]..[object].
    /// For display. A part that has a dot, a space or a bracket in it stays one part.
    /// </summary>
    public string FullName => string.Join(".",
        new[] { ServerName, DatabaseName, SchemaName, ObjectName }
            .SkipWhile(string.IsNullOrEmpty)
            .Where(part => part.Length > 0 || DatabaseName.Length > 0)
            .Select(part => part.Length == 0 ? "" : SchemaQueryService.QuoteName(part)));

    /// <summary>True when the name has a server part, which makes it an object on a linked server.</summary>
    public bool IsLinkedServerObject => SchemaQueryService.IsLinkedServerObject(ServerName);

    /// <summary>
    /// [schema].[object] with no database part: the name to hand to the SchemaQueryService
    /// lookups, together with <see cref="DatabaseName"/> as their database argument.
    /// </summary>
    public string LookupName => SchemaQueryService.LookupName(SchemaName, ObjectName);

    /// <summary>The name the scripts write: database, schema and object, unquoted, for them to bracket.</summary>
    public TableName ScriptName => new(DatabaseName, SchemaName, ObjectName);
}

/// <summary>
/// Parses T-SQL text using ScriptDom and resolves what object is at a given cursor offset.
/// </summary>
public static class SqlObjectResolver
{
    /// <summary>
    /// Resolve the SQL object at the given zero-based character offset in the SQL text.
    /// Returns null if no recognizable object is at that position, or if the text is too long or
    /// too deeply nested to parse while the UI thread waits (see <see cref="ScriptDomStack"/>).
    /// </summary>
    public static ResolvedSqlObject? Resolve(string sqlText, int offset) => Resolve(sqlText, offset, out _);

    /// <param name="refused">True when the text was too long or too deeply nested to look in.</param>
    /// <param name="followUse">False on Azure SQL Database, which refuses a USE of another database.</param>
    internal static ResolvedSqlObject? Resolve(string sqlText, int offset, out bool refused, bool followUse = true)
    {
        refused = false;
        if (string.IsNullOrWhiteSpace(sqlText) || offset < 0 || offset >= sqlText.Length)
            return null;

        refused = !ScriptDomStack.TryRun(sqlText, () => ResolveParsed(sqlText, offset, followUse), out var found,
            ScriptDomStack.MaxNestingOnUiThread);
        return found;
    }

    private static ResolvedSqlObject? ResolveParsed(string sqlText, int offset, bool followUse)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);

        using var reader = new StringReader(sqlText);
        var fragment = parser.Parse(reader, out var errors);

        if (fragment == null)
            return null;

        var visitor = new ObjectAtOffsetVisitor(offset, TableNames.In(fragment));
        fragment.Accept(visitor);

        /* A name with a database or a server of its own does not follow USE, and a temp table is in
           tempdb whatever the database is. */
        if (!followUse || visitor.Result is not { DatabaseName: "", ServerName: "" } found || found.ObjectName.StartsWith('#')
            || SqlBatchSplitter.DatabaseInUseAt(sqlText, offset) is not { } database)
            return visitor.Result;

        return new ResolvedSqlObject
        {
            DatabaseName = database,
            SchemaName = found.SchemaName,
            ObjectName = found.ObjectName,
            Kind = found.Kind
        };
    }

    /// <summary>
    /// Resolve all distinct SQL objects referenced in the text.
    /// </summary>
    public static IReadOnlyList<ResolvedSqlObject> ResolveAll(string sqlText)
    {
        if (string.IsNullOrWhiteSpace(sqlText)
            || !ScriptDomStack.TryRun(sqlText, () => ResolveAllParsed(sqlText), out var all))
            return Array.Empty<ResolvedSqlObject>();

        return all;
    }

    private static IReadOnlyList<ResolvedSqlObject> ResolveAllParsed(string sqlText)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);

        using var reader = new StringReader(sqlText);
        var fragment = parser.Parse(reader, out var errors);

        if (fragment == null)
            return Array.Empty<ResolvedSqlObject>();

        var visitor = new AllObjectsVisitor(TableNames.In(fragment));
        fragment.Accept(visitor);

        return visitor.Results;
    }

    /// <summary>
    /// A method of the xml type on a column (<c>t.x.value(...)</c>) parses as a function in a schema
    /// named after the column. SQL Server takes the method names in lower case only. A user's own
    /// function with exactly one of these names is taken for the method.
    /// </summary>
    private static bool IsXmlMethod(Identifier? name) =>
        name?.Value is "value" or "query" or "exist" or "modify" or "nodes";

    /// <summary>
    /// Walks the AST to find the object reference whose token span covers the given offset.
    /// </summary>
    private sealed class ObjectAtOffsetVisitor : TSqlFragmentVisitor
    {
        private readonly int _offset;
        private readonly TableNames _names;

        public ResolvedSqlObject? Result { get; private set; }

        public ObjectAtOffsetVisitor(int offset, TableNames names) => (_offset, _names) = (offset, names);

        public override void Visit(NamedTableReference node)
        {
            if (Covers(node.SchemaObject, _offset))
            {
                Result = _names.ObjectFor(node);
            }
        }

        /* Only a call with a schema: a scalar function of the user's own cannot be called without
           one, so a bare name is a built-in and has no definition to show. */
        public override void Visit(FunctionCall node)
        {
            if (node.CallTarget is MultiPartIdentifierCallTarget target && !IsXmlMethod(node.FunctionName))
            {
                if (CoversIdentifier(target.MultiPartIdentifier, _offset) ||
                    CoversToken(node.FunctionName, _offset))
                {
                    Result = FromFunctionCall(target.MultiPartIdentifier, node.FunctionName.Value, SqlObjectKind.Function);
                }
            }
        }

        public override void Visit(SchemaObjectFunctionTableReference node)
        {
            if (Covers(node.SchemaObject, _offset) && !IsXmlMethod(node.SchemaObject.BaseIdentifier))
            {
                Result = FromSchemaObjectName(node.SchemaObject, SqlObjectKind.Function);
            }
        }

        public override void Visit(ExecutableProcedureReference node)
        {
            if (node.ProcedureReference?.ProcedureReference != null &&
                Covers(node.ProcedureReference.ProcedureReference.Name, _offset))
            {
                Result = FromSchemaObjectName(
                    node.ProcedureReference.ProcedureReference.Name,
                    SqlObjectKind.Procedure);
            }
        }
    }

    /// <summary>
    /// Collects all distinct object references in the SQL text.
    /// </summary>
    private sealed class AllObjectsVisitor : TSqlFragmentVisitor
    {
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ResolvedSqlObject> _results = new();

        private readonly TableNames _names;

        public AllObjectsVisitor(TableNames names) => _names = names;

        public IReadOnlyList<ResolvedSqlObject> Results => _results;

        public override void Visit(NamedTableReference node)
        {
            if (_names.ObjectFor(node) is { } found)
                Add(found);
        }

        public override void Visit(SchemaObjectFunctionTableReference node)
        {
            if (!IsXmlMethod(node.SchemaObject.BaseIdentifier))
                Add(FromSchemaObjectName(node.SchemaObject, SqlObjectKind.Function));
        }

        public override void Visit(ExecutableProcedureReference node)
        {
            if (node.ProcedureReference?.ProcedureReference?.Name != null)
            {
                Add(FromSchemaObjectName(
                    node.ProcedureReference.ProcedureReference.Name,
                    SqlObjectKind.Procedure));
            }
        }

        private void Add(ResolvedSqlObject obj)
        {
            if (_seen.Add(obj.FullName))
                _results.Add(obj);
        }
    }

    /// <summary>
    /// The table names that are not a table of their own: an alias that UPDATE or DELETE targets,
    /// and a CTE name, inside the statement that declares it.
    /// </summary>
    private sealed class TableNames : TSqlFragmentVisitor
    {
        private readonly Dictionary<NamedTableReference, TableReference> _aliasTargets = new();
        private readonly HashSet<NamedTableReference> _cteReferences = new();

        public static TableNames In(TSqlFragment fragment)
        {
            var names = new TableNames();
            fragment.Accept(names);
            return names;
        }

        /// <summary>The object a table name stands for, or null when it stands for none.</summary>
        public ResolvedSqlObject? ObjectFor(NamedTableReference node)
        {
            var table = _aliasTargets.GetValueOrDefault(node) ?? node;
            return table switch
            {
                NamedTableReference named when !_cteReferences.Contains(named) =>
                    FromSchemaObjectName(named.SchemaObject, SqlObjectKind.Table),
                SchemaObjectFunctionTableReference function =>
                    FromSchemaObjectName(function.SchemaObject, SqlObjectKind.Function),
                /* A CTE, a derived table, a table variable and the like. */
                _ => null
            };
        }

        public override void Visit(UpdateSpecification node) => FindAlias(node.Target, node.FromClause);

        public override void Visit(DeleteSpecification node) => FindAlias(node.Target, node.FromClause);

        /* SELECT, INSERT, UPDATE, DELETE and MERGE: every statement that can start with WITH. */
        public override void Visit(StatementWithCtesAndXmlNamespaces node)
        {
            var ctes = node.WithCtesAndXmlNamespaces?.CommonTableExpressions;
            if (ctes == null || ctes.Count == 0)
                return;

            /* A CTE sees itself and the ones before it. The same name before that is a table. */
            var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var inCtes = new HashSet<NamedTableReference>();
            foreach (var cte in ctes)
            {
                visible.Add(cte.ExpressionName.Value);
                foreach (var reference in TableReferencesIn(cte))
                {
                    inCtes.Add(reference);
                    if (IsOneOf(reference, visible))
                        _cteReferences.Add(reference);
                }
            }

            /* The rest of the statement sees all of them. */
            foreach (var reference in TableReferencesIn(node))
            {
                if (!inCtes.Contains(reference) && IsOneOf(reference, visible))
                    _cteReferences.Add(reference);
            }
        }

        /* A target of one part is first looked for among the names FROM exposes. */
        private void FindAlias(TableReference target, FromClause? from)
        {
            if (from == null || target is not NamedTableReference named || !IsOnePart(named.SchemaObject))
                return;

            var name = named.SchemaObject.BaseIdentifier.Value;
            var sources = new List<TableReference>();
            foreach (var reference in from.TableReferences)
                AddSources(reference, sources);

            var match = sources.Find(s => Same(AliasOf(s), name))
                ?? sources.Find(s => s is NamedTableReference { Alias: null } table
                    && Same(table.SchemaObject.BaseIdentifier.Value, name));
            if (match != null)
                _aliasTargets[named] = match;
        }

        /* The tables FROM joins, not those inside its derived tables. */
        private static void AddSources(TableReference reference, List<TableReference> sources)
        {
            switch (reference)
            {
                case JoinTableReference join:
                    AddSources(join.FirstTableReference, sources);
                    AddSources(join.SecondTableReference, sources);
                    break;
                case JoinParenthesisTableReference parenthesis:
                    AddSources(parenthesis.Join, sources);
                    break;
                default:
                    sources.Add(reference);
                    break;
            }
        }

        private static string? AliasOf(TableReference reference) => reference switch
        {
            TableReferenceWithAlias withAlias => withAlias.Alias?.Value,
            _ => null
        };

        private static bool Same(string? left, string right) =>
            string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        private static bool IsOnePart(SchemaObjectName name) => name.Identifiers.Count == 1;

        private static bool IsOneOf(NamedTableReference reference, HashSet<string> names) =>
            IsOnePart(reference.SchemaObject) && names.Contains(reference.SchemaObject.BaseIdentifier.Value);

        private static List<NamedTableReference> TableReferencesIn(TSqlFragment fragment)
        {
            var collector = new Collector();
            fragment.Accept(collector);
            return collector.Found;
        }

        private sealed class Collector : TSqlFragmentVisitor
        {
            public List<NamedTableReference> Found { get; } = new();

            public override void Visit(NamedTableReference node) => Found.Add(node);
        }
    }

    // --- Helpers ---

    private static ResolvedSqlObject FromSchemaObjectName(SchemaObjectName name, SqlObjectKind kind)
    {
        return new ResolvedSqlObject
        {
            ServerName = name.ServerIdentifier?.Value ?? "",
            DatabaseName = name.DatabaseIdentifier?.Value ?? "",
            SchemaName = name.SchemaIdentifier?.Value ?? "",
            ObjectName = name.BaseIdentifier?.Value ?? "",
            Kind = kind
        };
    }

    private static ResolvedSqlObject FromFunctionCall(
        MultiPartIdentifier identifier, string functionName, SqlObjectKind kind)
    {
        // e.g., dbo.MyFunction() → schema = "dbo", object = "MyFunction";
        // OtherDb.dbo.MyFunction() → database = "OtherDb" as well;
        // Srv.OtherDb.dbo.MyFunction() → server = "Srv" as well
        var parts = identifier.Identifiers;
        var schema = parts.Count > 0 ? parts[parts.Count - 1].Value : "";
        var database = parts.Count > 1 ? parts[parts.Count - 2].Value : "";
        var server = parts.Count > 2 ? parts[parts.Count - 3].Value : "";

        return new ResolvedSqlObject
        {
            ServerName = server,
            DatabaseName = database,
            SchemaName = schema,
            ObjectName = functionName,
            Kind = kind
        };
    }

    /// <summary>
    /// Check if a SchemaObjectName's token range covers the given offset.
    /// </summary>
    private static bool Covers(SchemaObjectName name, int offset)
    {
        if (name == null) return false;

        int start = name.StartOffset;
        int end = start + name.FragmentLength;
        return offset >= start && offset < end;
    }

    /// <summary>
    /// Check if a MultiPartIdentifier's token range covers the given offset.
    /// </summary>
    private static bool CoversIdentifier(MultiPartIdentifier identifier, int offset)
    {
        if (identifier == null) return false;

        int start = identifier.StartOffset;
        int end = start + identifier.FragmentLength;
        return offset >= start && offset < end;
    }

    /// <summary>
    /// Check if a single Identifier token covers the given offset.
    /// </summary>
    private static bool CoversToken(Identifier token, int offset)
    {
        if (token == null) return false;

        int start = token.StartOffset;
        int end = start + token.FragmentLength;
        return offset >= start && offset < end;
    }
}
