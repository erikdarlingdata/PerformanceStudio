using System.Collections.Generic;
using System.Linq;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What the index script keeps of an index (#936): compression per partition, its filegroup, its
/// options, a disabled state and a unique constraint. Whatever is left out is named in a comment.
/// </summary>
public class IndexScriptTests
{
    private static readonly TableName T = new(null, "dbo", "T");

    private static IndexInfo Index(
        string name = "ix", string type = "NONCLUSTERED", string keys = "[a]", string include = "",
        bool primary = false, bool unique = false, bool constraint = false, bool disabled = false,
        PartitionCompression[]? partitions = null, string? fileGroup = null, bool isDefault = false,
        string? tableSpace = null, string? scheme = null, string? column = null, bool ignoreDupKey = false,
        bool noRecompute = false, bool incremental = false, bool sequentialKey = false, int delay = 0,
        string order = "", bool extendedProperties = false, int? xmlType = null, string? xmlSecondary = null,
        string? xmlPrimary = null, string? tessellation = null, string? durability = null,
        string? filter = null) => new()
        {
            IndexName = name, IndexType = type, IsUnique = unique || primary || constraint,
            IsPrimaryKey = primary, IsUniqueConstraint = constraint, IsDisabled = disabled,
            KeyColumns = keys, IncludeColumns = include, FilterDefinition = filter, RowCount = 1, SizeMB = 0,
            Partitions = partitions ?? [], FileGroup = fileGroup, IsDefaultFileGroup = isDefault,
            TableDataSpace = tableSpace, PartitionScheme = scheme, PartitionColumn = column,
            IgnoreDupKey = ignoreDupKey, NoRecompute = noRecompute, IsIncremental = incremental,
            OptimizeForSequentialKey = sequentialKey, CompressionDelay = delay, OrderColumns = order,
            HasExtendedProperties = extendedProperties, XmlIndexType = xmlType,
            XmlSecondaryType = xmlSecondary, XmlPrimaryIndexName = xmlPrimary,
            SpatialTessellation = tessellation, MemoryOptimizedDurability = durability
        };

    private static string Script(params IndexInfo[] indexes) =>
        DdlScripter.FormatIndexes(T, indexes).ReplaceLineEndings("\n");

    /// <summary>The script without its comment lines and line breaks.</summary>
    private static string Statements(params IndexInfo[] indexes) => string.Join(" ",
        Script(indexes).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("--")));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachPartitionKeepsItsCompression(bool constraint)
    {
        var script = Statements(Index(constraint: constraint,
            partitions: [new(1, "PAGE"), new(2, "ROW"), new(3, "ROW"), new(4, "NONE", true)]));

        Assert.Contains("WITH (DATA_COMPRESSION = PAGE ON PARTITIONS (1), " +
            "DATA_COMPRESSION = ROW ON PARTITIONS (2 TO 3), XML_COMPRESSION = ON ON PARTITIONS (4))", script);
    }

    [Theory]
    [InlineData("CLUSTERED COLUMNSTORE")]
    [InlineData("NONCLUSTERED COLUMNSTORE")]
    public void AColumnstoreIndexKeepsTheCompressionOfEachPartition(string type)
    {
        var script = Statements(Index(type: type, keys: "", include: "[a]",
            partitions: [new(1, "COLUMNSTORE_ARCHIVE"), new(2, "COLUMNSTORE")]));

        Assert.Contains("WITH (DATA_COMPRESSION = COLUMNSTORE_ARCHIVE ON PARTITIONS (1))", script);
    }

    public static TheoryData<string, string, bool, string, string> Places => new()
    {
        // type, the index's filegroup, whether it is the default one, the table's place, the ON clause
        { "NONCLUSTERED", "PRIMARY", true, "PRIMARY", "" },
        { "NONCLUSTERED", "fg]2", false, "PRIMARY", "ON [fg]]2]" },
        { "NONCLUSTERED", "fg2", false, "fg2", "" },
        { "NONCLUSTERED", "PRIMARY", true, "fg2", "ON [PRIMARY]" },
        { "NONCLUSTERED", "PRIMARY", true, "ps", "ON [PRIMARY]" },
        { "CLUSTERED", "PRIMARY", true, "PRIMARY", "" },
        { "CLUSTERED", "fg2", false, "fg2", "ON [fg2]" },
        { "NONCLUSTERED COLUMNSTORE", "fg2", false, "PRIMARY", "ON [fg2]" },
        { "CLUSTERED COLUMNSTORE", "fg2", false, "fg2", "ON [fg2]" },
        { "SPATIAL", "fg2", false, "PRIMARY", "ON [fg2]" }
    };

    [Theory]
    [MemberData(nameof(Places))]
    public void AnIndexNamesAPlaceItWouldNotGetByItself(
        string type, string fileGroup, bool isDefault, string tableSpace, string expected)
    {
        var script = Statements(Index(type: type, fileGroup: fileGroup, isDefault: isDefault,
            tableSpace: tableSpace, include: type.EndsWith("COLUMNSTORE") ? "[a]" : "",
            tessellation: type == "SPATIAL" ? "GEOMETRY_AUTO_GRID" : null));

        if (expected.Length == 0)
            Assert.DoesNotContain("ON [", script.Replace("ON [dbo].[T]", ""));
        else
            Assert.EndsWith(" " + expected + ";", script);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AConstraintNamesItsFileGroup(bool primary, bool constraint)
    {
        var script = Statements(Index(primary: primary, constraint: constraint, fileGroup: "fg2", tableSpace: "PRIMARY"));

        Assert.EndsWith("([a]) ON [fg2];", script);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void EachOptionThatIsNotTheDefaultIsWritten(bool primary, bool constraint)
    {
        var script = Statements(Index(primary: primary, constraint: constraint, unique: true,
            ignoreDupKey: true, noRecompute: true, incremental: true, sequentialKey: true));

        Assert.Contains("WITH (IGNORE_DUP_KEY = ON, STATISTICS_NORECOMPUTE = ON, " +
            "STATISTICS_INCREMENTAL = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)", script);
    }

    [Fact]
    public void AnXmlIndexKeepsItsXmlCompressionAndNoDataCompression()
    {
        var script = Statements(Index(type: "XML", keys: "[x]", xmlType: 0, partitions: [new(1, "PAGE", true)]));

        Assert.EndsWith("([x]) WITH (XML_COMPRESSION = ON);", script);
    }

    [Fact]
    public void AnIndexWithEveryDefaultHasNoWithClause()
    {
        Assert.DoesNotContain("WITH", Statements(Index(partitions: [new(1, "NONE")]),
            Index("cs", "NONCLUSTERED COLUMNSTORE", "", "[a]", partitions: [new(1, "COLUMNSTORE")])));
    }

    [Theory]
    [InlineData("CLUSTERED COLUMNSTORE",
        "CREATE CLUSTERED COLUMNSTORE INDEX [ix] ON [dbo].[T] ORDER ([b], [a]) WITH (COMPRESSION_DELAY = 30);")]
    [InlineData("NONCLUSTERED COLUMNSTORE",
        "CREATE NONCLUSTERED COLUMNSTORE INDEX [ix] ON [dbo].[T] ([a], [b]) ORDER ([b], [a]) WHERE ([a]>(0)) " +
        "WITH (COMPRESSION_DELAY = 30);")]
    public void AColumnstoreIndexKeepsItsOrderAndDelay(string type, string expected)
    {
        var script = Statements(Index(type: type, keys: "", include: "[a], [b]", order: "[b], [a]", delay: 30,
            filter: type.StartsWith("NON") ? "([a]>(0))" : null));

        Assert.Equal(expected, script);
    }

    [Fact]
    public void AMemoryOptimizedColumnstoreIndexKeepsItsDelay()
    {
        var script = Statements(Index(type: "CLUSTERED COLUMNSTORE", keys: "", delay: 30, durability: "SCHEMA_AND_DATA"));

        Assert.Equal("ALTER TABLE [dbo].[T] ADD INDEX [ix] CLUSTERED COLUMNSTORE WITH (COMPRESSION_DELAY = 30);", script);
    }

    [Theory]
    [InlineData("NONCLUSTERED", "UNIQUE NONCLUSTERED")]
    [InlineData("CLUSTERED", "UNIQUE CLUSTERED")]
    public void AUniqueConstraintIsWrittenAsOne(string type, string kind)
    {
        var script = Statements(Index("uq", type, constraint: true));

        Assert.Equal($"ALTER TABLE [dbo].[T] ADD CONSTRAINT [uq] {kind} ([a]);", script);
    }

    [Fact]
    public void ADisabledIndexIsCreatedAndThenDisabled()
    {
        var script = Script(Index("a]b", disabled: true), Index("on"));

        Assert.Contains("-- ** DISABLED **", script);
        Assert.Contains("([a]);\nALTER INDEX [a]]b] ON [dbo].[T] DISABLE;", script);
        Assert.Equal(1, script.Split("DISABLE;").Length - 1);
    }

    /// <summary>A disabled clustered index stops every later statement on its table.</summary>
    [Theory]
    [InlineData(true, "CLUSTERED")]
    [InlineData(false, "CLUSTERED")]
    [InlineData(false, "CLUSTERED COLUMNSTORE")]
    public void ADisabledClusteredIndexIsDisabledLast(bool primary, string type)
    {
        var script = Script(
            Index("cx", type, primary: primary, disabled: true),
            Index("ix", disabled: true),
            Index("other"));

        Assert.EndsWith("ALTER INDEX [cx] ON [dbo].[T] DISABLE;", script);
        Assert.True(script.IndexOf("ALTER INDEX [ix]") < script.IndexOf("INDEX [other]"));
    }

    [Fact]
    public void ADisabledPrimaryXmlIndexIsDisabledAfterItsSecondaryIsMade()
    {
        var script = Script(
            Index("px", "XML", "[x]", xmlType: 0, disabled: true),
            Index("sx", "XML", "[x]", xmlType: 1, xmlSecondary: "PATH", xmlPrimary: "px", disabled: true));

        Assert.True(script.IndexOf("CREATE XML INDEX [sx]") < script.IndexOf("ALTER INDEX [px]"));
        Assert.Contains("ALTER INDEX [sx] ON [dbo].[T] DISABLE;", script);
    }

    [Fact]
    public void ADisabledIndexThatIsNotCreatedIsNotDisabled()
    {
        var script = Script(Index("vx", "VECTOR", disabled: true));

        Assert.DoesNotContain("ALTER INDEX", script);
    }

    [Fact]
    public void WhatIsNotScriptedIsNamed()
    {
        var script = Script(Index("a\nDROP TABLE x", extendedProperties: true));

        Assert.Contains("-- Not scripted: extended properties of a DROP TABLE x\n", script);
    }

    /// <summary>
    /// A statement with no compression option must not be read as "not compressed" when the
    /// catalog gave no row to say so.
    /// </summary>
    [Theory]
    [InlineData("NONCLUSTERED", null, true, "the catalog keeps none for this disabled index")]
    [InlineData("XML", 1, true, "the catalog keeps none for this disabled index")]
    [InlineData("XML", 0, false, "it could not be read")]
    [InlineData("SPATIAL", null, false, "it could not be read")]
    [InlineData("XML", 0, true, "it could not be read")]
    [InlineData("SPATIAL", null, true, "it could not be read")]
    [InlineData("CLUSTERED", null, true, "it could not be read")]
    [InlineData("NONCLUSTERED COLUMNSTORE", null, true, "the catalog keeps none for this disabled index")]
    public void CompressionThatWasNotReadIsNamed(string type, int? xmlType, bool disabled, string why)
    {
        var script = Script(Index(type: type, xmlType: xmlType, disabled: disabled,
            xmlSecondary: "PATH", xmlPrimary: "px", tessellation: "GEOMETRY_GRID"));

        Assert.Contains($"-- Not scripted: the compression of ix, because {why}\nCREATE ", script);
    }

    [Theory]
    [InlineData("NONCLUSTERED", false)]
    [InlineData("XML", true)]
    [InlineData("SPATIAL", true)]
    public void CompressionThatWasReadOrCannotBeSetGetsNoComment(string type, bool read)
    {
        var script = Script(Index(type: type, xmlType: 0, tessellation: "GEOMETRY_GRID",
            partitions: read ? [new(1, "NONE", false)] : null));

        Assert.DoesNotContain("the compression of", script);
    }

    /// <summary>
    /// A spatial index takes its partitioning from the table. SQL Server lists no partitioning
    /// column for it, and a list with one would still not make an ON clause it accepts.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("id")]
    public void ASpatialIndexOnAPartitionedTableGetsNoOnClause(string? column)
    {
        var statements = Statements(Index(type: "SPATIAL", keys: "[g]", tessellation: "GEOMETRY_GRID",
            scheme: "ps", column: column));

        Assert.StartsWith("CREATE SPATIAL INDEX [ix]", statements);
        Assert.DoesNotContain(" ON [ps]", statements);
    }

    [Fact]
    public void ASpatialIndexWhoseCompressionDiffersByPartitionSetsItByARebuild()
    {
        var statements = Statements(Index(type: "SPATIAL", keys: "[g]", tessellation: "GEOMETRY_GRID", scheme: "ps",
            partitions: [new(1, "PAGE"), new(2, "ROW"), new(3, "NONE")]));

        Assert.Equal("CREATE SPATIAL INDEX [ix] ON [dbo].[T] ([g]) USING GEOMETRY_GRID; " +
            "ALTER INDEX [ix] ON [dbo].[T] REBUILD PARTITION = ALL " +
            "WITH (DATA_COMPRESSION = PAGE ON PARTITIONS (1), DATA_COMPRESSION = ROW ON PARTITIONS (2));", statements);
    }

    [Fact]
    public void ASpatialIndexWithOneCompressionNamesItInItsCreate()
    {
        var statements = Statements(Index(type: "SPATIAL", keys: "[g]", tessellation: "GEOMETRY_GRID", scheme: "ps",
            partitions: [new(1, "PAGE"), new(2, "PAGE")]));

        Assert.EndsWith("USING GEOMETRY_GRID WITH (DATA_COMPRESSION = PAGE);", statements);
    }

    [Fact]
    public void AGraphTablesOwnIndexIsNamedAndNotCreated()
    {
        var script = Script(Index("GRAPH_UNIQUE_INDEX_0A1B", keys: "[graph_id_0A1B]", unique: true));

        Assert.Contains("-- GRAPH_UNIQUE_INDEX_0A1B is made by the graph table itself", script);
        Assert.DoesNotContain("CREATE", script);
    }
}
