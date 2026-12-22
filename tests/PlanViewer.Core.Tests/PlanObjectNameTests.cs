using System.ComponentModel;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #937: a name part from a plan is unquoted, not stripped of every bracket. The schema menus are
/// offered by what an operator reads and not by a word in the table's name, keep their underscores,
/// cover the Merge operators, and find a double-quoted name in the editor.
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
            "ON [odd.sch].[my ]]table.x's] ([a]]b], [select])\n" +
            "INCLUDE ([c.d]]]);",
            index.CreateStatement);
    }

    [Fact]
    public void StatisticsWarningsIndexedViewsAndFunctionNamesKeepTheirBrackets()
    {
        var queryPlanStart =
            "<OptimizerStatsUsage>" +
            $"<StatisticsInfo Database=\"[odd]]db]\" Schema=\"[odd.sch]\" Table=\"{Table}\" Statistics=\"[st]]1]\" />" +
            "</OptimizerStatsUsage>" +
            $"<Warnings UnmatchedIndexes=\"true\"><UnmatchedIndexes><Parameterization Schema=\"[odd.sch]\" Table=\"{Table}\" />" +
            "</UnmatchedIndexes></Warnings>" +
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
        var node = new PlanNode
        {
            PhysicalOp = physicalOp,
            SchemaName = schema,
            ObjectName = schema == null ? table : $"{schema}.{table}"
        };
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
        Assert.Contains("Show Indexes — dbo.all__types", headers);
        Assert.Contains("Show Table Definition — dbo.all__types", headers);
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
            Assert.Contains("Show Indexes — [dbo].[all__types]", headers);
            Assert.Contains("Show Table Definition — [dbo].[all__types]", headers);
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
