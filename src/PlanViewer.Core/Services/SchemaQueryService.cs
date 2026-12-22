using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace PlanViewer.Core.Services;

/// <summary>
/// A table's name as its unbracketed parts, for the scripts to bracket once (#812). Parsing a
/// joined name again splits a part that has a dot in it and brackets a bracketed one twice.
/// </summary>
public sealed record TableName(string? Database, string? Schema, string Name);

public sealed class IndexInfo
{
    public required string IndexName { get; init; }
    public required string IndexType { get; init; }
    public required bool IsUnique { get; init; }
    public required bool IsPrimaryKey { get; init; }
    public required string KeyColumns { get; init; }
    public required string IncludeColumns { get; init; }
    public required string? FilterDefinition { get; init; }
    public required long RowCount { get; init; }
    public required double SizeMB { get; init; }
    public long UserSeeks { get; init; }
    public long UserScans { get; init; }
    public long UserLookups { get; init; }
    public long UserUpdates { get; init; }
    /// <summary>The four usage numbers were not read, so none of them means anything.</summary>
    public bool UsageNotRead { get; init; }
    public int FillFactor { get; init; }
    public bool IsPadded { get; init; }
    public bool AllowRowLocks { get; init; } = true;
    public bool AllowPageLocks { get; init; } = true;
    public bool IsDisabled { get; init; }
    public string DataCompression { get; init; } = "NONE";
    /// <summary>The compression of each partition. An XML or spatial index reports its internal table's.</summary>
    public IReadOnlyList<PartitionCompression> Partitions { get; init; } = [];
    public bool IgnoreDupKey { get; init; }
    /// <summary>STATISTICS_NORECOMPUTE.</summary>
    public bool NoRecompute { get; init; }
    /// <summary>STATISTICS_INCREMENTAL.</summary>
    public bool IsIncremental { get; init; }
    public bool OptimizeForSequentialKey { get; init; }
    public int CompressionDelay { get; init; }
    /// <summary>The ORDER columns of a columnstore index, each bracketed.</summary>
    public string OrderColumns { get; init; } = "";
    /// <summary>The index's filegroup. Null for a partitioned index, which has a partition scheme.</summary>
    public string? FileGroup { get; init; }
    public bool IsDefaultFileGroup { get; init; }
    /// <summary>The filegroup or partition scheme of the table: of its heap or clustered index.</summary>
    public string? TableDataSpace { get; init; }
    public bool HasExtendedProperties { get; init; }
    public string? PartitionScheme { get; init; }
    public string? PartitionColumn { get; init; }

    /// <summary>sys.xml_indexes.xml_index_type: 0 primary, 1 secondary, 2 and 3 selective.</summary>
    public int? XmlIndexType { get; init; }
    public string? XmlSecondaryType { get; init; }
    public string? XmlPrimaryIndexName { get; init; }
    public string? SpatialTessellation { get; init; }
    /// <summary>xmin, ymin, xmax, ymax. Geometry indexes only.</summary>
    public IReadOnlyList<double>? BoundingBox { get; init; }
    /// <summary>LOW, MEDIUM or HIGH for levels 1 to 4. Manual grids only.</summary>
    public IReadOnlyList<string>? GridLevels { get; init; }
    public int? CellsPerObject { get; init; }
    public int? BucketCount { get; init; }
    public bool IsUniqueConstraint { get; init; }
    /// <summary>sys.tables.durability_desc of a memory-optimized table, null for any other table.</summary>
    public string? MemoryOptimizedDurability { get; init; }
}

public sealed class ColumnInfo
{
    public required int OrdinalPosition { get; init; }
    public required string ColumnName { get; init; }
    public required string DataType { get; init; }
    public required bool IsNullable { get; init; }
    public required bool IsIdentity { get; init; }
    public required bool IsComputed { get; init; }
    public required string? DefaultValue { get; init; }
    public required string? ComputedDefinition { get; init; }
    public required long IdentitySeed { get; init; }
    public required long IdentityIncrement { get; init; }
    public bool IsPersisted { get; init; }
}

/// <summary>
/// Fetches schema information (indexes, columns, object definitions) from a connected SQL Server.
/// </summary>
public static partial class SchemaQueryService
{
    /* sys.dm_db_index_usage_stats needs VIEW SERVER STATE and nothing else here does, so the
       query has a second form that leaves it out and returns NULL for the four usage columns.
       Both forms read sys.dm_db_partition_stats, which still needs VIEW DATABASE STATE. */
    internal const string IndexQuery =
        IndexQueryStart + UsageColumns + IndexQueryColumns + UsageJoin + IndexQueryEnd;

    internal const string IndexQueryWithoutUsage =
        IndexQueryStart + NoUsageColumns + IndexQueryColumns + IndexQueryEnd;

    private const string UsageColumns = @"
    ISNULL(us.user_seeks, 0) AS user_seeks,
    ISNULL(us.user_scans, 0) AS user_scans,
    ISNULL(us.user_lookups, 0) AS user_lookups,
    ISNULL(us.user_updates, 0) AS user_updates,";

    private const string NoUsageColumns = @"
    CAST(NULL AS bigint) AS user_seeks,
    CAST(NULL AS bigint) AS user_scans,
    CAST(NULL AS bigint) AS user_lookups,
    CAST(NULL AS bigint) AS user_updates,";

    private const string UsageJoin = @"
LEFT JOIN sys.dm_db_index_usage_stats AS us
    ON us.object_id = i.object_id AND us.index_id = i.index_id AND us.database_id = DB_ID()";

    private const string IndexQueryStart = @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT
    i.name AS index_name,
    i.type_desc AS index_type,
    i.is_unique,
    i.is_primary_key,
    STUFF((
        SELECT ', ' + QUOTENAME(c.name) + CASE WHEN ic2.is_descending_key = 1 THEN ' DESC' ELSE '' END
        FROM sys.index_columns AS ic2
        JOIN sys.columns AS c ON c.object_id = ic2.object_id AND c.column_id = ic2.column_id
        WHERE ic2.object_id = i.object_id AND ic2.index_id = i.index_id AND ic2.is_included_column = 0
        /* A partitioning column that SQL Server added to the index has key_ordinal 0 and is not
           a key. XML and spatial index columns have key_ordinal 0 too, and stay. */
        AND (ic2.key_ordinal > 0 OR ic2.partition_ordinal = 0)
        ORDER BY ic2.key_ordinal
        FOR XML PATH(''), TYPE
    ).value('.', 'nvarchar(max)'), 1, 2, '') AS key_columns,
    ISNULL(STUFF((
        SELECT ', ' + QUOTENAME(c.name)
        FROM sys.index_columns AS ic2
        JOIN sys.columns AS c ON c.object_id = ic2.object_id AND c.column_id = ic2.column_id
        WHERE ic2.object_id = i.object_id AND ic2.index_id = i.index_id AND ic2.is_included_column = 1
        ORDER BY c.name
        FOR XML PATH(''), TYPE
    ).value('.', 'nvarchar(max)'), 1, 2, ''), '') AS include_columns,
    i.filter_definition,
    p.row_count,
    CAST(ROUND(p.reserved_page_count * 8.0 / 1024, 2) AS float) AS size_mb,";

    private const string IndexQueryColumns = @"
    CAST(i.fill_factor AS int) AS fill_factor,
    i.is_padded,
    i.allow_row_locks,
    i.allow_page_locks,
    i.is_disabled,
    ISNULL(p.data_compression_desc, 'NONE') AS data_compression,
    psch.name AS partition_scheme,
    pc.name AS partition_column,
    CAST(xi.xml_index_type AS int) AS xml_index_type,
    xi.secondary_type_desc AS xml_secondary_type,
    xp.name AS xml_primary_index,
    si.tessellation_scheme,
    st.bounding_box_xmin,
    st.bounding_box_ymin,
    st.bounding_box_xmax,
    st.bounding_box_ymax,
    st.level_1_grid_desc,
    st.level_2_grid_desc,
    st.level_3_grid_desc,
    st.level_4_grid_desc,
    st.cells_per_object,
    hi.bucket_count,
    i.is_unique_constraint,
    CASE WHEN tb.is_memory_optimized = 1 THEN tb.durability_desc END AS memory_optimized_durability
FROM sys.indexes AS i
LEFT JOIN sys.tables AS tb
    ON tb.object_id = i.object_id
CROSS APPLY (
    SELECT ISNULL(SUM(ps.row_count), 0) AS row_count,
           ISNULL(SUM(ps.reserved_page_count), 0) AS reserved_page_count,
           MAX(pt.data_compression_desc) AS data_compression_desc
    FROM sys.dm_db_partition_stats AS ps
    JOIN sys.partitions AS pt ON pt.partition_id = ps.partition_id
    WHERE ps.object_id = i.object_id AND ps.index_id = i.index_id
) AS p";

    private const string IndexQueryEnd = @"
LEFT JOIN sys.partition_schemes AS psch
    ON psch.data_space_id = i.data_space_id
LEFT JOIN sys.index_columns AS pic
    ON pic.object_id = i.object_id AND pic.index_id = i.index_id AND pic.partition_ordinal > 0
LEFT JOIN sys.columns AS pc
    ON pc.object_id = pic.object_id AND pc.column_id = pic.column_id
LEFT JOIN sys.xml_indexes AS xi
    ON xi.object_id = i.object_id AND xi.index_id = i.index_id
LEFT JOIN sys.indexes AS xp
    ON xp.object_id = xi.object_id AND xp.index_id = xi.using_xml_index_id
LEFT JOIN sys.spatial_indexes AS si
    ON si.object_id = i.object_id AND si.index_id = i.index_id
LEFT JOIN sys.spatial_index_tessellations AS st
    ON st.object_id = i.object_id AND st.index_id = i.index_id
LEFT JOIN sys.hash_indexes AS hi
    ON hi.object_id = i.object_id AND hi.index_id = i.index_id
WHERE i.object_id = OBJECT_ID(@objectName)
    AND i.type > 0
    AND i.is_hypothetical = 0
ORDER BY i.index_id;";

    private const string ColumnQuery = @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT
    c.column_id AS ordinal_position,
    c.name AS column_name,
    CASE
        WHEN tp.is_user_defined = 1
            THEN QUOTENAME(SCHEMA_NAME(tp.schema_id)) + '.' + QUOTENAME(tp.name)
        ELSE tp.name +
        CASE
            WHEN tp.name IN ('varchar','nvarchar','char','nchar','binary','varbinary')
                THEN '(' + CASE WHEN c.max_length = -1 THEN 'max' ELSE CAST(
                    CASE WHEN tp.name IN ('nvarchar','nchar') THEN c.max_length / 2 ELSE c.max_length END
                AS varchar) END + ')'
            WHEN tp.name IN ('decimal','numeric')
                THEN '(' + CAST(c.precision AS varchar) + ',' + CAST(c.scale AS varchar) + ')'
            WHEN tp.name IN ('datetime2','datetimeoffset','time')
                THEN '(' + CAST(c.scale AS varchar) + ')'
            ELSE ''
        END
    END AS data_type,
    c.is_nullable,
    c.is_identity,
    c.is_computed,
    dc.definition AS default_value,
    cc.definition AS computed_definition,
    CAST(ISNULL(ic.seed_value, 0) AS bigint) AS identity_seed,
    CAST(ISNULL(ic.increment_value, 0) AS bigint) AS identity_increment,
    ISNULL(cc.is_persisted, 0) AS is_persisted
FROM sys.columns AS c
JOIN sys.types AS tp ON tp.user_type_id = c.user_type_id
LEFT JOIN sys.default_constraints AS dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
LEFT JOIN sys.computed_columns AS cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
LEFT JOIN sys.identity_columns AS ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
WHERE c.object_id = OBJECT_ID(@objectName)
ORDER BY c.column_id;";

    public static async Task<IReadOnlyList<IndexInfo>> FetchIndexesAsync(
        string connectionString, string objectName, string? database = null, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(ConnectionStringFor(connectionString, database));
        await conn.OpenAsync(ct);

        return await ReadIndexesAsync(query =>
        {
            var cmd = new SqlCommand(query, conn) { CommandTimeout = 10 };
            cmd.Parameters.AddWithValue("@objectName", objectName);
            return cmd;
        }, ct);
    }

    /// <summary>"VIEW SERVER STATE permission was denied", or PERFORMANCE STATE from 2022.</summary>
    private const int ServerStateDenied = 300;

    /// <summary>
    /// The reads of <see cref="FetchIndexesAsync"/>. A login that may not read the usage numbers
    /// still gets the indexes, each marked <see cref="IndexInfo.UsageNotRead"/>.
    /// </summary>
    internal static async Task<IReadOnlyList<IndexInfo>> ReadIndexesAsync(
        Func<string, DbCommand> createCommand, CancellationToken ct)
    {
        try
        {
            return await ReadIndexRowsAsync(createCommand, IndexQuery, ct);
        }
        catch (SqlException ex) when (ex.Number == ServerStateDenied
            && !CancellationHelper.IsCancellation(ex, ct))
        {
            return await ReadIndexRowsAsync(createCommand, IndexQueryWithoutUsage, ct);
        }
    }

    private static async Task<List<IndexInfo>> ReadIndexRowsAsync(
        Func<string, DbCommand> createCommand, string query, CancellationToken ct)
    {
        var results = new List<IndexInfo>();

        await using var cmd = createCommand(query);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            results.Add(new IndexInfo
            {
                IndexName = reader.GetString(0),
                IndexType = reader.GetString(1),
                IsUnique = reader.GetBoolean(2),
                IsPrimaryKey = reader.GetBoolean(3),
                KeyColumns = reader.IsDBNull(4) ? "" : reader.GetString(4),
                IncludeColumns = reader.IsDBNull(5) ? "" : reader.GetString(5),
                FilterDefinition = reader.IsDBNull(6) ? null : reader.GetString(6),
                RowCount = reader.GetInt64(7),
                SizeMB = reader.GetDouble(8),
                UsageNotRead = reader.IsDBNull(9),
                UserSeeks = reader.IsDBNull(9) ? 0 : reader.GetInt64(9),
                UserScans = reader.IsDBNull(10) ? 0 : reader.GetInt64(10),
                UserLookups = reader.IsDBNull(11) ? 0 : reader.GetInt64(11),
                UserUpdates = reader.IsDBNull(12) ? 0 : reader.GetInt64(12),
                FillFactor = reader.GetInt32(13),
                IsPadded = reader.GetBoolean(14),
                AllowRowLocks = reader.GetBoolean(15),
                AllowPageLocks = reader.GetBoolean(16),
                IsDisabled = reader.GetBoolean(17),
                DataCompression = reader.GetString(18),
                PartitionScheme = reader.IsDBNull(19) ? null : reader.GetString(19),
                PartitionColumn = reader.IsDBNull(20) ? null : reader.GetString(20),
                XmlIndexType = reader.IsDBNull(21) ? null : reader.GetInt32(21),
                XmlSecondaryType = reader.IsDBNull(22) ? null : reader.GetString(22),
                XmlPrimaryIndexName = reader.IsDBNull(23) ? null : reader.GetString(23),
                SpatialTessellation = reader.IsDBNull(24) ? null : reader.GetString(24),
                BoundingBox = reader.IsDBNull(25) || reader.IsDBNull(26) || reader.IsDBNull(27) || reader.IsDBNull(28)
                    ? null
                    : new[] { reader.GetDouble(25), reader.GetDouble(26), reader.GetDouble(27), reader.GetDouble(28) },
                GridLevels = reader.IsDBNull(29) || reader.IsDBNull(30) || reader.IsDBNull(31) || reader.IsDBNull(32)
                    ? null
                    : new[] { reader.GetString(29), reader.GetString(30), reader.GetString(31), reader.GetString(32) },
                CellsPerObject = reader.IsDBNull(33) ? null : reader.GetInt32(33),
                BucketCount = reader.IsDBNull(34) ? null : reader.GetInt32(34),
                IsUniqueConstraint = reader.GetBoolean(35),
                MemoryOptimizedDurability = reader.IsDBNull(36) ? null : reader.GetString(36)
            });
        }

        return results;
    }

    public static async Task<IReadOnlyList<ColumnInfo>> FetchColumnsAsync(
        string connectionString, string objectName, string? database = null, CancellationToken ct = default)
    {
        var results = new List<ColumnInfo>();

        await using var conn = new SqlConnection(ConnectionStringFor(connectionString, database));
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(ColumnQuery, conn);
        cmd.CommandTimeout = 10;
        cmd.Parameters.AddWithValue("@objectName", objectName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            results.Add(new ColumnInfo
            {
                OrdinalPosition = reader.GetInt32(0),
                ColumnName = reader.GetString(1),
                DataType = reader.GetString(2),
                IsNullable = reader.GetBoolean(3),
                IsIdentity = reader.GetBoolean(4),
                IsComputed = reader.GetBoolean(5),
                DefaultValue = reader.IsDBNull(6) ? null : reader.GetString(6),
                ComputedDefinition = reader.IsDBNull(7) ? null : reader.GetString(7),
                IdentitySeed = reader.GetInt64(8),
                IdentityIncrement = reader.GetInt64(9),
                IsPersisted = reader.GetBoolean(10)
            });
        }

        return results;
    }

    /// <summary>
    /// <paramref name="name"/> as one bracketed name part, with each <c>]</c> doubled, the way
    /// QUOTENAME does. A part with a dot or a space in it stays one part when OBJECT_ID reads it.
    /// </summary>
    public static string QuoteName(string name) => "[" + name.Replace("]", "]]") + "]";

    /// <summary>
    /// The name to hand to the lookups: <c>[schema].[object]</c>, each part quoted. No database
    /// part: the catalog views the lookups read are per database, so a three-part OBJECT_ID would
    /// still match nothing there. Pass the database separately, as the <c>database</c> argument.
    /// </summary>
    public static string LookupName(string? schemaName, string objectName) =>
        string.IsNullOrEmpty(schemaName)
            ? QuoteName(objectName)
            : QuoteName(schemaName) + "." + QuoteName(objectName);

    /// <summary>
    /// The lookup name for an operator's object, from the two values the plan parser keeps:
    /// the schema and the <c>schema.table</c> text. The schema is cut off the front by length, not
    /// by splitting on a dot, because either part can contain one.
    /// </summary>
    public static string LookupNameFromPlan(string? schemaName, string planObjectName) =>
        LookupName(schemaName, TableNameFromPlan(schemaName, planObjectName).Name);

    /// <summary>
    /// The same object's name for the scripts, cut the same way.
    /// </summary>
    public static TableName TableNameFromPlan(string? schemaName, string planObjectName)
    {
        var table = planObjectName;
        if (!string.IsNullOrEmpty(schemaName)
            && planObjectName.Length > schemaName.Length + 1
            && planObjectName.StartsWith(schemaName + ".", StringComparison.Ordinal))
        {
            table = planObjectName.Substring(schemaName.Length + 1);
        }

        return new TableName(null, schemaName, table);
    }

    /// <summary>
    /// Why the schema lookups are off for an object on a linked server. They run on a connection to
    /// the monitored server and read its catalog views, so they cannot see the remote object, and
    /// a same-named local database would give the wrong answer.
    /// </summary>
    public const string LinkedServerLookupMessage =
        "The object is on a linked server. The lookup runs on the connected server and cannot read it.";

    /// <summary>
    /// Whether an object name carries a server part, which is true only for an object on a linked
    /// server: a plan's <c>Object</c> element or a four-part name in the editor. A lookup for it
    /// must not run, because its database name would be read on the connected server.
    /// </summary>
    public static bool IsLinkedServerObject(string? serverName) =>
        !string.IsNullOrWhiteSpace(serverName);

    /// <summary>
    /// The connection string a lookup for an object in <paramref name="database"/> opens: the
    /// given one with its initial database replaced. The lookups read catalog views, which belong
    /// to the database the connection is in, so the connection has to be in the object's own
    /// database. Returned unchanged when no database is named or it already is that database.
    /// Each lookup opens and disposes its own connection, so there is nothing to switch back.
    /// </summary>
    public static string ConnectionStringFor(string connectionString, string? database)
    {
        if (string.IsNullOrEmpty(database))
            return connectionString;

        var builder = new SqlConnectionStringBuilder(connectionString);
        if (string.Equals(builder.InitialCatalog, database, StringComparison.OrdinalIgnoreCase))
            return connectionString;

        builder.InitialCatalog = database;
        return builder.ConnectionString;
    }
}
