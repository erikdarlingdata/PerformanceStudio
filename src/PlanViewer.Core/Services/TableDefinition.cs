using System.Collections.Generic;

namespace PlanViewer.Core.Services;

/// <summary>One partition's compression settings. An object that is not partitioned has one, numbered 1.</summary>
public sealed record PartitionCompression(int PartitionNumber, string DataCompression, bool XmlCompression = false);

/// <summary>What the catalog views say about a table, for the CREATE TABLE script (#936).</summary>
internal sealed class TableDefinition
{
    public string? DatabaseCollation { get; init; }
    /// <summary>False when the login has no VIEW DEFINITION on the table, so some of it reads as NULL.</summary>
    public bool CanViewDefinition { get; init; } = true;
    /// <summary>
    /// False when the login has no VIEW DEFINITION on the database, so the catalog views can
    /// leave rows out without a word.
    /// </summary>
    public bool SeesAllDefinitions { get; init; } = true;
    /// <summary>sys.tables.durability_desc of a memory-optimized table, null for any other table.</summary>
    public string? MemoryOptimizedDurability { get; init; }
    public bool IsNode { get; init; }
    public bool IsEdge { get; init; }
    /// <summary>sys.tables.temporal_type: 1 is a history table, 2 a system-versioned one.</summary>
    public int TemporalType { get; init; }
    public TableName? HistoryTable { get; init; }
    public TableName? HistoryOf { get; init; }
    public int? RetentionPeriod { get; init; }
    public string? RetentionUnit { get; init; }
    public (string Start, string End)? Period { get; init; }
    public string LockEscalation { get; init; } = "TABLE";
    /// <summary>The filegroup of the (max) and XML data, when it is not the default one.</summary>
    public string? LobFileGroup { get; init; }

    public IReadOnlyList<TableColumn> Columns { get; init; } = new List<TableColumn>();
    public IReadOnlyList<TableIndex> Indexes { get; init; } = new List<TableIndex>();
    public IReadOnlyList<CheckConstraint> Checks { get; init; } = new List<CheckConstraint>();
    public IReadOnlyList<ForeignKey> ForeignKeys { get; init; } = new List<ForeignKey>();
    public IReadOnlyList<EdgeConstraint> EdgeConstraints { get; init; } = new List<EdgeConstraint>();

    /// <summary>Things the table has and the script does not create, each as it reads in the comment.</summary>
    public IReadOnlyList<string> NotScripted { get; init; } = new List<string>();
    /// <summary>What could not be read, so the script does not say whether the table has it.</summary>
    public IReadOnlyList<string> NotChecked { get; init; } = new List<string>();
}

internal sealed class TableColumn
{
    public required string Name { get; init; }
    public required string TypeName { get; init; }
    public string? TypeSchema { get; init; }
    public bool IsUserType { get; init; }
    /// <summary>The login cannot see the column's own type, so the name is the base type's, or empty.</summary>
    public bool IsTypeHidden { get; init; }
    public int MaxLength { get; init; }
    public int Precision { get; init; }
    public int Scale { get; init; }
    public int? VectorDimensions { get; init; }
    public string? VectorBaseType { get; init; }
    public string? Collation { get; init; }
    public bool IsNullable { get; init; }
    public bool IsAnsiPadded { get; init; } = true;
    public bool IsIdentity { get; init; }
    public string? IdentitySeed { get; init; }
    public string? IdentityIncrement { get; init; }
    public bool IdentityNotForReplication { get; init; }
    public bool IsComputed { get; init; }
    public string? ComputedDefinition { get; init; }
    public bool IsPersisted { get; init; }
    public bool HasDefault { get; init; }
    public string? DefaultName { get; init; }
    public bool DefaultIsSystemNamed { get; init; }
    public string? DefaultDefinition { get; init; }
    /// <summary>A CREATE DEFAULT object bound with sp_bindefault, which is not a constraint.</summary>
    public string? BoundDefault { get; init; }
    public string? BoundRule { get; init; }
    public bool IsSparse { get; init; }
    public bool IsColumnSet { get; init; }
    public bool IsRowGuid { get; init; }
    public bool IsFileStream { get; init; }
    public string? MaskingFunction { get; init; }
    public string? XmlCollectionSchema { get; init; }
    public string? XmlCollectionName { get; init; }
    public bool IsXmlDocument { get; init; }
    /// <summary>The column is typed XML, and the login cannot see the collection.</summary>
    public bool IsXmlCollectionHidden { get; init; }
    /// <summary>1 and 2 are the period columns, 5 and up belong to a ledger table.</summary>
    public int GeneratedAlwaysType { get; init; }
    /// <summary>A ledger table keeps a dropped column, hidden and under a new name.</summary>
    public bool IsDroppedLedgerColumn { get; init; }
    public bool IsHidden { get; init; }
    /// <summary>sys.columns.graph_type: not null for a column the graph table made itself.</summary>
    public int? GraphType { get; init; }
    public bool IsEncrypted { get; init; }
}

internal sealed record IndexColumn(
    string Name, int KeyOrdinal, bool IsDescending = false, int PartitionOrdinal = 0,
    int? GraphType = null, int StoreOrderOrdinal = 0);

internal sealed class TableIndex
{
    public required int IndexId { get; init; }
    public string? Name { get; init; }
    /// <summary>sys.indexes.type: 0 heap, 1 clustered, 2 nonclustered, 3 XML, 4 spatial, 5 and 6 columnstore, 7 hash.</summary>
    public required int Type { get; init; }
    public bool IsUnique { get; init; }
    public bool IsPrimaryKey { get; init; }
    public bool IsUniqueConstraint { get; init; }
    public bool IsSystemNamed { get; init; }
    public bool IsDisabled { get; init; }
    public int FillFactor { get; init; }
    public bool IsPadded { get; init; }
    public bool AllowRowLocks { get; init; } = true;
    public bool AllowPageLocks { get; init; } = true;
    public bool IgnoreDupKey { get; init; }
    public bool NoRecompute { get; init; }
    public bool IsIncremental { get; init; }
    public bool OptimizeForSequentialKey { get; init; }
    public int CompressionDelay { get; init; }
    public int? BucketCount { get; init; }
    public string? DataSpace { get; init; }
    /// <summary>sys.data_spaces.type: PS is a partition scheme, FG a filegroup.</summary>
    public string? DataSpaceType { get; init; }
    /// <summary>The partition function of the scheme, when <see cref="DataSpaceType"/> is PS.</summary>
    public string? PartitionFunction { get; init; }
    public bool IsDefaultDataSpace { get; init; } = true;
    public IReadOnlyList<IndexColumn> Columns { get; init; } = new List<IndexColumn>();
    public IReadOnlyList<PartitionCompression> Partitions { get; init; } = new List<PartitionCompression>();
}

internal sealed record CheckConstraint(
    string Name, bool IsSystemNamed, string? Definition,
    bool IsDisabled = false, bool IsNotTrusted = false, bool IsNotForReplication = false);

internal sealed record ForeignKey(
    string Name, bool IsSystemNamed, IReadOnlyList<string> Columns,
    TableName? Referenced, IReadOnlyList<string> ReferencedColumns,
    string DeleteAction = "NO_ACTION", string UpdateAction = "NO_ACTION",
    bool IsDisabled = false, bool IsNotTrusted = false, bool IsNotForReplication = false,
    bool IsKeyDisabled = false, bool IsSelfReference = false, bool ReferencesAnIndex = false,
    string? ReferencedIndexName = null);

/// <summary><see cref="Connections"/> is null when the login cannot see a connected table.</summary>
internal sealed record EdgeConstraint(
    string Name, bool IsSystemNamed, IReadOnlyList<(TableName From, TableName To)>? Connections,
    string DeleteAction = "NO_ACTION", bool IsDisabled = false, bool IsNotTrusted = false);
