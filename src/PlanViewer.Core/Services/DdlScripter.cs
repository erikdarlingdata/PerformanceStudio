using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PlanViewer.Core.Services;

/// <summary>
/// Builds CREATE INDEX / CREATE TABLE DDL from collected schema metadata.
/// Shared by the desktop plan viewer and the query-session schema views so both
/// emit identical, safely-bracketed scripts. Previously duplicated in both
/// controls' code-behind, where the two copies had drifted (only one used
/// safe identifier bracketing); this is the more-correct version.
/// </summary>
public static class DdlScripter
{
    public static string FormatIndexes(string objectName, IReadOnlyList<IndexInfo> indexes)
    {
        var commentName = CommentText(objectName);
        var tableName = QuoteObjectName(objectName);

        if (indexes.Count == 0)
            return $"-- No indexes found on {commentName}";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"-- Indexes on {commentName}");
        sb.AppendLine($"-- {indexes.Count} {(indexes.Count == 1 ? "index" : "indexes")}, {indexes[0].RowCount:N0} {(indexes[0].RowCount == 1 ? "row" : "rows")}");
        sb.AppendLine();

        foreach (var ix in indexes)
        {
            if (ix.IsDisabled)
                sb.AppendLine("-- ** DISABLED **");

            // Usage stats as a comment
            sb.AppendLine($"-- {ix.SizeMB:N1} MB | Seeks: {ix.UserSeeks:N0} | Scans: {ix.UserScans:N0} | Lookups: {ix.UserLookups:N0} | Updates: {ix.UserUpdates:N0}");

            var withOptions = BuildWithOptions(ix);

            var onPartition = ix.PartitionScheme != null && ix.PartitionColumn != null
                ? $"ON {BracketName(ix.PartitionScheme)}({BracketName(ix.PartitionColumn)})"
                : null;

            if (ix.IsPrimaryKey)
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

    private static bool IsColumnstore(IndexInfo ix) =>
        ix.IndexType.Contains("COLUMNSTORE", System.StringComparison.OrdinalIgnoreCase);

    private static List<string> BuildWithOptions(IndexInfo ix)
    {
        var options = new List<string>();

        if (ix.FillFactor > 0 && ix.FillFactor != 100)
            options.Add($"FILLFACTOR = {ix.FillFactor}");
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
            options.Add($"FILLFACTOR = {ix.FillFactor}");
        if (ix.IsPadded)
            options.Add("PAD_INDEX = ON");
        if (string.Equals(ix.DataCompression, "COLUMNSTORE_ARCHIVE", System.StringComparison.OrdinalIgnoreCase))
            options.Add("DATA_COMPRESSION = COLUMNSTORE_ARCHIVE");

        return options;
    }

    public static string FormatColumns(string objectName, IReadOnlyList<ColumnInfo> columns, IReadOnlyList<IndexInfo> indexes)
    {
        if (columns.Count == 0)
            return $"-- No columns found for {CommentText(objectName)}";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"CREATE TABLE {QuoteObjectName(objectName)}");
        sb.AppendLine("(");

        for (int i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            var isLast = i == columns.Count - 1;

            sb.Append($"    {BracketName(col.ColumnName)} ");

            if (col.IsComputed && col.ComputedDefinition != null)
            {
                sb.Append($"AS {col.ComputedDefinition}");
            }
            else
            {
                sb.Append(col.DataType);

                if (col.IsIdentity)
                    sb.Append($" IDENTITY({col.IdentitySeed}, {col.IdentityIncrement})");

                sb.Append(col.IsNullable ? " NULL" : " NOT NULL");

                if (col.DefaultValue != null)
                    sb.Append($" DEFAULT {col.DefaultValue}");
            }

            // Check if we need a PK constraint after all columns
            var pk = indexes.FirstOrDefault(ix => ix.IsPrimaryKey);
            var needsTrailingComma = !isLast || pk != null;

            sb.AppendLine(needsTrailingComma ? "," : "");
        }

        // Add PK constraint
        var pkIndex = indexes.FirstOrDefault(ix => ix.IsPrimaryKey);
        if (pkIndex != null)
        {
            var clustered = pkIndex.IndexType.Contains("CLUSTERED", System.StringComparison.OrdinalIgnoreCase)
                && !pkIndex.IndexType.Contains("NONCLUSTERED", System.StringComparison.OrdinalIgnoreCase)
                ? "CLUSTERED " : "NONCLUSTERED ";
            sb.AppendLine($"    CONSTRAINT {BracketName(pkIndex.IndexName)}");
            sb.Append($"        PRIMARY KEY {clustered}({pkIndex.KeyColumns})");
            var pkOptions = BuildWithOptions(pkIndex);
            if (pkOptions.Count > 0)
            {
                sb.AppendLine();
                sb.Append($"        WITH ({string.Join(", ", pkOptions)})");
            }
            sb.AppendLine();
        }

        sb.Append(")");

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
    /// Brackets each dot-separated part of an object name (schema.table, db.schema.table).
    /// Callers pass raw, bracket-stripped parts joined by dots; a name that itself
    /// contains a dot cannot be resolved by OBJECT_ID, so it never reaches the script.
    /// </summary>
    private static string QuoteObjectName(string objectName)
    {
        var parts = objectName.Split('.', System.StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0
            ? BracketName(objectName)
            : string.Join(".", parts.Select(BracketName));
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
