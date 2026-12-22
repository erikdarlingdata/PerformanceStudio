using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using PlanViewer.Web;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Deeply nested plans in the web viewer. Blazor WebAssembly's stack is 1 MB and a stack overflow
/// there ends the page, so the page refuses statements nested past what it was measured to hold,
/// and it draws the operator tree without recursion.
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

    private static string Nested(string open, string close, int levels)
    {
        var xml = new StringBuilder($"<ShowPlanXML xmlns=\"{Showplan}\" Version=\"1.6\"><BatchSequence><Batch><Statements>");
        for (var i = 0; i < levels; i++)
            xml.Append(open);
        xml.Append("<StmtSimple StatementText=\"SELECT 1\" StatementType=\"SELECT\" />");
        for (var i = 0; i < levels; i++)
            xml.Append(close);
        return xml.Append("</Statements></Batch></BatchSequence></ShowPlanXML>").ToString();
    }

    [Theory]
    [InlineData(IfBlock, EndIfBlock)]
    [InlineData(ProcBody, EndProcBody)]
    public void StatementsNestedToTheViewersLimitParse(string open, string close)
    {
        var plan = PlanViewFormat.ParseForViewer(Nested(open, close, PlanViewFormat.MaxStatementNesting));

        Assert.Null(plan.ParseError);
        Assert.Contains(PlanStatements.EnumerateAll(plan), s => s.StatementText == "SELECT 1");
    }

    [Theory]
    [InlineData(IfBlock, EndIfBlock)]
    [InlineData(ProcBody, EndProcBody)]
    public void StatementsNestedPastTheViewersLimitGetAPlainMessage(string open, string close)
    {
        var xml = Nested(open, close, PlanViewFormat.MaxStatementNesting + 1);

        var plan = PlanViewFormat.ParseForViewer(xml);

        Assert.NotNull(plan.ParseError);
        Assert.Equal(PlanViewFormat.TooDeepForViewerMessage,
            PlanViewFormat.PlanParseErrorMessage(xml, plan.ParseError));
        // The limit is the viewer's alone
        Assert.Null(ShowPlanParser.Parse(xml).ParseError);
    }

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
