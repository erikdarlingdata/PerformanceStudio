using System.Collections.Generic;
using System.Linq;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

public class DdlScripterTests
{
    private static readonly TableName T = new(null, "dbo", "T");

    private static IndexInfo Index(
        string name,
        string type,
        string keyColumns,
        bool isPrimaryKey = false,
        bool isUnique = false,
        string includeColumns = "",
        string? filter = null,
        string compression = "NONE",
        int fillFactor = 0,
        string? partitionScheme = null,
        string? partitionColumn = null) => new()
        {
            IndexName = name,
            IndexType = type,
            IsUnique = isUnique,
            IsPrimaryKey = isPrimaryKey,
            KeyColumns = keyColumns,
            IncludeColumns = includeColumns,
            FilterDefinition = filter,
            RowCount = 1000,
            SizeMB = 1.5,
            DataCompression = compression,
            FillFactor = fillFactor,
            PartitionScheme = partitionScheme,
            PartitionColumn = partitionColumn
        };

    private static ColumnInfo Column(
        string name,
        string dataType,
        bool nullable = false,
        bool identity = false,
        bool computed = false,
        string? defaultValue = null,
        string? computedDef = null) => new()
        {
            OrdinalPosition = 1,
            ColumnName = name,
            DataType = dataType,
            IsNullable = nullable,
            IsIdentity = identity,
            IsComputed = computed,
            DefaultValue = defaultValue,
            ComputedDefinition = computedDef,
            IdentitySeed = 1,
            IdentityIncrement = 1
        };

    [Fact]
    public void FormatIndexes_NoIndexes_ReturnsComment()
    {
        var sql = DdlScripter.FormatIndexes(T, new List<IndexInfo>());
        Assert.Equal("-- No indexes found on dbo.T", sql);
    }

    [Fact]
    public void FormatIndexes_EndsAtTheLastSemicolonWithNoBlankLines()
    {
        var one = DdlScripter.FormatIndexes(T, new[] { Index("IX_T", "NONCLUSTERED", "A") });
        Assert.EndsWith(";", one);

        var two = DdlScripter.FormatIndexes(T, new[] { Index("IX_T", "NONCLUSTERED", "A"), Index("PK_T", "CLUSTERED", "Id", isPrimaryKey: true) });
        Assert.EndsWith(";", two);
        // The blank line between two indexes stays.
        var nl = System.Environment.NewLine;
        Assert.Contains($";{nl}{nl}-- ", two);
    }

    [Fact]
    public void FormatIndexes_ClusteredPrimaryKey_EmitsAlterTableConstraint()
    {
        var sql = DdlScripter.FormatIndexes(T, new[] { Index("PK_T", "CLUSTERED", "Id", isPrimaryKey: true) });

        Assert.Contains("ALTER TABLE [dbo].[T]", sql);
        Assert.Contains("ADD CONSTRAINT [PK_T]", sql);
        Assert.Contains("PRIMARY KEY CLUSTERED (Id)", sql);
    }

    [Fact]
    public void FormatIndexes_NonClustered_EmitsIncludeFilterAndOptions()
    {
        var ix = Index("IX_T", "NONCLUSTERED", "A, B", includeColumns: "C, D", filter: "[A] > 0", fillFactor: 90);
        var sql = DdlScripter.FormatIndexes(T, new[] { ix });

        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_T]", sql);
        Assert.Contains("INCLUDE (C, D)", sql);
        Assert.Contains("WHERE [A] > 0", sql);
        Assert.Contains("WITH (FILLFACTOR = 90)", sql);
    }

    [Fact]
    public void FormatIndexes_Columnstore_EmitsColumnstoreCreate()
    {
        var sql = DdlScripter.FormatIndexes(T, new[] { Index("CCI_T", "CLUSTERED COLUMNSTORE", "") });
        Assert.Contains("CREATE CLUSTERED COLUMNSTORE INDEX [CCI_T]", sql);
    }

    [Fact]
    public void FormatIndexes_NonclusteredColumnstore_ListsColumnsFromIncludeColumns()
    {
        // The catalog marks every column of a columnstore index as an included column,
        // so key_columns is empty and the column list is in IncludeColumns.
        var ix = Index("NCCI_T", "NONCLUSTERED COLUMNSTORE", "", includeColumns: "[A], [B]");
        var sql = DdlScripter.FormatIndexes(T, new[] { ix });

        Assert.Contains("CREATE NONCLUSTERED COLUMNSTORE INDEX [NCCI_T] ON [dbo].[T]", sql);
        Assert.Contains("([A], [B])", sql);
    }

    [Fact]
    public void FormatIndexes_NonclusteredColumnstore_KeepsFilterAndArchiveCompression()
    {
        var ix = Index("NCCI_T", "NONCLUSTERED COLUMNSTORE", "",
            includeColumns: "[A], [B]", filter: "([A]>(0))", compression: "COLUMNSTORE_ARCHIVE");
        var sql = DdlScripter.FormatIndexes(T, new[] { ix });

        Assert.Contains("WHERE ([A]>(0))", sql);
        Assert.Contains("WITH (DATA_COMPRESSION = COLUMNSTORE_ARCHIVE)", sql);
        // Clause order: column list, WHERE, WITH, then the closing semicolon
        Assert.True(sql.IndexOf("([A], [B])") < sql.IndexOf("WHERE"));
        Assert.True(sql.IndexOf("WHERE") < sql.IndexOf("WITH"));
        Assert.Contains("COLUMNSTORE_ARCHIVE);", sql);
    }

    [Fact]
    public void FormatIndexes_NonclusteredColumnstore_DefaultCompressionAddsNoOptions()
    {
        var ix = Index("NCCI_T", "NONCLUSTERED COLUMNSTORE", "", includeColumns: "[A]", compression: "COLUMNSTORE");
        var sql = DdlScripter.FormatIndexes(T, new[] { ix });

        Assert.DoesNotContain("WITH (", sql);
        Assert.DoesNotContain("WHERE", sql);
    }

    [Fact]
    public void FormatIndexes_ClusteredColumnstore_ArchiveCompressionKeptNoColumnList()
    {
        var ix = Index("CCI_T", "CLUSTERED COLUMNSTORE", "", includeColumns: "[A], [B]", compression: "COLUMNSTORE_ARCHIVE");
        var sql = DdlScripter.FormatIndexes(T, new[] { ix });

        Assert.Contains("CREATE CLUSTERED COLUMNSTORE INDEX [CCI_T] ON [dbo].[T]", sql);
        Assert.Contains("WITH (DATA_COMPRESSION = COLUMNSTORE_ARCHIVE)", sql);
        Assert.DoesNotContain("([A], [B])", sql);
    }

    [Fact]
    public void FormatIndexes_ObjectNamePartsAreBracketedAndEscaped()
    {
        var sql = DdlScripter.FormatIndexes(new TableName(null, "my schema", "T]; DROP TABLE x; --"), new[] { Index("IX_T", "NONCLUSTERED", "A") });

        Assert.Contains("ON [my schema].[T]]; DROP TABLE x; --]", sql);
        Assert.DoesNotContain("[T];", sql);
    }

    [Fact]
    public void FormatIndexes_ObjectNameWithLineBreak_CannotEscapeTheCommentLine()
    {
        var name = new TableName(null, "dbo", "T\r\nDROP TABLE dbo.X;\u2028DROP TABLE dbo.Y;");
        var sql = DdlScripter.FormatIndexes(name, new[] { Index("IX_T", "NONCLUSTERED", "A") });

        // The comment line holds the whole name on one line; the name in the statement is bracketed.
        var lines = sql.Split('\n');
        Assert.Equal("-- Indexes on dbo.T  DROP TABLE dbo.X; DROP TABLE dbo.Y;", lines[0].TrimEnd('\r'));
        Assert.StartsWith("-- 1 index", lines[1]);
    }

    [Fact]
    public void FormatIndexes_NoIndexes_NameWithLineBreak_StaysOneCommentLine()
    {
        var sql = DdlScripter.FormatIndexes(new TableName(null, "dbo", "T\nDROP TABLE dbo.X"), new List<IndexInfo>());

        Assert.Equal("-- No indexes found on dbo.T DROP TABLE dbo.X", sql);
    }

    [Fact]
    public void FormatIndexes_NameContainingBracket_IsEscapedNotPassedThrough()
    {
        // These scripts exist to be copy/pasted and executed, so a ']' in a catalog
        // name must not be able to close the identifier early and start new T-SQL.
        var sql = DdlScripter.FormatIndexes(T, new[] { Index("IX] ; DROP TABLE dbo.T --", "NONCLUSTERED", "A") });

        Assert.Contains("[IX]] ; DROP TABLE dbo.T --]", sql);
        Assert.DoesNotContain("[IX] ; DROP TABLE dbo.T --]", sql);
    }

    [Fact]
    public void FormatIndexes_NameLookingBracketed_IsStillEscaped()
    {
        // Catalog names are always raw, so a leading '[' is part of the name, not
        // pre-quoting — escaping it is what keeps a crafted name inert.
        var sql = DdlScripter.FormatIndexes(T, new[] { Index("[IX_T]", "NONCLUSTERED", "A") });

        Assert.Contains("[[IX_T]]]", sql);
    }

    [Fact]
    public void FormatColumns_NoColumns_ReturnsComment()
    {
        var sql = DdlScripter.FormatColumns(T, new List<ColumnInfo>(), new List<IndexInfo>());
        Assert.Equal("-- No columns found for dbo.T", sql);
    }

    [Fact]
    public void FormatColumns_TableWithColumnsAndPrimaryKey()
    {
        var cols = new[]
        {
            Column("Id", "int", identity: true),
            Column("Name", "nvarchar(50)", nullable: true)
        };
        var pk = Index("PK_T", "CLUSTERED", "Id", isPrimaryKey: true);

        var sql = DdlScripter.FormatColumns(T, cols, new[] { pk });

        Assert.Contains("CREATE TABLE [dbo].[T]", sql);
        Assert.Contains("[Id] int IDENTITY(1, 1) NOT NULL", sql);
        Assert.Contains("[Name] nvarchar(50) NULL", sql);
        Assert.Contains("CONSTRAINT [PK_T]", sql);
        Assert.Contains("PRIMARY KEY CLUSTERED (Id)", sql);
    }

    [Fact]
    public void FormatColumns_ObjectNameAndNoColumnsComment_AreSafe()
    {
        var cols = new[] { Column("Id", "int") };
        var sql = DdlScripter.FormatColumns(new TableName(null, "dbo", "T]\r\nDROP TABLE x"), cols, new List<IndexInfo>());
        Assert.Contains("CREATE TABLE [dbo].[T]]\r\nDROP TABLE x]", sql);

        var none = DdlScripter.FormatColumns(new TableName(null, "dbo", "T\r\nDROP TABLE x"), new List<ColumnInfo>(), new List<IndexInfo>());
        Assert.Equal("-- No columns found for dbo.T  DROP TABLE x", none);
    }

    [Fact]
    public void FormatColumns_ComputedColumn_EmitsAsExpression()
    {
        var cols = new[] { Column("Total", "int", computed: true, computedDef: "([A] + [B])") };
        var sql = DdlScripter.FormatColumns(T, cols, new List<IndexInfo>());

        Assert.Contains("[Total] AS ([A] + [B])", sql);
    }

    [Fact]
    public void QueryEditorName_IsBracketedOnce()
    {
        var sql = "SELECT * FROM [dbo].[Users];";
        var resolved = SqlObjectResolver.Resolve(sql, sql.IndexOf("Users", System.StringComparison.Ordinal))!;
        var ix = Index("IX_U", "NONCLUSTERED", "[A]");

        var indexes = DdlScripter.FormatIndexes(resolved.ScriptName, new[] { ix });
        var table = DdlScripter.FormatColumns(resolved.ScriptName, new[] { Column("A", "int") }, new List<IndexInfo>());

        Assert.Contains("-- Indexes on dbo.Users", indexes);
        Assert.Contains("ON [dbo].[Users]", indexes);
        Assert.Contains("CREATE TABLE [dbo].[Users]", table);
    }

    [Theory]
    [InlineData("SELECT * FROM [odd].[a]]b.c];", "[odd].[a]]b.c]")]
    [InlineData("SELECT * FROM other..Users;", "[other]..[Users]")]
    [InlineData("SELECT * FROM other.dbo.Users;", "[other].[dbo].[Users]")]
    [InlineData("SELECT * FROM Users;", "[Users]")]
    public void QueryEditorName_KeepsItsParts(string sql, string expected)
    {
        var resolved = SqlObjectResolver.Resolve(sql, sql.Length - 3)!;

        var script = DdlScripter.FormatColumns(resolved.ScriptName, new[] { Column("A", "int") }, new List<IndexInfo>());

        Assert.StartsWith("CREATE TABLE " + expected + System.Environment.NewLine, script);
    }

    [Fact]
    public void PlanName_WithADotAndABracketInIt_StaysOnePart()
    {
        var name = SchemaQueryService.TableNameFromPlan("dbo", "dbo.a.b]c");

        var sql = DdlScripter.FormatIndexes(name, new[] { Index("IX", "NONCLUSTERED", "[A]") });

        Assert.Contains("ON [dbo].[a.b]]c]", sql);
    }

    [Theory]
    [InlineData(false, "AS ([a]+(1)) PERSISTED NOT NULL")]
    [InlineData(true, "AS ([a]+(1)) PERSISTED")]
    public void FormatColumns_PersistedComputedColumn(bool nullable, string expected)
    {
        var col = new ColumnInfo
        {
            OrdinalPosition = 1, ColumnName = "b", DataType = "int", IsNullable = nullable,
            IsIdentity = false, IsComputed = true, IsPersisted = true, DefaultValue = null,
            ComputedDefinition = "([a]+(1))", IdentitySeed = 0, IdentityIncrement = 0
        };

        var sql = DdlScripter.FormatColumns(T, new[] { col }, new List<IndexInfo>());

        Assert.Contains("[b] " + expected + System.Environment.NewLine, sql);
    }

    private static IndexInfo Special(
        string name, string type, string key, int? xmlType = null, string? xmlSecondary = null,
        string? xmlPrimary = null, string? tessellation = null, double[]? box = null,
        string[]? grids = null, int? cells = null, int? buckets = null,
        bool primaryKey = false, bool unique = false, bool constraint = false, string? durability = null) => new()
        {
            IndexName = name, IndexType = type, IsUnique = unique, IsPrimaryKey = primaryKey,
            KeyColumns = key, IncludeColumns = "", FilterDefinition = null, RowCount = 1, SizeMB = 0,
            DataCompression = "NONE", XmlIndexType = xmlType, XmlSecondaryType = xmlSecondary,
            XmlPrimaryIndexName = xmlPrimary, SpatialTessellation = tessellation, BoundingBox = box,
            GridLevels = grids, CellsPerObject = cells, BucketCount = buckets,
            IsUniqueConstraint = constraint, MemoryOptimizedDurability = durability
        };

    /// <summary>The script without its comment lines and line breaks.</summary>
    private static string Statements(string sql) => string.Join(" ",
        sql.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("--")));

    [Fact]
    public void FormatIndexes_XmlIndexes_PrimaryIsWrittenFirst()
    {
        var sql = DdlScripter.FormatIndexes(T, new[]
        {
            Special("sx", "XML", "[x]", xmlType: 1, xmlSecondary: "PATH", xmlPrimary: "px"),
            Special("px", "XML", "[x]", xmlType: 0)
        });

        Assert.Equal(
            "CREATE PRIMARY XML INDEX [px] ON [dbo].[T] ([x]); " +
            "CREATE XML INDEX [sx] ON [dbo].[T] ([x]) USING XML INDEX [px] FOR PATH;",
            Statements(sql));
    }

    [Fact]
    public void FormatIndexes_SpatialIndexes()
    {
        var sql = DdlScripter.FormatIndexes(T, new[]
        {
            Special("sp", "SPATIAL", "[g]", tessellation: "GEOMETRY_GRID", box: new[] { 0, 0, 100.5, 200 },
                grids: new[] { "LOW", "MEDIUM", "HIGH", "LOW" }, cells: 32),
            Special("sg", "SPATIAL", "[gg]", tessellation: "GEOGRAPHY_AUTO_GRID", cells: 12)
        });

        Assert.Equal(
            "CREATE SPATIAL INDEX [sp] ON [dbo].[T] ([g]) USING GEOMETRY_GRID " +
            "WITH (BOUNDING_BOX = (0, 0, 100.5, 200), GRIDS = (LEVEL_1 = LOW, LEVEL_2 = MEDIUM, LEVEL_3 = HIGH, LEVEL_4 = LOW), CELLS_PER_OBJECT = 32); " +
            "CREATE SPATIAL INDEX [sg] ON [dbo].[T] ([gg]) USING GEOGRAPHY_AUTO_GRID WITH (CELLS_PER_OBJECT = 12);",
            Statements(sql));
    }

    [Fact]
    public void FormatIndexes_HashIndexes()
    {
        var sql = DdlScripter.FormatIndexes(T, new[]
        {
            Special("pk", "NONCLUSTERED HASH", "[id]", buckets: 1024, primaryKey: true, unique: true),
            Special("hx", "NONCLUSTERED HASH", "[a]", buckets: 128),
            Special("ux", "NONCLUSTERED HASH", "[b]", buckets: 64, unique: true),
            Special("uq", "NONCLUSTERED HASH", "[c]", buckets: 64, unique: true, constraint: true)
        });

        Assert.Equal(
            "ALTER TABLE [dbo].[T] ADD CONSTRAINT [pk] PRIMARY KEY NONCLUSTERED HASH ([id]) WITH (BUCKET_COUNT = 1024); " +
            "ALTER TABLE [dbo].[T] ADD INDEX [hx] NONCLUSTERED HASH ([a]) WITH (BUCKET_COUNT = 128); " +
            "ALTER TABLE [dbo].[T] ADD INDEX [ux] UNIQUE NONCLUSTERED HASH ([b]) WITH (BUCKET_COUNT = 64); " +
            "ALTER TABLE [dbo].[T] ADD CONSTRAINT [uq] UNIQUE NONCLUSTERED HASH ([c]) WITH (BUCKET_COUNT = 64);",
            Statements(sql));
    }

    [Fact]
    public void FormatIndexes_MemoryOptimizedTable_AddsEveryIndexThroughAlterTable()
    {
        const string durable = "SCHEMA_AND_DATA";
        var sql = DdlScripter.FormatIndexes(T, new[]
        {
            Special("cc", "CLUSTERED COLUMNSTORE", "", durability: durable),
            Special("pk", "NONCLUSTERED", "[id]", primaryKey: true, unique: true, durability: durable),
            Special("ix", "NONCLUSTERED", "[a], [b] DESC", durability: durable),
            Special("ux", "NONCLUSTERED", "[c]", unique: true, durability: durable),
            Special("uq", "NONCLUSTERED", "[d]", unique: true, constraint: true, durability: durable)
        });

        Assert.Equal(
            "ALTER TABLE [dbo].[T] ADD CONSTRAINT [pk] PRIMARY KEY NONCLUSTERED ([id]); " +
            "ALTER TABLE [dbo].[T] ADD INDEX [ix] NONCLUSTERED ([a], [b] DESC); " +
            "ALTER TABLE [dbo].[T] ADD INDEX [ux] UNIQUE NONCLUSTERED ([c]); " +
            "ALTER TABLE [dbo].[T] ADD CONSTRAINT [uq] UNIQUE NONCLUSTERED ([d]); " +
            "ALTER TABLE [dbo].[T] ADD INDEX [cc] CLUSTERED COLUMNSTORE;",
            Statements(sql));
    }

    [Theory]
    [InlineData("SCHEMA_AND_DATA", true,
        "CREATE TABLE [dbo].[T] ( [A] int NOT NULL, CONSTRAINT [pk] PRIMARY KEY NONCLUSTERED HASH ([A]) " +
        "WITH (BUCKET_COUNT = 1024) ) WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_AND_DATA);")]
    [InlineData("SCHEMA_ONLY", false,
        "CREATE TABLE [dbo].[T] ( [A] int NOT NULL, INDEX [hx] NONCLUSTERED HASH ([A]) WITH (BUCKET_COUNT = 64), " +
        "INDEX [ix] NONCLUSTERED ([A]) ) WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_ONLY);")]
    public void FormatColumns_MemoryOptimizedTable(string durability, bool hasPrimaryKey, string expected)
    {
        var indexes = hasPrimaryKey
            ? new[]
            {
                Special("pk", "NONCLUSTERED HASH", "[A]", buckets: 1024, primaryKey: true, unique: true, durability: durability),
                Special("ix", "NONCLUSTERED", "[A]", durability: durability)
            }
            : new[]
            {
                Special("hx", "NONCLUSTERED HASH", "[A]", buckets: 64, durability: durability),
                Special("ix", "NONCLUSTERED", "[A]", durability: durability)
            };

        var sql = DdlScripter.FormatColumns(T, new[] { Column("A", "int") }, indexes);

        Assert.Equal(expected, Statements(sql));
    }

    [Theory]
    [InlineData(true, "[A] int NOT NULL )")]
    [InlineData(false, "[A] int NOT NULL, INDEX [ix] NONCLUSTERED ([A]) )")]
    public void FormatColumns_HashIndexWithNoBucketCount_IsNamedAndNotCreated(bool isPrimaryKey, string expected)
    {
        var sql = DdlScripter.FormatColumns(T, new[] { Column("A", "int") }, new[]
        {
            Special("hx", "NONCLUSTERED HASH", "[A]", primaryKey: isPrimaryKey, unique: isPrimaryKey, durability: "SCHEMA_ONLY"),
            Special("ix", "NONCLUSTERED", "[A]", durability: "SCHEMA_ONLY")
        });

        Assert.Contains("-- hx is a NONCLUSTERED HASH index. This script does not create it.", sql);
        Assert.Equal($"CREATE TABLE [dbo].[T] ( {expected} WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_ONLY);", Statements(sql));
    }

    [Theory]
    [InlineData("XML", 2, "-- ix is a selective XML index. This script does not create it.")]
    [InlineData("VECTOR", null, "-- ix is a VECTOR index. This script does not create it.")]
    // Details not read: a secondary XML index with no primary name or type, a spatial and a hash index.
    [InlineData("XML", 1, "-- ix is a XML index. This script does not create it.")]
    [InlineData("SPATIAL", null, "-- ix is a SPATIAL index. This script does not create it.")]
    [InlineData("NONCLUSTERED HASH", null, "-- ix is a NONCLUSTERED HASH index. This script does not create it.")]
    public void FormatIndexes_IndexItCannotScript_IsNamedAndNotCreated(string type, int? xmlType, string expected)
    {
        var sql = DdlScripter.FormatIndexes(T, new[] { Special("ix", type, "[x]", xmlType: xmlType) });

        Assert.Contains(expected, sql);
        Assert.Equal("", Statements(sql));
    }
}
