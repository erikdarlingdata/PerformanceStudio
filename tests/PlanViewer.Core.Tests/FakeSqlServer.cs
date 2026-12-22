using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Data.SqlClient;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A <see cref="SqlException"/> with a chosen error number. SqlClient gives no public way to build
/// one, and the reads under test catch that type only, so this goes through its internals.
/// </summary>
internal static class SqlErrors
{
    private const BindingFlags Hidden =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;

    public static SqlException Create(int number, string message)
    {
        var constructor = typeof(SqlError).GetConstructors(Hidden)
            .OrderBy(c => c.GetParameters().Length)
            .First();
        var arguments = constructor.GetParameters()
            .Select(p =>
                p.Name == "infoNumber" ? number
                : p.ParameterType == typeof(string) ? (object?)(p.Name == "errorMessage" ? message : "")
                : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType)
                : null)
            .ToArray();

        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        typeof(SqlErrorCollection).GetMethod("Add", Hidden)!.Invoke(errors, [constructor.Invoke(arguments)]);

        return (SqlException)typeof(SqlException)
            .GetMethod("CreateException", Hidden, [typeof(SqlErrorCollection), typeof(string)])!
            .Invoke(null, [errors, "16.0.0"])!;
    }
}

/// <summary>
/// A connection that answers the metadata and index queries as a server does: a batch that names
/// something the server refuses fails as a whole, with all of its result sets.
/// </summary>
internal sealed class FakeSqlServer(string version) : DbConnection
{
    public bool DeniesServerState { get; init; }
    public bool RefusesScopedConfigs { get; init; }

    /// <summary>The error a query that reads the index usage numbers fails with, if any.</summary>
    public int? UsageError { get; init; }

    /// <summary>
    /// A query naming this is cancelled while it runs: the token is cancelled and the server
    /// answers with an error, which is what SqlClient does.
    /// </summary>
    public (string Text, CancellationTokenSource Source, int Number)? CancelOn { get; init; }

    public List<(string Name, string Value, string? Secondary)> ScopedRows { get; } = new();
    public List<string> Queries { get; } = new();
    public string LastQuery => Queries.Count > 0 ? Queries[^1] : "";

    public DbDataReader Run(string query)
    {
        Queries.Add(query);
        var results = new List<DataTable>();

        if (CancelOn is { } cancel && query.Contains(cancel.Text))
        {
            cancel.Source.Cancel();
            throw SqlErrors.Create(cancel.Number, "Operation cancelled by user.");
        }

        if (query.Contains("dm_os_sys_info") && DeniesServerState)
            throw SqlErrors.Create(300, "VIEW SERVER STATE permission was denied.");
        if (query.Contains("dm_db_index_usage_stats") && UsageError is { } usageError)
            throw SqlErrors.Create(usageError, "permission was denied");
        if (query.Contains("is_value_default") && version.StartsWith("13."))
            throw SqlErrors.Create(207, "Invalid column name 'is_value_default'.");
        if (query.Contains("database_scoped_configurations") && RefusesScopedConfigs)
            throw SqlErrors.Create(229, "The SELECT permission was denied.");

        if (query.Contains("@@SERVERNAME"))
            results.Add(Table(["TESTSERVER", "16.0.4000.1", "RTM", "Developer Edition (64-bit)"]));
        if (query.Contains("dm_os_sys_info"))
            results.Add(Table([16, 65536L * 1024]));
        if (query.Contains("sys.configurations"))
            results.Add(Table(
                ["max degree of parallelism", 8L],
                ["cost threshold for parallelism", 50L],
                ["max server memory (MB)", 4096L]));
        if (query.Contains("sys.databases"))
            results.Add(Table(["db", (byte)130, "Latin1_General_CI_AS", (byte)0, true, true, true, false, false]));
        if (query.Contains("database_scoped_configurations"))
            results.Add(Table(
                [typeof(string), typeof(string), typeof(string)],
                ScopedRows.Select(r => new object?[] { r.Name, r.Value, r.Secondary }).ToArray()));
        if (query.Contains("FROM sys.indexes AS i"))
            results.Add(OneIndex(withUsage: query.Contains("us.user_seeks")));

        return new DataTableReader(results.ToArray());
    }

    /* The index query's columns, in its order. */
    private static DataTable OneIndex(bool withUsage)
    {
        Type s = typeof(string), b = typeof(bool), l = typeof(long), i = typeof(int), d = typeof(double);
        long? Usage(long value) => withUsage ? value : null;

        return Table(
            [s, s, b, b, s, s, s, l, d, l, l, l, l, i, b, b, b, b, s, s, s, i, s, s, s, d, d, d, d, s, s, s, s, i, i, b, s],
            [[
                "IX_T_A", "NONCLUSTERED", false, false, "[A]", "", null, 1000L, 1.5,
                Usage(5), Usage(6), Usage(7), Usage(8),
                0, false, true, true, false, "NONE",
                null, null, null, null, null, null, null, null, null, null, null, null, null, null,
                null, null, false, null
            ]]);
    }

    private static DataTable Table(params object?[][] rows) =>
        Table(rows[0].Select(v => v!.GetType()).ToArray(), rows);

    private static DataTable Table(Type[] columns, object?[][] rows)
    {
        var table = new DataTable();
        foreach (var type in columns)
            table.Columns.Add($"c{table.Columns.Count}", type);
        foreach (var row in rows)
            table.Rows.Add(row);
        return table;
    }

    public override string ServerVersion => version;

    [AllowNull]
    public override string ConnectionString { get; set; } = "";
    public override string Database => "db";
    public override string DataSource => "fake";
    public override ConnectionState State => ConnectionState.Open;
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
    public override void Close() { }
    public override void Open() { }
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        throw new NotSupportedException();
    protected override DbCommand CreateDbCommand() => new FakeSqlCommand(this);

    private sealed class FakeSqlCommand(FakeSqlServer server) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = server;
        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object? ExecuteScalar() => throw new NotSupportedException();
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => server.Run(CommandText);
    }
}
