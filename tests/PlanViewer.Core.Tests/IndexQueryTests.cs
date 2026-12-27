using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// SQL Server adds the partitioning column to an aligned index that does not name it, with
/// <c>key_ordinal</c> 0. It is not a key, and listed as one it sorts in front of the real keys
/// (#834). XML and spatial index columns have <c>key_ordinal</c> 0 too and are still listed.
/// What the query returns needs a server, so its text is checked and parsed. The usage numbers
/// need VIEW SERVER STATE, and a login without it still gets the indexes.
/// </summary>
public class IndexQueryTests
{
    [Fact]
    public void TheKeyListLeavesOutAnAddedPartitioningColumnAndNothingElse()
    {
        var query = SchemaQueryService.IndexBatch(true, true, true, true, true, true);
        var start = query.IndexOf("STUFF((", StringComparison.Ordinal);
        var end = query.IndexOf("AS key_columns", StringComparison.Ordinal);
        var keyList = query.Substring(start, end - start);

        Assert.Contains("(ic2.key_ordinal > 0 OR ic2.partition_ordinal = 0)", keyList);
        // The include list keeps every column, and so does a columnstore index's list, which it is.
        Assert.DoesNotContain("key_ordinal", query.Substring(end));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BothFormsOfTheQueryParseOnSqlServer2016(bool withUsage)
    {
        var query = SchemaQueryService.IndexBatch(withUsage, false, false, false, false, false);

        using var reader = new StringReader(query);
        new TSql130Parser(initialQuotedIdentifiers: true).Parse(reader, out var errors);

        Assert.Empty(errors.Select(e => $"{e.Line}:{e.Column} {e.Message}"));
        Assert.Equal(withUsage, query.Contains("sys.dm_db_index_usage_stats"));
    }

    /// <summary>Every column a newer version added. The graph columns are there from SQL Server 2017.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BothFormsOfTheQueryParseWithEveryFeature(bool withUsage)
    {
        var query = SchemaQueryService.IndexBatch(withUsage, true, true, true, true, true);

        using var reader = new StringReader(query);
        new TSql140Parser(initialQuotedIdentifiers: true).Parse(reader, out var errors);

        Assert.Empty(errors.Select(e => $"{e.Line}:{e.Column} {e.Message}"));
    }

    [Fact]
    public void TheFeatureQueryParsesOnSqlServer2016()
    {
        using var reader = new StringReader(SchemaQueryService.IndexFeatureQuery);
        new TSql130Parser(initialQuotedIdentifiers: true).Parse(reader, out var errors);

        Assert.Empty(errors.Select(e => $"{e.Line}:{e.Column} {e.Message}"));
    }

    /// <summary>A column that a newer version added fails the whole batch on an older one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheBatchReadsOnlyTheColumnsTheServerHas(bool newer)
    {
        var server = new FakeSqlServer("16.00.4000") { NewerIndexColumns = newer };

        await Read(server);

        foreach (var column in new[]
        {
            "i.optimize_for_sequential_key", "p.xml_compression", "ic2.column_store_order_ordinal",
            "c.graph_type", "tb.is_edge", "i.compression_delay"
        })
            Assert.Equal(newer, server.LastQuery.Contains(column));
        Assert.DoesNotContain("{", server.LastQuery);
    }

    /// <summary>
    /// A statement cannot name a graph table's internal columns. The key list and the include list
    /// both take the pseudo-column names, and write the two columns of one of them once.
    /// </summary>
    [Fact]
    public async Task AGraphTablesInternalColumnsGoByTheirPseudoColumnNames()
    {
        var server = new FakeSqlServer("16.00.4000");

        await Read(server);

        var query = server.LastQuery;
        var lists = query.Substring(0, query.IndexOf("AS include_columns", StringComparison.Ordinal));
        foreach (var name in new[] { "$node_id", "$edge_id", "$from_id", "$to_id" })
            Assert.Equal(2, lists.Split("N'" + name + "'").Length - 1);
        Assert.Equal(2, lists.Split("GROUP BY k.column_name").Length - 1);
    }

    [Fact]
    public async Task WhatTheCatalogSaysReachesTheScript()
    {
        var index = Assert.Single(await Read(new FakeSqlServer("16.00.4000")));

        Assert.Contains(
            "WITH (IGNORE_DUP_KEY = ON, STATISTICS_NORECOMPUTE = ON, STATISTICS_INCREMENTAL = ON, " +
            "OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, DATA_COMPRESSION = PAGE ON PARTITIONS (2))" +
            Environment.NewLine + "ON [fg2];",
            Script(index));
        Assert.Contains("-- Not scripted: extended properties of IX_T_A", Script(index));
        Assert.Equal(30, index.CompressionDelay);
        Assert.Equal("[A]", index.OrderColumns);
    }

    /// <summary>
    /// An XML index's compression comes in the third result set and reaches its script by
    /// <c>index_id</c>. Which internal rows the query matches to an index needs a server.
    /// </summary>
    [Fact]
    public async Task TheCompressionOfAnInternalTableReachesEachXmlIndex()
    {
        var indexes = await Read(new FakeSqlServer("16.00.4000") { XmlIndexes = true });

        var script = DdlScripter.FormatIndexes(new TableName(null, "dbo", "T"), indexes);

        var end = Environment.NewLine + "WITH (XML_COMPRESSION = ON);";
        Assert.Contains(
            "CREATE PRIMARY XML INDEX [PX_T_D] ON [dbo].[T]" + Environment.NewLine + "([d])" + end, script);
        Assert.Contains("USING XML INDEX [PX_T_D] FOR PATH" + end, script);
        Assert.DoesNotContain("DATA_COMPRESSION", script);
    }

    [Fact]
    public async Task ALoginThatMayReadTheUsageNumbersGetsThem()
    {
        var index = Assert.Single(await Read(new FakeSqlServer("16.00.4000")));

        Assert.False(index.UsageNotRead);
        Assert.Contains("-- 1.5 MB | Seeks: 5 | Scans: 6 | Lookups: 7 | Updates: 8", Script(index));
        Assert.DoesNotContain("could not be read", Script(index));
    }

    [Fact]
    public async Task ALoginWithoutViewServerStateGetsTheIndexesAndNoUsageNumbers()
    {
        var index = Assert.Single(await Read(new FakeSqlServer("16.00.4000") { UsageError = 300 }));

        Assert.Equal("IX_T_A", index.IndexName);
        Assert.Equal(1000, index.RowCount);
        Assert.True(index.UsageNotRead);
        var script = Script(index);
        Assert.Contains("-- Index usage could not be read: it needs VIEW SERVER STATE", script);
        Assert.Contains("-- 1.5 MB" + Environment.NewLine, script);
        Assert.DoesNotContain("Seeks", script);
        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_T_A]", script);
    }

    /// <summary>The fake's one index holds 10 rows of a table of 1000, as a filtered index can.</summary>
    [Fact]
    public async Task TheRowCountIsTheTablesAndNotTheFirstIndexs()
    {
        var index = Assert.Single(await Read(new FakeSqlServer("16.00.4000")));

        Assert.Contains("1,000 rows", Script(index));
    }

    /// <summary>The usage view had no row for any of these on SQL Server 2016, 2022 or 2025.</summary>
    [Theory]
    [InlineData("NONCLUSTERED HASH", "SCHEMA_AND_DATA", false)]
    [InlineData("NONCLUSTERED", "SCHEMA_ONLY", false)]
    [InlineData("CLUSTERED COLUMNSTORE", "SCHEMA_AND_DATA", false)]
    [InlineData("XML", null, false)]
    [InlineData("SPATIAL", null, false)]
    [InlineData("VECTOR", null, false)]
    [InlineData("JSON", null, false)]
    [InlineData("NONCLUSTERED", null, true)]
    [InlineData("CLUSTERED", null, true)]
    [InlineData("NONCLUSTERED COLUMNSTORE", null, true)]
    public void OnlyAnIndexTheUsageViewCoversHasUsageNumbers(string type, string? durability, bool covered)
    {
        IndexInfo Index(bool notRead) => new()
        {
            IndexName = "ix", IndexType = type, IsUnique = false, IsPrimaryKey = false,
            KeyColumns = "[a]", IncludeColumns = "", FilterDefinition = null, RowCount = 5, SizeMB = 0,
            MemoryOptimizedDurability = durability, UsageNotRead = notRead
        };

        Assert.Equal(covered, Script(Index(notRead: false)).Contains("Seeks: 0 | Scans: 0"));
        // The permission would not help an index that the view leaves out.
        Assert.Equal(covered, Script(Index(notRead: true)).Contains("VIEW SERVER STATE"));
    }

    [Fact]
    public async Task AnotherErrorIsNotAnsweredWithTheShorterQuery()
    {
        var server = new FakeSqlServer("16.00.4000") { UsageError = 262 };

        var error = await Assert.ThrowsAsync<SqlException>(() => Read(server));

        Assert.Equal(262, error.Number);
        // The one that says which columns there are, and the one that failed.
        Assert.Equal(2, server.Queries.Count);
    }

    [Fact]
    public async Task ACancelledIndexReadIsNotRunAgain()
    {
        using var cts = new CancellationTokenSource();
        var server = new FakeSqlServer("16.00.4000") { CancelOn = ("FROM sys.indexes AS i", cts, 300) };

        await Assert.ThrowsAsync<SqlException>(
            () => SchemaQueryService.ReadIndexesAsync(Command(server), cts.Token));

        Assert.Equal(2, server.Queries.Count);
    }

    private static async Task<IReadOnlyList<IndexInfo>> Read(FakeSqlServer server) =>
        (await SchemaQueryService.ReadIndexesAsync(Command(server), TestContext.Current.CancellationToken)).Indexes;

    private static Func<string, System.Data.Common.DbCommand> Command(FakeSqlServer server) => query =>
    {
        var command = server.CreateCommand();
        command.CommandText = query;
        return command;
    };

    private static string Script(IndexInfo index) =>
        DdlScripter.FormatIndexes(new TableName(null, "dbo", "T"), new[] { index });
}
