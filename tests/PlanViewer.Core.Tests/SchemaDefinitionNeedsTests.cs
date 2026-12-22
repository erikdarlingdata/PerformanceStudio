using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What the table script leaves out, what it could not read and what it needs to run (#949).
/// </summary>
public class SchemaDefinitionNeedsTests
{
    private static readonly TableName T = new(null, "dbo", "t");

    private static TableColumn Col(string name, string type = "int") =>
        new() { Name = name, TypeName = type, IsNullable = true };

    private static TableColumn Computed(string name, string definition) =>
        new() { Name = name, TypeName = "int", IsNullable = true, IsComputed = true, ComputedDefinition = definition };

    private static TableIndex Unique(string name, params string[] columns) => new()
    {
        IndexId = 2,
        Name = name,
        Type = 2,
        IsUnique = true,
        IsUniqueConstraint = true,
        Columns = columns.Select((c, i) => new IndexColumn(c, i + 1)).ToArray()
    };

    private static string Script(TableDefinition definition, TableName? name = null) =>
        DdlScripter.FormatTable(name ?? T, definition).ReplaceLineEndings("\n");

    public static TheoryData<string, string> LeftOutColumns => new()
    {
        { "ledger", "-- Not scripted: ledger column gone" },
        { "hidden type", "-- Not scripted: column gone, whose type could not be read by this login" }
    };

    [Theory]
    [MemberData(nameof(LeftOutColumns))]
    public void WhatNamesALeftOutColumnGoesWithIt(string kind, string line)
    {
        var gone = kind == "ledger"
            ? new TableColumn { Name = "gone", TypeName = "bigint", GeneratedAlwaysType = 7, IsHidden = true }
            : new TableColumn { Name = "gone", TypeName = "", IsTypeHidden = true };

        var script = Script(new TableDefinition
        {
            Columns = [Col("id"), gone, Computed("made", "([gone]+(1))"), Computed("made_again", "([made]+(1))")],
            Indexes = [Unique("uq_gone", "id", "gone"), Unique("uq_id", "id")],
            Checks =
            [
                new CheckConstraint("ck_gone", false, "([GONE]>(0))"),
                // Neither the text in quotes nor a property after a dot is the column.
                new CheckConstraint("ck_id", false, "([id]>(0) AND 'x [gone]'<>[id].[gone])")
            ],
            ForeignKeys = [new ForeignKey("fk_gone", false, ["gone"], new TableName(null, "dbo", "p"), ["pid"])]
        });

        Assert.Contains(line + ", and with it computed column made, computed column made_again, unique constraint uq_gone, check constraint ck_gone, foreign key fk_gone\n", script);
        Assert.Contains("CONSTRAINT [uq_id]", script);
        Assert.Contains("CONSTRAINT [ck_id]", script);
        Assert.DoesNotContain("[uq_gone]", script);
        Assert.DoesNotContain("[ck_gone]", script);
        Assert.DoesNotContain("FOREIGN KEY", script);
        Assert.DoesNotContain("[made", script);
        Assert.DoesNotContain("-- Needs:", script);
    }

    [Fact]
    public void ADroppedLedgerColumnIsNotWritten()
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("id"), new TableColumn { Name = "MSSQL_DroppedLedgerColumn_x", TypeName = "int", IsDroppedLedgerColumn = true }]
        });

        Assert.Contains("-- Not scripted: dropped ledger column MSSQL_DroppedLedgerColumn_x\n", script);
        Assert.DoesNotContain("[MSSQL_DroppedLedgerColumn_x]", script);
    }

    [Fact]
    public void AKeyToTheTableItselfThatNamesAnIndexIsNotWritten()
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("id"), Col("boss")],
            ForeignKeys = [new ForeignKey("fk_boss", false, ["boss"], T, ["id"], IsSelfReference: true, ReferencesAnIndex: true)]
        });

        Assert.Contains("-- Not scripted: foreign key fk_boss, which references a unique index that is not scripted", script);
        Assert.DoesNotContain("FOREIGN KEY", script);
    }

    [Fact]
    public void TheScriptNamesWhatItUsesAndDoesNotCreate()
    {
        var script = Script(new TableDefinition
        {
            Columns =
            [
                new TableColumn { Name = "a", TypeName = "n", TypeSchema = "app", IsUserType = true },
                new TableColumn { Name = "x", TypeName = "xml", XmlCollectionSchema = "app", XmlCollectionName = "docs" },
                new TableColumn { Name = "id", TypeName = "int", HasDefault = true, DefaultDefinition = "(NEXT VALUE FOR [app].[seq])" },
                Computed("c", "([app].[twice]([id]))")
            ],
            Indexes =
            [
                new TableIndex
                {
                    IndexId = 1, Name = "cx", Type = 1, DataSpace = "ps", DataSpaceType = "PS",
                    PartitionFunction = "pf", Columns = [new IndexColumn("id", 1, PartitionOrdinal: 1)]
                },
                new TableIndex
                {
                    IndexId = 2, Name = "uq", Type = 2, IsUnique = true, IsUniqueConstraint = true,
                    DataSpace = "fg_keys", DataSpaceType = "FG", IsDefaultDataSpace = false,
                    Columns = [new IndexColumn("id", 1)]
                }
            ],
            Checks = [new CheckConstraint("ck", false, "([app].[is_ok]([id])=(1) AND [dbo].[is_ok]([id])=(1))")],
            ForeignKeys =
            [
                new ForeignKey("fk_p", false, ["id"], new TableName(null, "app", "p"), ["id"]),
                new ForeignKey("fk_ix", false, ["id"], new TableName(null, "app", "q"), ["code"],
                    ReferencesAnIndex: true, ReferencedIndexName: "ux_code"),
                new ForeignKey("fk_self", false, ["id"], new TableName(null, "app", "t"), ["id"], IsSelfReference: true)
            ],
            LobFileGroup = "fg_large",
            TemporalType = 2,
            HistoryTable = new TableName(null, "past", "t_history")
        }, new TableName(null, "app", "t"));

        var needs = script.Split('\n').Where(l => l.StartsWith("-- Needs: ")).Select(l => l["-- Needs: ".Length..]).ToList();

        Assert.Equal(
        [
            "schema app",
            "type app.n",
            "XML schema collection app.docs",
            "sequence app.seq",
            "function app.twice",
            "filegroup fg_keys",
            "function app.is_ok",
            "function dbo.is_ok",
            "table app.p",
            "table app.q",
            "unique index [ux_code] on table app.q, which the script of that table does not create: see Show Indexes",
            "partition scheme ps and its partition function pf",
            "schema past",
            "the history table name past.t_history: versioning makes that table, and fails when it is already the history of another table"
        ], needs);
    }

    /// <summary>A left-out column named like a function's schema does not take what calls the function (#990).</summary>
    [Fact]
    public void ACallOfAFunctionIsNotAUseOfTheColumnNamedLikeItsSchema()
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("id"), new TableColumn { Name = "app", TypeName = "bigint", GeneratedAlwaysType = 5 }],
            Checks = [new CheckConstraint("ck", false, "([app].[is_ok]([id])=(1))")]
        });

        Assert.Contains("CONSTRAINT [ck] CHECK ([app].[is_ok]([id])=(1))", script);
        Assert.Contains("-- Needs: function app.is_ok\n", script);
        Assert.Contains("-- Not scripted: ledger column app\n", script);
    }

    /// <summary>A method of a column whose type could not be read still uses the column.</summary>
    [Fact]
    public void AMethodOfAColumnThatIsLeftOutGoesWithIt()
    {
        var script = Script(new TableDefinition
        {
            Columns = [Col("id"), new TableColumn { Name = "h", TypeName = "", IsTypeHidden = true }],
            Checks = [new CheckConstraint("ck", false, "([h].[GetLevel]()>(0))")]
        });

        Assert.DoesNotContain("CONSTRAINT [ck]", script);
        Assert.DoesNotContain("-- Needs: function", script);
        Assert.Contains("check constraint ck", script);
    }

    [Fact]
    public void ATableThatStandsOnItsOwnNeedsNothing()
    {
        var script = Script(new TableDefinition
        {
            Columns =
            [
                Col("id"), new TableColumn { Name = "h", TypeName = "hierarchyid" },
                Computed("c", "([id]+len('[dbo].[f](')+[h].[GetLevel]())")
            ],
            Indexes = [Unique("uq", "id")]
        });

        Assert.DoesNotContain("-- Needs:", script);
    }

    [Fact]
    public void AFilegroupAndMemoryOptimizedDataAreNeeded()
    {
        var onFileGroup = Script(new TableDefinition
        {
            Columns = [Col("id")],
            Indexes = [new TableIndex { IndexId = 0, Type = 0, DataSpace = "fg_two", DataSpaceType = "FG", IsDefaultDataSpace = false }]
        });
        var inMemory = Script(new TableDefinition { Columns = [Col("id")], MemoryOptimizedDurability = "SCHEMA_ONLY" });

        Assert.Contains("-- Needs: filegroup fg_two\n", onFileGroup);
        Assert.Contains("-- Needs: a filegroup for memory-optimized data\n", inMemory);
    }

    private static Dictionary<string, object?> Found(string type = "U", bool seesAll = true) => new()
    {
        ["database_name"] = "db",
        ["object_type"] = type,
        ["object_name"] = "t",
        ["schema_name"] = "dbo",
        ["definition"] = type == "V" ? "CREATE VIEW dbo.t AS SELECT x = 1;" : null,
        ["sees_all_definitions"] = seesAll,
        ["has_temporal"] = 1,
        ["has_ledger"] = 1,
        ["has_edge_constraints"] = 1
    };

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows(params Dictionary<string, object?>[] rows) => rows;

    /// <summary>The ten result sets of a table with one column.</summary>
    private static IReadOnlyList<IReadOnlyDictionary<string, object?>>[] Sets()
    {
        var sets = Enumerable.Range(0, 10).Select(_ => Rows()).ToArray();
        sets[2] = Rows(new Dictionary<string, object?> { ["column_name"] = "id", ["type_name"] = "int", ["is_ansi_padded"] = true });
        return sets;
    }

    private static async Task<string> ScriptAsync(Dictionary<string, object?> found, IReadOnlyList<IReadOnlyDictionary<string, object?>>[] sets) =>
        (await new FakeCatalog(found, sets).ScriptAsync(T)).ReplaceLineEndings("\n");

    [Fact]
    public async Task ATableKeepsItsScriptWhenTheOtherObjectsCannotBeRead()
    {
        var catalog = new FakeCatalog(Found(), Sets()) { FailingBatch = 3 };

        var script = await catalog.ScriptAsync(T);

        Assert.Contains("-- Not checked: triggers, statistics, extended properties, permissions, full-text index, change tracking and security policies. The query for them failed: The server refused the query.", script);
        Assert.Contains("CREATE TABLE [dbo].[t]", script);
        Assert.DoesNotContain("sys.triggers", catalog.Batches[1]);
        Assert.Contains("sys.triggers", catalog.Batches[2]);
    }

    [Fact]
    public async Task AViewKeepsItsTextWhenItsExtrasCannotBeRead()
    {
        var script = await new FakeCatalog(Found("V")) { FailingBatch = 2 }.ScriptAsync(T);

        Assert.Contains("-- Not checked: indexes, triggers", script);
        Assert.EndsWith("CREATE VIEW dbo.t AS SELECT x = 1;", script);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALoginThatCannotSeeEveryPermissionIsTold(bool seesAll)
    {
        var table = await ScriptAsync(Found(seesAll: seesAll), Sets());
        var view = await ScriptAsync(Found("V", seesAll), [Rows(), Rows()]);

        const string line = "-- Not checked: permissions granted or denied on it: this login does not have VIEW DEFINITION on the database";
        Assert.Equal(!seesAll, table.Contains(line));
        Assert.Equal(!seesAll, view.Contains(line));
    }

    [Theory]
    [InlineData("is_published")]
    [InlineData("is_schema_published")]
    [InlineData("is_merge_published")]
    public async Task APublishedTableSaysReplicationIsNotScripted(string flag)
    {
        var sets = Sets();
        sets[0] = Rows(new Dictionary<string, object?> { [flag] = true, ["uses_ansi_nulls"] = true });

        Assert.Contains("-- Not scripted: replication\n", await ScriptAsync(Found(), sets));
    }

    [Theory]
    [InlineData(1, 0, null, "ledger settings of this ledger history table")]
    [InlineData(2, 0, "h", "ledger settings of this updatable ledger table, its ledger view and its history table dbo.h")]
    [InlineData(2, 2, "h", "ledger settings of this updatable ledger table, and its ledger view")]
    [InlineData(3, 0, null, "ledger settings of this append-only ledger table, and its ledger view")]
    // A type that is not one of these is not called an updatable ledger table.
    [InlineData(4, 0, "h", "ledger settings of this table, of ledger_type 4")]
    public async Task ALedgerTableSaysWhatItLoses(int ledgerType, int temporalType, string? history, string expected)
    {
        var sets = Sets();
        sets[0] = Rows(new Dictionary<string, object?>
        {
            ["ledger_type"] = ledgerType,
            ["temporal_type"] = temporalType,
            ["history_schema"] = history == null ? null : "dbo",
            ["history_table"] = history,
            ["uses_ansi_nulls"] = true
        });

        Assert.Contains($"-- Not scripted: {expected}\n", await ScriptAsync(Found(), sets));
    }

    /// <summary>A server can have ledger tables and not the column that marks a dropped ledger column.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheDroppedLedgerColumnIsReadOnlyWhereItExists(bool exists)
    {
        var queries = string.Concat(SchemaQueryService.TableQueries(
            new Dictionary<string, bool> { ["has_ledger"] = true, ["has_dropped_ledger"] = exists }));

        Assert.Contains("t.ledger_type", queries);
        Assert.Equal(exists, queries.Contains("c.is_dropped_ledger_column"));
    }

    private static Dictionary<string, object?> Clause(int number, string to) => new()
    {
        ["constraint_name"] = "ec",
        ["clause_number"] = number,
        ["from_schema"] = "dbo",
        ["from_table"] = "a",
        ["to_schema"] = "dbo",
        ["to_table"] = to
    };

    [Fact]
    public async Task AnEdgeConstraintWithAHiddenClauseBeforeAnotherIsNotWritten()
    {
        var sets = Sets();
        sets[8] = Rows(Clause(2, "c"));

        var script = await ScriptAsync(Found(seesAll: false), sets);

        Assert.Contains("-- Not scripted: edge constraint ec, whose connected tables could not be read by this login\n", script);
        Assert.DoesNotContain("CONNECTION", script);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEdgeConstraintSaysWhenItsLastClauseCouldBeHidden(bool seesAll)
    {
        var sets = Sets();
        sets[8] = Rows(Clause(1, "b"));

        var script = await ScriptAsync(Found(seesAll: seesAll), sets);

        Assert.Contains("CONNECTION ([dbo].[a] TO [dbo].[b])", script);
        Assert.Equal(!seesAll, script.Contains("-- Edge constraint ec may connect more tables than are written"));
        Assert.Contains("-- Needs: table dbo.a\n-- Needs: table dbo.b\n", script);
    }
}
