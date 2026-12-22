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
/// </summary>
internal sealed class FakeCatalog(
    IReadOnlyDictionary<string, object?> found,
    params IReadOnlyList<IReadOnlyDictionary<string, object?>>[] sets)
{
    /// <summary>Every batch that was run, in order.</summary>
    public List<string> Batches { get; } = new();

    /// <summary>The number of the command that fails as a server error would, counted from 1.</summary>
    public int? FailingBatch { get; init; }

    public Task<string> ScriptAsync(TableName name) =>
        SchemaQueryService.ReadDefinitionScriptAsync(
            query =>
            {
                Batches.Add(query);
                if (Batches.Count == FailingBatch)
                    throw new Failure();

                var served = Batches.Count == 1 ? [[found]]
                    : found.GetValueOrDefault("object_type") as string != "U" ? sets
                    : Batches.Count == 2 ? sets[..^1]
                    : sets[^1..];
                return new Command(Data(served)) { CommandText = query };
            },
            name, CancellationToken.None);

    private sealed class Failure() : DbException("The server refused the query.");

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
