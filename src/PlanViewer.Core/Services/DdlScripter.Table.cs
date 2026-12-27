using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace PlanViewer.Core.Services;

/// <summary>
/// The CREATE TABLE script of a table as the catalog views describe it (#936). Everything the table
/// has is either in the script or named in a comment above it: no script is short without a word.
/// </summary>
public static partial class DdlScripter
{
    /// <summary>
    /// The DATA_COMPRESSION and XML_COMPRESSION options of a WITH clause, from the settings of each
    /// partition. One setting for all of them is written once. Otherwise each setting names its
    /// partitions. NONE and COLUMNSTORE are what a new object gets, so they are not written.
    /// </summary>
    public static IReadOnlyList<string> CompressionOptions(IReadOnlyList<PartitionCompression> partitions)
    {
        var options = new List<string>();

        foreach (var group in partitions
            .OrderBy(p => p.PartitionNumber)
            .GroupBy(p => p.DataCompression.ToUpperInvariant())
            .Where(g => g.Key != "NONE" && g.Key != "COLUMNSTORE"))
        {
            options.Add($"DATA_COMPRESSION = {group.Key}{OnPartitions(group.ToList(), partitions.Count)}");
        }

        var xml = partitions.Where(p => p.XmlCompression).OrderBy(p => p.PartitionNumber).ToList();
        if (xml.Count > 0)
            options.Add($"XML_COMPRESSION = ON{OnPartitions(xml, partitions.Count)}");

        return options;
    }

    /// <summary>" ON PARTITIONS (1, 3 TO 5)", or nothing when the setting is every partition's.</summary>
    private static string OnPartitions(List<PartitionCompression> chosen, int total)
    {
        if (chosen.Count == total)
            return "";

        var ranges = new List<string>();
        for (var i = 0; i < chosen.Count; i++)
        {
            var first = chosen[i].PartitionNumber;
            var last = first;
            while (i + 1 < chosen.Count && chosen[i + 1].PartitionNumber == last + 1)
                last = chosen[++i].PartitionNumber;

            ranges.Add(first == last
                ? first.ToString(CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"{first} TO {last}"));
        }

        return $" ON PARTITIONS ({string.Join(", ", ranges)})";
    }

    internal static string FormatTable(TableName table, TableDefinition definition)
    {
        var script = new TableScript(table, definition);
        return script.Build();
    }

    /// <summary>One CREATE TABLE script while it is put together.</summary>
    private sealed class TableScript(TableName table, TableDefinition definition)
    {
        private readonly string _tableName = QuoteTableName(table);
        private readonly List<string> _notScripted = new();
        private readonly List<string> _notes = new();
        /// <summary>The lines between the parentheses, without their commas.</summary>
        private readonly List<string> _elements = new();
        /// <summary>The statements that follow the CREATE TABLE.</summary>
        private readonly List<string> _after = new();
        /// <summary>The last statements: a disabled clustered index stops every ALTER TABLE ADD after it.</summary>
        private readonly List<string> _disables = new();
        /// <summary>What the script uses and does not create.</summary>
        private readonly List<string> _needs = new();
        /// <summary>The columns that are not written, each with the comment line that names it.</summary>
        private readonly Dictionary<string, LeftOut> _leftOut = new(StringComparer.Ordinal);

        private bool IsMemoryOptimized => definition.MemoryOptimizedDurability != null;

        /// <summary>The heap or the clustered index, which says where the rows are.</summary>
        private TableIndex? Storage => definition.Indexes.FirstOrDefault(ix => ix.IndexId <= 1);

        public string Build()
        {
            if (!definition.CanViewDefinition)
                _notes.Add("This login does not have VIEW DEFINITION on the table: some of it may be missing");
            if (definition.HistoryOf != null)
                _notes.Add($"This table is the history table of {DisplayName(definition.HistoryOf)}");

            if (!string.IsNullOrEmpty(table.Schema))
                NeedSchema(table.Schema);
            if (IsMemoryOptimized)
                Need("a filegroup for memory-optimized data");

            AddColumns();
            if (definition.Period is { } period)
                _elements.Add($"PERIOD FOR SYSTEM_TIME ({BracketName(period.Start)}, {BracketName(period.End)})");
            var inlineColumnstore = AddIndexes();
            AddChecks();
            AddForeignKeys();
            AddEdgeConstraints();
            if (definition.TemporalType == 2 && definition.HistoryTable is { } history)
                _notScripted.Add($"the settings and indexes of the history table {DisplayName(history)}");
            // A login that cannot see the history table gets no name for it.
            if (definition.TemporalType == 2 && definition.HistoryTable == null)
                _notScripted.Add("system versioning: the history table could not be read");
            if (definition.TemporalType == 1 && definition.HistoryOf == null)
                _notScripted.Add("the link to its current table: this is a history table, and the current table could not be read by this login");
            _notScripted.AddRange(definition.NotScripted);

            if (definition.LockEscalation != "TABLE")
                _after.Add($"ALTER TABLE {_tableName} SET (LOCK_ESCALATION = {definition.LockEscalation});");

            // Written before the comments, which name what it leaves out and what it needs.
            var storageClauses = new StringBuilder();
            AppendStorage(storageClauses, inlineColumnstore);

            _notScripted.InsertRange(0, _leftOut.Values.Distinct().Select(l => l.Line()));

            var sb = new StringBuilder();
            foreach (var item in _notScripted)
                sb.AppendLine($"-- Not scripted: {CommentText(item)}");
            foreach (var item in definition.NotChecked)
                sb.AppendLine($"-- Not checked: {CommentText(item)}");
            foreach (var note in _notes)
                sb.AppendLine($"-- {CommentText(note)}");
            foreach (var need in _needs)
                sb.AppendLine($"-- Needs: {CommentText(need)}");

            sb.Append($"CREATE TABLE {_tableName}");
            if (_elements.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("(");
                sb.AppendLine(string.Join("," + Environment.NewLine, _elements.Select(e => "    " + e)));
                sb.Append(')');
            }

            if (definition.IsNode || definition.IsEdge)
            {
                sb.Append(_elements.Count > 0 ? Environment.NewLine : " ");
                sb.Append(definition.IsNode ? "AS NODE" : "AS EDGE");
            }

            sb.Append(storageClauses);
            sb.AppendLine(";");

            foreach (var statement in _after.Concat(_disables))
            {
                sb.AppendLine();
                sb.AppendLine(statement);
            }

            return sb.ToString();
        }

        private void AppendStorage(StringBuilder sb, bool inlineColumnstore)
        {
            var storage = Storage;

            if (storage?.DataSpaceType == "PS"
                && storage.Columns.FirstOrDefault(c => c.PartitionOrdinal == 1) is { } partitioning)
            {
                if (_leftOut.TryGetValue(partitioning.Name, out var leftOut))
                    leftOut.With.Add($"the partitioning of the table on {storage.DataSpace}");
                else
                {
                    sb.AppendLine();
                    sb.Append($"ON {BracketName(storage.DataSpace!)}({BracketName(partitioning.Name)})");
                    NeedDataSpace(storage);
                }
            }
            else if (storage is { DataSpaceType: "FG", IsDefaultDataSpace: false })
            {
                sb.AppendLine();
                sb.Append($"ON {BracketName(storage.DataSpace!)}");
                NeedDataSpace(storage);
            }

            // A partitioned table cannot name a filegroup for its large values.
            if (definition.LobFileGroup != null && storage?.DataSpaceType != "PS")
            {
                sb.AppendLine();
                sb.Append($"TEXTIMAGE_ON {BracketName(definition.LobFileGroup)}");
                NeedFileGroup(definition.LobFileGroup);
            }

            var options = new List<string>();
            if (IsMemoryOptimized)
                options.Add($"MEMORY_OPTIMIZED = ON, DURABILITY = {definition.MemoryOptimizedDurability}");
            else if (storage is { Type: 0 } && !inlineColumnstore)
                options.AddRange(CompressionOptions(storage.Partitions));

            if (definition.TemporalType == 2 && definition.HistoryTable is { } history)
            {
                var retention = definition.RetentionPeriod > 0 && definition.RetentionUnit != null
                    ? string.Create(CultureInfo.InvariantCulture,
                        $", HISTORY_RETENTION_PERIOD = {definition.RetentionPeriod} {definition.RetentionUnit}{(definition.RetentionPeriod == 1 ? "" : "S")}")
                    : "";
                options.Add($"SYSTEM_VERSIONING = ON (HISTORY_TABLE = {QuoteTableName(history)}{retention})");
                NeedSchema(history.Schema);
                Need($"the history table name {DisplayName(history)}: versioning makes that table, " +
                    "and fails when it is already the history of another table");
            }

            if (options.Count > 0)
            {
                sb.AppendLine();
                sb.Append($"WITH ({string.Join(", ", options)})");
            }
        }

        private void AddColumns()
        {
            LeaveOutColumns();
            var takesDefault = false;
            var computedTakesDefault = false;

            foreach (var column in definition.Columns)
            {
                // A graph table makes these itself, from AS NODE or AS EDGE.
                if (column.GraphType != null || _leftOut.ContainsKey(column.Name))
                    continue;

                _elements.Add(Column(column));
                if (column.Collation == null || definition.DatabaseCollation == null)
                    continue;

                if (column.IsComputed && column.ComputedDefinition != null)
                    computedTakesDefault |= HasDefaultCollation(column);
                else if (HasDefaultCollation(column))
                    takesDefault = true;
                else if (column.IsUserType)
                    _notScripted.Add($"the collation {column.Collation} of column {column.Name}: a column of an alias type takes no COLLATE, so it gets the default of the database");
            }

            if (takesDefault || computedTakesDefault)
                _notes.Add($"The default collation of the source database is {definition.DatabaseCollation}. The database this script is run in can have another");
            if (takesDefault)
                _notes.Add("A text column written without COLLATE gets the default collation of the database it is made in. A column of an alias type does too");
            if (computedTakesDefault)
                _notes.Add("A computed text column takes its collation from its expression, and the default of the database when the expression gives none");
        }

        private bool HasDefaultCollation(TableColumn column) =>
            string.Equals(column.Collation, definition.DatabaseCollation, StringComparison.OrdinalIgnoreCase);

        /// <summary>The columns the script cannot write, and the computed columns that are made from them.</summary>
        private void LeaveOutColumns()
        {
            foreach (var column in definition.Columns)
            {
                if (column.IsDroppedLedgerColumn)
                    _leftOut[column.Name] = new LeftOut($"dropped ledger column {column.Name}");
                else if (column.GeneratedAlwaysType >= 5)
                    _leftOut[column.Name] = new LeftOut($"ledger column {column.Name}");
                // A CLR type has no base type to write in its place.
                else if (column.IsTypeHidden && column.TypeName.Length == 0)
                    _leftOut[column.Name] = new LeftOut($"column {column.Name}, whose type could not be read by this login");
            }

            // A computed column can be made from another one that was just left out.
            for (var found = _leftOut.Count > 0; found;)
            {
                found = false;
                foreach (var column in definition.Columns)
                {
                    if (column.ComputedDefinition != null && !_leftOut.ContainsKey(column.Name)
                        && LeftOutIn(column.ComputedDefinition) is { } leftOut)
                    {
                        leftOut.With.Add($"computed column {column.Name}");
                        _leftOut[column.Name] = leftOut;
                        found = true;
                    }
                }
            }
        }

        /// <summary>The first of these columns that is not written, or null when all of them are.</summary>
        private LeftOut? LeftOutAmong(IEnumerable<string> columns) =>
            columns.Select(c => _leftOut.GetValueOrDefault(c)).FirstOrDefault(l => l != null);

        /// <summary>As <see cref="LeftOutAmong"/>, for the columns an expression names.</summary>
        private LeftOut? LeftOutIn(string expression)
        {
            var tokens = ExpressionTokens(expression);
            return LeftOutAmong(tokens
                // A name after a dot is a property, a method or the second part of a function's name.
                .Where((t, i) => t.IsName && (i == 0 || tokens[i - 1].Text != ".") && !IsFunctionSchema(tokens, i))
                .Select(t => ColumnNamed(t.Text)?.Name ?? t.Text));
        }

        private TableColumn? ColumnNamed(string name) =>
            definition.Columns.FirstOrDefault(c => c.Name.Equals(name, StringComparison.Ordinal))
            ?? definition.Columns.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Whether the token at <paramref name="i"/> is the schema of a function that is called there:
        /// a name, a dot, a name and "(". The same words call a method of a column, when the column is
        /// of a type that can have one: a CLR type, or one this login cannot read.
        /// </summary>
        private bool IsFunctionSchema(List<(bool IsName, string Text)> t, int i) =>
            i + 3 < t.Count && t[i].IsName && t[i + 1].Text == "." && t[i + 2].IsName && t[i + 3].Text == "("
            && !(ColumnNamed(t[i].Text) is { } column
                && (column.IsUserType || column.IsTypeHidden
                    || column.TypeName is "hierarchyid" or "geometry" or "geography"));

        /// <summary>Adds the functions and sequences a written expression uses to what the script needs.</summary>
        private void NeedObjectsOf(string expression)
        {
            var t = ExpressionTokens(expression);

            for (var i = 0; i < t.Count; i++)
            {
                if (IsFunctionSchema(t, i) && (i == 0 || t[i - 1].Text != "."))
                {
                    Need($"function {t[i].Text}.{t[i + 2].Text}");
                }
                else if (i + 3 < t.Count && !t[i].IsName && t[i].Text.Equals("NEXT", StringComparison.OrdinalIgnoreCase)
                    && t[i + 1].Text.Equals("VALUE", StringComparison.OrdinalIgnoreCase)
                    && t[i + 2].Text.Equals("FOR", StringComparison.OrdinalIgnoreCase) && t[i + 3].IsName)
                {
                    Need(i + 5 < t.Count && t[i + 4].Text == "." && t[i + 5].IsName
                        ? $"sequence {t[i + 3].Text}.{t[i + 5].Text}"
                        : $"sequence {t[i + 3].Text}");
                }
            }
        }

        private void Need(string what)
        {
            if (!_needs.Contains(what))
                _needs.Add(what);
        }

        private void NeedSchema(string? schema)
        {
            if (!string.IsNullOrEmpty(schema) && !schema.Equals("dbo", StringComparison.OrdinalIgnoreCase))
                Need($"schema {schema}");
        }

        private void NeedFileGroup(string fileGroup)
        {
            // Every database has this one.
            if (!fileGroup.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
                Need($"filegroup {fileGroup}");
        }

        private void NeedDataSpace(TableIndex index)
        {
            if (index.DataSpaceType != "PS")
                NeedFileGroup(index.DataSpace!);
            else
                Need($"partition scheme {index.DataSpace}" +
                    (index.PartitionFunction == null ? "" : $" and its partition function {index.PartitionFunction}"));
        }

        private string Column(TableColumn column)
        {
            var name = column.Name;
            var line = new StringBuilder(BracketName(name));

            if (column.IsComputed && column.ComputedDefinition != null)
            {
                line.Append($" AS {column.ComputedDefinition}");

                NeedObjectsOf(column.ComputedDefinition);

                // NOT NULL is only allowed on a computed column that is stored.
                if (column.IsPersisted)
                    line.Append(column.IsNullable ? " PERSISTED" : " PERSISTED NOT NULL");

                return line.ToString();
            }

            if (column.IsComputed)
                _notes.Add($"Could not read the expression of computed column {name}, which is written as a plain column: VIEW DEFINITION may be missing");

            line.Append(' ').Append(DataType(column));

            if (column.IsUserType)
                Need($"type {column.TypeSchema ?? "dbo"}.{column.TypeName}");
            else if (column.TypeName == "xml" && column.XmlCollectionName != null)
                Need($"XML schema collection {column.XmlCollectionSchema ?? "dbo"}.{column.XmlCollectionName}");

            if (column.IsTypeHidden)
                _notScripted.Add($"the type of column {name}, which is written as {DataType(column)}: it could not be read by this login");
            if (column.IsXmlCollectionHidden)
                _notScripted.Add($"the XML schema collection of column {name}, which is written as plain xml: it could not be read by this login");

            if (column.IsColumnSet)
            {
                line.Append(" COLUMN_SET FOR ALL_SPARSE_COLUMNS");
                return line.ToString();
            }

            // A column of an alias type takes no COLLATE (error 452).
            if (!column.IsUserType && column.Collation != null && definition.DatabaseCollation != null
                && !HasDefaultCollation(column))
            {
                line.Append($" COLLATE {column.Collation}");
            }

            if (column.IsSparse)
                line.Append(" SPARSE");

            /* The catalog holds the function as the server read the literal, not as it was typed: a
               backslash it holds before a line break is one the server kept, so it is written again as
               KeepBackslashBreaks says. Quotes are the exception: a quote inside the function reads back
               as two, and a run of two as four. Seen on SQL Server 2022 (16.0.4255). No other version
               was checked. */
            if (column.MaskingFunction != null)
            {
                var function = ParameterSubstitution.KeepBackslashBreaks(
                    column.MaskingFunction.Replace("''", "'").Replace("'", "''"));
                line.Append($" MASKED WITH (FUNCTION = N'{function}')");
            }

            if (column.IsIdentity)
            {
                line.Append($" IDENTITY({column.IdentitySeed}, {column.IdentityIncrement})");
                if (column.IdentityNotForReplication)
                    line.Append(" NOT FOR REPLICATION");
            }

            if (column.GeneratedAlwaysType is 1 or 2)
            {
                line.Append(column.GeneratedAlwaysType == 1
                    ? " GENERATED ALWAYS AS ROW START"
                    : " GENERATED ALWAYS AS ROW END");
                if (column.IsHidden)
                    line.Append(" HIDDEN");
            }

            line.Append(column.IsNullable ? " NULL" : " NOT NULL");

            if (column.IsRowGuid)
                line.Append(" ROWGUIDCOL");

            if (column.BoundDefault != null)
                _notScripted.Add($"default {column.BoundDefault}, bound to column {name}");
            else if (column.DefaultDefinition != null)
            {
                if (column.DefaultName != null && !column.DefaultIsSystemNamed)
                    line.Append($" CONSTRAINT {BracketName(column.DefaultName)}");
                line.Append($" DEFAULT {column.DefaultDefinition}");
                NeedObjectsOf(column.DefaultDefinition);
            }
            else if (column.HasDefault)
                _notes.Add($"Could not read the default of column {name}: VIEW DEFINITION may be missing");

            if (column.BoundRule != null)
                _notScripted.Add($"rule {column.BoundRule}, bound to column {name}");
            if (column.IsEncrypted)
                _notScripted.Add($"Always Encrypted on column {name}, which is written as a plain column");
            if (column.IsFileStream)
                _notScripted.Add($"FILESTREAM on column {name}");
            if (!column.IsAnsiPadded && !column.IsUserType
                && column.TypeName is "char" or "varchar" or "binary" or "varbinary")
            {
                _notScripted.Add($"ANSI_PADDING OFF on column {name}");
            }

            return line.ToString();
        }

        private static string DataType(TableColumn column)
        {
            if (column.IsUserType)
                return $"{BracketName(column.TypeSchema ?? "dbo")}.{BracketName(column.TypeName)}";

            var name = column.TypeName;
            switch (name)
            {
                case "varchar" or "char" or "varbinary" or "binary" or "nvarchar" or "nchar":
                    var length = column.MaxLength == -1 ? "max"
                        : (name[0] == 'n' ? column.MaxLength / 2 : column.MaxLength).ToString(CultureInfo.InvariantCulture);
                    return $"{name}({length})";

                case "decimal" or "numeric":
                    return string.Create(CultureInfo.InvariantCulture, $"{name}({column.Precision},{column.Scale})");

                case "datetime2" or "datetimeoffset" or "time":
                    return string.Create(CultureInfo.InvariantCulture, $"{name}({column.Scale})");

                case "vector":
                    var half = column.VectorBaseType?.Equals("float16", StringComparison.OrdinalIgnoreCase) == true;
                    // Without the catalog column: an 8 byte header, then 4 or 2 bytes a dimension.
                    var dimensions = column.VectorDimensions ?? (column.MaxLength - 8) / (half ? 2 : 4);
                    return string.Create(CultureInfo.InvariantCulture,
                        $"vector({dimensions}{(half ? ", float16" : "")})");

                case "xml" when column.XmlCollectionName != null:
                    return $"xml({(column.IsXmlDocument ? "DOCUMENT" : "CONTENT")} " +
                        $"{BracketName(column.XmlCollectionSchema ?? "dbo")}.{BracketName(column.XmlCollectionName)})";

                default:
                    return name;
            }
        }

        /// <summary>
        /// The constraints' indexes, and what a table must declare to be made at all. Every other
        /// index is named. True when the clustered columnstore index is in the CREATE TABLE.
        /// </summary>
        private bool AddIndexes()
        {
            var indexes = definition.Indexes.Where(ix => ix.IndexId > 0).ToList();
            var hasPrimaryKey = indexes.Any(ix => ix.IsPrimaryKey);
            var inlineColumnstore = false;
            int nonclustered = 0, xml = 0, spatial = 0;

            foreach (var index in indexes)
            {
                var name = index.Name ?? "";

                // A key or index on a column that is not written goes with it.
                if (LeftOutAmong(index.Columns
                        .Where(c => c.KeyOrdinal > 0 || c.PartitionOrdinal > 0)
                        .Select(c => c.Name)) is { } leftOut
                    && (index.IsPrimaryKey || index.IsUniqueConstraint
                        || (IsMemoryOptimized && !hasPrimaryKey && index.Type != 5)))
                {
                    leftOut.With.Add((index.IsPrimaryKey ? "primary key "
                        : index.IsUniqueConstraint ? "unique constraint " : "index ") + name);
                }
                else if (index.IsPrimaryKey || index.IsUniqueConstraint)
                {
                    AddKeyConstraint(index);
                }
                else if (IsMemoryOptimized && !hasPrimaryKey && index.Type != 5)
                {
                    // A memory-optimized table with no primary key cannot be created with no index.
                    if (index.Type == 7 && index.BucketCount == null)
                        _notScripted.Add($"hash index {name}, whose bucket count could not be read");
                    else
                        _elements.Add($"INDEX {BracketName(name)} {(index.IsUnique ? "UNIQUE " : "")}{MemoryOptimizedKey(index)}");
                }
                else if (index.Type == 5 && !IsMemoryOptimized && !index.IsDisabled
                    && index.Columns.All(c => c.StoreOrderOrdinal == 0))
                {
                    var options = CompressionOptions(index.Partitions).ToList();
                    if (index.CompressionDelay > 0)
                        options.Add(string.Create(CultureInfo.InvariantCulture, $"COMPRESSION_DELAY = {index.CompressionDelay}"));
                    _elements.Add($"INDEX {BracketName(name)} CLUSTERED COLUMNSTORE" +
                        (options.Count > 0 ? $" WITH ({string.Join(", ", options)})" : ""));
                    inlineColumnstore = true;
                }
                else if (index.Type == 5)
                {
                    _notScripted.Add($"clustered columnstore index {name}: see Show Indexes");
                }
                else if (index.Type == 1)
                {
                    _notScripted.Add($"clustered index {name}: see Show Indexes");
                }
                else if (index.Type == 3)
                    xml++;
                else if (index.Type == 4)
                    spatial++;
                else
                    nonclustered++;
            }

            AddCount(nonclustered, "nonclustered index", "nonclustered indexes");
            AddCount(xml, "XML index", "XML indexes");
            AddCount(spatial, "spatial index", "spatial indexes");

            return inlineColumnstore;

            void AddCount(int count, string one, string many)
            {
                if (count > 0)
                    _notScripted.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{count} {(count == 1 ? one : many)}: see Show Indexes"));
            }
        }

        private void AddKeyConstraint(TableIndex index)
        {
            var name = index.Name ?? "";
            var kind = index.IsPrimaryKey ? "PRIMARY KEY" : "UNIQUE";
            // A system name has a random end, so the new table gets its own.
            var head = index.IsSystemNamed && !index.IsDisabled ? "" : $"CONSTRAINT {BracketName(name)}";

            if (IsMemoryOptimized)
            {
                if (index.Type == 7 && index.BucketCount == null)
                    _notScripted.Add($"{kind.ToLowerInvariant()} {name}, a hash index whose bucket count could not be read");
                else
                    _elements.Add($"{(head.Length > 0 ? head + " " : "")}{kind} {MemoryOptimizedKey(index)}");
                return;
            }

            var sb = new StringBuilder();
            if (head.Length > 0)
                sb.AppendLine(head).Append("        ");
            sb.Append($"{kind} {(index.Type == 1 ? "CLUSTERED" : "NONCLUSTERED")} ({KeyList(index)})");

            var options = RowstoreOptions(
                index.FillFactor, index.IsPadded, index.IgnoreDupKey, index.NoRecompute, index.IsIncremental,
                index.AllowRowLocks, index.AllowPageLocks, index.OptimizeForSequentialKey, index.Partitions);
            if (options.Count > 0)
                sb.AppendLine().Append($"        WITH ({string.Join(", ", options)})");

            // A clustered constraint is where the table is, which the table's own ON says.
            if (index.Type != 1 && OnClause(index) is { } on && on != OnClause(Storage))
            {
                sb.AppendLine().Append($"        {on}");
                NeedDataSpace(index);
            }

            _elements.Add(sb.ToString());

            if (index.IsDisabled)
            {
                _notes.Add($"{(index.IsPrimaryKey ? "Primary key" : "Unique constraint")} {name} is disabled");
                // The catalog keeps no partition row for a disabled nonclustered index.
                if (index.Partitions.Count == 0)
                    _notScripted.Add($"the compression of {name}, because the catalog keeps none for a disabled index");
                _disables.Add($"ALTER INDEX {BracketName(name)} ON {_tableName} DISABLE;");
            }
        }

        private static string? OnClause(TableIndex? index)
        {
            if (index?.DataSpace == null)
                return null;
            if (index.DataSpaceType != "PS")
                return $"ON {BracketName(index.DataSpace)}";

            var column = index.Columns.FirstOrDefault(c => c.PartitionOrdinal == 1);
            return column == null ? null : $"ON {BracketName(index.DataSpace)}({BracketName(column.Name)})";
        }

        private string MemoryOptimizedKey(TableIndex index) =>
            index.Type == 7
                ? string.Create(CultureInfo.InvariantCulture,
                    $"NONCLUSTERED HASH ({KeyList(index)}) WITH (BUCKET_COUNT = {index.BucketCount})")
                : $"NONCLUSTERED ({KeyList(index)})";

        /// <summary>
        /// The key columns as the constraint names them. A graph table's internal columns go by
        /// their pseudo-column names, and the two that make up one of them are written once.
        /// </summary>
        private string KeyList(TableIndex index)
        {
            var keys = new List<string>();

            foreach (var column in index.Columns.Where(c => c.KeyOrdinal > 0).OrderBy(c => c.KeyOrdinal))
            {
                var key = column.GraphType switch
                {
                    null => BracketName(column.Name),
                    1 or 2 => definition.IsEdge ? "$edge_id" : "$node_id",
                    3 or 4 or 5 => "$from_id",
                    _ => "$to_id"
                };
                if (column.IsDescending)
                    key += " DESC";
                if (!keys.Contains(key))
                    keys.Add(key);
            }

            return string.Join(", ", keys);
        }

        private void AddChecks()
        {
            foreach (var check in definition.Checks)
            {
                if (check.Definition == null)
                {
                    _notes.Add($"Could not read check constraint {check.Name}: VIEW DEFINITION may be missing");
                    continue;
                }

                if (LeftOutIn(check.Definition) is { } leftOut)
                {
                    leftOut.With.Add($"check constraint {check.Name}");
                    continue;
                }

                AddState("Check constraint", check.Name, check.IsDisabled, check.IsNotTrusted);
                NeedObjectsOf(check.Definition);

                var body = $"CHECK {(check.IsNotForReplication ? "NOT FOR REPLICATION " : "")}{check.Definition}";
                // NOT FOR REPLICATION is not trusted by itself. Any other untrusted one is added unchecked.
                if (check.IsDisabled || (check.IsNotTrusted && !check.IsNotForReplication))
                    AddUnchecked(check.Name, body, check.IsDisabled);
                else
                    _elements.Add(check.IsSystemNamed ? body : $"CONSTRAINT {BracketName(check.Name)} {body}");
            }
        }

        private void AddForeignKeys()
        {
            foreach (var key in definition.ForeignKeys)
            {
                if (key.Referenced is not { } referenced)
                {
                    _notScripted.Add($"foreign key {key.Name}, whose referenced table or columns could not be read by this login");
                    continue;
                }

                if (key.IsKeyDisabled)
                {
                    _notScripted.Add($"foreign key {key.Name}, which references a disabled index of {DisplayName(referenced)}");
                    continue;
                }

                // A key to the table itself names its own columns on both sides.
                var names = key.IsSelfReference ? key.Columns.Concat(key.ReferencedColumns) : key.Columns;
                if (LeftOutAmong(names) is { } leftOut)
                {
                    leftOut.With.Add($"foreign key {key.Name}");
                    continue;
                }

                // Only the key constraints are in this script, so nothing would be there to reference.
                if (key.IsSelfReference && key.ReferencesAnIndex)
                {
                    _notScripted.Add($"foreign key {key.Name}, which references a unique index that is not scripted: see Show Indexes");
                    continue;
                }

                if (!key.IsSelfReference)
                {
                    Need($"table {DisplayName(referenced)}");
                    // That table's script writes its key constraints only, and this key fails without the index.
                    if (key.ReferencesAnIndex)
                        Need($"unique index {BracketName(key.ReferencedIndexName!)} on table {DisplayName(referenced)}, which the script of that table does not create: see Show Indexes");
                }

                AddState("Foreign key", key.Name, key.IsDisabled, key.IsNotTrusted);

                var body = new StringBuilder();
                body.AppendLine($"    FOREIGN KEY ({string.Join(", ", key.Columns.Select(BracketName))})");
                body.Append($"    REFERENCES {QuoteTableName(referenced)} ({string.Join(", ", key.ReferencedColumns.Select(BracketName))})");
                if (key.DeleteAction != "NO_ACTION")
                    body.AppendLine().Append($"    ON DELETE {key.DeleteAction.Replace('_', ' ')}");
                if (key.UpdateAction != "NO_ACTION")
                    body.AppendLine().Append($"    ON UPDATE {key.UpdateAction.Replace('_', ' ')}");
                if (key.IsNotForReplication)
                    body.AppendLine().Append("    NOT FOR REPLICATION");

                var named = !key.IsSystemNamed || key.IsDisabled;
                var add = named ? $"ADD CONSTRAINT {BracketName(key.Name)}" : "ADD";
                var withNoCheck = key.IsDisabled || (key.IsNotTrusted && !key.IsNotForReplication);

                _after.Add($"ALTER TABLE {_tableName}{(withNoCheck ? " WITH NOCHECK" : "")}{Environment.NewLine}" +
                    $"{add}{Environment.NewLine}{body};");
                if (key.IsDisabled)
                    _after.Add($"ALTER TABLE {_tableName} NOCHECK CONSTRAINT {BracketName(key.Name)};");
            }
        }

        private void AddEdgeConstraints()
        {
            foreach (var edge in definition.EdgeConstraints)
            {
                if (edge.Connections == null)
                {
                    _notScripted.Add($"edge constraint {edge.Name}, whose connected tables could not be read by this login");
                    continue;
                }

                AddState("Edge constraint", edge.Name, edge.IsDisabled, edge.IsNotTrusted);

                /* A clause that names a table the login cannot see is not listed, and nothing
                   says how many there are. */
                if (!definition.SeesAllDefinitions)
                    _notes.Add($"Edge constraint {edge.Name} may connect more tables than are written: this login does not have VIEW DEFINITION on the database, so it may not see every clause");

                foreach (var connected in edge.Connections.SelectMany(c => new[] { c.From, c.To }))
                    Need($"table {DisplayName(connected)}");

                var connections = string.Join(", ",
                    edge.Connections.Select(c => $"{QuoteTableName(c.From)} TO {QuoteTableName(c.To)}"));
                // A system name is kept only when the NOCHECK CONSTRAINT below has to use it.
                var head = edge.IsSystemNamed && !edge.IsDisabled ? "" : $"CONSTRAINT {BracketName(edge.Name)} ";
                var action = edge.DeleteAction == "NO_ACTION" ? "" : $" ON DELETE {edge.DeleteAction.Replace('_', ' ')}";
                var body = $"{head}CONNECTION ({connections}){action}";

                if (edge.IsDisabled || edge.IsNotTrusted)
                    _after.Add($"ALTER TABLE {_tableName} WITH NOCHECK{Environment.NewLine}ADD {body};");
                else
                    _elements.Add(body);
                if (edge.IsDisabled)
                    _after.Add($"ALTER TABLE {_tableName} NOCHECK CONSTRAINT {BracketName(edge.Name)};");
            }
        }

        private void AddState(string kind, string name, bool disabled, bool notTrusted)
        {
            if (disabled)
                _notes.Add($"{kind} {name} is disabled");
            else if (notTrusted)
                _notes.Add($"{kind} {name} is not trusted");
        }

        private void AddUnchecked(string name, string body, bool disabled)
        {
            _after.Add($"ALTER TABLE {_tableName} WITH NOCHECK{Environment.NewLine}ADD CONSTRAINT {BracketName(name)} {body};");
            if (disabled)
                _after.Add($"ALTER TABLE {_tableName} NOCHECK CONSTRAINT {BracketName(name)};");
        }
    }

    /// <summary>One comment line for a column that is not written, and what goes with it.</summary>
    private sealed class LeftOut(string what)
    {
        public List<string> With { get; } = new();

        public string Line() => With.Count == 0 ? what : $"{what}, and with it {string.Join(", ", With)}";
    }

    /// <summary>
    /// An expression as the catalog stores it, cut into names in brackets, words and single
    /// characters. A string literal is one token, so nothing inside it reads as a name.
    /// </summary>
    private static List<(bool IsName, string Text)> ExpressionTokens(string expression)
    {
        var tokens = new List<(bool IsName, string Text)>();

        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];
            if (char.IsWhiteSpace(c))
                continue;

            if (c is '[' or '\'')
            {
                // A doubled closing character is one of them, inside the name or the literal.
                var close = c == '[' ? ']' : '\'';
                var text = new StringBuilder();
                for (i++; i < expression.Length; i++)
                {
                    if (expression[i] == close && (++i >= expression.Length || expression[i] != close))
                    {
                        i--;
                        break;
                    }
                    text.Append(expression[i]);
                }
                tokens.Add(c == '[' ? (true, text.ToString()) : (false, "'"));
            }
            else if (char.IsLetterOrDigit(c) || c is '_' or '@' or '#')
            {
                var start = i;
                while (i + 1 < expression.Length && (char.IsLetterOrDigit(expression[i + 1]) || expression[i + 1] == '_'))
                    i++;
                tokens.Add((false, expression[start..(i + 1)]));
            }
            else
                tokens.Add((false, c.ToString()));
        }

        return tokens;
    }

    internal static string TempTableMessage(TableName name) =>
        name.Name.StartsWith("##", StringComparison.Ordinal)
            ? $"-- {CommentText(DisplayName(name))} is a global temp table. This script does not read those."
            : $"-- {CommentText(DisplayName(name))} is a temp table. Temp tables cannot be looked up: only the session that made one can see it.";

    internal static string OldServerMessage(TableName name) =>
        $"-- Show Table Definition needs SQL Server 2016 or later, so {CommentText(DisplayName(name))} is not scripted.";

    /// <summary>For an object that is neither a table nor a module, from its sys.all_objects type_desc.</summary>
    internal static string OtherObjectMessage(string schema, string objectName, string typeDesc)
    {
        var kind = typeDesc.Replace('_', ' ').ToLowerInvariant();
        // Not u: it is "a unique constraint".
        var article = kind.Length > 0 && "aeio".Contains(kind[0]) ? "an" : "a";
        return $"-- {CommentText($"{schema}.{objectName}")} is {article} {CommentText(kind)}. This script does not create it.";
    }

    internal static string MissingObjectMessage(TableName name, string database) =>
        $"-- {CommentText(DisplayName(name))} does not exist in database {CommentText(database)}, or this login cannot see it.";

    internal static string SynonymMessage(TableName name, string baseObject) =>
        $"-- {CommentText(DisplayName(name))} is a synonym for {CommentText(baseObject)}.";

    /// <summary>
    /// What to show for a view, procedure, function or trigger: its own definition, or why there is
    /// none. <paramref name="notScripted"/> names what a view has beside its definition.
    /// The two settings are the ones SQL Server stored with the module, null when they were not read.
    /// </summary>
    internal static string FormatModule(
        TableName name, string schema, string objectName, string objectType,
        string? definition, bool isEncrypted, IReadOnlyList<string> notScripted, IReadOnlyList<string> notChecked,
        bool? usesAnsiNulls, bool? usesQuotedIdentifier)
    {
        var display = CommentText(DisplayName(name));

        if (objectType is "PC" or "FS" or "FT" or "AF" or "TA" or "X")
            return $"-- {display} is a CLR or extended object. It has no T-SQL definition.";
        if (definition == null)
        {
            return isEncrypted
                ? $"-- {display} is encrypted. SQL Server does not give out its definition."
                : $"-- The definition of {display} could not be read. The login may be missing VIEW DEFINITION.";
        }

        var sb = new StringBuilder();
        foreach (var item in notScripted)
            sb.AppendLine($"-- Not scripted: {CommentText(item)}");
        foreach (var item in notChecked)
            sb.AppendLine($"-- Not checked: {CommentText(item)}");

        /* A rename leaves the text as it was, so running it makes the old name (#936). */
        if (ModuleName.Read(definition) is { } written
            && (!written.Name.Equals(objectName, StringComparison.OrdinalIgnoreCase)
                || (written.Schema != null && !written.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase))))
        {
            var old = written.Schema == null ? written.Name : $"{written.Schema}.{written.Name}";
            sb.AppendLine($"-- The text below creates {CommentText(old)}, but the object is now {CommentText($"{schema}.{objectName}")}. SQL Server keeps the old text after a rename.");
        }

        // Above the SET lines, so that SQL Server does not store these with the module.
        if (!string.IsNullOrEmpty(name.Database))
            sb.AppendLine($"-- This is from database {CommentText(name.Database)}. The text below does not name it, so run the script there.");
        foreach (var (setting, on) in new[] { ("ANSI_NULLS", usesAnsiNulls), ("QUOTED_IDENTIFIER", usesQuotedIdentifier) })
        {
            if (on == false)
                sb.AppendLine($"-- The session keeps {setting} OFF after this script. Set it back to ON before you make an index on a view or a filtered index.");
        }

        // CREATE has to be the first statement of its batch.
        void Set(string setting, bool? on)
        {
            if (on != null)
                sb.AppendLine($"SET {setting} {(on.Value ? "ON" : "OFF")};").AppendLine("GO");
        }
        Set("ANSI_NULLS", usesAnsiNulls);
        Set("QUOTED_IDENTIFIER", usesQuotedIdentifier);

        sb.Append(definition);
        return sb.ToString();
    }
}
