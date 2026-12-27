using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #937: a name part from a plan loses its quoting brackets and keeps every bracket that is part of
/// the name. The schema menus are offered by what an operator reads, keep the name's underscores and
/// cover the Merge operators, and the editor finds a double-quoted name.
/// </summary>
public class PlanObjectNameTests
{
    // The table is my ]table.x's in the schema odd.sch, and it has the columns a]b and select.
    private const string Table = "[my ]]table.x's]";

    private const string OddObject =
        "<Object Database=\"[odd]]db]\" Schema=\"[odd.sch]\" Table=\"" + Table + "\" Index=\"[ix]]1]\" Alias=\"[a]]l]\" />";

    private static string OddColumn(string column) =>
        $"<ColumnReference Database=\"[odd]]db]\" Schema=\"[odd.sch]\" Table=\"{Table}\" Column=\"{column}\" />";

    private static PlanStatement Parse(string relOp, string queryPlanStart = "")
    {
        var xml = "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.5\">" +
            "<BatchSequence><Batch><Statements><StmtSimple StatementText=\"SELECT 1\">" +
            $"<QueryPlan>{queryPlanStart}{relOp}</QueryPlan>" +
            "</StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";
        var plan = ShowPlanParser.Parse(xml);
        PlanAnalyzer.Analyze(plan);
        return plan.Batches.Single().Statements.Single();
    }

    private static string Scan(string obj, string output = "", string extra = "") =>
        "<RelOp NodeId=\"1\" PhysicalOp=\"Clustered Index Scan\" LogicalOp=\"Clustered Index Scan\" EstimateRows=\"1000\">" +
        $"<OutputList>{output}</OutputList><IndexScan>{obj}{extra}</IndexScan></RelOp>";

    private static PlanNode Node(PlanStatement stmt) => PlanTestHelper.FindNode(stmt.RootNode!, 1)!;

    // ---------------------------------------------------------------
    // Names read from the plan
    // ---------------------------------------------------------------

    [Fact]
    public void AnOperatorsObjectKeepsTheBracketsThatArePartOfItsNames()
    {
        var node = Node(Parse(Scan(OddObject, OddColumn("a]b") + OddColumn("select"))));

        Assert.Equal("odd]db", node.DatabaseName);
        Assert.Equal("odd.sch.my ]table.x's", node.ObjectName);
        Assert.Equal("odd]db.odd.sch.my ]table.x's.ix]1", node.FullObjectName);
        Assert.Equal("ix]1", node.IndexName);
        Assert.Equal("a]l", node.ObjectAlias);
        Assert.Equal("my ]table.x's.a]b, my ]table.x's.select", node.OutputColumns);
        Assert.Equal("[odd.sch].[my ]]table.x's]",
            SchemaQueryService.LookupNameFromPlan(node.SchemaName, node.ObjectName!));
    }

    [Fact]
    public void ANameTheObjectLeavesOutStaysNull()
    {
        var node = Node(Parse(Scan("<Object Table=\"[@t]\" />")));

        Assert.Null(node.DatabaseName);
        Assert.Null(node.SchemaName);
        Assert.Null(node.IndexName);
        Assert.Null(node.ObjectAlias);
        Assert.Null(node.ServerName);
    }

    [Fact]
    public void TheMissingIndexScriptQuotesEachNameOnce()
    {
        var missing =
            "<MissingIndexes><MissingIndexGroup Impact=\"90\">" +
            $"<MissingIndex Database=\"[odd]]db]\" Schema=\"[odd.sch]\" Table=\"{Table}\">" +
            "<ColumnGroup Usage=\"EQUALITY\"><Column Name=\"[a]]b]\" ColumnId=\"1\" /></ColumnGroup>" +
            "<ColumnGroup Usage=\"INEQUALITY\"><Column Name=\"[select]\" ColumnId=\"2\" /></ColumnGroup>" +
            "<ColumnGroup Usage=\"INCLUDE\"><Column Name=\"[c.d]]]\" ColumnId=\"3\" /></ColumnGroup>" +
            "</MissingIndex></MissingIndexGroup></MissingIndexes>";

        var index = Parse(Scan(OddObject), missing).MissingIndexes.Single();

        Assert.Equal("my ]table.x's", index.Table);
        Assert.Equal(new[] { "a]b" }, index.EqualityColumns);
        Assert.Equal(new[] { "c.d]" }, index.IncludeColumns);
        Assert.Equal(
            "CREATE NONCLUSTERED INDEX [my ]]table.x's_a]]b_select]\n" +
            "ON [odd]]db].[odd.sch].[my ]]table.x's] ([a]]b], [select])\n" +
            "INCLUDE ([c.d]]]);",
            index.CreateStatement);
    }

    /// <summary>
    /// A temp table is found in tempdb from any database. A table that was made there is not. The name
    /// on the card and in the outputs has the same parts as the statement under it.
    /// </summary>
    [Theory]
    [InlineData("[tempdb]", "[dbo]", "#t", "[dbo].[#t]", "dbo.#t")]
    [InlineData("[tempdb]", "[dbo]", "##t", "[dbo].[##t]", "dbo.##t")]
    [InlineData("[tempdb]", null, "#t", "[#t]", "#t")]
    [InlineData("[tempdb]", "[dbo]", "t", "[tempdb].[dbo].[t]", "tempdb.dbo.t")]
    [InlineData("[db]", null, "t", "[db]..[t]", "db..t")]
    [InlineData(null, "[dbo]", "t", "[dbo].[t]", "dbo.t")]
    [InlineData(null, null, "t", "[t]", "t")]
    public void AMissingIndexNamesTheSamePartsInItsStatementAndItsName(
        string? database, string? schema, string table, string target, string name)
    {
        static string Attribute(string attribute, string? value) => value == null ? "" : $" {attribute}=\"{value}\"";
        var missing =
            "<MissingIndexes><MissingIndexGroup Impact=\"90\">" +
            $"<MissingIndex{Attribute("Database", database)}{Attribute("Schema", schema)} Table=\"[{table}]\">" +
            "<ColumnGroup Usage=\"EQUALITY\"><Column Name=\"[a]\" ColumnId=\"1\" /></ColumnGroup>" +
            "</MissingIndex></MissingIndexGroup></MissingIndexes>";

        var stmt = Parse(Scan(OddObject), missing);
        var index = stmt.MissingIndexes.Single();

        Assert.Contains($"\nON {target} ([a])", index.CreateStatement);
        Assert.Equal(name, index.FullTableName);

        var plan = new ParsedPlan { Batches = [new PlanBatch { Statements = [stmt] }] };
        var output = ResultMapper.Map(plan, "test").Statements.Single().MissingIndexes.Single();
        Assert.Equal(name, output.Table);
    }

    /// <summary>The scripts of an operator's menu, for an object in another database than the connection's.</summary>
    [Fact]
    public void AnOperatorsSchemaScriptNamesTheDatabaseItWasReadFrom()
    {
        var name = PlanViewerControl.ScriptName(Node(Parse(Scan(OddObject))));

        Assert.Equal(new TableName("odd]db", "odd.sch", "my ]table.x's"), name);
        Assert.Contains("CREATE TABLE [odd]]db].[odd.sch].[my ]]table.x's]",
            DdlScripter.FormatTable(name, new TableDefinition()));
    }

    [Fact]
    public void StatisticsWarningsIndexedViewsAndFunctionNamesKeepTheirBrackets()
    {
        var queryPlanStart =
            "<OptimizerStatsUsage>" +
            $"<StatisticsInfo Database=\"[odd]]db]\" Schema=\"[odd.sch]\" Table=\"{Table}\" Statistics=\"[st]]1]\" />" +
            "</OptimizerStatsUsage>" +
            $"<UnmatchedIndexes><Parameterization><Object Schema=\"[odd.sch]\" Table=\"{Table}\" /></Parameterization>" +
            "</UnmatchedIndexes><Warnings UnmatchedIndexes=\"true\" />" +
            "<IndexedViewInfo><Object Schema=\"[dbo]\" Table=\"[v]]1]\" /></IndexedViewInfo>";
        var udf =
            "<DefinedValues><DefinedValue><ScalarOperator ScalarString=\"x\">" +
            "<UserDefinedFunction FunctionName=\"[odd]]db].[dbo].[f]]n.x]\" />" +
            "</ScalarOperator></DefinedValue></DefinedValues>";

        var stmt = Parse(Scan(OddObject, extra: udf), queryPlanStart);

        var statistic = stmt.StatsUsage.Single();
        Assert.Equal("st]1", statistic.StatisticsName);
        Assert.Equal("my ]table.x's", statistic.TableName);
        Assert.Equal("odd]db", statistic.DatabaseName);
        Assert.Equal("v]1", stmt.IndexedViews.Single().Split('.')[1]);
        Assert.Equal("odd]db.dbo.f]n.x", Node(stmt).ScalarUdfs.Single().FunctionName);
        Assert.Contains(stmt.PlanWarnings, w =>
            w.WarningType == "Unmatched Indexes" && w.Message.EndsWith(": odd.sch.my ]table.x's"));
    }

    /// <summary>
    /// The analyzer matches a column in a predicate to the scanned table by name, so both are
    /// unquoted the same way. A dot in the table's name does not start a new part.
    /// </summary>
    [Theory]
    [InlineData("[Order.Lines]")]
    [InlineData("[a]]b]")]
    public void AWrappedColumnOfAnOddlyNamedTableIsStillItsOwnColumn(string table)
    {
        var predicate =
            "<Predicate><ScalarOperator ScalarString=\"isnull([db].[dbo]." + table + ".[c],(0))=(1)\" /></Predicate>";

        var node = Node(Parse(Scan($"<Object Database=\"[db]\" Schema=\"[dbo]\" Table=\"{table}\" />", extra: predicate)));

        Assert.Contains(node.Warnings, w => w.WarningType == "Non-SARGable Predicate");
    }

    // ---------------------------------------------------------------
    // The schema menu on a plan operator
    // ---------------------------------------------------------------

    private static string[] MenuHeaders(string physicalOp, string? schema, string table)
    {
        return MenuHeaders(new PlanNode
        {
            PhysicalOp = physicalOp,
            SchemaName = schema,
            ObjectName = schema == null ? table : $"{schema}.{table}"
        });
    }

    private static string[] MenuHeaders(PlanNode node)
    {
        string[] headers = [];
        HeadlessUi.Run(() =>
        {
            var menu = (ContextMenu)typeof(PlanViewerControl)
                .GetMethod("BuildNodeContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(new PlanViewerControl(), [node])!;
            headers = menu.Items.OfType<MenuItem>().Select(item => (string)item.Header!).ToArray();
        });
        return headers;
    }

    private static bool OffersSchemaItems(string physicalOp, string? schema, string table) =>
        MenuHeaders(physicalOp, schema, table).Any(h => h.StartsWith("Show Indexes"));

    [Theory]
    [InlineData("dbo", "Worktable")]
    [InlineData("dbo", "my_worktable_log")]
    [InlineData("dbo", "WorksortQueue")]
    [InlineData("dbo", "a#b")]
    [InlineData("dbo", "user@host")]
    [InlineData("s#1", "t")]
    [InlineData("dbo", "@t")]
    [InlineData("@s", "t")]
    public void AUserTableIsNotTakenForATemporaryOne(string schema, string table) =>
        Assert.True(OffersSchemaItems("Table Scan", schema, table));

    [Theory]
    [InlineData(null, "Worktable")]
    [InlineData(null, "Worksort")]
    [InlineData(null, "@t")]
    [InlineData("dbo", "#t")]
    [InlineData("dbo", "##t")]
    public void ATemporaryObjectGetsNoSchemaItems(string? schema, string table) =>
        Assert.False(OffersSchemaItems("Table Scan", schema, table));

    [Theory]
    [InlineData("Table Merge", true)]
    [InlineData("Clustered Index Merge", true)]
    [InlineData("Merge Join", false)]
    [InlineData("Merge Interval", false)]
    public void TheMergeOperatorsThatNameAnObjectGetTheSchemaItems(string physicalOp, bool expected) =>
        Assert.Equal(expected, OffersSchemaItems(physicalOp, "dbo", "t"));

    [Fact]
    public void AnOperatorsMenuKeepsTheUnderscoresInTheName()
    {
        var headers = MenuHeaders("Table Scan", "dbo", "all_types");

        // A header takes one underscore as an access key and shows two as one
        Assert.Contains("Show Indexes for dbo.all__types", headers);
        Assert.Contains("Show Table Definition for dbo.all__types", headers);
    }

    // ---------------------------------------------------------------
    // Operators read from showplan XML, through to their menu
    // ---------------------------------------------------------------

    private static PlanNode Operator(string physicalOp, string element, string obj) =>
        Node(Parse($"<RelOp NodeId=\"1\" PhysicalOp=\"{physicalOp}\" LogicalOp=\"{physicalOp}\" EstimateRows=\"1\">" +
            $"<OutputList /><{element}>{obj}</{element}></RelOp>"));

    private static bool OffersSchemaItems(PlanNode node) =>
        MenuHeaders(node).Any(h => h.StartsWith("Show Indexes"));

    /// <summary>The objects of the two Merge operators, as SQL Server 2022 writes them.</summary>
    [Theory]
    [InlineData("Table Merge", "Table=\"[m_heap]\" Alias=\"[t]\" IndexKind=\"Heap\"", "dbo.m_heap")]
    [InlineData("Clustered Index Merge",
        "Table=\"[m_cl]\" Index=\"[PK_m_cl]\" Alias=\"[t]\" IndexKind=\"Clustered\"", "dbo.m_cl")]
    public void AParsedMergeOperatorHasItsObjectAndTheSchemaItems(string physicalOp, string names, string expected)
    {
        var node = Operator(physicalOp, "Update",
            $"<Object Database=\"[db]\" Schema=\"[dbo]\" {names} Storage=\"RowStore\" />");

        Assert.Equal(expected, node.ObjectName);
        Assert.True(OffersSchemaItems(node));
    }

    [Fact]
    public void AParsedTempTableLosesItsPaddingAndGetsNoSchemaItems()
    {
        var node = Operator("Table Scan", "TableScan",
            "<Object Database=\"[tempdb]\" Schema=\"[dbo]\" Table=\"[#t" + new string('_', 100) +
            "000000000A86]\" />");

        Assert.Equal("dbo.#t", node.ObjectName);
        Assert.False(OffersSchemaItems(node));
    }

    /// <summary>
    /// A cursor's worktable on SQL Server 2022 is an index with no table. A spool's has no Object
    /// element at all.
    /// </summary>
    [Theory]
    [InlineData("Clustered Index Seek", "IndexScan",
        "<Object Database=\"[tempdb]\" Index=\"[CWT_PrimaryKey]\" Storage=\"RowStore\" />")]
    [InlineData("Table Spool", "Spool", "")]
    public void AParsedWorktableGetsNoSchemaItems(string physicalOp, string element, string obj)
    {
        var node = Operator(physicalOp, element, obj);

        Assert.Null(node.ObjectName);
        Assert.False(OffersSchemaItems(node));
    }

    /// <summary>A schema's name can start with @. A table variable has no schema.</summary>
    [Theory]
    [InlineData("<Object Table=\"[@t]\" />", true)]
    [InlineData("<Object Schema=\"[@s]\" Table=\"[t]\" />", false)]
    public void OnlyAnObjectWithNoSchemaIsATableVariable(string obj, bool expected)
    {
        var stmt = Parse(Scan(obj));

        Assert.Equal(expected, stmt.PlanWarnings.Any(w => w.WarningType == "Table Variable"));
    }

    /// <summary>
    /// The report leaves out the table variable a plan reads. A schema named @s is not one, so a
    /// local variable of that name is still reported.
    /// </summary>
    [Fact]
    public void TheUnresolvedVariableReport_LeavesOutOnlyTheTableVariable()
    {
        var stmt = Parse("<RelOp NodeId=\"0\" PhysicalOp=\"Nested Loops\" LogicalOp=\"Inner Join\" EstimateRows=\"1\">" +
            "<OutputList /><NestedLoops>" +
            Scan("<Object Table=\"[@t]\" />") +
            Scan("<Object Schema=\"[@s]\" Table=\"[t]\" />") +
            "</NestedLoops></RelOp>");
        stmt.StatementText = "SELECT x.a FROM @t AS x JOIN [@s].[t] AS y ON y.a = x.a WHERE y.a = @s";

        var unresolved = typeof(PlanViewerControl)
            .GetMethod("UnresolvedVariables", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [stmt])!;
        var report = (List<string>)unresolved.GetType().GetProperty("LocalVariables")!.GetValue(unresolved)!;

        Assert.Equal(new[] { "@s" }, report);
    }

    /// <summary>
    /// The inner table variable's predicate wraps a column of the outer one, which the plan writes
    /// bare. It is not the inner one's own column, whether or not its name has a dot in it.
    /// </summary>
    [Theory]
    [InlineData("A", true)]
    [InlineData("a.b", true)]
    [InlineData("a.b", false)]
    [InlineData("A", true, "Table=\"\" ")]
    [InlineData("A", true, "Table=\"[]\" ")]
    public void ABareOuterReferenceWithADotIsNotTheScansOwnColumn(string column, bool outer, string table = "")
    {
        var reference = outer
            ? $"<OuterReferences><ColumnReference {table}Column=\"{column}\" /></OuterReferences>"
            : "";
        var inner = Scan("<Object Table=\"[@b]\" />",
            extra: $"<Predicate><ScalarOperator ScalarString=\"[Y]=abs([{column}])\" /></Predicate>");
        var join = "<RelOp NodeId=\"0\" PhysicalOp=\"Nested Loops\" LogicalOp=\"Inner Join\" EstimateRows=\"1000\">" +
            $"<OutputList /><NestedLoops>{reference}" +
            Scan("<Object Table=\"[@a]\" />").Replace("NodeId=\"1\"", "NodeId=\"2\"") +
            inner + "</NestedLoops></RelOp>";

        var node = Node(Parse(join));

        Assert.Equal(!outer, node.Warnings.Any(w => w.WarningType == "Non-SARGable Predicate"));
    }

    // ---------------------------------------------------------------
    // The length of the missing index's name
    // ---------------------------------------------------------------

    private static string MissingIndexName(string table, string column)
    {
        var missing =
            "<MissingIndexes><MissingIndexGroup Impact=\"90\">" +
            $"<MissingIndex Database=\"[db]\" Schema=\"[dbo]\" Table=\"[{table}]\">" +
            $"<ColumnGroup Usage=\"EQUALITY\"><Column Name=\"[{column}]\" ColumnId=\"1\" /></ColumnGroup>" +
            "</MissingIndex></MissingIndexGroup></MissingIndexes>";
        var statement = Parse(Scan("<Object Table=\"[t]\" />"), missing).MissingIndexes.Single().CreateStatement;
        return statement.Split('[', ']')[1];
    }

    [Fact]
    public void ALongIndexNameIsCutToWhatAnIdentifierMayBeAndStaysItsOwn()
    {
        var table = new string('t', 120);

        var first = MissingIndexName(table, "column_number_one");
        var second = MissingIndexName(table, "column_number_two");

        Assert.Equal(128, first.Length);
        Assert.Equal(128, second.Length);
        Assert.NotEqual(first, second);
        Assert.StartsWith(new string('t', 119), first);
        Assert.Equal(new string('t', 126) + "_a", MissingIndexName(new string('t', 126), "a"));
    }

    [Fact]
    public void ALongIndexNameIsNotCutInsideASurrogatePair()
    {
        // The pair sits across the place where the name is cut
        var name = MissingIndexName(new string('t', 118) + "\U0001F600" + new string('t', 6), "a_long_column");

        Assert.Equal(127, name.Length);
        Assert.DoesNotContain(name, char.IsSurrogate);
    }

    // ---------------------------------------------------------------
    // The schema menu in the editor
    // ---------------------------------------------------------------

    [Fact]
    public void TheEditorsMenuKeepsTheUnderscoresInTheName()
    {
        HeadlessUi.Run(() =>
        {
            var session = new QuerySessionControl(new InMemoryCredentialService(), new ConnectionStore());
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(QuerySessionControl).GetField("_connectionString", hidden)!
                .SetValue(session, "Server=tcp:127.0.0.1,1;Integrated Security=True");
            session.QueryEditor.Text = "SELECT * FROM dbo.all_types;";
            session.QueryEditor.CaretOffset = session.QueryEditor.Text.IndexOf("all_types");

            typeof(QuerySessionControl).GetMethod("OnContextMenuOpening", hidden)!
                .Invoke(session, [null, new CancelEventArgs()]);

            var headers = session.QueryEditor.TextArea.ContextMenu!.Items.OfType<MenuItem>()
                .Select(item => item.Header as string)
                .ToArray();
            Assert.Contains("Show Indexes for [dbo].[all__types]", headers);
            Assert.Contains("Show Table Definition for [dbo].[all__types]", headers);
        });
    }

    [Fact]
    public void ADoubleQuotedNameResolves()
    {
        const string sql = "SELECT * FROM \"dbo\".\"order details\";";

        var found = SqlObjectResolver.Resolve(sql, sql.IndexOf("order"));

        Assert.NotNull(found);
        Assert.Equal("dbo", found!.SchemaName);
        Assert.Equal("order details", found.ObjectName);
        Assert.Equal("[dbo].[order details]", SqlObjectResolver.ResolveAll(sql).Single().FullName);
    }

    [Fact]
    public void AScriptThatTurnsQuotedIdentifiersOffStillResolvesItsNames()
    {
        const string sql =
            "SET QUOTED_IDENTIFIER OFF;\n" +
            "SELECT * FROM dbo.a WHERE x = \"it's\" OR x = \"\";\n" +
            "PRINT \"say [hi\";\n" +
            "EXEC dbo.p @v = \"some text\";\n" +
            "SELECT * FROM dbo.b;";

        var names = SqlObjectResolver.ResolveAll(sql).Select(o => o.FullName).ToArray();

        Assert.Equal(new[] { "[dbo].[a]", "[dbo].[p]", "[dbo].[b]" }, names);
    }
}
