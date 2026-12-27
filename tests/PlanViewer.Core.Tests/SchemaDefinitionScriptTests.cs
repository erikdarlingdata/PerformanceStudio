using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>The table and object definition scripts (#936).</summary>
public class SchemaDefinitionScriptTests
{
    private static readonly TableName T = new(null, "dbo", "t");

    private static TableColumn Col(string name, string type = "int") =>
        new() { Name = name, TypeName = type, IsNullable = true };

    private static string Script(TableDefinition definition) =>
        DdlScripter.FormatTable(T, definition).ReplaceLineEndings("\n");

    private static TableIndex Heap(string? space = null, string? spaceType = null, string? partitionColumn = null,
        params PartitionCompression[] partitions) => new()
        {
            IndexId = 0,
            Type = 0,
            DataSpace = space,
            DataSpaceType = spaceType,
            Columns = partitionColumn == null ? [] : [new IndexColumn(partitionColumn, 0, PartitionOrdinal: 1)],
            Partitions = partitions
        };

    private static TableIndex Key(string name, bool primary = true, bool disabled = false, params IndexColumn[] columns) => new()
    {
        IndexId = primary ? 1 : 2,
        Name = name,
        Type = primary ? 1 : 2,
        IsUnique = true,
        IsPrimaryKey = primary,
        IsUniqueConstraint = !primary,
        IsDisabled = disabled,
        Columns = columns.Length > 0 ? columns : [new IndexColumn("id", 1)]
    };

    [Fact]
    public void UniqueCheckAndForeignKeyConstraintsAreScripted()
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("id")],
            Indexes = [Key("uq_t", primary: false)],
            Checks = [new CheckConstraint("ck_t", false, "([id]>(0))")],
            ForeignKeys = [new ForeignKey("fk_t", false, ["id"], new TableName(null, "dbo", "p"), ["pid"], "CASCADE", "SET_NULL")]
        });

        Assert.Contains("CONSTRAINT [uq_t]\n        UNIQUE NONCLUSTERED ([id])", script);
        Assert.Contains("CONSTRAINT [ck_t] CHECK ([id]>(0))", script);
        Assert.Contains("ADD CONSTRAINT [fk_t]\n    FOREIGN KEY ([id])\n    REFERENCES [dbo].[p] ([pid])\n    ON DELETE CASCADE\n    ON UPDATE SET NULL;", script);
    }

    [Theory]
    [InlineData(true, false, "-- Check constraint ck_t is disabled", true)]
    [InlineData(false, true, "-- Check constraint ck_t is not trusted", false)]
    public void ADisabledOrUntrustedCheckIsAddedUnchecked(bool disabled, bool notTrusted, string note, bool turnedOff)
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("id")],
            Checks = [new CheckConstraint("ck_t", false, "([id]>(0))", disabled, notTrusted)]
        });

        Assert.Contains(note, script);
        Assert.Contains("ALTER TABLE [dbo].[t] WITH NOCHECK\nADD CONSTRAINT [ck_t]", script);
        Assert.Equal(turnedOff, script.Contains("NOCHECK CONSTRAINT [ck_t]"));
    }

    [Fact]
    public void ADisabledKeyIsDisabledAfterEveryOtherStatement()
    {
        /* A disabled clustered index stops every ALTER TABLE ... ADD that follows it. */
        var script = Script(new TableDefinition
        {
            Columns = [Col("id")],
            Indexes = [Key("pk_t", disabled: true)],
            ForeignKeys = [new ForeignKey("fk_t", false, ["id"], T, ["id"], IsDisabled: true)]
        });

        Assert.EndsWith("ALTER INDEX [pk_t] ON [dbo].[t] DISABLE;\n", script);
    }

    /// <summary>The catalog keeps no partition row, so no compression, for a disabled nonclustered index.</summary>
    [Fact]
    public void ADisabledKeyWithNoPartitionRowSaysItsCompressionIsNotScripted()
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("id")],
            Indexes = [Key("uq_t", primary: false, disabled: true)]
        });

        Assert.Contains("-- Not scripted: the compression of uq_t, because the catalog keeps none for a disabled index", script);
    }

    [Fact]
    public void AForeignKeyToADisabledKeyIsNamedAndNotScripted()
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("id")],
            ForeignKeys = [new ForeignKey("fk_t", false, ["id"], new TableName(null, "dbo", "p"), ["id"], IsKeyDisabled: true)]
        });

        Assert.Contains("-- Not scripted: foreign key fk_t, which references a disabled index of dbo.p", script);
        Assert.DoesNotContain("FOREIGN KEY", script);
    }

    public static TheoryData<string, string> ColumnProperties => new()
    {
        { "sparse", "[c] int SPARSE NULL" },
        { "column set", "[c] xml COLUMN_SET FOR ALL_SPARSE_COLUMNS" },
        { "mask", "[c] varchar(10) MASKED WITH (FUNCTION = N'partial(1, \"a''b\", 1)') NULL" },
        { "mask with a run of quotes", "[c] varchar(10) MASKED WITH (FUNCTION = N'partial(1, \"a''''b\", 1)') NULL" },
        { "collation", "[c] varchar(10) COLLATE Latin1_General_BIN2 NULL" },
        { "rowguid", "[c] uniqueidentifier NULL ROWGUIDCOL" },
        { "typed xml", "[c] xml(DOCUMENT [dbo].[x]) NULL" },
        { "vector", "[c] vector(3) NULL" },
        { "identity", "[c] int IDENTITY(-10, -1) NOT FOR REPLICATION NULL" },
        { "named default", "[c] int NULL CONSTRAINT [df_c] DEFAULT ((7))" },
        { "system named default", "[c] int NULL DEFAULT ((7))" }
    };

    [Theory]
    [MemberData(nameof(ColumnProperties))]
    public void AColumnKeepsItsProperties(string property, string expected)
    {
        var column = property switch
        {
            "sparse" => new TableColumn { Name = "c", TypeName = "int", IsNullable = true, IsSparse = true },
            "column set" => new TableColumn { Name = "c", TypeName = "xml", IsColumnSet = true },
            // The catalog keeps the function's quotes doubled.
            "mask" => new TableColumn { Name = "c", TypeName = "varchar", MaxLength = 10, IsNullable = true, MaskingFunction = "partial(1, \"a''b\", 1)" },
            // Two quotes inside the function, which the catalog gives back as four.
            "mask with a run of quotes" => new TableColumn { Name = "c", TypeName = "varchar", MaxLength = 10, IsNullable = true, MaskingFunction = "partial(1, \"a''''b\", 1)" },
            "collation" => new TableColumn { Name = "c", TypeName = "varchar", MaxLength = 10, IsNullable = true, Collation = "Latin1_General_BIN2" },
            "rowguid" => new TableColumn { Name = "c", TypeName = "uniqueidentifier", IsNullable = true, IsRowGuid = true },
            "typed xml" => new TableColumn { Name = "c", TypeName = "xml", IsNullable = true, XmlCollectionName = "x", XmlCollectionSchema = "dbo", IsXmlDocument = true },
            "vector" => new TableColumn { Name = "c", TypeName = "vector", MaxLength = 20, IsNullable = true },
            "identity" => new TableColumn { Name = "c", TypeName = "int", IsNullable = true, IsIdentity = true, IdentitySeed = "-10", IdentityIncrement = "-1", IdentityNotForReplication = true },
            _ => new TableColumn
            {
                Name = "c",
                TypeName = "int",
                IsNullable = true,
                HasDefault = true,
                DefaultName = "df_c",
                DefaultDefinition = "((7))",
                DefaultIsSystemNamed = property == "system named default"
            }
        };

        var script = Script(new TableDefinition { DatabaseCollation = "SQL_Latin1_General_CP1_CI_AS", Columns = [column] });

        Assert.Contains("    " + expected + "\n", script);
    }

    /* What sys.masked_columns.masking_function held on SQL Server 2022 for a padding with a backslash
       before a line break, and the literal that gave the same bytes back when it was run there. Written
       as the catalog holds it, the first three came back as partial(1, "ab", 1) or "a<CR>b". */
    [Theory]
    [InlineData("partial(1, \"a\\\r\nb\", 1)", "partial(1, \"a\\\\\r\n\r\nb\", 1)")]
    [InlineData("partial(1, \"a\\\nb\", 1)", "partial(1, \"a\\\\\n\nb\", 1)")]
    [InlineData("partial(1, \"a\\\rb\", 1)", "partial(1, \"a\\\\\r\n\rb\", 1)")]
    [InlineData("partial(1, \"c''d\\\r\ne\", 1)", "partial(1, \"c''d\\\\\r\n\r\ne\", 1)")]
    public void AMaskWithABackslashBeforeALineBreakIsScriptedToReadBackTheSame(string catalog, string literal)
    {
        var column = new TableColumn { Name = "c", TypeName = "varchar", MaxLength = 100, IsNullable = true, MaskingFunction = catalog };

        /* Not Script(): that rewrites every line break, the ones inside the literal too. */
        var script = DdlScripter.FormatTable(T, new TableDefinition { Columns = [column] });

        Assert.Contains("[c] varchar(100) MASKED WITH (FUNCTION = N'" + literal + "') NULL", script);
    }

    [Fact]
    public void APartitionedHeapKeepsItsSchemeAndCompression()
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("id")],
            Indexes = [Heap("ps", "PS", "id", new(1, "PAGE"), new(2, "ROW"), new(3, "ROW"))]
        });

        Assert.Contains("ON [ps]([id])\nWITH (DATA_COMPRESSION = PAGE ON PARTITIONS (1), DATA_COMPRESSION = ROW ON PARTITIONS (2 TO 3));", script);
    }

    [Theory]
    [InlineData(0, "    INDEX [cci] CLUSTERED COLUMNSTORE\n")]
    [InlineData(1, "-- Not scripted: clustered columnstore index cci: see Show Indexes")]
    public void AClusteredColumnstoreIsScriptedOrNamed(int orderOrdinal, string expected)
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("id")],
            Indexes = [new TableIndex { IndexId = 1, Type = 5, Name = "cci", Columns = [new IndexColumn("id", 0, StoreOrderOrdinal: orderOrdinal)] }]
        });

        Assert.Contains(expected, script);
    }

    [Theory]
    [InlineData(true, "WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = [dbo].[h], HISTORY_RETENTION_PERIOD = 6 MONTHS));")]
    [InlineData(false, "-- Not scripted: system versioning: the history table could not be read")]
    public void ATemporalTableKeepsItsPeriodAndVersioning(bool historyRead, string expected)
    {
        var script = Script(new TableDefinition
        {
            TemporalType = 2,
            HistoryTable = historyRead ? new TableName(null, "dbo", "h") : null,
            RetentionPeriod = 6,
            RetentionUnit = "MONTH",
            Period = ("a", "b"),
            Columns = [new TableColumn { Name = "a", TypeName = "datetime2", Scale = 7, GeneratedAlwaysType = 1, IsHidden = true }]
        });

        Assert.Contains("[a] datetime2(7) GENERATED ALWAYS AS ROW START HIDDEN NOT NULL", script);
        Assert.Contains("PERIOD FOR SYSTEM_TIME ([a], [b])", script);
        Assert.Contains(expected, script);
    }

    [Fact]
    public void AnEdgeTableUsesThePseudoColumnsAndItsConnection()
    {
        var script = Script(new TableDefinition
        {
            IsEdge = true,
            Columns = [Col("w"), new TableColumn { Name = "from_id_1", TypeName = "bigint", GraphType = 5 }],
            Indexes = [Key("uq_t", primary: false, columns: [new IndexColumn("from_obj_id_1", 1, GraphType: 4), new IndexColumn("from_id_1", 2, GraphType: 3), new IndexColumn("to_id_1", 3, GraphType: 7)])],
            EdgeConstraints = [new EdgeConstraint("ec", false, [(new TableName(null, "dbo", "a"), new TableName(null, "dbo", "b"))], "CASCADE")]
        });

        Assert.Contains("UNIQUE NONCLUSTERED ($from_id, $to_id)", script);
        Assert.Contains("CONSTRAINT [ec] CONNECTION ([dbo].[a] TO [dbo].[b]) ON DELETE CASCADE", script);
        Assert.Contains("\nAS EDGE;", script);
        Assert.DoesNotContain("from_id_1", script);
    }

    [Fact]
    public void ANameInACommentCannotEndIt()
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("a]\r\nDROP TABLE x")],
            NotScripted = ["trigger a]\r\nDROP TABLE x"]
        });

        Assert.StartsWith("-- Not scripted: trigger a]  DROP TABLE x\nCREATE TABLE", script);
        Assert.Contains("[a]]", script);
    }

    [Theory]
    [InlineData(false, false, "[c] AS ([a]+(1))")]
    [InlineData(true, false, "[c] AS ([a]+(1)) PERSISTED NOT NULL")]
    [InlineData(true, true, "[c] AS ([a]+(1)) PERSISTED")]
    public void AComputedColumnIsWrittenAsItsExpression(bool persisted, bool nullable, string expected)
    {
        var script = Script(new TableDefinition
        {
            Columns = [new TableColumn { Name = "c", TypeName = "int", IsComputed = true, ComputedDefinition = "([a]+(1))", IsPersisted = persisted, IsNullable = nullable }]
        });

        Assert.Contains("    " + expected + "\n", script);
    }

    [Fact]
    public void AClusteredPrimaryKeyFollowsTheColumns()
    {
        var script = Script(new TableDefinition { Columns = [Col("id")], Indexes = [Key("pk_t")] });

        Assert.Contains("    [id] int NULL,\n    CONSTRAINT [pk_t]\n        PRIMARY KEY CLUSTERED ([id])\n);", script);
    }

    [Fact]
    public void ATableNameCannotEndItsBrackets()
    {
        var script = DdlScripter.FormatTable(
            new TableName(null, "dbo", "T]\r\nDROP TABLE x"), new TableDefinition { Columns = [Col("id")] });

        Assert.StartsWith("CREATE TABLE [dbo].[T]]\r\nDROP TABLE x]", script);
    }

    private static TableIndex MemoryIndex(int id, string name, int type, int? buckets = null, bool primary = false) => new()
    {
        IndexId = id,
        Name = name,
        Type = type,
        IsUnique = primary,
        IsPrimaryKey = primary,
        BucketCount = buckets,
        Columns = [new IndexColumn("id", 1)]
    };

    [Theory]
    [InlineData("SCHEMA_AND_DATA", true, "    CONSTRAINT [pk] PRIMARY KEY NONCLUSTERED HASH ([id]) WITH (BUCKET_COUNT = 1024)\n)")]
    [InlineData("SCHEMA_ONLY", false, "    INDEX [hx] NONCLUSTERED HASH ([id]) WITH (BUCKET_COUNT = 64),\n    INDEX [ix] NONCLUSTERED ([id])\n)")]
    public void AMemoryOptimizedTableDeclaresWhatItCannotBeMadeWithout(string durability, bool hasPrimaryKey, string expected)
    {
        var script = Script(new TableDefinition
        {
            MemoryOptimizedDurability = durability,
            Columns = [Col("id")],
            Indexes = hasPrimaryKey
                ? [MemoryIndex(2, "pk", 7, 1024, primary: true)]
                : [MemoryIndex(2, "hx", 7, 64), MemoryIndex(3, "ix", 2)]
        });

        Assert.Contains(expected, script);
        Assert.Contains($"WITH (MEMORY_OPTIMIZED = ON, DURABILITY = {durability});", script);
    }

    [Theory]
    [InlineData(true, "-- Not scripted: primary key hx, a hash index whose bucket count could not be read")]
    [InlineData(false, "-- Not scripted: hash index hx, whose bucket count could not be read")]
    public void AHashIndexWithNoBucketCountIsNamedAndNotCreated(bool primaryKey, string expected)
    {
        var script = Script(new TableDefinition
        {
            MemoryOptimizedDurability = "SCHEMA_ONLY",
            Columns = [Col("id")],
            Indexes = [MemoryIndex(2, "hx", 7, primary: primaryKey)]
        });

        Assert.Contains(expected, script);
        Assert.DoesNotContain("BUCKET_COUNT", script);
    }

    private static Dictionary<string, object?> Found(string? type, string? definition = null, bool encrypted = false,
        bool newer = true, bool canView = true)
    {
        var row = new Dictionary<string, object?>
        {
            ["database_name"] = "db",
            ["object_type"] = type,
            ["type_desc"] = "SEQUENCE_OBJECT",
            ["object_name"] = "t",
            ["schema_name"] = "dbo",
            ["synonym_base"] = "[dbo].[other]",
            ["definition"] = definition,
            ["is_encrypted"] = encrypted,
            ["can_view_definition"] = canView,
            // SQL Server 2016, which even the older of the two servers here is.
            ["has_temporal"] = 1
        };
        foreach (var feature in new[] { "graph", "retention", "ledger", "vector", "vector_base", "edge_constraints", "xml_compression", "sequential_key", "store_order" })
            row["has_" + feature] = newer ? 1 : null;
        return row;
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows(params Dictionary<string, object?>[] rows) => rows;

    /// <summary>The ten result sets of a table with one column.</summary>
    private static IReadOnlyList<IReadOnlyDictionary<string, object?>>[] TableSets(
        Dictionary<string, object?> column, params Dictionary<string, object?>[] other)
    {
        var sets = Enumerable.Range(0, 10).Select(_ => Rows()).ToArray();
        sets[2] = Rows(column);
        sets[9] = Rows(other);
        return sets;
    }

    private static Dictionary<string, object?> CatalogColumn(string name, bool computed = false, int defaultId = 0) => new()
    {
        ["column_name"] = name,
        ["type_name"] = "int",
        ["is_nullable"] = true,
        ["is_ansi_padded"] = true,
        ["is_computed"] = computed,
        ["default_object_id"] = defaultId
    };

    [Theory]
    [InlineData(null, "-- dbo.t does not exist in database db, or this login cannot see it.")]
    [InlineData("SO", "-- dbo.t is a sequence object. This script does not create it.")]
    [InlineData("PC", "-- dbo.t is a CLR or extended object. It has no T-SQL definition.")]
    [InlineData("P", "-- The definition of dbo.t could not be read. The login may be missing VIEW DEFINITION.")]
    public async Task AnObjectWithNoScriptSaysWhatItIs(string? type, string expected)
    {
        Assert.Equal(expected, await new FakeCatalog(Found(type)).ScriptAsync(T));
    }

    /// <summary>The parts of a synonym's base name, as PARSENAME gives them.</summary>
    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> BaseName(
        string? database = null, string? server = null, string? name = "u") => Rows(new Dictionary<string, object?>
        {
            ["server_name"] = server,
            ["database_name"] = database,
            ["schema_name"] = name == null ? null : "dbo",
            ["object_name"] = name
        });

    private static Dictionary<string, object?> FoundBase(string type, string? definition = null)
    {
        var row = Found(type, definition);
        row["object_name"] = "u";
        return row;
    }

    private const string SynonymLine = "-- dbo.t is a synonym for [dbo].[other].";

    [Theory]
    [InlineData("U", null)]
    [InlineData("U", "other")]
    [InlineData("V", null)]
    [InlineData("P", "other")]
    [InlineData("FN", null)]
    public async Task ASynonymGetsItsBaseObjectsDefinitionUnderThatObjectsName(string type, string? database)
    {
        var definition = type switch
        {
            "U" => null,
            "V" => "CREATE VIEW dbo.u AS SELECT x = 1;",
            "P" => "CREATE PROCEDURE dbo.u AS SELECT 1;",
            _ => "CREATE FUNCTION dbo.u() RETURNS int AS BEGIN RETURN 1; END;"
        };
        // A view reads its indexes and other objects too, and here has none.
        var sets = type switch
        {
            "U" => TableSets(CatalogColumn("id")),
            "V" => [Rows(), Rows()],
            _ => []
        };
        var baseObject = new FakeCatalog(FoundBase(type, definition), sets);
        var synonym = new FakeCatalog(Found("SN"), BaseName(database)) { Base = baseObject };

        var script = (await synonym.ScriptAsync(T)).ReplaceLineEndings("\n");

        Assert.Equal((database, "[dbo].[u]"), synonym.Opened);
        Assert.StartsWith(SynonymLine + "\n\n", script);
        var expected = definition
            ?? (database == null ? "CREATE TABLE [dbo].[u]" : "CREATE TABLE [other].[dbo].[u]");
        Assert.Contains(expected, script);
        Assert.DoesNotContain("[dbo].[t]", script);
    }

    [Theory]
    [InlineData(null, "[sales].[dbo].[u]")]
    [InlineData("other", "[other].[dbo].[u]")]
    public async Task ASynonymInAnotherDatabaseGetsABaseObjectNamedWithItsDatabase(string? baseDatabase, string expected)
    {
        var baseObject = new FakeCatalog(FoundBase("U"), TableSets(CatalogColumn("id")));
        var synonym = new FakeCatalog(Found("SN"), BaseName(baseDatabase)) { Base = baseObject };

        var script = await synonym.ScriptAsync(T with { Database = "sales" });

        Assert.Equal((baseDatabase, "[dbo].[u]"), synonym.Opened);
        Assert.Contains("CREATE TABLE " + expected, script);
    }

    /// <summary>With no schema, the table would go to the default schema of whoever runs the script.</summary>
    [Theory]
    [InlineData(null, "CREATE TABLE [dbo].[t]")]
    [InlineData("sales", "CREATE TABLE [sales].[dbo].[t]")]
    public async Task ANameWithNoSchemaIsScriptedInTheSchemaItWasFoundIn(string? database, string expected)
    {
        var catalog = new FakeCatalog(Found("U"), TableSets(CatalogColumn("id")));

        var script = await catalog.ScriptAsync(new TableName(database, null, "t"));

        Assert.Contains(expected, script);
    }

    [Fact]
    public async Task ASynonymForAnObjectThatIsNotThereSaysSo()
    {
        var synonym = new FakeCatalog(Found("SN"), BaseName()) { Base = new FakeCatalog(Found(null)) };

        var script = await synonym.ScriptAsync(T);

        Assert.StartsWith(SynonymLine, script);
        Assert.EndsWith("-- dbo.u does not exist in database db, or this login cannot see it.", script);
    }

    /// <summary>One made before the synonym that it names, which SQL Server does not run.</summary>
    [Fact]
    public async Task ASynonymForASynonymNamesBothAndGoesNoFurther()
    {
        var baseObject = new FakeCatalog(FoundBase("SN"));
        var synonym = new FakeCatalog(Found("SN"), BaseName()) { Base = baseObject };

        var script = await synonym.ScriptAsync(T);

        Assert.EndsWith("-- dbo.u is a synonym for [dbo].[other].", script);
        Assert.Single(baseObject.Batches);
    }

    [Theory]
    [InlineData("database", "-- Its definition is in a database that could not be opened: Cannot open database. Login failed.")]
    [InlineData("server", "-- Its definition is on another server, which is not read.")]
    [InlineData("dropped", "-- The synonym was dropped while it was being read, so no definition is shown.")]
    [InlineData("unreadable", "-- Its base object's name could not be read, so no definition is shown.")]
    public async Task ASynonymWhoseBaseCannotBeReadSaysWhy(string why, string expected)
    {
        var rows = why switch
        {
            "database" => BaseName("other"),
            "server" => BaseName("other", "linked"),
            "dropped" => Rows(),
            _ => BaseName(name: null)
        };
        // With no Base, opening one fails as a database that the login cannot open does.
        var synonym = new FakeCatalog(Found("SN"), rows);

        var script = (await synonym.ScriptAsync(T)).ReplaceLineEndings("\n");

        Assert.Equal(SynonymLine + "\n" + expected, script);
        if (why != "database")
            Assert.Null(synonym.Opened);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ASynonymWhoseBaseFailsToReadKeepsItsLine(int failingBatch)
    {
        var baseObject = new FakeCatalog(FoundBase("U"), TableSets(CatalogColumn("id"))) { FailingBatch = failingBatch };
        var synonym = new FakeCatalog(Found("SN"), BaseName("other")) { Base = baseObject };

        var script = (await synonym.ScriptAsync(T)).ReplaceLineEndings("\n");

        Assert.Equal(SynonymLine + "\n-- Its definition is not shown, because the read failed: The server refused the query.", script);
    }

    [Fact]
    public async Task AnEncryptedModuleSaysSo()
    {
        var script = await new FakeCatalog(Found("P", encrypted: true)).ScriptAsync(T);

        Assert.Equal("-- dbo.t is encrypted. SQL Server does not give out its definition.", script);
    }

    [Fact]
    public async Task ATempTableIsNotLookedUp()
    {
        var catalog = new FakeCatalog(Found("U"));

        var script = await catalog.ScriptAsync(new TableName(null, null, "#work"));

        Assert.StartsWith("-- #work is a temp table.", script);
        Assert.Empty(catalog.Batches);
    }

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.old AS SELECT 1;", true)]
    [InlineData("/* create proc x */ CREATE OR ALTER PROC [dbo].[t] AS SELECT 1;", false)]
    public async Task ARenamedModuleSaysItsTextCreatesTheOldName(string definition, bool renamed)
    {
        var script = await new FakeCatalog(Found("P", definition)).ScriptAsync(T);

        Assert.Equal(renamed, script.StartsWith("-- The text below creates dbo.old, but the object is now dbo.t."));
        Assert.EndsWith(definition, script);
    }

    /// <summary>CREATE has to come first in its batch, so each SET ends its own.</summary>
    [Theory]
    [InlineData(true, false, "SET ANSI_NULLS ON;\nGO\nSET QUOTED_IDENTIFIER OFF;\nGO\n")]
    [InlineData(false, true, "SET ANSI_NULLS OFF;\nGO\nSET QUOTED_IDENTIFIER ON;\nGO\n")]
    public async Task AModuleIsScriptedWithTheSettingsStoredWithIt(bool ansiNulls, bool quotedIdentifier, string expected)
    {
        const string definition = "CREATE PROCEDURE dbo.old AS SELECT \"text\";";
        var found = Found("P", definition);
        found["uses_ansi_nulls"] = ansiNulls;
        found["uses_quoted_identifier"] = quotedIdentifier;

        var script = (await new FakeCatalog(found).ScriptAsync(T)).ReplaceLineEndings("\n");

        Assert.StartsWith("-- The text below creates dbo.old", script);
        Assert.EndsWith("\n" + expected + definition, script);

        // The session keeps a setting that the script turns off, and a comment above the SET lines says so.
        var comments = script[..script.IndexOf("SET ANSI_NULLS", StringComparison.Ordinal)];
        Assert.Equal(!ansiNulls, comments.Contains("ANSI_NULLS OFF"));
        Assert.Equal(!quotedIdentifier, comments.Contains("QUOTED_IDENTIFIER OFF"));
    }

    /// <summary>
    /// A stored definition does not name its database. The comment that does is in a batch before the
    /// CREATE, so SQL Server does not store it with the module.
    /// </summary>
    [Theory]
    [InlineData("other\ndb", 1)]
    [InlineData(null, 0)]
    public async Task AModuleOfANamedDatabaseSaysWhichOneAboveTheSetLines(string? database, int lines)
    {
        const string definition = "CREATE VIEW dbo.t WITH SCHEMABINDING AS SELECT x FROM dbo.u;";
        var found = Found("V", definition);
        found["uses_ansi_nulls"] = true;
        found["uses_quoted_identifier"] = true;
        var catalog = new FakeCatalog(found, Rows(), Rows());

        var script = (await catalog.ScriptAsync(T with { Database = database })).ReplaceLineEndings("\n");

        var comments = script[..script.IndexOf("SET ANSI_NULLS", StringComparison.Ordinal)];
        Assert.Equal(lines, comments.Split('\n').Count(l => l.StartsWith("--") && l.Contains("other db")));
        Assert.EndsWith("GO\n" + definition, script);
    }

    /* An alias type gets the default collation of its database, also after that default was changed,
       and COLLATE on such a column is error 452 (SQL Server 2016 and 2022). */
    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CS_AS", false, true)]
    [InlineData("SQL_Latin1_General_CP1_CS_AS", true, true)]
    [InlineData("Latin1_General_BIN2", false, false)]
    [InlineData("Latin1_General_BIN2", true, false)]
    [InlineData(null, false, false)]
    public void ATextColumnWithTheDefaultCollationGetsACommentThatNamesIt(string? collation, bool aliasType, bool named)
    {
        const string database = "SQL_Latin1_General_CP1_CS_AS";
        TableColumn Text(string name) => new()
        {
            Name = name, TypeName = "varchar", TypeSchema = "dbo", MaxLength = 10, IsUserType = aliasType, Collation = collation
        };

        var script = Script(new TableDefinition { DatabaseCollation = database, Columns = [Text("a"), Text("b")] });

        // One comment, however many columns there are.
        Assert.Equal(named ? 1 : 0, script.Split('\n').Count(l => l.StartsWith("--") && l.Contains(database)));
        Assert.DoesNotContain("COLLATE " + database, script);

        // An alias type cannot be written with the collation that this column has.
        var lost = aliasType && !named;
        Assert.Equal(lost ? 2 : 0, script.Split('\n').Count(l => l.StartsWith("-- Not scripted: ") && l.Contains("Latin1_General_BIN2")));
        Assert.Equal(!aliasType && collation == "Latin1_General_BIN2", script.Contains("] varchar(10) COLLATE Latin1_General_BIN2"));
    }

    /// <summary>
    /// UPPER([a]) has the collation of a, wherever it is made. So the line that says a column gets the
    /// default of its new database is not written for a computed column.
    /// </summary>
    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CS_AS", true)]
    [InlineData("Latin1_General_BIN2", false)]
    public void AComputedTextColumnGetsItsOwnCollationComment(string collation, bool named)
    {
        const string database = "SQL_Latin1_General_CP1_CS_AS";

        var script = Script(new TableDefinition
        {
            DatabaseCollation = database,
            Columns = [new() { Name = "u", TypeName = "varchar", MaxLength = 10, IsComputed = true, ComputedDefinition = "(upper([a]))", Collation = collation }]
        });

        Assert.Equal(named, script.Contains(database));
        Assert.Equal(named, script.Contains("-- A computed text column"));
        Assert.DoesNotContain("written without COLLATE", script);
        Assert.DoesNotContain("Not scripted", script);
    }

    /* Each script was run on SQL Server 2022, which gave back the same state in sys.edge_constraints. */
    [Theory]
    [InlineData(false, false, false, null)]
    [InlineData(false, true, false, "WITH NOCHECK\nADD CONSTRAINT [ec] CONNECTION ([dbo].[a] TO [dbo].[b]) ON DELETE CASCADE;")]
    [InlineData(true, true, false, "WITH NOCHECK\nADD CONSTRAINT [ec] CONNECTION ([dbo].[a] TO [dbo].[b]) ON DELETE CASCADE;")]
    [InlineData(false, true, true, "WITH NOCHECK\nADD CONNECTION ([dbo].[a] TO [dbo].[b]) ON DELETE CASCADE;")]
    [InlineData(true, true, true, "WITH NOCHECK\nADD CONSTRAINT [ec] CONNECTION ([dbo].[a] TO [dbo].[b]) ON DELETE CASCADE;")]
    public void AnEdgeConstraintKeepsItsState(bool disabled, bool notTrusted, bool systemNamed, string? added)
    {
        var script = Script(new TableDefinition
        {
            IsEdge = true,
            EdgeConstraints = [new EdgeConstraint("ec", systemNamed,
                [(new TableName(null, "dbo", "a"), new TableName(null, "dbo", "b"))], "CASCADE", disabled, notTrusted)]
        });

        var create = script[..script.IndexOf("AS EDGE;", StringComparison.Ordinal)];
        Assert.Equal(added == null, create.Contains("CONNECTION ("));
        if (added != null)
            Assert.Contains("ALTER TABLE [dbo].[t] " + added, script);
        Assert.Equal(disabled, script.Contains("ALTER TABLE [dbo].[t] NOCHECK CONSTRAINT [ec];"));
    }

    [Fact]
    public async Task AViewShowsItsOwnDefinitionAndNamesItsIndexesAndTriggers()
    {
        const string definition = "CREATE VIEW dbo.t AS SELECT x = 1;";
        var catalog = new FakeCatalog(Found("V", definition),
            Rows(new Dictionary<string, object?> { ["index_count"] = 2L }),
            Rows(new Dictionary<string, object?> { ["kind"] = "trigger", ["item"] = "tr" }));

        var script = (await catalog.ScriptAsync(T)).ReplaceLineEndings("\n");

        Assert.Equal("-- Not scripted: 2 indexes on this view: see Show Indexes\n-- Not scripted: trigger tr\n" + definition, script);
    }

    [Fact]
    public async Task ATableNamesItsTriggersStatisticsAndProperties()
    {
        static Dictionary<string, object?> Item(string kind, string item) => new() { ["kind"] = kind, ["item"] = item };

        var script = await new FakeCatalog(Found("U"), TableSets(CatalogColumn("id"),
            Item("trigger", "tr"), Item("user statistics", "s"), Item("extended property", "a"),
            Item("extended property", "b"), Item("permission", "SELECT"))).ScriptAsync(T);

        Assert.Contains("-- Not scripted: trigger tr", script);
        Assert.Contains("-- Not scripted: 1 user-created statistic", script);
        Assert.Contains("-- Not scripted: 2 extended properties", script);
        Assert.Contains("-- Not scripted: permissions granted or denied on it", script);
        Assert.Contains("CREATE TABLE [dbo].[t]", script);
    }

    [Fact]
    public async Task ALoginThatCannotSeeDefinitionsIsToldWhatIsMissing()
    {
        var sets = TableSets(CatalogColumn("d", defaultId: 5));
        sets[2] = Rows(CatalogColumn("d", defaultId: 5), CatalogColumn("c", computed: true));

        var script = await new FakeCatalog(Found("U", canView: false), sets).ScriptAsync(T);

        Assert.Contains("-- This login does not have VIEW DEFINITION on the table", script);
        Assert.Contains("-- Could not read the default of column d", script);
        Assert.Contains("-- Could not read the expression of computed column c", script);
    }

    [Fact]
    public async Task AnIncrementalKeyConstraintKeepsItsStatisticsOption()
    {
        var sets = TableSets(CatalogColumn("id"));
        sets[3] = Rows(new Dictionary<string, object?>
        {
            ["index_id"] = 1,
            ["index_name"] = "pk_t",
            ["index_type"] = 1,
            ["is_unique"] = true,
            ["is_primary_key"] = true,
            ["allow_row_locks"] = true,
            ["allow_page_locks"] = true,
            ["is_incremental"] = true
        });
        sets[4] = Rows(new Dictionary<string, object?> { ["index_id"] = 1, ["column_name"] = "id", ["key_ordinal"] = 1 });
        var catalog = new FakeCatalog(Found("U"), sets);

        var script = await catalog.ScriptAsync(T);

        Assert.Contains("WITH (STATISTICS_INCREMENTAL = ON)", script);
        Assert.Contains("is_incremental = st.is_incremental", catalog.Batches[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTableBatchReadsOnlyTheColumnsTheServerHas(bool newer)
    {
        var catalog = new FakeCatalog(Found("U", newer: newer), TableSets(CatalogColumn("id")));

        await catalog.ScriptAsync(T);

        foreach (var column in new[] { "c.graph_type", "i.optimize_for_sequential_key", "p.xml_compression", "c.vector_dimensions", "t.history_retention_period", "sys.edge_constraints" })
            Assert.Equal(newer, catalog.Batches[1].Contains(column));
        Assert.DoesNotContain("{", catalog.Batches[1]);
    }
}
