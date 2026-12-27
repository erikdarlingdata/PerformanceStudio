using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using PlanViewer.Web;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Deeply nested plans in the web viewer. Blazor WebAssembly's stack is 1 MB and a stack overflow
/// there ends the page, so the parser walks nested statements and the page draws the operator tree
/// without recursion.
/// </summary>
public class WebViewerDeepPlanTests
{
    private const string Showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private const string IfBlock =
        "<StmtCond StatementText=\"IF 1 = 1\" StatementType=\"COND\"><Condition/><Then><Statements>";
    private const string EndIfBlock = "</Statements></Then></StmtCond>";
    private const string ProcBody =
        "<StmtSimple StatementText=\"EXEC p\" StatementType=\"EXECUTE PROC\"><StoredProc ProcName=\"p\"><Statements>";
    private const string EndProcBody = "</Statements></StoredProc></StmtSimple>";

    private static string Statements(string inner) =>
        $"<ShowPlanXML xmlns=\"{Showplan}\" Version=\"1.6\"><BatchSequence><Batch><Statements>{inner}</Statements></Batch></BatchSequence></ShowPlanXML>";

    private static string Nested(string open, string close, int levels)
    {
        var xml = new StringBuilder();
        for (var i = 0; i < levels; i++)
            xml.Append(open);
        xml.Append(Simple("SELECT 1"));
        for (var i = 0; i < levels; i++)
            xml.Append(close);
        return Statements(xml.ToString());
    }

    private static string Simple(string text) => $"<StmtSimple StatementText=\"{text}\" StatementType=\"SELECT\" />";

    /* The parser's own thread has 32 MB, so Parse cannot show what the walk takes from a stack.
       The walk itself is run here on a thread with far less than 1,000 recursive levels need. A
       walk that recursed again would end the test host. */
    [Theory]
    [InlineData(IfBlock, EndIfBlock)]
    [InlineData(ProcBody, EndProcBody)]
    public void StatementsNestedToTheParsersLimitAreWalkedWithoutRecursion(string open, string close)
    {
        var document = XDocument.Parse(Nested(open, close, ShowPlanParser.MaxParseDepth));
        var plan = new ParsedPlan();
        var thread = new Thread(
            () => ShowPlanParser.ParseDocument(document, plan, CancellationToken.None), 128 * 1024);
        thread.Start();
        thread.Join();

        Assert.Null(plan.ParseError);
        Assert.Contains(PlanStatements.EnumerateAll(plan), s => s.StatementText == "SELECT 1");
    }

    [Theory]
    [InlineData(IfBlock, EndIfBlock)]
    [InlineData(ProcBody, EndProcBody)]
    public void StatementsNestedPastTheParsersLimitAreRefused(string open, string close)
    {
        var plan = ShowPlanParser.Parse(Nested(open, close, ShowPlanParser.MaxParseDepth + 1));

        Assert.Equal("Plan statement nesting exceeds the supported depth limit.", plan.ParseError);
    }

    [Fact]
    public void NestedStatementsKeepPlanOrder()
    {
        static string Function(string name, string body) =>
            $"<UDF ProcName=\"{name}\"><Statements>{body}</Statements></UDF>";
        // A RECEIVE with no operation to read still shows, also after a statement in the same list.
        const string receive = "<StmtReceive StatementText=\"RECEIVE\" StatementType=\"RECEIVE MSG\" />";
        var condition =
            "<StmtCond StatementText=\"IF f\" StatementType=\"COND WITH QUERY\">"
            + "<Condition>" + Function("c", Simple("c1") + Simple("c2")) + "</Condition>"
            + "<Then><Statements>" + Simple("then1") + IfBlock + Simple("inner") + EndIfBlock + Simple("then2") + "</Statements></Then>"
            + "<Else><Statements>" + Simple("else1") + "</Statements></Else></StmtCond>";
        var call =
            "<StmtSimple StatementText=\"EXEC p\" StatementType=\"EXECUTE PROC\">"
            + Function("f", Simple("f1") + Simple("f2")) + Function("g", Simple("g1"))
            + "<StoredProc ProcName=\"p\"><Statements>" + Simple("p1") + condition + receive + Simple("p2") + "</Statements></StoredProc></StmtSimple>";

        var plan = ShowPlanParser.Parse(Statements(call + Simple("last")));

        Assert.Null(plan.ParseError);
        var batch = plan.Batches.Single().Statements;
        Assert.Equal(new[] { "EXEC p", "last" }, batch.Select(s => s.StatementText));
        Assert.Equal(new[] { "f1", "f2" }, Texts(batch[0].UdfPlans[0].Statements));
        Assert.Equal(new[] { "g1" }, Texts(batch[0].UdfPlans[1].Statements));
        var body = batch[0].StoredProcPlan!.Statements;
        Assert.Equal(new[] { "p1", "IF f", "then1", "inner", "then2", "else1", "RECEIVE", "p2" }, Texts(body));
        Assert.Equal(new[] { "c1", "c2" }, Texts(body[1].UdfPlans.Single().Statements));
    }

    private static IEnumerable<string> Texts(IEnumerable<PlanStatement> statements) =>
        statements.Select(s => s.StatementText);

    [Fact]
    public void TheViewerDrawsOperatorsParentFirstInPlanOrder()
    {
        var root = Node(0,
            Node(1, Node(2), Node(3)),
            Node(4, Node(5)));

        Assert.Equal(Enumerable.Range(0, 6), PlanViewFormat.OperatorsInTreeOrder(root).Select(n => n.NodeId));
    }

    [Fact]
    public void TheViewersWalkOfTheTreeDoesNotRecurse()
    {
        var root = Node(0);
        for (var i = 1; i < 100_000; i++)
            root = Node(i, root);

        var seen = 0;
        var thread = new Thread(() => seen = PlanViewFormat.OperatorsInTreeOrder(root).Count(), 256 * 1024);
        thread.Start();
        thread.Join();

        Assert.Equal(100_000, seen);
    }

    private static PlanNode Node(int id, params PlanNode[] children)
    {
        var node = new PlanNode { NodeId = id };
        node.Children.AddRange(children);
        return node;
    }
}
