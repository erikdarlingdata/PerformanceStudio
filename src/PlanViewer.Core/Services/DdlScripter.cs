using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace PlanViewer.Core.Services;

/// <summary>
/// Builds CREATE INDEX / CREATE TABLE DDL from collected schema metadata.
/// Shared by the desktop plan viewer and the query-session schema views so both
/// emit identical, safely-bracketed scripts. Previously duplicated in both
/// controls' code-behind, where the two copies had drifted (only one used
/// safe identifier bracketing); this is the more-correct version.
///
/// <para>The script is T-SQL to copy and run, so every number in it is written in the invariant
/// culture: a comma as the decimal separator, or another minus sign, must not reach it (#862).</para>
/// </summary>
public static partial class DdlScripter
{
    public static string FormatIndexes(TableName table, IReadOnlyList<IndexInfo> indexes)
    {
        var commentName = CommentText(DisplayName(table));
        var tableName = QuoteTableName(table);

        if (indexes.Count == 0)
            return $"-- No indexes found on {commentName}";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"-- Indexes on {commentName}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"-- {indexes.Count} {(indexes.Count == 1 ? "index" : "indexes")}, {indexes[0].RowCount:N0} {(indexes[0].RowCount == 1 ? "row" : "rows")}");
        if (indexes.Any(ix => ix.UsageNotRead && !ix.UsageNotTracked))
            sb.AppendLine("-- Index usage could not be read: it needs VIEW SERVER STATE");
        sb.AppendLine();

        /* A secondary XML index names its primary one, and can have the lower index_id when it
           took the id of a dropped index, so the secondary ones go last. So does a memory-optimized
           table's columnstore index: once it is there, ALTER TABLE adds nothing more (error 10794). */
        var disableLast = new List<(bool Clustered, string Statement)>();

        foreach (var ix in indexes.OrderBy(ix => ix.XmlIndexType == 1
            || (ix.MemoryOptimizedDurability != null && IsColumnstore(ix))))
        {
            if (ix.IsDisabled)
                sb.AppendLine("-- ** DISABLED **");

            // Usage stats as a comment
            sb.AppendLine(ix.UsageNotTracked
                ? "-- No size or usage: the views this script reads do not cover this kind of index"
                : ix.UsageNotRead
                ? string.Create(CultureInfo.InvariantCulture, $"-- {ix.SizeMB:N1} MB")
                : string.Create(CultureInfo.InvariantCulture, $"-- {ix.SizeMB:N1} MB | Seeks: {ix.UserSeeks:N0} | Scans: {ix.UserScans:N0} | Lookups: {ix.UserLookups:N0} | Updates: {ix.UserUpdates:N0}"));

            if (ix.HasExtendedProperties)
                sb.AppendLine($"-- Not scripted: extended properties of {CommentText(ix.IndexName)}");

            var start = sb.Length;
            var created = AppendIndex(sb, ix, tableName);
            if (created && CompressionNotRead(ix) is { } notRead)
                sb.Insert(start, notRead + Environment.NewLine);

            /* A disabled clustered index stops every later statement on the table, and a disabled
               primary XML index its secondary ones, so those two are disabled at the end. */
            if (created && ix.IsDisabled)
            {
                var disable = $"ALTER INDEX {BracketName(ix.IndexName)} ON {tableName} DISABLE;";
                if (IsClustered(ix) || ix.XmlIndexType == 0)
                    disableLast.Add((IsClustered(ix), disable));
                else
                    sb.AppendLine(disable);
            }

            sb.AppendLine();
        }

        foreach (var (_, statement) in disableLast.OrderBy(d => d.Clustered))
        {
            sb.AppendLine(statement);
            sb.AppendLine();
        }

        // Every index ends with a blank line to set it apart from the next; the last one has no next.
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// A comment for an index whose compression is not known, so that a statement without it is not
    /// taken to mean there is none. The catalog keeps no partition row for a disabled nonclustered
    /// or secondary XML index. A disabled clustered, primary XML or spatial index keeps its row. An
    /// XML or spatial index gets its rows from an internal table, and has none when that read found
    /// nothing. Null when the compression was read.
    /// </summary>
    private static string? CompressionNotRead(IndexInfo ix)
    {
        var special = ix.IndexType.Equals("XML", StringComparison.OrdinalIgnoreCase)
            || ix.IndexType.Equals("SPATIAL", StringComparison.OrdinalIgnoreCase);
        if (ix.Partitions.Count > 0 || ix.MemoryOptimizedDurability != null || !(special || ix.IsDisabled))
            return null;

        var keepsNoRow = ix.IsDisabled
            && (ix.XmlIndexType == 1 || ix.IndexType.StartsWith("NONCLUSTERED", StringComparison.OrdinalIgnoreCase));
        var why = keepsNoRow ? "the catalog keeps none for this disabled index" : "it could not be read";
        return $"-- Not scripted: the compression of {CommentText(ix.IndexName)}, because {why}";
    }

    /// <summary>One index's statement, or a comment that says why it has none.</summary>
    private static bool AppendIndex(StringBuilder sb, IndexInfo ix, string tableName)
    {
        var onClause = OnClause(ix);

        // A graph table makes its own unique index on an internal column, from AS NODE or AS EDGE.
        if (ix is { IsUnique: true, IsPrimaryKey: false, IsUniqueConstraint: false }
            && ix.IndexName.StartsWith("GRAPH_UNIQUE_INDEX_", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"-- {CommentText(ix.IndexName)} is made by the graph table itself. This script does not create it.");
            return false;
        }

        // A hash index whose bucket count was not read falls through to the comment.
        if (IsHash(ix) ? ix.BucketCount != null : ix.MemoryOptimizedDurability != null)
        {
            sb.AppendLine($"ALTER TABLE {tableName}");
            sb.AppendLine($"ADD {MemoryOptimizedIndex(ix)};");
        }
        else if (!HasRowstoreSyntax(ix))
        {
            return AppendSpecialIndex(sb, ix, tableName, onClause);
        }
        else if (ix.IsPrimaryKey || ix.IsUniqueConstraint)
        {
            var kind = ix.IsPrimaryKey ? "PRIMARY KEY" : "UNIQUE";
            var clustered = IsClustered(ix) ? "CLUSTERED" : "NONCLUSTERED";
            sb.AppendLine($"ALTER TABLE {tableName}");
            sb.AppendLine($"ADD CONSTRAINT {BracketName(ix.IndexName)}");
            sb.Append($"    {kind} {clustered} ({ix.KeyColumns})");
            var options = BuildWithOptions(ix);
            if (options.Count > 0)
            {
                sb.AppendLine();
                sb.Append($"    WITH ({string.Join(", ", options)})");
            }
            if (onClause != null)
            {
                sb.AppendLine();
                sb.Append($"    {onClause}");
            }
            sb.AppendLine(";");
        }
        else if (IsColumnstore(ix))
        {
            // Columnstore indexes: no key columns, no INCLUDE, no row/page lock options
            var clustered = IsClustered(ix) ? "CLUSTERED " : "NONCLUSTERED ";
            sb.Append($"CREATE {clustered}COLUMNSTORE INDEX {BracketName(ix.IndexName)}");
            sb.AppendLine($" ON {tableName}");

            // Nonclustered columnstore requires a column list. The catalog reports every
            // column of a columnstore index as an included column (key_ordinal is 0), so the
            // list is in IncludeColumns; KeyColumns is only a fallback.
            if (!IsClustered(ix))
            {
                var csColumns = !string.IsNullOrEmpty(ix.IncludeColumns) ? ix.IncludeColumns : ix.KeyColumns;
                if (!string.IsNullOrEmpty(csColumns))
                    sb.AppendLine($"({csColumns})");
            }

            if (!string.IsNullOrEmpty(ix.OrderColumns))
                sb.AppendLine($"ORDER ({ix.OrderColumns})");

            // Only a nonclustered columnstore index can be filtered
            if (!IsClustered(ix) && !string.IsNullOrEmpty(ix.FilterDefinition))
                sb.AppendLine($"WHERE {ix.FilterDefinition}");

            AppendWithAndOn(sb, BuildColumnstoreWithOptions(ix), onClause);
        }
        else
        {
            var unique = ix.IsUnique ? "UNIQUE " : "";
            var clustered = IsClustered(ix) ? "CLUSTERED " : "NONCLUSTERED ";
            sb.Append($"CREATE {unique}{clustered}INDEX {BracketName(ix.IndexName)}");
            sb.AppendLine($" ON {tableName}");
            sb.Append($"(");
            sb.Append(ix.KeyColumns);
            sb.AppendLine(")");

            if (!string.IsNullOrEmpty(ix.IncludeColumns))
                sb.AppendLine($"INCLUDE ({ix.IncludeColumns})");

            if (!string.IsNullOrEmpty(ix.FilterDefinition))
                sb.AppendLine($"WHERE {ix.FilterDefinition}");

            AppendWithAndOn(sb, BuildWithOptions(ix), onClause);
        }

        return true;
    }

    /// <summary>The end of a CREATE INDEX: its options, its place and the semicolon.</summary>
    private static void AppendWithAndOn(StringBuilder sb, List<string> options, string? onClause)
    {
        if (options.Count > 0)
            sb.AppendLine($"WITH ({string.Join(", ", options)})");

        if (onClause != null)
            sb.AppendLine(onClause);

        // Remove trailing newline before semicolon
        if (sb[sb.Length - 1] == '\n') sb.Length--;
        if (sb[sb.Length - 1] == '\r') sb.Length--;
        sb.AppendLine(";");
    }

    /// <summary>
    /// The ON clause of an index that would not get its place without one. A partition scheme is
    /// always named. A filegroup is named for a clustered index when it is not the default one, and
    /// for any other index when it is not where the table is, which is what CREATE INDEX picks.
    /// </summary>
    private static string? OnClause(IndexInfo ix)
    {
        if (ix.PartitionScheme != null && ix.PartitionColumn != null)
            return $"ON {BracketName(ix.PartitionScheme)}({BracketName(ix.PartitionColumn)})";

        if (ix.FileGroup == null)
            return null;

        var named = IsClustered(ix)
            ? !ix.IsDefaultFileGroup
            : !string.Equals(ix.FileGroup, ix.TableDataSpace, StringComparison.Ordinal);
        return named ? $"ON {BracketName(ix.FileGroup)}" : null;
    }

    private static bool IsClustered(IndexInfo ix) =>
        ix.IndexType.StartsWith("CLUSTERED", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether CREATE INDEX or a PRIMARY KEY constraint as written for disk rowstore and
    /// columnstore indexes fits this one. XML, spatial, hash and any other type do not (#812).
    /// </summary>
    private static bool HasRowstoreSyntax(IndexInfo ix) =>
        IsColumnstore(ix)
        || ix.IndexType.Equals("CLUSTERED", StringComparison.OrdinalIgnoreCase)
        || ix.IndexType.Equals("NONCLUSTERED", StringComparison.OrdinalIgnoreCase);

    private static bool IsHash(IndexInfo ix) =>
        ix.IndexType.Equals("NONCLUSTERED HASH", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A memory-optimized table's index or constraint, for ALTER TABLE ... ADD or inside CREATE
    /// TABLE. Such a table refuses CREATE INDEX (error 10794) and the disk options (#817).
    /// </summary>
    private static string MemoryOptimizedIndex(IndexInfo ix)
    {
        var name = BracketName(ix.IndexName);
        var head = ix.IsPrimaryKey ? $"CONSTRAINT {name} PRIMARY KEY "
            : ix.IsUniqueConstraint ? $"CONSTRAINT {name} UNIQUE "
            : $"INDEX {name} {(ix.IsUnique ? "UNIQUE " : "")}";

        if (IsHash(ix))
            return string.Create(CultureInfo.InvariantCulture, $"{head}NONCLUSTERED HASH ({ix.KeyColumns}){Environment.NewLine}WITH (BUCKET_COUNT = {ix.BucketCount})");

        if (!IsColumnstore(ix))
            return $"{head}NONCLUSTERED ({ix.KeyColumns})";

        return ix.CompressionDelay > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{head}CLUSTERED COLUMNSTORE WITH (COMPRESSION_DELAY = {ix.CompressionDelay})")
            : $"{head}CLUSTERED COLUMNSTORE";
    }

    /// <summary>
    /// An XML or spatial index in its own syntax. Any other type, a selective XML index, or one
    /// whose details were not read gets a comment that names it and no statement, and false.
    /// </summary>
    private static bool AppendSpecialIndex(
        StringBuilder sb, IndexInfo ix, string tableName, string? onClause)
    {
        var name = BracketName(ix.IndexName);
        var type = ix.IndexType.ToUpperInvariant();
        var withOptions = BuildWithOptions(ix);
        var afterwards = new List<string>();

        /* The internal table of an XML index with XML compression reports page compression too,
           and CREATE XML INDEX takes no DATA_COMPRESSION. */
        if (type == "XML")
            withOptions.RemoveAll(o => o.StartsWith("DATA_COMPRESSION", StringComparison.Ordinal));

        if (type == "XML" && ix.XmlIndexType == 0)
        {
            sb.AppendLine($"CREATE PRIMARY XML INDEX {name} ON {tableName}");
            sb.Append($"({ix.KeyColumns})");
            onClause = null;
        }
        else if (type == "XML" && ix.XmlIndexType == 1
            && ix.XmlPrimaryIndexName != null && ix.XmlSecondaryType != null)
        {
            sb.AppendLine($"CREATE XML INDEX {name} ON {tableName}");
            sb.AppendLine($"({ix.KeyColumns})");
            sb.Append($"USING XML INDEX {BracketName(ix.XmlPrimaryIndexName)} FOR {ix.XmlSecondaryType}");
            // An XML index takes no ON clause: it goes where the table is.
            onClause = null;
        }
        else if (type == "SPATIAL" && ix.SpatialTessellation != null)
        {
            sb.AppendLine($"CREATE SPATIAL INDEX {name} ON {tableName}");
            sb.AppendLine($"({ix.KeyColumns})");
            sb.Append($"USING {ix.SpatialTessellation}");
            withOptions = BuildSpatialOptions(ix).Concat(withOptions).ToList();

            /* A partitioned one follows the table: CREATE SPATIAL INDEX takes a filegroup after ON,
               not a partition scheme. It takes no ON PARTITIONS either, so compression that differs
               by partition is set by a rebuild. */
            if (ix.PartitionScheme != null)
                onClause = null;
            afterwards = withOptions.Where(o => o.Contains(" ON PARTITIONS (", StringComparison.Ordinal)).ToList();
            withOptions = withOptions.Except(afterwards).ToList();
        }
        else
        {
            sb.AppendLine(NotScripted(ix));
            return false;
        }

        if (withOptions.Count > 0)
        {
            sb.AppendLine();
            sb.Append($"WITH ({string.Join(", ", withOptions)})");
        }

        if (onClause != null)
        {
            sb.AppendLine();
            sb.Append(onClause);
        }

        sb.AppendLine(";");

        if (afterwards.Count > 0)
        {
            sb.AppendLine($"ALTER INDEX {name} ON {tableName} REBUILD PARTITION = ALL");
            sb.AppendLine($"WITH ({string.Join(", ", afterwards)});");
        }

        return true;
    }

    private static string NotScripted(IndexInfo ix)
    {
        var kind = ix.XmlIndexType >= 2 ? "selective XML" : ix.IndexType;
        // "an XML": the name is said by its letters.
        var article = kind == "XML" ? "an" : "a";
        return $"-- {CommentText(ix.IndexName)} is {article} {CommentText(kind)} index. This script does not create it.";
    }

    private static IEnumerable<string> BuildSpatialOptions(IndexInfo ix)
    {
        if (ix.BoundingBox != null)
            yield return $"BOUNDING_BOX = ({string.Join(", ", ix.BoundingBox.Select(v => v.ToString("R", CultureInfo.InvariantCulture)))})";

        // The automatic grids choose their own levels and refuse GRIDS.
        if (ix.GridLevels != null && !ix.SpatialTessellation!.Contains("AUTO", StringComparison.OrdinalIgnoreCase))
            yield return $"GRIDS = ({string.Join(", ", ix.GridLevels.Select((level, i) => $"LEVEL_{i + 1} = {level}"))})";

        if (ix.CellsPerObject != null)
            yield return string.Create(CultureInfo.InvariantCulture, $"CELLS_PER_OBJECT = {ix.CellsPerObject}");
    }

    private static bool IsColumnstore(IndexInfo ix) =>
        ix.IndexType.Contains("COLUMNSTORE", System.StringComparison.OrdinalIgnoreCase);

    private static List<string> BuildWithOptions(IndexInfo ix) =>
        RowstoreOptions(
            ix.FillFactor, ix.IsPadded, ix.IgnoreDupKey, ix.NoRecompute, ix.IsIncremental,
            ix.AllowRowLocks, ix.AllowPageLocks, ix.OptimizeForSequentialKey, ix.Partitions);

    /// <summary>
    /// The options of a rowstore index or key constraint that are not the default, in the order
    /// both the table script and the index script write them.
    /// </summary>
    private static List<string> RowstoreOptions(
        int fillFactor, bool isPadded, bool ignoreDupKey, bool noRecompute, bool isIncremental,
        bool allowRowLocks, bool allowPageLocks, bool optimizeForSequentialKey,
        IReadOnlyList<PartitionCompression> partitions)
    {
        var options = new List<string>();

        if (fillFactor > 0 && fillFactor != 100)
            options.Add(string.Create(CultureInfo.InvariantCulture, $"FILLFACTOR = {fillFactor}"));
        if (isPadded)
            options.Add("PAD_INDEX = ON");
        if (ignoreDupKey)
            options.Add("IGNORE_DUP_KEY = ON");
        if (noRecompute)
            options.Add("STATISTICS_NORECOMPUTE = ON");
        if (isIncremental)
            options.Add("STATISTICS_INCREMENTAL = ON");
        if (!allowRowLocks)
            options.Add("ALLOW_ROW_LOCKS = OFF");
        if (!allowPageLocks)
            options.Add("ALLOW_PAGE_LOCKS = OFF");
        if (optimizeForSequentialKey)
            options.Add("OPTIMIZE_FOR_SEQUENTIAL_KEY = ON");
        options.AddRange(CompressionOptions(partitions));

        return options;
    }

    /// <summary>
    /// For columnstore indexes, skip options that are inherent to the storage format
    /// (row/page locks are always OFF, compression is COLUMNSTORE by default).
    /// Emit fill factor and pad index if non-default, archive compression and the delay.
    /// </summary>
    private static List<string> BuildColumnstoreWithOptions(IndexInfo ix)
    {
        var options = new List<string>();

        if (ix.FillFactor > 0 && ix.FillFactor != 100)
            options.Add(string.Create(CultureInfo.InvariantCulture, $"FILLFACTOR = {ix.FillFactor}"));
        if (ix.IsPadded)
            options.Add("PAD_INDEX = ON");
        options.AddRange(CompressionOptions(ix.Partitions));
        if (ix.CompressionDelay > 0)
            options.Add(string.Create(CultureInfo.InvariantCulture, $"COMPRESSION_DELAY = {ix.CompressionDelay}"));

        return options;
    }

    /// <summary>
    /// The name with each part bracketed once. A database with no schema keeps the empty part
    /// (<c>[db]..[t]</c>): dropped, the database would be read as the schema.
    /// </summary>
    private static string QuoteTableName(TableName table)
    {
        var schema = string.IsNullOrEmpty(table.Schema) ? "" : BracketName(table.Schema);

        if (!string.IsNullOrEmpty(table.Database))
            return $"{BracketName(table.Database)}.{schema}.{BracketName(table.Name)}";

        return schema.Length == 0 ? BracketName(table.Name) : $"{schema}.{BracketName(table.Name)}";
    }

    /// <summary>The name as plain text, for a comment.</summary>
    private static string DisplayName(TableName table)
    {
        if (!string.IsNullOrEmpty(table.Database))
            return $"{table.Database}.{table.Schema}.{table.Name}";

        return string.IsNullOrEmpty(table.Schema) ? table.Name : $"{table.Schema}.{table.Name}";
    }

    /// <summary>
    /// A name placed after a "--" marker must not be able to end the comment: replace
    /// every control character and Unicode line separator with a space.
    /// </summary>
    private static string CommentText(string text)
    {
        var chars = text.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (char.IsControl(chars[i]) || chars[i] == '\u2028' || chars[i] == '\u2029')
                chars[i] = ' ';
        }
        return new string(chars);
    }

    private static string BracketName(string name)
    {
        // Double embedded ']' so a name can't terminate the identifier early —
        // this output exists to be copy/pasted and executed. Callers always pass
        // raw catalog names, never pre-bracketed ones.
        return "[" + name.Replace("]", "]]") + "]";
    }
}
