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
        if (indexes.Any(ix => ix.UsageNotRead))
            sb.AppendLine("-- Index usage could not be read: it needs VIEW SERVER STATE");
        sb.AppendLine();

        /* A secondary XML index names its primary one, and can have the lower index_id when it
           took the id of a dropped index, so the secondary ones go last. So does a memory-optimized
           table's columnstore index: once it is there, ALTER TABLE adds nothing more (error 10794). */
        foreach (var ix in indexes.OrderBy(ix => ix.XmlIndexType == 1
            || (ix.MemoryOptimizedDurability != null && IsColumnstore(ix))))
        {
            if (ix.IsDisabled)
                sb.AppendLine("-- ** DISABLED **");

            // Usage stats as a comment
            sb.AppendLine(ix.UsageNotRead
                ? string.Create(CultureInfo.InvariantCulture, $"-- {ix.SizeMB:N1} MB")
                : string.Create(CultureInfo.InvariantCulture, $"-- {ix.SizeMB:N1} MB | Seeks: {ix.UserSeeks:N0} | Scans: {ix.UserScans:N0} | Lookups: {ix.UserLookups:N0} | Updates: {ix.UserUpdates:N0}"));

            var withOptions = BuildWithOptions(ix);

            var onPartition = ix.PartitionScheme != null && ix.PartitionColumn != null
                ? $"ON {BracketName(ix.PartitionScheme)}({BracketName(ix.PartitionColumn)})"
                : null;

            // A hash index whose bucket count was not read falls through to the comment.
            if (IsHash(ix) ? ix.BucketCount != null : ix.MemoryOptimizedDurability != null)
            {
                sb.AppendLine($"ALTER TABLE {tableName}");
                sb.AppendLine($"ADD {MemoryOptimizedIndex(ix)};");
            }
            else if (!HasRowstoreSyntax(ix))
            {
                AppendSpecialIndex(sb, ix, tableName, withOptions);
            }
            else if (ix.IsPrimaryKey)
            {
                var clustered = ix.IndexType.Contains("CLUSTERED", System.StringComparison.OrdinalIgnoreCase)
                    && !ix.IndexType.Contains("NONCLUSTERED", System.StringComparison.OrdinalIgnoreCase)
                    ? "CLUSTERED" : "NONCLUSTERED";
                sb.AppendLine($"ALTER TABLE {tableName}");
                sb.AppendLine($"ADD CONSTRAINT {BracketName(ix.IndexName)}");
                sb.Append($"    PRIMARY KEY {clustered} ({ix.KeyColumns})");
                if (withOptions.Count > 0)
                {
                    sb.AppendLine();
                    sb.Append($"    WITH ({string.Join(", ", withOptions)})");
                }
                if (onPartition != null)
                {
                    sb.AppendLine();
                    sb.Append($"    {onPartition}");
                }
                sb.AppendLine(";");
            }
            else if (IsColumnstore(ix))
            {
                // Columnstore indexes: no key columns, no INCLUDE, no row/page lock or compression options
                var clustered = ix.IndexType.Contains("NONCLUSTERED", System.StringComparison.OrdinalIgnoreCase)
                    ? "NONCLUSTERED " : "CLUSTERED ";
                sb.Append($"CREATE {clustered}COLUMNSTORE INDEX {BracketName(ix.IndexName)}");
                sb.AppendLine($" ON {tableName}");

                // Nonclustered columnstore requires a column list. The catalog reports every
                // column of a columnstore index as an included column (key_ordinal is 0), so the
                // list is in IncludeColumns; KeyColumns is only a fallback.
                var isNonclusteredColumnstore = ix.IndexType.Contains("NONCLUSTERED", System.StringComparison.OrdinalIgnoreCase);
                if (isNonclusteredColumnstore)
                {
                    var csColumns = !string.IsNullOrEmpty(ix.IncludeColumns) ? ix.IncludeColumns : ix.KeyColumns;
                    if (!string.IsNullOrEmpty(csColumns))
                        sb.AppendLine($"({csColumns})");

                    // Only a nonclustered columnstore index can be filtered
                    if (!string.IsNullOrEmpty(ix.FilterDefinition))
                        sb.AppendLine($"WHERE {ix.FilterDefinition}");
                }

                // Only emit non-default options that aren't inherent to columnstore
                var csOptions = BuildColumnstoreWithOptions(ix);
                if (csOptions.Count > 0)
                    sb.AppendLine($"WITH ({string.Join(", ", csOptions)})");

                if (onPartition != null)
                    sb.AppendLine(onPartition);

                // Remove trailing newline before semicolon
                if (sb[sb.Length - 1] == '\n') sb.Length--;
                if (sb[sb.Length - 1] == '\r') sb.Length--;
                sb.AppendLine(";");
            }
            else
            {
                var unique = ix.IsUnique ? "UNIQUE " : "";
                var clustered = ix.IndexType.Contains("CLUSTERED", System.StringComparison.OrdinalIgnoreCase)
                    && !ix.IndexType.Contains("NONCLUSTERED", System.StringComparison.OrdinalIgnoreCase)
                    ? "CLUSTERED " : "NONCLUSTERED ";
                sb.Append($"CREATE {unique}{clustered}INDEX {BracketName(ix.IndexName)}");
                sb.AppendLine($" ON {tableName}");
                sb.Append($"(");
                sb.Append(ix.KeyColumns);
                sb.AppendLine(")");

                if (!string.IsNullOrEmpty(ix.IncludeColumns))
                    sb.AppendLine($"INCLUDE ({ix.IncludeColumns})");

                if (!string.IsNullOrEmpty(ix.FilterDefinition))
                    sb.AppendLine($"WHERE {ix.FilterDefinition}");

                if (withOptions.Count > 0)
                    sb.AppendLine($"WITH ({string.Join(", ", withOptions)})");

                if (onPartition != null)
                    sb.AppendLine(onPartition);

                // Remove trailing newline before semicolon
                if (sb[sb.Length - 1] == '\n') sb.Length--;
                if (sb[sb.Length - 1] == '\r') sb.Length--;
                sb.AppendLine(";");
            }

            sb.AppendLine();
        }

        // Every index ends with a blank line to set it apart from the next; the last one has no next.
        return sb.ToString().TrimEnd();
    }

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

        return IsColumnstore(ix)
            ? $"{head}CLUSTERED COLUMNSTORE"
            : $"{head}NONCLUSTERED ({ix.KeyColumns})";
    }

    /// <summary>
    /// An XML or spatial index in its own syntax. Any other type, a selective XML index, or one
    /// whose details were not read gets a comment that names it and no statement.
    /// </summary>
    private static void AppendSpecialIndex(
        StringBuilder sb, IndexInfo ix, string tableName, List<string> withOptions)
    {
        var name = BracketName(ix.IndexName);
        var type = ix.IndexType.ToUpperInvariant();

        if (type == "XML" && ix.XmlIndexType == 0)
        {
            sb.AppendLine($"CREATE PRIMARY XML INDEX {name} ON {tableName}");
            sb.Append($"({ix.KeyColumns})");
        }
        else if (type == "XML" && ix.XmlIndexType == 1
            && ix.XmlPrimaryIndexName != null && ix.XmlSecondaryType != null)
        {
            sb.AppendLine($"CREATE XML INDEX {name} ON {tableName}");
            sb.AppendLine($"({ix.KeyColumns})");
            sb.Append($"USING XML INDEX {BracketName(ix.XmlPrimaryIndexName)} FOR {ix.XmlSecondaryType}");
        }
        else if (type == "SPATIAL" && ix.SpatialTessellation != null)
        {
            sb.AppendLine($"CREATE SPATIAL INDEX {name} ON {tableName}");
            sb.AppendLine($"({ix.KeyColumns})");
            sb.Append($"USING {ix.SpatialTessellation}");
            withOptions = BuildSpatialOptions(ix).Concat(withOptions).ToList();
        }
        else
        {
            sb.AppendLine(NotScripted(ix));
            return;
        }

        if (withOptions.Count > 0)
        {
            sb.AppendLine();
            sb.Append($"WITH ({string.Join(", ", withOptions)})");
        }

        sb.AppendLine(";");
    }

    private static string NotScripted(IndexInfo ix)
    {
        var kind = ix.XmlIndexType >= 2 ? "selective XML" : ix.IndexType;
        return $"-- {CommentText(ix.IndexName)} is a {CommentText(kind)} index. This script does not create it.";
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

    private static List<string> BuildWithOptions(IndexInfo ix)
    {
        var options = new List<string>();

        if (ix.FillFactor > 0 && ix.FillFactor != 100)
            options.Add(string.Create(CultureInfo.InvariantCulture, $"FILLFACTOR = {ix.FillFactor}"));
        if (ix.IsPadded)
            options.Add("PAD_INDEX = ON");
        if (!ix.AllowRowLocks)
            options.Add("ALLOW_ROW_LOCKS = OFF");
        if (!ix.AllowPageLocks)
            options.Add("ALLOW_PAGE_LOCKS = OFF");
        if (!string.Equals(ix.DataCompression, "NONE", System.StringComparison.OrdinalIgnoreCase))
            options.Add($"DATA_COMPRESSION = {ix.DataCompression}");

        return options;
    }

    /// <summary>
    /// For columnstore indexes, skip options that are inherent to the storage format
    /// (row/page locks are always OFF, compression is COLUMNSTORE by default).
    /// Emit fill factor and pad index if non-default, and archive compression.
    /// </summary>
    private static List<string> BuildColumnstoreWithOptions(IndexInfo ix)
    {
        var options = new List<string>();

        if (ix.FillFactor > 0 && ix.FillFactor != 100)
            options.Add(string.Create(CultureInfo.InvariantCulture, $"FILLFACTOR = {ix.FillFactor}"));
        if (ix.IsPadded)
            options.Add("PAD_INDEX = ON");
        if (string.Equals(ix.DataCompression, "COLUMNSTORE_ARCHIVE", System.StringComparison.OrdinalIgnoreCase))
            options.Add("DATA_COMPRESSION = COLUMNSTORE_ARCHIVE");

        return options;
    }

    public static string FormatColumns(TableName table, IReadOnlyList<ColumnInfo> columns, IReadOnlyList<IndexInfo> indexes)
    {
        if (columns.Count == 0)
            return $"-- No columns found for {CommentText(DisplayName(table))}";

        var pkIndex = indexes.FirstOrDefault(ix => ix.IsPrimaryKey);
        var durability = indexes.Select(ix => ix.MemoryOptimizedDurability).FirstOrDefault(d => d != null);

        /* A memory-optimized table cannot be created with no index. It declares its primary key here,
           or every index when it has none (SCHEMA_ONLY) (#817). A hash index whose bucket count was
           not read gets a comment instead. */
        var declared = durability == null ? new List<IndexInfo>()
            : indexes.Where(ix => pkIndex == null || ix == pkIndex).ToList();
        var inlineIndexes = declared.Where(ix => !IsHash(ix) || ix.BucketCount != null).ToList();
        var diskPk = durability == null ? pkIndex : null;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"CREATE TABLE {QuoteTableName(table)}");
        sb.AppendLine("(");

        for (int i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            var isLast = i == columns.Count - 1;

            sb.Append($"    {BracketName(col.ColumnName)} ");

            if (col.IsComputed && col.ComputedDefinition != null)
            {
                sb.Append($"AS {col.ComputedDefinition}");

                // NOT NULL is only allowed on a computed column that is stored.
                if (col.IsPersisted)
                    sb.Append(col.IsNullable ? " PERSISTED" : " PERSISTED NOT NULL");
            }
            else
            {
                sb.Append(col.DataType);

                if (col.IsIdentity)
                    sb.Append(CultureInfo.InvariantCulture, $" IDENTITY({col.IdentitySeed}, {col.IdentityIncrement})");

                sb.Append(col.IsNullable ? " NULL" : " NOT NULL");

                if (col.DefaultValue != null)
                    sb.Append($" DEFAULT {col.DefaultValue}");
            }

            // Check if a PK constraint or an index follows the columns
            var needsTrailingComma = !isLast || diskPk != null || inlineIndexes.Count > 0;

            sb.AppendLine(needsTrailingComma ? "," : "");
        }

        // Add PK constraint
        if (diskPk != null)
        {
            var clustered = diskPk.IndexType.Contains("CLUSTERED", System.StringComparison.OrdinalIgnoreCase)
                && !diskPk.IndexType.Contains("NONCLUSTERED", System.StringComparison.OrdinalIgnoreCase)
                ? "CLUSTERED " : "NONCLUSTERED ";
            sb.AppendLine($"    CONSTRAINT {BracketName(diskPk.IndexName)}");
            sb.Append($"        PRIMARY KEY {clustered}({diskPk.KeyColumns})");
            var pkOptions = BuildWithOptions(diskPk);
            if (pkOptions.Count > 0)
            {
                sb.AppendLine();
                sb.Append($"        WITH ({string.Join(", ", pkOptions)})");
            }
            sb.AppendLine();
        }

        if (inlineIndexes.Count > 0)
            sb.AppendLine(string.Join("," + Environment.NewLine, inlineIndexes.Select(ix => "    " + MemoryOptimizedIndex(ix))));
        foreach (var ix in declared.Except(inlineIndexes))
            sb.AppendLine($"    {NotScripted(ix)}");

        sb.Append(")");

        if (durability != null)
        {
            sb.AppendLine();
            sb.Append($"WITH (MEMORY_OPTIMIZED = ON, DURABILITY = {durability})");
        }

        // Add partition scheme from the clustered index (determines table storage)
        var clusteredIx = indexes.FirstOrDefault(ix =>
            ix.IndexType.Contains("CLUSTERED", System.StringComparison.OrdinalIgnoreCase)
            && !ix.IndexType.Contains("NONCLUSTERED", System.StringComparison.OrdinalIgnoreCase));
        if (clusteredIx?.PartitionScheme != null && clusteredIx.PartitionColumn != null)
        {
            sb.AppendLine();
            sb.Append($"ON {BracketName(clusteredIx.PartitionScheme)}({BracketName(clusteredIx.PartitionColumn)})");
        }

        sb.AppendLine(";");

        return sb.ToString();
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
