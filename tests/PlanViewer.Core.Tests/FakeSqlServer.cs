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
    public bool RefusesConfigurations { get; init; }

    /// <summary>The refused settings read also ends the connection, as a severe error does.</summary>
    public bool ClosesOnRefusedConfigurations { get; init; }

    private ConnectionState _state = ConnectionState.Open;

    /// <summary>SERVERPROPERTY('EngineEdition'): 3 is Enterprise and Developer.</summary>
    public int? EngineEdition { get; init; } = 3;

    /// <summary>SERVERPROPERTY('ProductVersion').</summary>
    public string ProductVersion { get; init; } = "16.0.4000.1";

    /// <summary>The name the client connected to.</summary>
    public string Host { get; init; } = "fake";

    /// <summary>DB_ID() is not the database's sys.databases.database_id, as on Azure SQL Database.</summary>
    public bool DatabaseIdsDiffer { get; init; }

    public bool DatabaseRowMissing { get; init; }

    /// <summary>The error a query that reads the index usage numbers fails with, if any.</summary>
    public int? UsageError { get; init; }

    /// <summary>Whether the server has the index columns that newer versions added.</summary>
    public bool NewerIndexColumns { get; init; } = true;

    /// <summary>
    /// The object's indexes are a primary XML index and a secondary one. Neither has partition rows
    /// of its own, so their compression is in the third result set, from the internal table.
    /// </summary>
    public bool XmlIndexes { get; init; }

    /// <summary>The object has no index: the three result sets of the index batch are empty.</summary>
    public bool NoIndexes { get; init; }

    /// <summary>The sys.all_objects type of the object the script names, null when there is none.</summary>
    public string? ObjectType { get; init; } = "U";

    /// <summary>
    /// A query naming this is cancelled while it runs: the token is cancelled and the server
    /// answers with an error, which is what SqlClient does.
    /// </summary>
    public (string Text, CancellationTokenSource Source, int Number)? CancelOn { get; init; }

    public List<(string Name, string Value, string? Secondary)> ScopedRows { get; } = new();
    /// <summary>The parts of the object's base name, when it is a synonym.</summary>
    public (string? Database, string? Schema, string? Name) SynonymBase { get; init; }

    /// <summary>The synonym is gone by the time its base name is read.</summary>
    public bool SynonymDropped { get; init; }

    public List<string> Queries { get; } = new();
    public string LastQuery => Queries.Count > 0 ? Queries[^1] : "";

    public DbDataReader Run(string query)
    {
        if (_state != ConnectionState.Open)
            throw new InvalidOperationException("The connection is closed.");
        Queries.Add(query);
        var results = new List<DataTable>();

        if (CancelOn is { } cancel && query.Contains(cancel.Text))
        {
            cancel.Source.Cancel();
            throw SqlErrors.Create(cancel.Number, "Operation cancelled by user.");
        }

        if (query.Contains("dm_os_sys_info") && DeniesServerState)
            throw SqlErrors.Create(300, "VIEW SERVER STATE permission was denied.");
        if (query.Contains("sys.configurations") && ClosesOnRefusedConfigurations)
            _state = ConnectionState.Closed;
        if (query.Contains("sys.configurations") && (RefusesConfigurations || ClosesOnRefusedConfigurations))
            throw SqlErrors.Create(229, "The SELECT permission was denied.");
        if (query.Contains("dm_db_index_usage_stats") && UsageError is { } usageError)
            throw SqlErrors.Create(usageError, "permission was denied");
        if (query.Contains("is_value_default") && version.StartsWith("13."))
            throw SqlErrors.Create(207, "Invalid column name 'is_value_default'.");
        if (query.Contains("database_scoped_configurations") && RefusesScopedConfigs)
            throw SqlErrors.Create(229, "The SELECT permission was denied.");

        /* The object's own row, which names the columns the feature query names too. */
        if (query.Contains("object_type = RTRIM(o.type)"))
            return new DataTableReader(Named(("database_name", "db"), ("object_type", ObjectType), ("schema_name", "dbo"),
                ("synonym_base", ObjectType == "SN" ? "[base]" : null)));

        if (query.Contains("PARSENAME(sn.base_object_name") && SynonymDropped)
            return new DataTableReader(new DataTable());

        if (query.Contains("PARSENAME(sn.base_object_name"))
            return new DataTableReader(Named(("server_name", null), ("database_name", SynonymBase.Database),
                ("schema_name", SynonymBase.Schema), ("object_name", SynonymBase.Name)));

        if (query.Contains("@@SERVERNAME"))
            results.Add(Table(
                [typeof(string), typeof(string), typeof(string), typeof(string), typeof(int)],
                [["TESTSERVER", ProductVersion, "RTM", "Developer Edition (64-bit)", EngineEdition]]));
        if (query.Contains("dm_os_sys_info"))
            results.Add(Table([16, 65536L * 1024]));
        if (query.Contains("sys.configurations"))
            results.Add(Table(
                ["max degree of parallelism", 8L],
                ["cost threshold for parallelism", 50L],
                ["max server memory (MB)", 4096L]));
        if (query.Contains("sys.databases"))
        {
            var row = Table(["db", (byte)130, "Latin1_General_CI_AS", (byte)0, true, true, true, false, false]);
            if (DatabaseRowMissing || (DatabaseIdsDiffer && query.Contains("DB_ID()")))
                row.Rows.Clear();
            results.Add(row);
        }
        if (query.Contains("database_scoped_configurations"))
            results.Add(Table(
                [typeof(string), typeof(string), typeof(string)],
                ScopedRows.Select(r => new object?[] { r.Name, r.Value, r.Secondary }).ToArray()));
        if (query.Contains("has_sequential_key = COL_LENGTH"))
        {
            object? has = NewerIndexColumns ? 1 : null;
            results.Add(Named(("has_sequential_key", has), ("has_store_order", has), ("has_xml_compression", has), ("has_compression_delay", has),
                ("has_graph", has), ("schema_name", ObjectType == null ? null : "dbo")));
        }
        if (query.Contains("FROM sys.indexes AS i") && NoIndexes)
            results.AddRange([Rows(["index_name"]), Rows(["index_id"]), Rows(["index_id"])]);
        else if (query.Contains("FROM sys.indexes AS i") && XmlIndexes)
            results.AddRange(XmlIndexSets());
        else if (query.Contains("FROM sys.indexes AS i"))
        {
            results.Add(OneIndex(withUsage: query.Contains("us.user_seeks")));
            results.Add(Named(("index_id", 2), ("partition_number", 1), ("data_compression", "NONE"), ("xml_compression", false)));
            var second = Named(("index_id", 2), ("partition_number", 2), ("data_compression", "PAGE"), ("xml_compression", false));
            results[^1].Merge(second);
        }

        return new DataTableReader(results.ToArray());
    }

    private static DataTable OneIndex(bool withUsage)
    {
        long? Usage(long value) => withUsage ? value : null;

        return Named(
            ("index_name", "IX_T_A"), ("index_type", "NONCLUSTERED"), ("is_unique", false),
            ("is_primary_key", false), ("key_columns", "[A]"), ("include_columns", ""),
            ("row_count", 10L), ("table_row_count", 1000L), ("size_mb", 1.5), ("user_seeks", Usage(5)), ("user_scans", Usage(6)),
            ("user_lookups", Usage(7)), ("user_updates", Usage(8)), ("fill_factor", 0), ("is_padded", false),
            ("allow_row_locks", true), ("allow_page_locks", true), ("is_disabled", false), ("index_id", 2),
            ("ignore_dup_key", true), ("no_recompute", true), ("is_incremental", true), ("sequential_key", true),
            ("compression_delay", 30), ("order_columns", "[A]"), ("file_group", "fg2"),
            ("is_default_file_group", false), ("table_data_space", "PRIMARY"), ("has_extended_properties", 1),
            ("is_unique_constraint", false));
    }

    /// <summary>The three result sets of the index batch for <see cref="XmlIndexes"/>.</summary>
    private static DataTable[] XmlIndexSets()
    {
        string[] partition = ["index_id", "partition_number", "data_compression", "xml_compression"];

        return
        [
            Rows(
                ["index_name", "index_type", "key_columns", "index_id", "allow_row_locks",
                    "allow_page_locks", "xml_index_type", "xml_secondary_type", "xml_primary_index"],
                ["PX_T_D", "XML", "[d]", 256000, true, true, 0, null, null],
                ["SX_T_D", "XML", "[d]", 256001, true, true, 1, "PATH", "PX_T_D"]),
            Rows(partition),
            // An internal table with XML compression reports page compression too.
            Rows(partition, [256000, 1, "PAGE", true], [256001, 1, "PAGE", true])
        ];
    }

    private static DataTable Rows(string[] columns, params object?[][] rows)
    {
        var table = new DataTable();
        foreach (var name in columns)
            table.Columns.Add(name, typeof(object));
        foreach (var row in rows)
            table.Rows.Add(row.Select(v => v ?? DBNull.Value).ToArray());
        return table;
    }

    /// <summary>One row by column name. A column that is not given reads as NULL.</summary>
    private static DataTable Named(params (string Name, object? Value)[] row)
    {
        var table = new DataTable();
        foreach (var (name, value) in row)
            table.Columns.Add(name, value?.GetType() ?? typeof(object));
        table.Rows.Add(row.Select(c => c.Value ?? DBNull.Value).ToArray());
        return table;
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
    public override string DataSource => Host;
    public override ConnectionState State => _state;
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
