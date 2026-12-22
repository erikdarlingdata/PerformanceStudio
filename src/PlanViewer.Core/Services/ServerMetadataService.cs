using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

public static class ServerMetadataService
{
    private const string InstanceQuery = @"
SELECT @@SERVERNAME,
       SERVERPROPERTY('ProductVersion'),
       SERVERPROPERTY('ProductLevel'),
       SERVERPROPERTY('Edition'),
       CONVERT(integer, SERVERPROPERTY('EngineEdition'));";

    /* Read on its own: if the server refuses the view, what it is has still been read. */
    private const string SettingsQuery = @"
SELECT name, CAST(value_in_use AS bigint)
FROM sys.configurations
WHERE name IN (
    'max degree of parallelism',
    'cost threshold for parallelism',
    'max server memory (MB)'
);";

    /* Read on its own: it needs VIEW SERVER STATE, and nothing above does. Not read on an Azure
       service, where it describes the machine that hosts the database or the instance. */
    private const string HardwareQuery = @"
SELECT cpu_count, physical_memory_kb FROM sys.dm_os_sys_info;";

    /* By name: on Azure SQL Database DB_ID() need not match sys.databases.database_id. */
    private const string DatabaseMetadataQuery = @"
SELECT
    d.name,
    d.compatibility_level,
    d.collation_name,
    d.snapshot_isolation_state,
    d.is_read_committed_snapshot_on,
    d.is_auto_create_stats_on,
    d.is_auto_update_stats_on,
    d.is_auto_update_stats_async_on,
    d.is_parameterization_forced
FROM sys.databases AS d
WHERE d.name = DB_NAME();";

    private const string ScopedConfigQuery = @"
SELECT name,
       CAST(value AS nvarchar(256)),
       CAST(value_for_secondary AS nvarchar(256))
FROM sys.database_scoped_configurations
WHERE is_value_default = 0;";

    /* SQL Server 2016 has no is_value_default: read every row and compare with Defaults2016. */
    private const string ScopedConfigQuery2016 = @"
SELECT name,
       CAST(value AS nvarchar(256)),
       CAST(value_for_secondary AS nvarchar(256))
FROM sys.database_scoped_configurations;";

    /// <summary>
    /// The settings SQL Server 2016 has, with their defaults. A name that is not here is left
    /// out on 2016, because nothing says whether somebody set it.
    /// </summary>
    private static readonly Dictionary<string, string> Defaults2016 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MAXDOP"] = "0",
        ["LEGACY_CARDINALITY_ESTIMATION"] = "0",
        ["PARAMETER_SNIFFING"] = "1",
        ["QUERY_OPTIMIZER_HOTFIXES"] = "0"
    };

    public static async Task<ServerMetadata> FetchServerMetadataAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);

        return await ReadServerMetadataAsync(conn, cancellationToken);
    }

    /// <summary>The reads of <see cref="FetchServerMetadataAsync"/>, on an open connection.</summary>
    internal static async Task<ServerMetadata> ReadServerMetadataAsync(
        DbConnection conn,
        CancellationToken cancellationToken)
    {
        var metadata = new ServerMetadata();

        await ReadInstanceAsync(conn, metadata, cancellationToken);
        metadata.IsAzure = AzureSql.IsAzureService(metadata.EngineEdition, conn.DataSource);

        try
        {
            await ReadSettingsAsync(conn, metadata, cancellationToken);
        }
        catch (SqlException ex) when (!CancellationHelper.IsCancellation(ex, cancellationToken))
        {
            metadata.SettingsUnavailable = true;
        }

        /* The host machine's CPUs and memory are not the database's (sys.dm_os_sys_info says so
           for Azure SQL Database), so they stay unknown without having failed. */
        if (metadata.IsAzure)
            return metadata;

        /* A settings error severe enough to close the connection leaves nothing to read with. */
        if (conn.State != ConnectionState.Open)
        {
            metadata.HardwareUnavailable = true;
            return metadata;
        }

        try
        {
            await ReadHardwareAsync(conn, metadata, cancellationToken);
        }
        catch (SqlException ex) when (!CancellationHelper.IsCancellation(ex, cancellationToken))
        {
            // CpuCount and PhysicalMemoryMB stay 0, which means unknown
            metadata.HardwareUnavailable = true;
        }

        return metadata;
    }

    private static async Task ReadInstanceAsync(
        DbConnection conn,
        ServerMetadata metadata,
        CancellationToken cancellationToken)
    {
        await using var cmd = CreateCommand(conn, InstanceQuery);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        if (await reader.ReadAsync(cancellationToken))
        {
            metadata.ServerName = reader.IsDBNull(0) ? null : reader.GetString(0);
            metadata.ProductVersion = reader.IsDBNull(1) ? null : reader.GetValue(1)?.ToString();
            metadata.ProductLevel = reader.IsDBNull(2) ? null : reader.GetValue(2)?.ToString();
            metadata.Edition = reader.IsDBNull(3) ? null : reader.GetValue(3)?.ToString();
            metadata.EngineEdition = reader.IsDBNull(4) ? null : reader.GetInt32(4);
        }
    }

    private static async Task ReadSettingsAsync(
        DbConnection conn,
        ServerMetadata metadata,
        CancellationToken cancellationToken)
    {
        await using var cmd = CreateCommand(conn, SettingsQuery);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            var value = reader.GetInt64(1);

            switch (name)
            {
                case "max degree of parallelism":
                    metadata.MaxDop = (int)value;
                    break;
                case "cost threshold for parallelism":
                    metadata.CostThresholdForParallelism = (int)value;
                    break;
                case "max server memory (MB)":
                    metadata.MaxServerMemoryMB = value;
                    break;
            }
        }
    }

    private static async Task ReadHardwareAsync(
        DbConnection conn,
        ServerMetadata metadata,
        CancellationToken cancellationToken)
    {
        await using var cmd = CreateCommand(conn, HardwareQuery);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        if (await reader.ReadAsync(cancellationToken))
        {
            metadata.CpuCount = reader.GetInt32(0);
            metadata.PhysicalMemoryMB = reader.GetInt64(1) / 1024;
        }
    }

    /// <param name="server">
    /// The facts <see cref="FetchServerMetadataAsync"/> read. Its product version alone says
    /// whether there are scoped settings to read and which query reads them.
    /// </param>
    public static async Task<DatabaseMetadata> FetchDatabaseMetadataAsync(
        string connectionString,
        ServerMetadata server,
        CancellationToken cancellationToken = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);

        return await ReadDatabaseMetadataAsync(conn, server, cancellationToken);
    }

    /// <summary>The reads of <see cref="FetchDatabaseMetadataAsync"/>, on an open connection.</summary>
    internal static async Task<DatabaseMetadata> ReadDatabaseMetadataAsync(
        DbConnection conn,
        ServerMetadata server,
        CancellationToken cancellationToken)
    {
        var db = new DatabaseMetadata();

        await ReadDatabaseRowAsync(conn, db, cancellationToken);

        if (server.SupportsScopedConfigs)
        {
            /* A command of its own, so that its failure costs only the scoped settings. */
            try
            {
                /* Major version 13 is SQL Server 2016. Azure SQL Database and Managed Instance
                   report 12 and have is_value_default. */
                db.NonDefaultScopedConfigs = await ReadScopedConfigsAsync(
                    conn, is2016: server.MajorVersion == 13, cancellationToken);
            }
            catch (SqlException ex) when (!CancellationHelper.IsCancellation(ex, cancellationToken))
            {
                db.ScopedConfigsUnavailable = true;
            }
        }

        return db;
    }

    private static async Task ReadDatabaseRowAsync(
        DbConnection conn,
        DatabaseMetadata db,
        CancellationToken cancellationToken)
    {
        await using var cmd = CreateCommand(conn, DatabaseMetadataQuery);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        if (await reader.ReadAsync(cancellationToken))
        {
            db.Name = reader.GetString(0);                          // name
            db.CompatibilityLevel = reader.GetByte(1);              // compatibility_level
            db.CollationName = reader.GetString(2);                 // collation_name
            db.SnapshotIsolationState = reader.GetByte(3);          // snapshot_isolation_state
            db.IsReadCommittedSnapshotOn = reader.GetBoolean(4);    // is_read_committed_snapshot_on
            db.IsAutoCreateStatsOn = reader.GetBoolean(5);          // is_auto_create_stats_on
            db.IsAutoUpdateStatsOn = reader.GetBoolean(6);          // is_auto_update_stats_on
            db.IsAutoUpdateStatsAsyncOn = reader.GetBoolean(7);     // is_auto_update_stats_async_on
            db.IsParameterizationForced = reader.GetBoolean(8);     // is_parameterization_forced
        }
        else
        {
            /* No row, so the values above are not known: not compat 0 with every option off. */
            db.Unavailable = true;
        }
    }

    private static async Task<List<ScopedConfigItem>> ReadScopedConfigsAsync(
        DbConnection conn,
        bool is2016,
        CancellationToken cancellationToken)
    {
        var configs = new List<ScopedConfigItem>();

        await using var cmd = CreateCommand(conn, is2016 ? ScopedConfigQuery2016 : ScopedConfigQuery);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            var item = new ScopedConfigItem
            {
                Name = reader.GetString(0),
                Value = reader.IsDBNull(1) ? "" : reader.GetString(1),
                ValueForSecondary = reader.IsDBNull(2) ? null : reader.GetString(2)
            };

            if (!is2016 || IsSetOn2016(item))
                configs.Add(item);
        }

        return configs;
    }

    /// <summary>
    /// Whether a 2016 row differs from the default, for the primary or for the secondaries. A
    /// NULL value_for_secondary means the secondaries use the primary's value.
    /// </summary>
    private static bool IsSetOn2016(ScopedConfigItem item) =>
        Defaults2016.TryGetValue(item.Name, out var defaultValue)
        && (item.Value != defaultValue
            || (item.ValueForSecondary != null && item.ValueForSecondary != defaultValue));

    private static DbCommand CreateCommand(DbConnection conn, string query)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = query;
        cmd.CommandTimeout = 10;
        return cmd;
    }
}
