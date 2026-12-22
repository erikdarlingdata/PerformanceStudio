using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The catalog rows of one object, served to <see cref="SchemaQueryService.ReadDefinitionScriptAsync"/>
/// in place of a server: the object's own row, then the result sets of its table or view batch.
/// A table's last set is the other objects, which it reads with a command of their own.
/// A synonym's one set is the parts of its base name, and <see cref="Base"/> is that object.
/// </summary>
internal sealed class FakeCatalog(
    IReadOnlyDictionary<string, object?> found,
    params IReadOnlyList<IReadOnlyDictionary<string, object?>>[] sets)
{
    /// <summary>Every batch that was run, in order.</summary>
    public List<string> Batches { get; } = new();

    /// <summary>The number of the command that fails as a server error would, counted from 1.</summary>
    public int? FailingBatch { get; init; }

    /// <summary>The object a synonym stands for. Without one, its database cannot be opened.</summary>
    public FakeCatalog? Base { get; init; }

    /// <summary>The database and name that were opened for the base object.</summary>
    public (string? Database, string Name)? Opened { get; private set; }

    public Task<string> ScriptAsync(TableName name) =>
        SchemaQueryService.ReadDefinitionScriptAsync(
            CreateCommand, name, CancellationToken.None,
            (database, lookupName) =>
            {
                Opened = (database, lookupName);
                return Base is { } baseObject
                    ? Task.FromResult<Func<string, DbCommand>>(baseObject.CreateCommand)
                    : Task.FromException<Func<string, DbCommand>>(new Failure("Cannot open database.\r\nLogin failed."));
            });

    private DbCommand CreateCommand(string query)
    {
        Batches.Add(query);
        if (Batches.Count == FailingBatch)
            throw new Failure("The server refused the query.");

        var served = Batches.Count == 1 ? [[found]]
            : found.GetValueOrDefault("object_type") as string != "U" ? sets
            : Batches.Count == 2 ? sets[..^1]
            : sets[^1..];
        return new Command(Data(served)) { CommandText = query };
    }

    private sealed class Failure(string message) : DbException(message);

    private static DataSet Data(IReadOnlyList<IReadOnlyList<IReadOnlyDictionary<string, object?>>> sets)
    {
        var data = new DataSet();
        foreach (var rows in sets)
        {
            var table = data.Tables.Add($"set{data.Tables.Count}");
            var names = rows.SelectMany(r => r.Keys).Distinct().ToList();
            // A reader cannot be made over a table with no columns.
            foreach (var name in names.Count > 0 ? names : ["none"])
                table.Columns.Add(name, typeof(object));
            foreach (var row in rows)
                table.Rows.Add(names.Select(n => row.GetValueOrDefault(n) ?? DBNull.Value).ToArray());
        }
        return data;
    }

    private sealed class Command(DataSet data) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object ExecuteScalar() => throw new NotSupportedException();
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => data.CreateDataReader();
    }
}
