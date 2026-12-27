using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace PlanViewer.Core.Services;

/// <summary>
/// The definition of an object, whatever it is: a table's CREATE TABLE script, a module's own text,
/// or one line that says why there is neither (#936). Everything is read from the catalog views,
/// so none of it needs VIEW DATABASE STATE.
/// </summary>
public static partial class SchemaQueryService
{
    /* A column that a newer version added fails the whole batch on an older one, so the queries
       below hold {tokens} for those, and this first query says which of them the server has. */
    private const string ObjectQuery = """
        SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
        SELECT
            database_name = DB_NAME(),
            object_type = RTRIM(o.type),
            type_desc = o.type_desc,
            object_name = o.name,
            schema_name = SCHEMA_NAME(o.schema_id),
            synonym_base = sn.base_object_name,
            definition = OBJECT_DEFINITION(o.object_id),
            uses_ansi_nulls = sm.uses_ansi_nulls,
            uses_quoted_identifier = sm.uses_quoted_identifier,
            is_encrypted = OBJECTPROPERTY(o.object_id, N'IsEncrypted'),
            can_view_definition = HAS_PERMS_BY_NAME(QUOTENAME(SCHEMA_NAME(o.schema_id)) + N'.' + QUOTENAME(o.name), N'OBJECT', N'VIEW DEFINITION'),
            /* Without it, the catalog views leave out rows about what the login cannot see. */
            sees_all_definitions = HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), N'DATABASE', N'VIEW DEFINITION'),
            /* SQL Server 2016, the oldest the table queries and the security policies run on. */
            has_temporal = COL_LENGTH(N'sys.tables', N'temporal_type'),
            has_retention = COL_LENGTH(N'sys.tables', N'history_retention_period'),
            has_ledger = COL_LENGTH(N'sys.tables', N'ledger_type'),
            has_dropped_ledger = COL_LENGTH(N'sys.columns', N'is_dropped_ledger_column'),
            has_vector = COL_LENGTH(N'sys.columns', N'vector_dimensions'),
            has_vector_base = COL_LENGTH(N'sys.columns', N'vector_base_type_desc'),
            has_edge_constraints = OBJECT_ID(N'sys.edge_constraints'),
""" + FeatureColumns + """

        FROM (SELECT object_id = OBJECT_ID(@objectName)) AS x
        LEFT JOIN sys.all_objects AS o
          ON o.object_id = x.object_id
        LEFT JOIN sys.synonyms AS sn
          ON sn.object_id = o.object_id
        LEFT JOIN sys.all_sql_modules AS sm
          ON sm.object_id = o.object_id;
        """;

    private const string TableQuery = """
        SELECT
            database_collation = CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), N'Collation')),
            durability = CASE WHEN t.is_memory_optimized = 1 THEN t.durability_desc END,
            is_node = {is_node},
            is_edge = {is_edge},
            temporal_type = CONVERT(integer, t.temporal_type),
            history_schema = SCHEMA_NAME(h.schema_id),
            history_table = h.name,
            history_of_schema = SCHEMA_NAME(c.schema_id),
            history_of_table = c.name,
            retention_period = {retention_period},
            retention_unit = {retention_unit},
            lock_escalation = t.lock_escalation_desc,
            lob_filegroup = lf.name,
            ledger_type = {ledger_type},
            is_filetable = t.is_filetable,
            is_external = t.is_external,
            is_stretched = t.is_remote_data_archive_enabled,
            is_replicated = t.is_replicated,
            is_published = t.is_published,
            is_schema_published = t.is_schema_published,
            is_merge_published = t.is_merge_published,
            is_tracked_by_cdc = t.is_tracked_by_cdc,
            large_values_out_of_row = t.large_value_types_out_of_row,
            text_in_row_limit = t.text_in_row_limit,
            uses_ansi_nulls = t.uses_ansi_nulls
        FROM sys.tables AS t
        LEFT JOIN sys.tables AS h
          ON h.object_id = t.history_table_id
        LEFT JOIN sys.tables AS c
          ON c.history_table_id = t.object_id
        LEFT JOIN sys.data_spaces AS lf
          ON  lf.data_space_id = t.lob_data_space_id
          AND lf.is_default = 0
        WHERE t.object_id = OBJECT_ID(@objectName);
        """;

    private const string PeriodQuery = """
        SELECT
            start_column = s.name,
            end_column = e.name
        FROM sys.periods AS p
        JOIN sys.columns AS s
          ON  s.object_id = p.object_id
          AND s.column_id = p.start_column_id
        JOIN sys.columns AS e
          ON  e.object_id = p.object_id
          AND e.column_id = p.end_column_id
        WHERE p.object_id = OBJECT_ID(@objectName);
        """;

    private const string TableColumnQuery = """
        SELECT
            column_name = c.name,
            type_name = ISNULL(tp.name, TYPE_NAME(c.system_type_id)),
            type_schema = SCHEMA_NAME(tp.schema_id),
            is_user_type = tp.is_user_defined,
            type_is_hidden = CASE WHEN tp.user_type_id IS NULL THEN 1 ELSE 0 END,
            max_length = CONVERT(integer, c.max_length),
            type_precision = CONVERT(integer, c.precision),
            type_scale = CONVERT(integer, c.scale),
            vector_dimensions = {vector_dimensions},
            vector_base_type = {vector_base_type},
            collation_name = c.collation_name,
            is_nullable = c.is_nullable,
            is_ansi_padded = c.is_ansi_padded,
            is_identity = c.is_identity,
            seed_value = CONVERT(nvarchar(40), ic.seed_value),
            increment_value = CONVERT(nvarchar(40), ic.increment_value),
            identity_not_for_replication = ic.is_not_for_replication,
            is_computed = c.is_computed,
            computed_definition = cc.definition,
            is_persisted = cc.is_persisted,
            default_object_id = c.default_object_id,
            default_name = dc.name,
            default_is_system_named = dc.is_system_named,
            default_definition = dc.definition,
            bound_default = QUOTENAME(SCHEMA_NAME(bd.schema_id)) + N'.' + QUOTENAME(bd.name),
            bound_rule = QUOTENAME(SCHEMA_NAME(br.schema_id)) + N'.' + QUOTENAME(br.name),
            is_sparse = c.is_sparse,
            is_column_set = c.is_column_set,
            is_rowguidcol = c.is_rowguidcol,
            is_filestream = c.is_filestream,
            masking_function = mc.masking_function,
            xml_schema = SCHEMA_NAME(x.schema_id),
            xml_collection = x.name,
            xml_collection_id = c.xml_collection_id,
            is_xml_document = c.is_xml_document,
            generated_always_type = CONVERT(integer, c.generated_always_type),
            is_dropped_ledger_column = {dropped_ledger_column},
            is_hidden = c.is_hidden,
            graph_type = {graph_type},
            encryption_type = c.encryption_type
        FROM sys.columns AS c
        LEFT JOIN sys.types AS tp
          ON tp.user_type_id = c.user_type_id
        LEFT JOIN sys.identity_columns AS ic
          ON  ic.object_id = c.object_id
          AND ic.column_id = c.column_id
        LEFT JOIN sys.computed_columns AS cc
          ON  cc.object_id = c.object_id
          AND cc.column_id = c.column_id
        LEFT JOIN sys.default_constraints AS dc
          ON dc.object_id = c.default_object_id
        LEFT JOIN sys.objects AS bd
          ON  bd.object_id = c.default_object_id
          AND bd.parent_object_id = 0
        LEFT JOIN sys.objects AS br
          ON br.object_id = c.rule_object_id
        LEFT JOIN sys.masked_columns AS mc
          ON  mc.object_id = c.object_id
          AND mc.column_id = c.column_id
        LEFT JOIN sys.xml_schema_collections AS x
          ON  x.xml_collection_id = c.xml_collection_id
          AND c.xml_collection_id > 0
        WHERE c.object_id = OBJECT_ID(@objectName)
        ORDER BY
            c.column_id;
        """;

    private const string TableIndexQuery = """
        SELECT
            index_id = i.index_id,
            index_name = i.name,
            index_type = CONVERT(integer, i.type),
            is_unique = i.is_unique,
            is_primary_key = i.is_primary_key,
            is_unique_constraint = i.is_unique_constraint,
            is_system_named = kc.is_system_named,
            is_disabled = i.is_disabled,
            fill_factor = CONVERT(integer, i.fill_factor),
            is_padded = i.is_padded,
            allow_row_locks = i.allow_row_locks,
            allow_page_locks = i.allow_page_locks,
            ignore_dup_key = i.ignore_dup_key,
            no_recompute = st.no_recompute,
            is_incremental = st.is_incremental,
            sequential_key = {sequential_key},
            compression_delay = i.compression_delay,
            bucket_count = hi.bucket_count,
            data_space = ds.name,
            data_space_type = RTRIM(ds.type),
            is_default_space = ds.is_default,
            partition_function = pf.name
        FROM sys.indexes AS i
        LEFT JOIN sys.key_constraints AS kc
          ON  kc.parent_object_id = i.object_id
          AND kc.unique_index_id = i.index_id
        LEFT JOIN sys.stats AS st
          ON  st.object_id = i.object_id
          AND st.stats_id = i.index_id
        LEFT JOIN sys.hash_indexes AS hi
          ON  hi.object_id = i.object_id
          AND hi.index_id = i.index_id
        LEFT JOIN sys.data_spaces AS ds
          ON ds.data_space_id = i.data_space_id
        LEFT JOIN sys.partition_schemes AS ps
          ON ps.data_space_id = i.data_space_id
        LEFT JOIN sys.partition_functions AS pf
          ON pf.function_id = ps.function_id
        WHERE i.object_id = OBJECT_ID(@objectName)
        AND   i.is_hypothetical = 0
        /* A graph table makes this one itself. */
        AND   NOT (i.is_unique = 1 AND i.is_unique_constraint = 0 AND i.is_primary_key = 0 AND ISNULL(i.name, N'') LIKE N'GRAPH[_]UNIQUE[_]INDEX[_]%')
        ORDER BY
            i.index_id;
        """;

    private const string TableIndexColumnQuery = """
        SELECT
            index_id = ic.index_id,
            column_name = c.name,
            key_ordinal = CONVERT(integer, ic.key_ordinal),
            is_descending = ic.is_descending_key,
            partition_ordinal = CONVERT(integer, ic.partition_ordinal),
            graph_type = {graph_type},
            store_order = {store_order}
        FROM sys.index_columns AS ic
        JOIN sys.columns AS c
          ON  c.object_id = ic.object_id
          AND c.column_id = ic.column_id
        WHERE ic.object_id = OBJECT_ID(@objectName)
        ORDER BY
            ic.index_id,
            ic.key_ordinal,
            ic.index_column_id;
        """;

    private const string PartitionQuery = """
        SELECT
            index_id = p.index_id,
            partition_number = p.partition_number,
            data_compression = p.data_compression_desc,
            xml_compression = {xml_compression}
        FROM sys.partitions AS p
        WHERE p.object_id = OBJECT_ID(@objectName)
        ORDER BY
            p.index_id,
            p.partition_number;
        """;

    private const string CheckQuery = """
        SELECT
            constraint_name = cc.name,
            is_system_named = cc.is_system_named,
            definition = cc.definition,
            is_disabled = cc.is_disabled,
            is_not_trusted = cc.is_not_trusted,
            is_not_for_replication = cc.is_not_for_replication
        FROM sys.check_constraints AS cc
        WHERE cc.parent_object_id = OBJECT_ID(@objectName)
        ORDER BY
            cc.name;
        """;

    private const string ForeignKeyQuery = """
        SELECT
            constraint_name = fk.name,
            is_system_named = fk.is_system_named,
            column_name = pc.name,
            referenced_schema = SCHEMA_NAME(r.schema_id),
            referenced_table = r.name,
            referenced_column = rc.name,
            delete_action = fk.delete_referential_action_desc,
            update_action = fk.update_referential_action_desc,
            is_disabled = fk.is_disabled,
            is_not_trusted = fk.is_not_trusted,
            is_not_for_replication = fk.is_not_for_replication,
            /* The table's own disabled index is made first and disabled last, so it does not count. */
            is_key_disabled = CASE WHEN fk.referenced_object_id <> fk.parent_object_id THEN ri.is_disabled END,
            is_self_reference = CASE WHEN fk.referenced_object_id = fk.parent_object_id THEN 1 ELSE 0 END,
            references_an_index = CASE WHEN ri.is_primary_key = 0 AND ri.is_unique_constraint = 0 THEN 1 ELSE 0 END,
            referenced_index_name = ri.name
        FROM sys.foreign_keys AS fk
        JOIN sys.foreign_key_columns AS fkc
          ON fkc.constraint_object_id = fk.object_id
        JOIN sys.columns AS pc
          ON  pc.object_id = fkc.parent_object_id
          AND pc.column_id = fkc.parent_column_id
        /* LEFT: a login that cannot see the referenced table still has to hear of the key. */
        LEFT JOIN sys.objects AS r
          ON r.object_id = fkc.referenced_object_id
        LEFT JOIN sys.columns AS rc
          ON  rc.object_id = fkc.referenced_object_id
          AND rc.column_id = fkc.referenced_column_id
        LEFT JOIN sys.indexes AS ri
          ON  ri.object_id = fk.referenced_object_id
          AND ri.index_id = fk.key_index_id
        WHERE fk.parent_object_id = OBJECT_ID(@objectName)
        ORDER BY
            fk.name,
            fkc.constraint_column_id;
        """;

    private const string EdgeConstraintQuery = """
        SELECT
            constraint_name = ec.name,
            is_system_named = ec.is_system_named,
            from_schema = SCHEMA_NAME(f.schema_id),
            from_table = f.name,
            to_schema = SCHEMA_NAME(t.schema_id),
            to_table = t.name,
            clause_number = cl.clause_number,
            delete_action = ec.delete_referential_action_desc,
            is_disabled = ec.is_disabled,
            is_not_trusted = ec.is_not_trusted
        FROM sys.edge_constraints AS ec
        /* A login that cannot see a connected table gets no clause row for it at all, so a
           constraint can come back with some of its clauses, or with one row of NULL. */
        LEFT JOIN sys.edge_constraint_clauses AS cl
          ON cl.object_id = ec.object_id
        LEFT JOIN sys.objects AS f
          ON f.object_id = cl.from_object_id
        LEFT JOIN sys.objects AS t
          ON t.object_id = cl.to_object_id
        WHERE ec.parent_object_id = OBJECT_ID(@objectName)
        ORDER BY
            ec.name,
            cl.clause_number;
        """;

    private const string NoEdgeConstraintQuery = """
        SELECT
            constraint_name = CONVERT(sysname, NULL)
        WHERE 1 = 0;
        """;

    /* What a table has that no other query reads, for the comment. A view uses the triggers. */
    private const string OtherQuery = """
        SELECT
            kind = N'trigger',
            item = tr.name + CASE WHEN tr.is_disabled = 1 THEN N' (disabled)' ELSE N'' END
        FROM sys.triggers AS tr
        WHERE tr.parent_id = OBJECT_ID(@objectName)

        UNION ALL

        SELECT
            kind = N'user statistics',
            item = st.name
        FROM sys.stats AS st
        WHERE st.object_id = OBJECT_ID(@objectName)
        AND   st.user_created = 1

        UNION ALL

        SELECT
            kind = N'extended property',
            item = ep.name
        FROM sys.extended_properties AS ep
        WHERE ep.class IN (1, 7)
        AND   ep.major_id = OBJECT_ID(@objectName)

        UNION ALL

        SELECT
            kind = N'permission',
            item = dp.permission_name COLLATE DATABASE_DEFAULT
        FROM sys.database_permissions AS dp
        WHERE dp.class = 1
        AND   dp.major_id = OBJECT_ID(@objectName)

        UNION ALL

        SELECT
            kind = N'full-text index',
            item = N''
        FROM sys.fulltext_indexes AS fi
        WHERE fi.object_id = OBJECT_ID(@objectName)

        UNION ALL

        SELECT
            kind = N'change tracking',
            item = N''
        FROM sys.change_tracking_tables AS ct
        WHERE ct.object_id = OBJECT_ID(@objectName){security_policies};
        """;

    private const string SecurityPolicyQuery = """


        UNION ALL

        SELECT
            kind = N'security policy',
            item = po.name
        FROM sys.security_predicates AS sp
        JOIN sys.security_policies AS po
          ON po.object_id = sp.object_id
        WHERE sp.target_object_id = OBJECT_ID(@objectName)
        """;

    private const string ViewIndexQuery = """
        SELECT
            index_count = COUNT_BIG(*)
        FROM sys.indexes AS i
        WHERE i.object_id = OBJECT_ID(@objectName)
        AND   i.index_id > 0
        AND   i.is_hypothetical = 0;
        """;

    /// <summary>
    /// The queries of a table's script, in the order their rows are read. The last one, for the
    /// other objects, runs on its own: the script is not lost when it fails.
    /// </summary>
    internal static IReadOnlyList<string> TableQueries(IReadOnlyDictionary<string, bool> features)
    {
        bool Has(string name) => features.TryGetValue(name, out var has) && has;
        string Column(string feature, string column, string otherwise) => Has(feature) ? column : otherwise;

        var tokens = new Dictionary<string, string>
        {
            ["{is_node}"] = Column("has_graph", "t.is_node", "0"),
            ["{is_edge}"] = Column("has_graph", "t.is_edge", "0"),
            ["{retention_period}"] = Column("has_retention", "t.history_retention_period", "NULL"),
            ["{retention_unit}"] = Column("has_retention", "t.history_retention_period_unit_desc", "NULL"),
            ["{ledger_type}"] = Column("has_ledger", "CONVERT(integer, t.ledger_type)", "0"),
            ["{dropped_ledger_column}"] = Column("has_dropped_ledger", "c.is_dropped_ledger_column", "0"),
            ["{vector_dimensions}"] = Column("has_vector", "c.vector_dimensions", "NULL"),
            ["{vector_base_type}"] = Column("has_vector_base", "c.vector_base_type_desc", "NULL"),
            ["{graph_type}"] = Column("has_graph", "c.graph_type", "NULL"),
            ["{sequential_key}"] = Column("has_sequential_key", "i.optimize_for_sequential_key", "0"),
            ["{store_order}"] = Column("has_store_order", "CONVERT(integer, ic.column_store_order_ordinal)", "0"),
            ["{xml_compression}"] = Column("has_xml_compression", "p.xml_compression", "0"),
            // A table is only read from SQL Server 2016 on, which has them.
            ["{security_policies}"] = SecurityPolicyQuery
        };

        return new[]
        {
            TableQuery, PeriodQuery, TableColumnQuery, TableIndexQuery, TableIndexColumnQuery,
            PartitionQuery, CheckQuery, ForeignKeyQuery,
            Has("has_edge_constraints") ? EdgeConstraintQuery : NoEdgeConstraintQuery,
            OtherQuery
        }
        .Select(query => tokens.Aggregate(query, (text, token) => text.Replace(token.Key, token.Value)))
        .ToArray();
    }

    /// <summary>
    /// The script for an object, ready to show: a CREATE TABLE for a table, its own definition for
    /// a view, procedure, function or trigger, and otherwise a comment that says what it is or why
    /// it cannot be read. A synonym gets the line that says what it stands for, then the script of
    /// that object, under the object's own name.
    /// <paramref name="scriptName"/> is the name as the script writes it, and
    /// <paramref name="lookupName"/> the one OBJECT_ID reads in <paramref name="database"/>.
    /// </summary>
    public static async Task<string> FetchDefinitionScriptAsync(
        string connectionString, TableName scriptName, string lookupName, string? database = null,
        CancellationToken ct = default)
    {
        // No connection is made for a name that is answered without one.
        if (TempTableAnswer(scriptName) is { } temp)
            return temp;

        return await ReadWithBaseAsync(connectionString, lookupName, database,
            (on, name) =>
            {
                var cmd = new SqlCommand { Connection = on, CommandTimeout = 30 };
                cmd.Parameters.Add("@objectName", SqlDbType.NVarChar, 776).Value = name;
                return cmd;
            },
            (commands, openBase) => ReadDefinitionScriptAsync(commands, scriptName, ct, openBase),
            ct);
    }

    /// <summary>
    /// The Show Indexes script for an object, named as for <see cref="FetchDefinitionScriptAsync"/>.
    /// A temp table, and a name that is not there, get the answer the definition script gives.
    /// A synonym gets the definition script's line, then the indexes of the object it stands for.
    /// </summary>
    public static async Task<string> FetchIndexScriptAsync(
        string connectionString, TableName scriptName, string lookupName, string? database = null,
        CancellationToken ct = default)
    {
        if (TempTableAnswer(scriptName) is { } temp)
            return temp;

        return await ReadWithBaseAsync(connectionString, lookupName, database,
            (on, name) =>
            {
                var cmd = new SqlCommand { Connection = on, CommandTimeout = 10 };
                cmd.Parameters.AddWithValue("@objectName", name);
                return cmd;
            },
            (commands, openBase) => ReadIndexScriptAsync(commands, scriptName, ct, openBase),
            ct);
    }

    /// <summary>
    /// Runs <paramref name="read"/> with the commands for an object, and with the way to those of a
    /// synonym's base object. <paramref name="createCommand"/> makes a command, with its @objectName,
    /// on a connection; its text is set here.
    /// </summary>
    private static async Task<string> ReadWithBaseAsync(
        string connectionString, string lookupName, string? database,
        Func<SqlConnection, string, SqlCommand> createCommand,
        Func<Func<string, DbCommand>, Func<string?, string, Task<Func<string, DbCommand>>>, Task<string>> read,
        CancellationToken ct)
    {
        await using var conn = new SqlConnection(ConnectionStringFor(connectionString, database));
        await conn.OpenAsync(ct);

        // Open only for a synonym whose base object is named with its database.
        SqlConnection? baseConn = null;

        Func<string, DbCommand> Commands(SqlConnection on, string name) => query =>
        {
            var cmd = createCommand(on, name);
            cmd.CommandText = query;
            return cmd;
        };

        try
        {
            return await read(Commands(conn, lookupName), async (baseDatabase, baseLookupName) =>
            {
                if (baseDatabase == null)
                    return Commands(conn, baseLookupName);

                baseConn = new SqlConnection(ConnectionStringFor(connectionString, baseDatabase));
                await baseConn.OpenAsync(ct);
                return Commands(baseConn, baseLookupName);
            });
        }
        finally
        {
            if (baseConn != null)
                await baseConn.DisposeAsync();
        }
    }

    /// <summary>
    /// The reads of <see cref="FetchIndexScriptAsync"/>. What the object is, is read only when no
    /// index came back or the name has no schema. <paramref name="openBase"/> gives the commands for a synonym's base object,
    /// from its database (null for the synonym's own) and the name OBJECT_ID reads there.
    /// </summary>
    internal static async Task<string> ReadIndexScriptAsync(
        Func<string, DbCommand> createCommand, TableName scriptName, CancellationToken ct,
        Func<string?, string, Task<Func<string, DbCommand>>>? openBase = null)
    {
        if (TempTableAnswer(scriptName) is { } temp)
            return temp;

        var indexes = await ReadIndexesAsync(createCommand, ct);
        if (indexes.Count == 0)
        {
            var found = await ReadObjectAsync(createCommand, ct);
            if (MissingObjectAnswer(scriptName, found) is { } missing)
                return missing;

            if (openBase != null && found.Text("object_type") == "SN")
            {
                // SQL Server does not run a chain of synonyms, so there is no base to open from there.
                return await ReadSynonymScriptAsync(
                    createCommand, scriptName, found.Text("synonym_base") ?? "", openBase,
                    (commands, baseName) => ReadIndexScriptAsync(commands, baseName, ct),
                    "Its indexes are", "no indexes are shown", ct);
            }

            scriptName = WithFoundSchema(scriptName, found);
        }
        else if (string.IsNullOrEmpty(scriptName.Schema))
        {
            scriptName = WithFoundSchema(scriptName, await ReadObjectAsync(createCommand, ct));
        }

        return DdlScripter.FormatIndexes(scriptName, indexes);
    }

    private const string SynonymBaseQuery = """
        SELECT
            server_name = PARSENAME(sn.base_object_name, 4),
            database_name = PARSENAME(sn.base_object_name, 3),
            schema_name = PARSENAME(sn.base_object_name, 2),
            object_name = PARSENAME(sn.base_object_name, 1)
        FROM sys.synonyms AS sn
        WHERE sn.object_id = OBJECT_ID(@objectName);
        """;

    /// <summary>
    /// A synonym's line, then <paramref name="readBase"/>'s script of the object it stands for, or
    /// why there is none. <paramref name="itsScript"/> and <paramref name="noScript"/> name the
    /// script in that answer.
    /// </summary>
    private static async Task<string> ReadSynonymScriptAsync(
        Func<string, DbCommand> createCommand, TableName synonym, string baseObject,
        Func<string?, string, Task<Func<string, DbCommand>>> openBase,
        Func<Func<string, DbCommand>, TableName, Task<string>> readBase,
        string itsScript, string noScript, CancellationToken ct)
    {
        var header = DdlScripter.SynonymMessage(synonym, baseObject);
        var rows = (await ReadSetsAsync(createCommand, SynonymBaseQuery, ct))[0];
        if (rows.Count == 0)
        {
            return header + Environment.NewLine
                + $"-- The synonym was dropped while it was being read, so {noScript}.";
        }

        var parts = rows[0];
        if (parts.Text("server_name") != null)
            return header + Environment.NewLine + $"-- {itsScript} on another server, which is not read.";

        // PARSENAME gives NULL for every part of a name that it cannot split.
        if (parts.Text("object_name") is not { } name)
            return header + Environment.NewLine + $"-- Its base object's name could not be read, so {noScript}.";

        var database = parts.Text("database_name");
        var schema = parts.Text("schema_name");
        // A base with no database part is in the synonym's own, which the script has to name too.
        var baseName = new TableName(database ?? synonym.Database, schema, name);
        var lookupName = schema == null ? QuoteName(name) : LookupName(schema, name);

        var script = TempTableAnswer(baseName);
        if (script == null)
        {
            Func<string, DbCommand> baseCommands;
            try
            {
                baseCommands = await openBase(database, lookupName);
            }
            catch (DbException ex) when (!ct.IsCancellationRequested)
            {
                // No access to that database, or no such database: a synonym may name either.
                return header + Environment.NewLine + $"-- {itsScript} in a database that could not be opened: "
                    + ex.Message.ReplaceLineEndings(" ");
            }

            try
            {
                script = await readBase(baseCommands, baseName);
            }
            catch (DbException ex) when (!ct.IsCancellationRequested)
            {
                // Such as a timeout behind a schema lock. What the synonym stands for is known.
                return header + Environment.NewLine + $"-- {itsScript} not shown, because the read failed: "
                    + ex.Message.ReplaceLineEndings(" ");
            }
        }

        return header + Environment.NewLine + Environment.NewLine + script;
    }

    /// <summary>What a temp table gets in place of a lookup, or null for any other name.</summary>
    private static string? TempTableAnswer(TableName name) =>
        // Another session's temp table is not there to be read.
        name.Name.StartsWith('#') ? DdlScripter.TempTableMessage(name) : null;

    /// <summary>The row of <see cref="ObjectQuery"/>, which is there whether or not the object is.</summary>
    private static async Task<CatalogRow> ReadObjectAsync(
        Func<string, DbCommand> createCommand, CancellationToken ct) =>
        (await ReadSetsAsync(createCommand, ObjectQuery, ct))[0][0];

    /// <summary>
    /// The name with the schema the object was found in. The script of a name with no schema would
    /// go to the default schema of whoever runs it.
    /// </summary>
    private static TableName WithFoundSchema(TableName name, CatalogRow found) =>
        name with { Schema = found.Text("schema_name") ?? name.Schema };

    /// <summary>What a name with no object behind it gets, or null when there is one.</summary>
    private static string? MissingObjectAnswer(TableName name, CatalogRow found) =>
        found.Text("object_type") == null
            ? DdlScripter.MissingObjectMessage(name, found.Text("database_name") ?? "")
            : null;

    /// <summary>
    /// The reads of <see cref="FetchDefinitionScriptAsync"/>. <paramref name="openBase"/> is as for
    /// <see cref="ReadIndexScriptAsync"/>: without it, a synonym gets only the line that says what
    /// it stands for.
    /// </summary>
    internal static async Task<string> ReadDefinitionScriptAsync(
        Func<string, DbCommand> createCommand, TableName scriptName, CancellationToken ct,
        Func<string?, string, Task<Func<string, DbCommand>>>? openBase = null)
    {
        if (TempTableAnswer(scriptName) is { } temp)
            return temp;

        var found = await ReadObjectAsync(createCommand, ct);
        if (MissingObjectAnswer(scriptName, found) is { } missing)
            return missing;

        var type = found.Text("object_type")!;

        if (type == "SN")
        {
            var baseObject = found.Text("synonym_base") ?? "";
            if (openBase == null)
                return DdlScripter.SynonymMessage(scriptName, baseObject);

            /* A base that is itself a synonym (one made before the synonym it names) gets no
               base to open, so it is only said to be one: SQL Server does not run such a chain. */
            return await ReadSynonymScriptAsync(
                createCommand, scriptName, baseObject, openBase,
                (commands, baseName) => ReadDefinitionScriptAsync(commands, baseName, ct),
                "Its definition is", "no definition is shown", ct);
        }

        var seesAll = found.Value("sees_all_definitions") == null || found.Flag("sees_all_definitions");
        // sys.database_permissions lists a limited login its own rows and no error.
        var notChecked = new List<string>();
        if (!seesAll)
            notChecked.Add("permissions granted or denied on it: this login does not have VIEW DEFINITION on the database, so it may not see them all");

        if (type is "V" or "P" or "PC" or "RF" or "FN" or "IF" or "TF" or "FS" or "FT" or "AF" or "TR" or "TA" or "X")
        {
            var notScripted = new List<string>();
            if (type == "V")
            {
                try
                {
                    notScripted = await ReadViewExtrasAsync(createCommand, found.Value("has_temporal") != null, ct);
                }
                catch (DbException ex) when (!ct.IsCancellationRequested)
                {
                    notChecked = [$"indexes, triggers, statistics, extended properties, permissions and security policies of this view. The query for them failed: {ex.Message}"];
                }
            }
            else
                notChecked.Clear();

            return DdlScripter.FormatModule(
                scriptName, found.Text("schema_name") ?? "", found.Text("object_name") ?? "", type,
                found.Text("definition"), found.Flag("is_encrypted"), notScripted, notChecked,
                found.Value("uses_ansi_nulls") == null ? null : found.Flag("uses_ansi_nulls"),
                found.Value("uses_quoted_identifier") == null ? null : found.Flag("uses_quoted_identifier"));
        }

        if (type != "U")
        {
            return DdlScripter.OtherObjectMessage(
                found.Text("schema_name") ?? "", found.Text("object_name") ?? "", found.Text("type_desc") ?? type);
        }

        // The table batch reads what SQL Server 2016 added, so an older server gets the reason instead.
        if (found.Value("has_temporal") == null)
            return DdlScripter.OldServerMessage(scriptName);

        var features = found.Names.Where(n => n.StartsWith("has_", StringComparison.Ordinal))
            .ToDictionary(n => n, n => found.Value(n) != null);
        var queries = TableQueries(features);
        var sets = await ReadSetsAsync(createCommand, string.Join(Environment.NewLine, queries.SkipLast(1)), ct);

        var others = new List<CatalogRow>();
        try
        {
            others = (await ReadSetsAsync(createCommand, queries[^1], ct))[0];
        }
        catch (DbException ex) when (!ct.IsCancellationRequested)
        {
            notChecked = [$"triggers, statistics, extended properties, permissions, full-text index, change tracking and security policies. The query for them failed: {ex.Message}"];
        }

        return DdlScripter.FormatTable(WithFoundSchema(scriptName, found), ToTableDefinition(
            sets, others, found.Value("can_view_definition") == null || found.Flag("can_view_definition"),
            seesAll, notChecked));
    }

    private static async Task<List<string>> ReadViewExtrasAsync(
        Func<string, DbCommand> createCommand, bool hasSecurityPolicies, CancellationToken ct)
    {
        var other = OtherQuery.Replace("{security_policies}", hasSecurityPolicies ? SecurityPolicyQuery : "");
        var sets = await ReadSetsAsync(createCommand, ViewIndexQuery + Environment.NewLine + other, ct);
        var items = new List<string>();

        var indexes = sets[0].Count > 0 ? sets[0][0].Number("index_count") : 0;
        if (indexes > 0)
        {
            items.Add(string.Create(CultureInfo.InvariantCulture,
                $"{indexes} {(indexes == 1 ? "index" : "indexes")} on this view: see Show Indexes"));
        }

        items.AddRange(OtherItems(sets[1]));
        return items;
    }

    private static async Task<List<List<CatalogRow>>> ReadSetsAsync(
        Func<string, DbCommand> createCommand, string batch, CancellationToken ct)
    {
        var sets = new List<List<CatalogRow>>();

        await using var cmd = createCommand(batch);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        do
        {
            var rows = new List<CatalogRow>();
            while (await reader.ReadAsync(ct))
            {
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < reader.FieldCount; i++)
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(new CatalogRow(row));
            }
            sets.Add(rows);
        }
        while (await reader.NextResultAsync(ct));

        return sets;
    }

    /// <summary>One catalog row by column name.</summary>
    private sealed class CatalogRow(Dictionary<string, object?> values)
    {
        public IEnumerable<string> Names => values.Keys;
        public object? Value(string name) => values.GetValueOrDefault(name);
        public string? Text(string name) => Value(name) is { } v ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
        public string Name(string name) => Text(name) ?? "";
        public int? NumberOrNull(string name) => Value(name) is { } v ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : null;
        public int Number(string name) => NumberOrNull(name) ?? 0;
        public bool Flag(string name) => Value(name) is { } v && Convert.ToBoolean(v, CultureInfo.InvariantCulture);
    }

    private static TableDefinition ToTableDefinition(
        List<List<CatalogRow>> sets, List<CatalogRow> others, bool canViewDefinition,
        bool seesAllDefinitions, IReadOnlyList<string> notChecked)
    {
        var table = sets[0].Count > 0 ? sets[0][0] : new CatalogRow(new Dictionary<string, object?>());
        var period = sets[1].Count > 0 ? sets[1][0] : null;

        var indexColumns = sets[4].ToLookup(r => r.Number("index_id"), r => new IndexColumn(
            r.Name("column_name"), r.Number("key_ordinal"), r.Flag("is_descending"),
            r.Number("partition_ordinal"), r.NumberOrNull("graph_type"), r.Number("store_order")));
        var partitions = sets[5].ToLookup(r => r.Number("index_id"), r => new PartitionCompression(
            r.Number("partition_number"), r.Text("data_compression") ?? "NONE", r.Flag("xml_compression")));

        var notScripted = new List<string>();
        if (LedgerSettings(table) is { } ledger) notScripted.Add(ledger);
        if (table.Flag("is_filetable")) notScripted.Add("FileTable settings");
        if (table.Flag("is_external")) notScripted.Add("the external data source: this is an external table");
        if (table.Flag("is_stretched")) notScripted.Add("Stretch Database settings");
        if (table.Flag("is_replicated") || table.Flag("is_published") || table.Flag("is_schema_published")
            || table.Flag("is_merge_published"))
        {
            notScripted.Add("replication");
        }
        if (table.Flag("is_tracked_by_cdc")) notScripted.Add("change data capture");
        if (table.Flag("large_values_out_of_row")) notScripted.Add("the table option large value types out of row");
        if (table.Number("text_in_row_limit") > 0) notScripted.Add("the table option text in row");
        if (table.Value("uses_ansi_nulls") != null && !table.Flag("uses_ansi_nulls")) notScripted.Add("ANSI_NULLS OFF");
        notScripted.AddRange(OtherItems(others));

        return new TableDefinition
        {
            DatabaseCollation = table.Text("database_collation"),
            CanViewDefinition = canViewDefinition,
            SeesAllDefinitions = seesAllDefinitions,
            NotChecked = notChecked,
            MemoryOptimizedDurability = table.Text("durability"),
            IsNode = table.Flag("is_node"),
            IsEdge = table.Flag("is_edge"),
            TemporalType = table.Number("temporal_type"),
            HistoryTable = table.Text("history_table") is { } history
                ? new TableName(null, table.Text("history_schema"), history) : null,
            HistoryOf = table.Text("history_of_table") is { } current
                ? new TableName(null, table.Text("history_of_schema"), current) : null,
            RetentionPeriod = table.NumberOrNull("retention_period"),
            RetentionUnit = table.Text("retention_unit"),
            Period = period == null ? null : (period.Name("start_column"), period.Name("end_column")),
            LockEscalation = table.Text("lock_escalation") ?? "TABLE",
            LobFileGroup = table.Text("lob_filegroup"),
            Columns = sets[2].Select(r => new TableColumn
            {
                Name = r.Name("column_name"),
                TypeName = r.Name("type_name"),
                TypeSchema = r.Text("type_schema"),
                IsUserType = r.Flag("is_user_type"),
                IsTypeHidden = r.Flag("type_is_hidden"),
                MaxLength = r.Number("max_length"),
                Precision = r.Number("type_precision"),
                Scale = r.Number("type_scale"),
                VectorDimensions = r.NumberOrNull("vector_dimensions"),
                VectorBaseType = r.Text("vector_base_type"),
                Collation = r.Text("collation_name"),
                IsNullable = r.Flag("is_nullable"),
                IsAnsiPadded = r.Flag("is_ansi_padded"),
                IsIdentity = r.Flag("is_identity"),
                IdentitySeed = r.Text("seed_value"),
                IdentityIncrement = r.Text("increment_value"),
                IdentityNotForReplication = r.Flag("identity_not_for_replication"),
                IsComputed = r.Flag("is_computed"),
                ComputedDefinition = r.Text("computed_definition"),
                IsPersisted = r.Flag("is_persisted"),
                HasDefault = r.Number("default_object_id") != 0,
                DefaultName = r.Text("default_name"),
                DefaultIsSystemNamed = r.Flag("default_is_system_named"),
                DefaultDefinition = r.Text("default_definition"),
                BoundDefault = r.Text("bound_default"),
                BoundRule = r.Text("bound_rule"),
                IsSparse = r.Flag("is_sparse"),
                IsColumnSet = r.Flag("is_column_set"),
                IsRowGuid = r.Flag("is_rowguidcol"),
                IsFileStream = r.Flag("is_filestream"),
                MaskingFunction = r.Text("masking_function"),
                XmlCollectionSchema = r.Text("xml_schema"),
                XmlCollectionName = r.Text("xml_collection"),
                IsXmlCollectionHidden = r.Number("xml_collection_id") != 0 && r.Text("xml_collection") == null,
                IsXmlDocument = r.Flag("is_xml_document"),
                GeneratedAlwaysType = r.Number("generated_always_type"),
                IsDroppedLedgerColumn = r.Flag("is_dropped_ledger_column"),
                IsHidden = r.Flag("is_hidden"),
                GraphType = r.NumberOrNull("graph_type"),
                IsEncrypted = r.Value("encryption_type") != null
            }).ToList(),
            Indexes = sets[3].Select(r => new TableIndex
            {
                IndexId = r.Number("index_id"),
                Name = r.Text("index_name"),
                Type = r.Number("index_type"),
                IsUnique = r.Flag("is_unique"),
                IsPrimaryKey = r.Flag("is_primary_key"),
                IsUniqueConstraint = r.Flag("is_unique_constraint"),
                IsSystemNamed = r.Flag("is_system_named"),
                IsDisabled = r.Flag("is_disabled"),
                FillFactor = r.Number("fill_factor"),
                IsPadded = r.Flag("is_padded"),
                AllowRowLocks = r.Flag("allow_row_locks"),
                AllowPageLocks = r.Flag("allow_page_locks"),
                IgnoreDupKey = r.Flag("ignore_dup_key"),
                NoRecompute = r.Flag("no_recompute"),
                IsIncremental = r.Flag("is_incremental"),
                OptimizeForSequentialKey = r.Flag("sequential_key"),
                CompressionDelay = r.Number("compression_delay"),
                BucketCount = r.NumberOrNull("bucket_count"),
                DataSpace = r.Text("data_space"),
                DataSpaceType = r.Text("data_space_type"),
                IsDefaultDataSpace = r.Value("is_default_space") == null || r.Flag("is_default_space"),
                PartitionFunction = r.Text("partition_function"),
                Columns = indexColumns[r.Number("index_id")].ToList(),
                Partitions = partitions[r.Number("index_id")].ToList()
            }).ToList(),
            Checks = sets[6].Select(r => new CheckConstraint(
                r.Name("constraint_name"), r.Flag("is_system_named"), r.Text("definition"),
                r.Flag("is_disabled"), r.Flag("is_not_trusted"), r.Flag("is_not_for_replication"))).ToList(),
            ForeignKeys = sets[7].GroupBy(r => r.Name("constraint_name")).Select(g =>
            {
                var first = g.First();
                // What the login cannot see joins to no row, and a key with part of it would be wrong.
                var readable = g.All(r => r.Text("referenced_table") != null && r.Text("referenced_column") != null);
                return new ForeignKey(
                    g.Key, first.Flag("is_system_named"),
                    g.Select(r => r.Name("column_name")).ToList(),
                    readable ? new TableName(null, first.Text("referenced_schema"), first.Name("referenced_table")) : null,
                    g.Select(r => r.Name("referenced_column")).ToList(),
                    first.Text("delete_action") ?? "NO_ACTION", first.Text("update_action") ?? "NO_ACTION",
                    first.Flag("is_disabled"), first.Flag("is_not_trusted"), first.Flag("is_not_for_replication"),
                    first.Flag("is_key_disabled"), first.Flag("is_self_reference"), first.Flag("references_an_index"),
                    first.Text("referenced_index_name"));
            }).ToList(),
            EdgeConstraints = sets[8].GroupBy(r => r.Name("constraint_name")).Select(g =>
            {
                var first = g.First();
                /* The clauses are numbered from 1, so a gap is one the login cannot see. A hidden
                   last clause leaves no gap: the script's own note is for that one. */
                var readable = g.All(r => r.Text("from_table") != null && r.Text("to_table") != null)
                    && g.Select((r, i) => (r.NumberOrNull("clause_number") ?? i + 1) == i + 1).All(inOrder => inOrder);
                return new EdgeConstraint(
                    g.Key, first.Flag("is_system_named"),
                    readable
                        ? g.Select(r => (
                            new TableName(null, r.Text("from_schema"), r.Name("from_table")),
                            new TableName(null, r.Text("to_schema"), r.Name("to_table")))).ToList()
                        : null,
                    first.Text("delete_action") ?? "NO_ACTION", first.Flag("is_disabled"), first.Flag("is_not_trusted"));
            }).ToList(),
            NotScripted = notScripted
        };
    }

    /// <summary>What a ledger table loses, by sys.tables.ledger_type, or null for any other table.</summary>
    private static string? LedgerSettings(CatalogRow table) => table.Number("ledger_type") switch
    {
        0 => null,
        1 => "ledger settings of this ledger history table",
        // With period columns it is written as system-versioned, and the history table is named there.
        2 when table.Number("temporal_type") != 2 && table.Text("history_table") is { } history =>
            $"ledger settings of this updatable ledger table, its ledger view and its history table {table.Name("history_schema")}.{history}",
        2 => "ledger settings of this updatable ledger table, and its ledger view",
        3 => "ledger settings of this append-only ledger table, and its ledger view",
        var type => string.Create(CultureInfo.InvariantCulture, $"ledger settings of this table, of ledger_type {type}")
    };

    /// <summary>
    /// The rows of the other things a table or view has, as comment lines: triggers, security
    /// policies and statistics by name, and the rest as a count or a plain mention.
    /// </summary>
    private static IEnumerable<string> OtherItems(List<CatalogRow> rows)
    {
        foreach (var group in rows.GroupBy(r => r.Name("kind")))
        {
            var count = group.Count();
            switch (group.Key)
            {
                case "trigger" or "security policy":
                    foreach (var row in group)
                        yield return $"{group.Key} {row.Name("item")}";
                    break;
                case "user statistics":
                    yield return string.Create(CultureInfo.InvariantCulture,
                        $"{count} user-created {(count == 1 ? "statistic" : "statistics")}");
                    break;
                case "extended property":
                    yield return string.Create(CultureInfo.InvariantCulture,
                        $"{count} extended {(count == 1 ? "property" : "properties")}");
                    break;
                case "permission":
                    yield return "permissions granted or denied on it";
                    break;
                default:
                    yield return group.Key;
                    break;
            }
        }
    }
}
