using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Globalization;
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
    /// <summary>The rows of the table or view, whichever index this is: a filtered index has fewer.</summary>
    public required long RowCount { get; init; }
    public required double SizeMB { get; init; }
    public long UserSeeks { get; init; }
    public long UserScans { get; init; }
    public long UserLookups { get; init; }
    public long UserUpdates { get; init; }
    /// <summary>The four usage numbers were not read, so none of them means anything.</summary>
    public bool UsageNotRead { get; init; }
    /// <summary>
    /// Whether the usage and partition stats views leave this index out. They have no usage row and
    /// no size for an index of a memory-optimized table, or for an XML, spatial, vector or JSON index.
    /// </summary>
    public bool UsageNotTracked => MemoryOptimizedDurability != null
        || IndexType.ToUpperInvariant() is "XML" or "SPATIAL" or "VECTOR" or "JSON";
    public int FillFactor { get; init; }
    public bool IsPadded { get; init; }
    public bool AllowRowLocks { get; init; } = true;
    public bool AllowPageLocks { get; init; } = true;
    public bool IsDisabled { get; init; }
    /// <summary>The compression of each partition. For an XML or spatial index it is that of its index on an internal table.</summary>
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

/// <summary>
/// Fetches schema information (indexes and object definitions) from a connected SQL Server.
/// </summary>
public static partial class SchemaQueryService
{
    /* sys.dm_db_index_usage_stats needs VIEW SERVER STATE and nothing else here does, so the
       query has a second form that leaves it out and returns NULL for the four usage columns.
       Both forms read sys.dm_db_partition_stats, which still needs VIEW DATABASE STATE.
       The {tokens} stand for columns that a newer version added (#936). */

    /// <summary>The columns that the index script and the table script both ask about.</summary>
    private const string FeatureColumns = @"
    has_sequential_key = COL_LENGTH(N'sys.indexes', N'optimize_for_sequential_key'),
    has_store_order = COL_LENGTH(N'sys.index_columns', N'column_store_order_ordinal'),
    has_xml_compression = COL_LENGTH(N'sys.partitions', N'xml_compression'),
    has_graph = COL_LENGTH(N'sys.columns', N'graph_type')";

    /// <summary>Which of those columns the server has, and the schema the object is found in.</summary>
    internal const string IndexFeatureQuery = @"
SELECT" + FeatureColumns + @",
    has_compression_delay = COL_LENGTH(N'sys.indexes', N'compression_delay'),
    schema_name = OBJECT_SCHEMA_NAME(OBJECT_ID(@objectName));";

    /// <summary>
    /// The indexes of an object, then the compression of each partition of each, then that of each
    /// XML or spatial index, read from the internal table which holds it.
    /// </summary>
    internal static string IndexBatch(
        bool withUsage, bool hasSequentialKey, bool hasStoreOrder, bool hasXmlCompression, bool hasGraph,
        bool hasCompressionDelay)
    {
        var query = IndexQueryStart
            + (withUsage ? UsageColumns : NoUsageColumns)
            + IndexQueryColumns
            + (withUsage ? UsageJoin : "")
            + IndexQueryEnd;

        return string.Join(Environment.NewLine, query, PartitionQuery, InternalPartitionQuery)
            .Replace("{sequential_key}", hasSequentialKey ? "i.optimize_for_sequential_key" : "CAST(0 AS bit)")
            .Replace("{order_columns}", hasStoreOrder ? OrderColumnList : "CAST(NULL AS nvarchar(max))")
            .Replace("{xml_compression}", hasXmlCompression ? "p.xml_compression" : "0")
            .Replace("{compression_delay}", hasCompressionDelay ? "i.compression_delay" : "0")
            .Replace("{column_name}", hasGraph ? GraphColumnName : "QUOTENAME(c.name)");
    }

    /* A statement cannot name a graph table's internal columns: they go by their pseudo-column
       names, as in the table script. ORDER of a columnstore index takes no pseudo-column, and
       no filtered index can use one, so only the key and include lists need this. */
    private const string GraphColumnName = @"CASE
                    WHEN c.graph_type IS NULL THEN QUOTENAME(c.name)
                    WHEN c.graph_type IN (1, 2) THEN CASE WHEN tb.is_edge = 1 THEN N'$edge_id' ELSE N'$node_id' END
                    WHEN c.graph_type IN (3, 4, 5) THEN N'$from_id'
                    ELSE N'$to_id'
                END";

    private const string OrderColumnList = @"STUFF((
        SELECT ', ' + QUOTENAME(c.name)
        FROM sys.index_columns AS ic2
        JOIN sys.columns AS c ON c.object_id = ic2.object_id AND c.column_id = ic2.column_id
        WHERE ic2.object_id = i.object_id AND ic2.index_id = i.index_id AND ic2.column_store_order_ordinal > 0
        ORDER BY ic2.column_store_order_ordinal
        FOR XML PATH(''), TYPE
    ).value('.', 'nvarchar(max)'), 1, 2, '')";

    /* An XML or spatial index is stored as an index of the same name on an internal table. A primary
       XML index or a spatial index owns that table, as parent_minor_id. A secondary XML index is
       one more index on its primary index's table, so its index_id there is found by name. */
    private const string InternalPartitionQuery = @"
SELECT
    index_id = i.index_id,
    partition_number = p.partition_number,
    data_compression = p.data_compression_desc,
    xml_compression = {xml_compression}
FROM sys.indexes AS i
LEFT JOIN sys.xml_indexes AS xi
  ON  xi.object_id = i.object_id
  AND xi.index_id = i.index_id
JOIN sys.internal_tables AS it
  ON  it.parent_object_id = i.object_id
  AND it.parent_minor_id = ISNULL(xi.using_xml_index_id, i.index_id)
JOIN sys.indexes AS ii
  ON  ii.object_id = it.object_id
  AND ii.name = i.name
JOIN sys.partitions AS p
  ON  p.object_id = ii.object_id
  AND p.index_id = ii.index_id
WHERE i.object_id = OBJECT_ID(@objectName)
AND   it.internal_type_desc IN (N'XML_INDEX_NODES', N'EXTENDED_INDEXES')
ORDER BY
    i.index_id,
    p.partition_number;";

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
        SELECT ', ' + k.column_name
        FROM
        (
            SELECT
                column_name = {column_name} + CASE WHEN ic2.is_descending_key = 1 THEN ' DESC' ELSE '' END,
                ic2.key_ordinal
            FROM sys.index_columns AS ic2
            JOIN sys.columns AS c ON c.object_id = ic2.object_id AND c.column_id = ic2.column_id
            WHERE ic2.object_id = i.object_id AND ic2.index_id = i.index_id AND ic2.is_included_column = 0
            /* A partitioning column that SQL Server added to the index has key_ordinal 0 and is not
               a key. XML and spatial index columns have key_ordinal 0 too, and stay. */
            AND (ic2.key_ordinal > 0 OR ic2.partition_ordinal = 0)
        ) AS k
        /* The two internal columns of one graph pseudo-column are written once. */
        GROUP BY k.column_name
        ORDER BY MIN(k.key_ordinal)
        FOR XML PATH(''), TYPE
    ).value('.', 'nvarchar(max)'), 1, 2, '') AS key_columns,
    ISNULL(STUFF((
        SELECT ', ' + k.column_name
        FROM
        (
            SELECT column_name = {column_name}, sort_name = c.name
            FROM sys.index_columns AS ic2
            JOIN sys.columns AS c ON c.object_id = ic2.object_id AND c.column_id = ic2.column_id
            WHERE ic2.object_id = i.object_id AND ic2.index_id = i.index_id AND ic2.is_included_column = 1
        ) AS k
        GROUP BY k.column_name
        ORDER BY MIN(k.sort_name)
        FOR XML PATH(''), TYPE
    ).value('.', 'nvarchar(max)'), 1, 2, ''), '') AS include_columns,
    i.filter_definition,
    t.table_row_count,
    CAST(ROUND(p.reserved_page_count * 8.0 / 1024, 2) AS float) AS size_mb,";

    private const string IndexQueryColumns = @"
    CAST(i.fill_factor AS int) AS fill_factor,
    i.is_padded,
    i.allow_row_locks,
    i.allow_page_locks,
    i.is_disabled,
    i.index_id,
    i.ignore_dup_key,
    st2.no_recompute,
    st2.is_incremental,
    {sequential_key} AS sequential_key,
    {compression_delay} AS compression_delay,
    {order_columns} AS order_columns,
    CASE WHEN ds.type = N'FG' THEN ds.name END AS file_group,
    ds.is_default AS is_default_file_group,
    tds.name AS table_data_space,
    CASE WHEN EXISTS (
        SELECT 1/0
        FROM sys.extended_properties AS ep
        LEFT JOIN sys.key_constraints AS kc
            ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
        WHERE (ep.class = 7 AND ep.major_id = i.object_id AND ep.minor_id = i.index_id)
        OR (ep.class = 1 AND ep.major_id = kc.object_id AND ep.minor_id = 0)
    ) THEN 1 ELSE 0 END AS has_extended_properties,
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
    SELECT ISNULL(SUM(ps.reserved_page_count), 0) AS reserved_page_count
    FROM sys.dm_db_partition_stats AS ps
    WHERE ps.object_id = i.object_id AND ps.index_id = i.index_id
) AS p
/* The rows of the heap or the clustered index. A memory-optimized table's heap has no row here, but
   each of its indexes holds every row. */
CROSS APPLY (
    SELECT ISNULL(SUM(ps.row_count), 0) AS table_row_count
    FROM sys.dm_db_partition_stats AS ps
    WHERE ps.object_id = i.object_id
    AND ((tb.is_memory_optimized = 1 AND ps.index_id = i.index_id)
        OR (ISNULL(tb.is_memory_optimized, 0) = 0 AND ps.index_id < 2))
) AS t";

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
LEFT JOIN sys.stats AS st2
    ON st2.object_id = i.object_id AND st2.stats_id = i.index_id
LEFT JOIN sys.data_spaces AS ds
    ON ds.data_space_id = i.data_space_id
LEFT JOIN sys.indexes AS base
    ON base.object_id = i.object_id AND base.index_id < 2
LEFT JOIN sys.data_spaces AS tds
    ON tds.data_space_id = base.data_space_id
WHERE i.object_id = OBJECT_ID(@objectName)
    AND i.type > 0
    AND i.is_hypothetical = 0
ORDER BY i.index_id;";

    /// <summary>"VIEW SERVER STATE permission was denied", or PERFORMANCE STATE from 2022.</summary>
    private const int ServerStateDenied = 300;

    /// <summary>
    /// The indexes of <see cref="FetchIndexScriptAsync"/>, and the schema of their table. A login that may not read the usage numbers
    /// still gets the indexes, each marked <see cref="IndexInfo.UsageNotRead"/>.
    /// </summary>
    internal static async Task<(IReadOnlyList<IndexInfo> Indexes, string? Schema)> ReadIndexesAsync(
        Func<string, DbCommand> createCommand, CancellationToken ct)
    {
        var features = (await ReadSetsAsync(createCommand, IndexFeatureQuery, ct))[0][0];
        string Batch(bool withUsage) => IndexBatch(
            withUsage,
            features.Value("has_sequential_key") != null,
            features.Value("has_store_order") != null,
            features.Value("has_xml_compression") != null,
            features.Value("has_graph") != null,
            features.Value("has_compression_delay") != null);

        try
        {
            return (await ReadIndexRowsAsync(createCommand, Batch(withUsage: true), ct), features.Text("schema_name"));
        }
        catch (SqlException ex) when (ex.Number == ServerStateDenied
            && !CancellationHelper.IsCancellation(ex, ct))
        {
            return (await ReadIndexRowsAsync(createCommand, Batch(withUsage: false), ct), features.Text("schema_name"));
        }
    }

    private static async Task<List<IndexInfo>> ReadIndexRowsAsync(
        Func<string, DbCommand> createCommand, string batch, CancellationToken ct)
    {
        var sets = await ReadSetsAsync(createCommand, batch, ct);

        var partitions = sets.Skip(1).SelectMany(set => set).ToLookup(
            r => r.Number("index_id"),
            r => new PartitionCompression(
                r.Number("partition_number"), r.Text("data_compression") ?? "NONE", r.Flag("xml_compression")));

        static long Long(CatalogRow row, string name) =>
            row.Value(name) is { } v ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0;
        static double? Real(CatalogRow row, string name) =>
            row.Value(name) is { } v ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : null;

        /* All four, or nothing: a login that sees only some of a spatial index's details gets none. */
        static IReadOnlyList<T>? All<T>(params T?[] values) =>
            values.Any(v => v == null) ? null : values.Select(v => v!).ToArray();

        return sets[0].Select(r =>
        {
            double? xMin = Real(r, "bounding_box_xmin"), yMin = Real(r, "bounding_box_ymin"),
                xMax = Real(r, "bounding_box_xmax"), yMax = Real(r, "bounding_box_ymax");

            return new IndexInfo
            {
                IndexName = r.Name("index_name"),
                IndexType = r.Name("index_type"),
                IsUnique = r.Flag("is_unique"),
                IsPrimaryKey = r.Flag("is_primary_key"),
                KeyColumns = r.Name("key_columns"),
                IncludeColumns = r.Name("include_columns"),
                FilterDefinition = r.Text("filter_definition"),
                RowCount = Long(r, "table_row_count"),
                SizeMB = Real(r, "size_mb") ?? 0,
                UsageNotRead = r.Value("user_seeks") == null,
                UserSeeks = Long(r, "user_seeks"),
                UserScans = Long(r, "user_scans"),
                UserLookups = Long(r, "user_lookups"),
                UserUpdates = Long(r, "user_updates"),
                FillFactor = r.Number("fill_factor"),
                IsPadded = r.Flag("is_padded"),
                AllowRowLocks = r.Flag("allow_row_locks"),
                AllowPageLocks = r.Flag("allow_page_locks"),
                IsDisabled = r.Flag("is_disabled"),
                Partitions = partitions[r.Number("index_id")].ToList(),
                IgnoreDupKey = r.Flag("ignore_dup_key"),
                NoRecompute = r.Flag("no_recompute"),
                IsIncremental = r.Flag("is_incremental"),
                OptimizeForSequentialKey = r.Flag("sequential_key"),
                CompressionDelay = r.Number("compression_delay"),
                OrderColumns = r.Name("order_columns"),
                FileGroup = r.Text("file_group"),
                IsDefaultFileGroup = r.Flag("is_default_file_group"),
                TableDataSpace = r.Text("table_data_space"),
                HasExtendedProperties = r.Flag("has_extended_properties"),
                PartitionScheme = r.Text("partition_scheme"),
                PartitionColumn = r.Text("partition_column"),
                XmlIndexType = r.NumberOrNull("xml_index_type"),
                XmlSecondaryType = r.Text("xml_secondary_type"),
                XmlPrimaryIndexName = r.Text("xml_primary_index"),
                SpatialTessellation = r.Text("tessellation_scheme"),
                BoundingBox = xMin == null || yMin == null || xMax == null || yMax == null
                    ? null : new[] { xMin.Value, yMin.Value, xMax.Value, yMax.Value },
                GridLevels = All(r.Text("level_1_grid_desc"), r.Text("level_2_grid_desc"),
                    r.Text("level_3_grid_desc"), r.Text("level_4_grid_desc")),
                CellsPerObject = r.NumberOrNull("cells_per_object"),
                BucketCount = r.NumberOrNull("bucket_count"),
                IsUniqueConstraint = r.Flag("is_unique_constraint"),
                MemoryOptimizedDurability = r.Text("memory_optimized_durability")
            };
        }).ToList();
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
        LookupName(schemaName, ShowPlanParser.BareTableName(schemaName, planObjectName));

    /// <summary>
    /// The same object's name for the scripts, cut the same way. It has the database, because the
    /// script can be run from another one that has a table of the same name.
    /// </summary>
    public static TableName TableNameFromPlan(string? databaseName, string? schemaName, string planObjectName) =>
        new(databaseName, schemaName, ShowPlanParser.BareTableName(schemaName, planObjectName));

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
    /// database. Returned unchanged when no database is named or it already is that database, by its
    /// exact name: on a case-sensitive server Sales and sales are two databases.
    /// Each lookup opens and disposes its own connection, so there is nothing to switch back.
    /// </summary>
    public static string ConnectionStringFor(string connectionString, string? database)
    {
        if (string.IsNullOrEmpty(database))
            return connectionString;

        var builder = new SqlConnectionStringBuilder(connectionString);
        if (builder.InitialCatalog == database)
            return connectionString;

        builder.InitialCatalog = database;
        return builder.ConnectionString;
    }
}
