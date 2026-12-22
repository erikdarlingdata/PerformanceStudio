using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Services;
using TableDefinition = PlanViewer.Core.Services.TableDefinition;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What a login that cannot see part of a table is told, the SQL Server 2016 floor, the catalog
/// queries as T-SQL, and the column types and table clauses of the CREATE TABLE script (#936).
/// </summary>
public class SchemaDefinitionReviewTests
{
    private static readonly TableName T = new(null, "dbo", "t");

    private static readonly string[] Features =
        ["graph", "retention", "ledger", "dropped_ledger", "vector", "vector_base", "edge_constraints", "xml_compression", "sequential_key", "store_order"];

    private static Dictionary<string, object?> Found(
        string type, string typeDesc = "USER_TABLE", bool before2016 = false, string? definition = null)
    {
        var row = new Dictionary<string, object?>
        {
            ["database_name"] = "db",
            ["object_type"] = type,
            ["type_desc"] = typeDesc,
            ["object_name"] = "t",
            ["schema_name"] = "dbo",
            ["definition"] = definition,
            ["can_view_definition"] = true,
            ["has_temporal"] = before2016 ? null : 1
        };
        foreach (var feature in Features)
            row["has_" + feature] = before2016 ? null : 1;
        return row;
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows(params Dictionary<string, object?>[] rows) => rows;

    private static Dictionary<string, object?> Column(string name, string type = "int") => new()
    {
        ["column_name"] = name,
        ["type_name"] = type,
        ["is_nullable"] = true,
        ["is_ansi_padded"] = true
    };

    /// <summary>The script of a table from its ten result sets, all empty but those given.</summary>
    private static async Task<string> TableScriptAsync(params (int Set, Dictionary<string, object?>[] Rows)[] given)
    {
        var sets = Enumerable.Range(0, 10).Select(_ => Rows()).ToArray();
        sets[2] = Rows(Column("id"));
        foreach (var (set, rows) in given)
            sets[set] = Rows(rows);

        return (await new FakeCatalog(Found("U"), sets).ScriptAsync(T)).ReplaceLineEndings("\n");
    }

    private static Dictionary<string, object?> KeyColumn(string key, string? schema, string? table, string? column) => new()
    {
        ["constraint_name"] = key,
        ["column_name"] = "id",
        ["referenced_schema"] = schema,
        ["referenced_table"] = table,
        ["referenced_column"] = column
    };

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("dbo", "p", null)]
    public async Task AForeignKeyToWhatTheLoginCannotReadIsNamed(string? schema, string? table, string? column)
    {
        var script = await TableScriptAsync((7, [
            KeyColumn("fk_hidden", schema, table, column),
            KeyColumn("fk_seen", "dbo", "q", "qid")]));

        Assert.Contains("-- Not scripted: foreign key fk_hidden, whose referenced table or columns could not be read by this login\n", script);
        Assert.Contains("REFERENCES [dbo].[q] ([qid])", script);
        Assert.Single(script.Split("FOREIGN KEY").Skip(1));
    }

    [Fact]
    public async Task AnXmlSchemaCollectionTheLoginCannotReadIsNamed()
    {
        var column = Column("doc", "xml");
        column["xml_collection_id"] = 65536;

        var script = await TableScriptAsync((2, [column]));

        Assert.Contains("-- Not scripted: the XML schema collection of column doc, which is written as plain xml: it could not be read by this login\n", script);
        Assert.Contains("    [doc] xml NULL\n", script);
    }

    [Fact]
    public async Task AnAliasTypeTheLoginCannotReadIsNamed()
    {
        var column = Column("code", "nvarchar");
        column["max_length"] = 40;
        column["type_is_hidden"] = 1;

        var script = await TableScriptAsync((2, [column]));

        Assert.Contains("-- Not scripted: the type of column code, which is written as nvarchar(20): it could not be read by this login\n", script);
        Assert.Contains("    [code] nvarchar(20) NULL\n", script);
    }

    /* A CLR type has no base type name to fall back to. */
    [Fact]
    public async Task AColumnWhoseTypeHasNoNameIsLeftOutAndNamed()
    {
        var column = Column("shape", "");
        column["type_is_hidden"] = 1;

        var script = await TableScriptAsync((2, [Column("id"), column]));

        Assert.Contains("-- Not scripted: column shape, whose type could not be read by this login\n", script);
        Assert.DoesNotContain("[shape]", script);
    }

    [Theory]
    [InlineData(null, "-- Not scripted: the link to its current table: this is a history table, and the current table could not be read by this login\n")]
    [InlineData("c", "-- This table is the history table of dbo.c\n")]
    public async Task AHistoryTableSaysWhoseItIsOrThatItCannotTell(string? current, string expected)
    {
        var script = await TableScriptAsync((0, [new Dictionary<string, object?>
        {
            ["temporal_type"] = 1,
            ["history_of_schema"] = current == null ? null : "dbo",
            ["history_of_table"] = current,
            ["uses_ansi_nulls"] = true
        }]));

        Assert.StartsWith(expected, script);
    }

    [Fact]
    public async Task AnEdgeConstraintOnATableTheLoginCannotReadIsNamed()
    {
        static Dictionary<string, object?> Clause(string? to) => new()
        {
            ["constraint_name"] = "ec",
            ["from_schema"] = "dbo",
            ["from_table"] = "a",
            ["to_schema"] = to == null ? null : "dbo",
            ["to_table"] = to
        };

        var script = await TableScriptAsync((8, [Clause("b"), Clause(null)]));

        Assert.Contains("-- Not scripted: edge constraint ec, whose connected tables could not be read by this login\n", script);
        Assert.DoesNotContain("CONNECTION", script);
    }

    [Fact]
    public async Task ATableBelow2016IsNotReadAndSaysWhy()
    {
        var catalog = new FakeCatalog(Found("U", before2016: true));

        var script = await catalog.ScriptAsync(T);

        Assert.Equal("-- Show Table Definition needs SQL Server 2016 or later, so dbo.t is not scripted.", script);
        Assert.Single(catalog.Batches);
    }

    private static FakeCatalog View(bool before2016) => new(
        Found("V", "VIEW", before2016, "CREATE VIEW dbo.t AS SELECT x = 1;"),
        Rows(new Dictionary<string, object?> { ["index_count"] = 0L }),
        Rows());

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AViewAsksForSecurityPoliciesOnlyWhereTheyExist(bool before2016, bool asked)
    {
        var catalog = View(before2016);

        var script = await catalog.ScriptAsync(T);

        Assert.Equal("CREATE VIEW dbo.t AS SELECT x = 1;", script);
        Assert.Equal(asked, catalog.Batches[1].Contains("sys.security_policies"));
    }

    [Theory]
    [InlineData("IT", "INTERNAL_TABLE", "an internal table")]
    [InlineData("UQ", "UNIQUE_CONSTRAINT", "a unique constraint")]
    [InlineData("SO", "SEQUENCE_OBJECT", "a sequence object")]
    public async Task AnObjectWithNoScriptGetsTheRightArticle(string type, string typeDesc, string expected)
    {
        var script = await new FakeCatalog(Found(type, typeDesc)).ScriptAsync(T);

        Assert.Equal($"-- dbo.t is {expected}. This script does not create it.", script);
    }

    [Theory]
    [InlineData("#work", "-- #work is a temp table. Temp tables cannot be looked up: only the session that made one can see it.")]
    [InlineData("##work", "-- ##work is a global temp table. This script does not read those.")]
    public async Task ATempTableSaysWhichKindItIs(string name, string expected)
    {
        var catalog = new FakeCatalog(Found("U"));

        Assert.Equal(expected, await catalog.ScriptAsync(new TableName(null, null, name)));
        Assert.Empty(catalog.Batches);
    }

    /* The fake catalog answers any text, so the queries themselves are parsed here. */
    private static void AssertParses(string batch)
    {
        using var reader = new StringReader(batch);
        new TSql130Parser(initialQuotedIdentifiers: true).Parse(reader, out var errors);

        Assert.Empty(errors.Select(e => $"line {e.Line}: {e.Message}"));
        Assert.DoesNotContain("{", batch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryTableQueryIsTSql(bool has)
    {
        var queries = SchemaQueryService.TableQueries(Features.ToDictionary(f => "has_" + f, _ => has));

        Assert.Equal(10, queries.Count);
        foreach (var query in queries)
            AssertParses(query);
        AssertParses(string.Join("\n", queries));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheObjectAndViewBatchesAreTSql(bool before2016)
    {
        var catalog = View(before2016);

        await catalog.ScriptAsync(T);

        Assert.Equal(2, catalog.Batches.Count);
        AssertParses(catalog.Batches[0]);
        AssertParses(catalog.Batches[1]);
    }

    private static string Script(TableDefinition definition) =>
        DdlScripter.FormatTable(T, definition).ReplaceLineEndings("\n");

    [Theory]
    [InlineData("nvarchar", 40, 0, 0, "nvarchar(20)")]
    [InlineData("nchar", 20, 0, 0, "nchar(10)")]
    [InlineData("nvarchar", -1, 0, 0, "nvarchar(max)")]
    [InlineData("varchar", 40, 0, 0, "varchar(40)")]
    [InlineData("varchar", -1, 0, 0, "varchar(max)")]
    [InlineData("char", 10, 0, 0, "char(10)")]
    [InlineData("binary", 16, 0, 0, "binary(16)")]
    [InlineData("varbinary", 50, 0, 0, "varbinary(50)")]
    [InlineData("varbinary", -1, 0, 0, "varbinary(max)")]
    [InlineData("decimal", 9, 19, 4, "decimal(19,4)")]
    [InlineData("numeric", 17, 38, 0, "numeric(38,0)")]
    [InlineData("time", 3, 8, 0, "time(0)")]
    [InlineData("datetime2", 8, 27, 7, "datetime2(7)")]
    [InlineData("datetimeoffset", 9, 30, 2, "datetimeoffset(2)")]
    [InlineData("int", 4, 10, 0, "int")]
    public void AColumnTypeKeepsItsSize(string type, int maxLength, int precision, int scale, string expected)
    {
        var script = Script(new TableDefinition
        {
            Columns = [new TableColumn { Name = "c", TypeName = type, MaxLength = maxLength, Precision = precision, Scale = scale, IsNullable = true }]
        });

        Assert.Contains($"    [c] {expected} NULL\n", script);
    }

    /* An alias type is named, with its schema, and takes neither the size nor the collation. */
    [Fact]
    public void AnAliasTypeIsWrittenByName()
    {
        var script = Script(new TableDefinition
        {
            DatabaseCollation = "SQL_Latin1_General_CP1_CI_AS",
            Columns = [new TableColumn { Name = "c", TypeName = "code]type", TypeSchema = "app", IsUserType = true, MaxLength = 40, Collation = "Latin1_General_BIN2" }]
        });

        Assert.Contains("    [c] [app].[code]]type] NOT NULL\n", script);
    }

    private static TableIndex Hash(string name, int id, int? buckets, bool primary) => new()
    {
        IndexId = id,
        Name = name,
        Type = 7,
        IsUnique = primary,
        IsPrimaryKey = primary,
        BucketCount = buckets,
        Columns = [new IndexColumn("id", 1)]
    };

    private static TableDefinition InMemory(params TableIndex[] indexes) => new()
    {
        MemoryOptimizedDurability = "SCHEMA_AND_DATA",
        Columns = [new TableColumn { Name = "id", TypeName = "int" }],
        Indexes = indexes
    };

    [Fact]
    public void AMemoryOptimizedTableDeclaresItsHashKey()
    {
        var script = Script(InMemory(Hash("pk", 2, 1024, primary: true), Hash("hx", 3, 64, primary: false)));

        Assert.Contains("CONSTRAINT [pk] PRIMARY KEY NONCLUSTERED HASH ([id]) WITH (BUCKET_COUNT = 1024)\n)", script);
        Assert.Contains("WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_AND_DATA);", script);
        Assert.Contains("-- Not scripted: 1 nonclustered index: see Show Indexes", script);
    }

    [Fact]
    public void AMemoryOptimizedTableWithNoPrimaryKeyDeclaresItsIndexes()
    {
        var range = new TableIndex { IndexId = 3, Name = "ix", Type = 2, Columns = [new IndexColumn("id", 1, IsDescending: true)] };

        var script = Script(InMemory(Hash("hx", 2, 64, primary: false), range));

        Assert.Contains("    INDEX [hx] NONCLUSTERED HASH ([id]) WITH (BUCKET_COUNT = 64),\n    INDEX [ix] NONCLUSTERED ([id] DESC)\n)", script);
    }

    [Theory]
    [InlineData(true, "-- Not scripted: primary key hx, a hash index whose bucket count could not be read\n")]
    [InlineData(false, "-- Not scripted: hash index hx, whose bucket count could not be read\n")]
    public void AHashIndexWithNoBucketCountIsNotGuessed(bool primary, string expected)
    {
        var script = Script(InMemory(Hash("hx", 2, null, primary)));

        Assert.Contains(expected, script);
        Assert.DoesNotContain("BUCKET_COUNT", script);
    }

    [Theory]
    [InlineData(true, false, "[c] AS ([id]+(1)) PERSISTED NOT NULL")]
    [InlineData(true, true, "[c] AS ([id]+(1)) PERSISTED")]
    [InlineData(false, false, "[c] AS ([id]+(1))")]
    public void AComputedColumnKeepsWhetherItIsStored(bool persisted, bool nullable, string expected)
    {
        var script = Script(new TableDefinition
        {
            Columns = [new TableColumn { Name = "c", TypeName = "int", IsComputed = true, ComputedDefinition = "([id]+(1))", IsPersisted = persisted, IsNullable = nullable }]
        });

        Assert.Contains($"    {expected}\n", script);
    }

    [Theory]
    [InlineData("FG", false, "lob", ")\nON [space]\nTEXTIMAGE_ON [lob];")]
    [InlineData("FG", true, "lob", ")\nTEXTIMAGE_ON [lob];")]
    [InlineData("FG", false, null, ")\nON [space];")]
    [InlineData("FG", true, null, ");")]
    [InlineData("PS", false, "lob", ")\nON [space]([id]);")]
    public void ATableKeepsItsFilegroups(string spaceType, bool isDefault, string? lobFileGroup, string expected)
    {
        var script = Script(new TableDefinition
        {
            LobFileGroup = lobFileGroup,
            Columns = [new TableColumn { Name = "id", TypeName = "int" }],
            Indexes = [new TableIndex
            {
                IndexId = 0,
                Type = 0,
                DataSpace = "space",
                DataSpaceType = spaceType,
                IsDefaultDataSpace = isDefault,
                Columns = spaceType == "PS" ? [new IndexColumn("id", 0, PartitionOrdinal: 1)] : []
            }]
        });

        Assert.EndsWith(expected + "\n", script);
    }
}
