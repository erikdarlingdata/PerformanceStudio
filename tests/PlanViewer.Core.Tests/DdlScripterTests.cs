using System.Collections.Generic;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

public class DdlScripterTests
{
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
        var sql = DdlScripter.FormatIndexes("dbo.T", new List<IndexInfo>());
        Assert.Equal("-- No indexes found on dbo.T", sql);
    }

    [Fact]
    public void FormatIndexes_EndsAtTheLastSemicolonWithNoBlankLines()
    {
        var one = DdlScripter.FormatIndexes("dbo.T", new[] { Index("IX_T", "NONCLUSTERED", "A") });
        Assert.EndsWith(";", one);

        var two = DdlScripter.FormatIndexes("dbo.T", new[] { Index("IX_T", "NONCLUSTERED", "A"), Index("PK_T", "CLUSTERED", "Id", isPrimaryKey: true) });
        Assert.EndsWith(";", two);
        // The blank line between two indexes stays.
        var nl = System.Environment.NewLine;
        Assert.Contains($";{nl}{nl}-- ", two);
    }

    [Fact]
    public void FormatIndexes_ClusteredPrimaryKey_EmitsAlterTableConstraint()
    {
        var sql = DdlScripter.FormatIndexes("dbo.T", new[] { Index("PK_T", "CLUSTERED", "Id", isPrimaryKey: true) });

        Assert.Contains("ALTER TABLE [dbo].[T]", sql);
        Assert.Contains("ADD CONSTRAINT [PK_T]", sql);
        Assert.Contains("PRIMARY KEY CLUSTERED (Id)", sql);
    }

    [Fact]
    public void FormatIndexes_NonClustered_EmitsIncludeFilterAndOptions()
    {
        var ix = Index("IX_T", "NONCLUSTERED", "A, B", includeColumns: "C, D", filter: "[A] > 0", fillFactor: 90);
        var sql = DdlScripter.FormatIndexes("dbo.T", new[] { ix });

        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_T]", sql);
        Assert.Contains("INCLUDE (C, D)", sql);
        Assert.Contains("WHERE [A] > 0", sql);
        Assert.Contains("WITH (FILLFACTOR = 90)", sql);
    }

    [Fact]
    public void FormatIndexes_Columnstore_EmitsColumnstoreCreate()
    {
        var sql = DdlScripter.FormatIndexes("dbo.T", new[] { Index("CCI_T", "CLUSTERED COLUMNSTORE", "") });
        Assert.Contains("CREATE CLUSTERED COLUMNSTORE INDEX [CCI_T]", sql);
    }

    [Fact]
    public void FormatIndexes_NonclusteredColumnstore_ListsColumnsFromIncludeColumns()
    {
        // The catalog marks every column of a columnstore index as an included column,
        // so key_columns is empty and the column list is in IncludeColumns.
        var ix = Index("NCCI_T", "NONCLUSTERED COLUMNSTORE", "", includeColumns: "[A], [B]");
        var sql = DdlScripter.FormatIndexes("dbo.T", new[] { ix });

        Assert.Contains("CREATE NONCLUSTERED COLUMNSTORE INDEX [NCCI_T] ON [dbo].[T]", sql);
        Assert.Contains("([A], [B])", sql);
    }

    [Fact]
    public void FormatIndexes_NonclusteredColumnstore_KeepsFilterAndArchiveCompression()
    {
        var ix = Index("NCCI_T", "NONCLUSTERED COLUMNSTORE", "",
            includeColumns: "[A], [B]", filter: "([A]>(0))", compression: "COLUMNSTORE_ARCHIVE");
        var sql = DdlScripter.FormatIndexes("dbo.T", new[] { ix });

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
        var sql = DdlScripter.FormatIndexes("dbo.T", new[] { ix });

        Assert.DoesNotContain("WITH (", sql);
        Assert.DoesNotContain("WHERE", sql);
    }

    [Fact]
    public void FormatIndexes_ClusteredColumnstore_ArchiveCompressionKeptNoColumnList()
    {
        var ix = Index("CCI_T", "CLUSTERED COLUMNSTORE", "", includeColumns: "[A], [B]", compression: "COLUMNSTORE_ARCHIVE");
        var sql = DdlScripter.FormatIndexes("dbo.T", new[] { ix });

        Assert.Contains("CREATE CLUSTERED COLUMNSTORE INDEX [CCI_T] ON [dbo].[T]", sql);
        Assert.Contains("WITH (DATA_COMPRESSION = COLUMNSTORE_ARCHIVE)", sql);
        Assert.DoesNotContain("([A], [B])", sql);
    }

    [Fact]
    public void FormatIndexes_ObjectNamePartsAreBracketedAndEscaped()
    {
        var sql = DdlScripter.FormatIndexes("my schema.T]; DROP TABLE x; --", new[] { Index("IX_T", "NONCLUSTERED", "A") });

        Assert.Contains("ON [my schema].[T]]; DROP TABLE x; --]", sql);
        Assert.DoesNotContain("[T];", sql);
    }

    [Fact]
    public void FormatIndexes_ObjectNameWithLineBreak_CannotEscapeTheCommentLine()
    {
        var name = "dbo.T\r\nDROP TABLE dbo.X;\u2028DROP TABLE dbo.Y;";
        var sql = DdlScripter.FormatIndexes(name, new[] { Index("IX_T", "NONCLUSTERED", "A") });

        // The comment line holds the whole name on one line; the name in the statement is bracketed.
        var lines = sql.Split('\n');
        Assert.Equal("-- Indexes on dbo.T  DROP TABLE dbo.X; DROP TABLE dbo.Y;", lines[0].TrimEnd('\r'));
        Assert.StartsWith("-- 1 index", lines[1]);
    }

    [Fact]
    public void FormatIndexes_NoIndexes_NameWithLineBreak_StaysOneCommentLine()
    {
        var sql = DdlScripter.FormatIndexes("dbo.T\nDROP TABLE dbo.X", new List<IndexInfo>());

        Assert.Equal("-- No indexes found on dbo.T DROP TABLE dbo.X", sql);
    }

    [Fact]
    public void FormatIndexes_NameContainingBracket_IsEscapedNotPassedThrough()
    {
        // These scripts exist to be copy/pasted and executed, so a ']' in a catalog
        // name must not be able to close the identifier early and start new T-SQL.
        var sql = DdlScripter.FormatIndexes("dbo.T", new[] { Index("IX] ; DROP TABLE dbo.T --", "NONCLUSTERED", "A") });

        Assert.Contains("[IX]] ; DROP TABLE dbo.T --]", sql);
        Assert.DoesNotContain("[IX] ; DROP TABLE dbo.T --]", sql);
    }

    [Fact]
    public void FormatIndexes_NameLookingBracketed_IsStillEscaped()
    {
        // Catalog names are always raw, so a leading '[' is part of the name, not
        // pre-quoting — escaping it is what keeps a crafted name inert.
        var sql = DdlScripter.FormatIndexes("dbo.T", new[] { Index("[IX_T]", "NONCLUSTERED", "A") });

        Assert.Contains("[[IX_T]]]", sql);
    }

    [Fact]
    public void FormatColumns_NoColumns_ReturnsComment()
    {
        var sql = DdlScripter.FormatColumns("dbo.T", new List<ColumnInfo>(), new List<IndexInfo>());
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

        var sql = DdlScripter.FormatColumns("dbo.T", cols, new[] { pk });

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
        var sql = DdlScripter.FormatColumns("dbo.T]\r\nDROP TABLE x", cols, new List<IndexInfo>());
        Assert.Contains("CREATE TABLE [dbo].[T]]\r\nDROP TABLE x]", sql);

        var none = DdlScripter.FormatColumns("dbo.T\r\nDROP TABLE x", new List<ColumnInfo>(), new List<IndexInfo>());
        Assert.Equal("-- No columns found for dbo.T  DROP TABLE x", none);
    }

    [Fact]
    public void FormatColumns_ComputedColumn_EmitsAsExpression()
    {
        var cols = new[] { Column("Total", "int", computed: true, computedDef: "([A] + [B])") };
        var sql = DdlScripter.FormatColumns("dbo.T", cols, new List<IndexInfo>());

        Assert.Contains("[Total] AS ([A] + [B])", sql);
    }
}
