using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The server and database facts are read in parts, so that a part the server refuses costs only
/// its own values (#834): the hardware needs VIEW SERVER STATE, and SQL Server 2016 has no
/// <c>is_value_default</c> on its database scoped configurations.
/// </summary>
public class ServerMetadataServiceTests
{
    private const string Sql2016 = "13.00.6300";

    [Fact]
    public async Task ALoginWithoutViewServerStateLosesOnlyTheHardware()
    {
        var server = new FakeServer("16.00.4000") { DeniesServerState = true };

        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            server, isAzure: false, TestContext.Current.CancellationToken);

        Assert.Equal("16.0.4000.1", metadata.ProductVersion);
        Assert.Equal("Developer Edition (64-bit)", metadata.Edition);
        Assert.Equal(8, metadata.MaxDop);
        Assert.Equal(50, metadata.CostThresholdForParallelism);
        Assert.Equal(4096, metadata.MaxServerMemoryMB);
        Assert.Equal(0, metadata.CpuCount);
        Assert.Equal(0, metadata.PhysicalMemoryMB);
        // What the Query Store screens ask before they show wait stats.
        Assert.True(metadata.SupportsQueryStoreWaitStats);
    }

    [Fact]
    public async Task TheHardwareIsReadWhenTheLoginMayReadIt()
    {
        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            new FakeServer("16.00.4000"), isAzure: false, TestContext.Current.CancellationToken);

        Assert.Equal(16, metadata.CpuCount);
        Assert.Equal(65536, metadata.PhysicalMemoryMB);
        Assert.Equal(8, metadata.MaxDop);
    }

    [Fact]
    public async Task On2016OnlyTheSettingsThatDifferFromTheirDefaultsAreListed()
    {
        var server = new FakeServer(Sql2016)
        {
            ScopedRows =
            {
                ("MAXDOP", "4", null),
                ("LEGACY_CARDINALITY_ESTIMATION", "0", "0"),
                ("PARAMETER_SNIFFING", "0", null),
                ("QUERY_OPTIMIZER_HOTFIXES", "0", "1"),
                // Its default is not known, so nothing says that somebody set it.
                ("A_LATER_SETTING", "1", null)
            }
        };

        var db = await ReadDatabase(server);

        Assert.Equal(
            new[] { "MAXDOP", "PARAMETER_SNIFFING", "QUERY_OPTIMIZER_HOTFIXES" },
            db.NonDefaultScopedConfigs.Select(c => c.Name));
        Assert.Equal("1", db.NonDefaultScopedConfigs[2].ValueForSecondary);
        AssertDatabaseSettings(db);
    }

    [Fact]
    public async Task On2016ADatabaseLeftAtTheDefaultsListsNothing()
    {
        var server = new FakeServer(Sql2016)
        {
            ScopedRows =
            {
                ("MAXDOP", "0", null),
                ("LEGACY_CARDINALITY_ESTIMATION", "0", null),
                ("PARAMETER_SNIFFING", "1", null),
                ("QUERY_OPTIMIZER_HOTFIXES", "0", null)
            }
        };

        var db = await ReadDatabase(server);

        Assert.Empty(db.NonDefaultScopedConfigs);
        AssertDatabaseSettings(db);
    }

    [Theory]
    [InlineData("12.00.2000")] // Azure SQL Database and Managed Instance
    [InlineData("14.00.3500")]
    [InlineData("16.00.4000")]
    public async Task LaterVersionsAndAzureListWhatTheServerMarksAsNotDefault(string version)
    {
        // The server filters on is_value_default, so every row it returns is listed as it is.
        var server = new FakeServer(version) { ScopedRows = { ("IDENTITY_CACHE", "0", null) } };

        var db = await ReadDatabase(server);

        Assert.Equal("IDENTITY_CACHE", Assert.Single(db.NonDefaultScopedConfigs).Name);
        Assert.Contains("is_value_default = 0", server.LastQuery);
    }

    [Fact]
    public async Task AFailedScopedReadKeepsTheDatabaseSettings()
    {
        var server = new FakeServer("16.00.4000") { RefusesScopedConfigs = true };

        var db = await ReadDatabase(server);

        Assert.Empty(db.NonDefaultScopedConfigs);
        AssertDatabaseSettings(db);
    }

    [Fact]
    public void TheJsonLeavesUnknownHardwareOutAndKeepsKnownHardware()
    {
        var unknown = ServerContextJson(new ServerMetadata { MaxDop = 8 });

        Assert.False(unknown.TryGetProperty("cpu_count", out _));
        Assert.False(unknown.TryGetProperty("physical_memory_mb", out _));
        Assert.Equal(8, unknown.GetProperty("max_dop").GetInt32());

        var known = ServerContextJson(new ServerMetadata { CpuCount = 16, PhysicalMemoryMB = 65536 });

        Assert.Equal(16, known.GetProperty("cpu_count").GetInt32());
        Assert.Equal(65536, known.GetProperty("physical_memory_mb").GetInt64());
    }

    private static JsonElement ServerContextJson(ServerMetadata metadata)
    {
        var plan = PlanTestHelper.LoadAndAnalyze("row_goal_plan.sqlplan");
        var json = JsonSerializer.Serialize(
            ResultMapper.Map(plan, "row_goal_plan.sqlplan", metadata), AnalysisJson.Indented);

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = AnalysisJson.MaxDepth });
        return document.RootElement.GetProperty("server_context").Clone();
    }

    private static Task<DatabaseMetadata> ReadDatabase(FakeServer server) =>
        ServerMetadataService.ReadDatabaseMetadataAsync(
            server, supportsScoped: true, TestContext.Current.CancellationToken);

    private static void AssertDatabaseSettings(DatabaseMetadata db)
    {
        Assert.Equal(130, db.CompatibilityLevel);
        Assert.True(db.IsReadCommittedSnapshotOn);
        Assert.True(db.IsAutoCreateStatsOn);
        Assert.True(db.IsAutoUpdateStatsOn);
    }

    private sealed class FakeDbException(string message) : DbException(message);

    /// <summary>
    /// A connection that answers the metadata queries as a server does: a batch that names
    /// something the server refuses fails as a whole, with all of its result sets.
    /// </summary>
    private sealed class FakeServer(string version) : DbConnection
    {
        public bool DeniesServerState { get; init; }
        public bool RefusesScopedConfigs { get; init; }
        public List<(string Name, string Value, string? Secondary)> ScopedRows { get; } = new();
        public string LastQuery { get; private set; } = "";

        public DbDataReader Run(string query)
        {
            LastQuery = query;
            var results = new List<DataTable>();

            if (query.Contains("dm_os_sys_info") && DeniesServerState)
                throw new FakeDbException("VIEW SERVER STATE permission was denied.");
            if (query.Contains("is_value_default") && version.StartsWith("13."))
                throw new FakeDbException("Invalid column name 'is_value_default'.");
            if (query.Contains("database_scoped_configurations") && RefusesScopedConfigs)
                throw new FakeDbException("The SELECT permission was denied.");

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

            return new DataTableReader(results.ToArray());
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
        protected override DbCommand CreateDbCommand() => new FakeCommand(this);
    }

    private sealed class FakeCommand(FakeServer server) : DbCommand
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
