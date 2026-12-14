using System.Text;
using System.Xml;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The XML limits bound the text of a plan, not the objects the parser builds from it. These pin
/// three bounds on those objects: a statement nested in another is parsed once, the parser stops
/// at a count of statements and operators, and a statement's module path has a fixed size. Every
/// plan here is built in code, by a loop that nests elements, and the asserts are on counts and
/// on a refused result, never on memory.
/// </summary>
public sealed class ParserMemoryBoundTests
{
    private const string Open = "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\">";
    private const string Close = "</ShowPlanXML>";

    /// <summary>
    /// A plan with no Batch element whose statements nest through StoredProc and Statements,
    /// <paramref name="levels"/> deep, with <paramref name="leafOperators"/> operators under the
    /// innermost one.
    /// </summary>
    private static string FallbackChain(int levels, int leafOperators = 0)
    {
        var xml = new StringBuilder(Open);
        for (var level = 0; level < levels; level++)
            xml.Append("<StmtSimple StatementText=\"EXEC p\"><StoredProc ProcName=\"p\"><Statements>");
        xml.Append("<StmtSimple StatementText=\"SELECT 1\" StatementType=\"SELECT\"><QueryPlan><RelOp NodeId=\"0\"><Concat>");
        for (var op = 0; op < leafOperators; op++)
            xml.Append("<RelOp NodeId=\"1\" />");
        xml.Append("</Concat></RelOp></QueryPlan></StmtSimple>");
        for (var level = 0; level < levels; level++)
            xml.Append("</Statements></StoredProc></StmtSimple>");
        xml.Append(Close);
        return xml.ToString();
    }

    private static int CountNodes(PlanNode node)
    {
        var count = 0;
        var pending = new Stack<PlanNode>();
        pending.Push(node);
        while (pending.TryPop(out var current))
        {
            count++;
            foreach (var child in current.Children)
                pending.Push(child);
        }
        return count;
    }

    [Fact]
    public void FallbackStatementsNestedInAStatementAreParsedOnce()
    {
        const int levels = 50;

        var plan = ShowPlanParser.Parse(FallbackChain(levels));

        Assert.Null(plan.ParseError);
        // One root: the outermost statement. The statements below it are its procedure bodies' and are not roots of their own.
        var batch = Assert.Single(plan.Batches);
        Assert.Single(batch.Statements);
        // levels EXEC statements and the SELECT, each listed once.
        Assert.Equal(levels + 1, PlanStatements.EnumerateAll(plan).Count());
    }

    [Fact]
    public void ANestedFallbackChainAtTheDepthLimitParsesLinearly()
    {
        const int levels = ShowPlanParser.MaxParseDepth - 1;

        var plan = ShowPlanParser.Parse(FallbackChain(levels));

        Assert.Null(plan.ParseError);
        // Parsing each statement once per ancestor made this chain 500,000 statements.
        Assert.Equal(levels + 1, PlanStatements.EnumerateAll(plan).Count());
    }

    [Fact]
    public void OperatorsUnderANestedFallbackStatementAreNotRepeatedPerAncestor()
    {
        const int levels = 600;
        const int leafOperators = 200;

        var plan = ShowPlanParser.Parse(FallbackChain(levels, leafOperators));

        Assert.Null(plan.ParseError);
        var operators = PlanStatements.EnumerateAll(plan)
            .Where(statement => statement.RootNode is not null)
            .Sum(statement => CountNodes(statement.RootNode!));
        // The EXEC statements each have one synthetic root node, and the SELECT has its synthetic
        // root, its RelOp and the leaves. Repeating it per ancestor would be 600 times as many leaves.
        Assert.Equal(levels + 1 + 1 + leafOperators, operators);
    }

    [Fact]
    public void ATopLevelFallbackStatementsAreAllKept()
    {
        var xml = new StringBuilder(Open);
        for (var i = 0; i < 3; i++)
            xml.Append("<QueryPlan><StmtSimple StatementText=\"SELECT 1\" StatementType=\"SELECT\" /></QueryPlan>");
        xml.Append(Close);

        var plan = ShowPlanParser.Parse(xml.ToString());

        Assert.Null(plan.ParseError);
        Assert.Equal(3, PlanStatements.EnumerateAll(plan).Count());
    }

    [Fact]
    public void AStatementCountPastTheLimitIsRefusedByTheParse()
    {
        var xml = new StringBuilder(Open + "<BatchSequence><Batch><Statements>");
        for (var i = 0; i <= ShowPlanParser.MaxParsedStatements; i++)
            xml.Append("<StmtSimple />");
        xml.Append("</Statements></Batch></BatchSequence>" + Close);

        var plan = ShowPlanParser.Parse(xml.ToString());

        Assert.NotNull(plan.ParseError);
        Assert.Contains("statements", plan.ParseError);
    }

    [Fact]
    public void AnOperatorCountPastTheLimitIsRefusedByTheParse()
    {
        var xml = new StringBuilder(Open
            + "<BatchSequence><Batch><Statements><StmtSimple StatementType=\"SELECT\"><QueryPlan><RelOp NodeId=\"0\"><Concat>");
        for (var i = 0; i < ShowPlanParser.MaxParsedOperators; i++)
            xml.Append("<RelOp/>");
        xml.Append("</Concat></RelOp></QueryPlan></StmtSimple></Statements></Batch></BatchSequence>" + Close);

        var plan = ShowPlanParser.Parse(xml.ToString());

        Assert.NotNull(plan.ParseError);
        Assert.Contains("operators", plan.ParseError);
    }

    private static string CursorPlan(string statementText, int operations)
    {
        var xml = new StringBuilder(Open + "<BatchSequence><Batch><Statements>");
        xml.Append($"<StmtCursor StatementText=\"{statementText}\"><CursorPlan CursorName=\"c\">");
        for (var op = 0; op < operations; op++)
            xml.Append("<Operation OperationType=\"FetchQuery\"><QueryPlan><RelOp NodeId=\"0\" /></QueryPlan></Operation>");
        xml.Append("</CursorPlan></StmtCursor></Statements></Batch></BatchSequence>" + Close);
        return xml.ToString();
    }

    [Fact]
    public void ACursorWhoseOperationsShareAHugeStatementTextIsRefusedByTheParse()
    {
        // One text under the plan size limit, handed to every Operation's statement: 10 x 4M characters.
        var text = new string('x', 4_000_000);
        var xml = CursorPlan(text, operations: 10);
        Assert.True(xml.Length < PlanXml.MaxCharacters);

        var plan = ShowPlanParser.Parse(xml);

        Assert.NotNull(plan.ParseError);
        Assert.Contains("statement text", plan.ParseError);
    }

    [Fact]
    public void AMultiOperationCursorWithAnOrdinaryStatementTextStillParses()
    {
        // No fixture plan has a cursor, so this is built in code: three Operations, one statement each.
        var plan = ShowPlanParser.Parse(CursorPlan("DECLARE c CURSOR FOR SELECT 1", operations: 3));

        Assert.Null(plan.ParseError);
        var statements = PlanStatements.EnumerateAll(plan).ToList();
        Assert.Equal(3, statements.Count);
        Assert.All(statements, statement => Assert.Equal("DECLARE c CURSOR FOR SELECT 1", statement.StatementText));
    }

    [Fact]
    public void ThePathOfADeeplyNestedStatementHasAFixedSize()
    {
        const int levels = 400;
        var name = new string('n', 100);
        var xml = new StringBuilder(Open + "<BatchSequence><Batch><Statements>");
        for (var level = 0; level < levels; level++)
            xml.Append($"<StmtSimple StatementText=\"EXEC\"><StoredProc ProcName=\"{name}{level}\"><Statements>");
        xml.Append("<StmtSimple StatementText=\"SELECT 1\" />");
        for (var level = 0; level < levels; level++)
            xml.Append("</Statements></StoredProc></StmtSimple>");
        xml.Append("</Statements></Batch></BatchSequence>" + Close);

        var plan = ShowPlanParser.Parse(xml.ToString());

        Assert.Null(plan.ParseError);
        var entries = PlanStatements.EnumerateAllWithContainer(plan).ToList();
        Assert.Equal(levels + 1, entries.Count);
        Assert.All(entries, entry => Assert.True(
            (entry.ContainerPath?.Length ?? 0) <= PlanStatements.MaxContainerPathLength));
        // The cut keeps the innermost module, the one that says where the statement is.
        var innermost = entries[^1].ContainerPath!;
        Assert.StartsWith("...", innermost);
        Assert.EndsWith($"{name}{levels - 1}", innermost);
    }

    [Fact]
    public void AModuleNameLongerThanTheCapIsCutToIt()
    {
        var name = new string('n', PlanStatements.MaxContainerPathLength * 4);
        var xml = Open + "<BatchSequence><Batch><Statements>"
            + $"<StmtSimple StatementText=\"EXEC\"><StoredProc ProcName=\"{name}\"><Statements><StmtSimple StatementText=\"SELECT 1\" /></Statements></StoredProc></StmtSimple>"
            + "</Statements></Batch></BatchSequence>" + Close;

        var plan = ShowPlanParser.Parse(xml);

        var path = PlanStatements.EnumerateAllWithContainer(plan).Last().ContainerPath;
        Assert.NotNull(path);
        Assert.Equal(PlanStatements.MaxContainerPathLength, path!.Length);
    }

    [Fact]
    public void ShortNestedModuleNamesStillJoinInFull()
    {
        var xml = Open + "<BatchSequence><Batch><Statements>"
            + "<StmtSimple StatementText=\"EXEC\"><StoredProc ProcName=\"dbo.Outer\"><Statements>"
            + "<StmtSimple StatementText=\"EXEC\"><StoredProc ProcName=\"dbo.Inner\"><Statements><StmtSimple StatementText=\"SELECT 1\" /></Statements></StoredProc></StmtSimple>"
            + "</Statements></StoredProc></StmtSimple>"
            + "</Statements></Batch></BatchSequence>" + Close;

        var plan = ShowPlanParser.Parse(xml);

        Assert.Equal("dbo.Outer > dbo.Inner", PlanStatements.EnumerateAllWithContainer(plan).Last().ContainerPath);
    }

    [Fact]
    public void AFileOverTheByteCeilingIsRefusedBeforeItIsRead()
    {
        var path = Path.Combine(Path.GetTempPath(), $"planxml-{Guid.NewGuid():N}.sqlplan");
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew))
                stream.SetLength(PlanXml.MaxFileBytes + 1);

            var error = Assert.Throws<XmlException>(() => PlanXml.ReadFile(path));

            Assert.Contains("size limit", error.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AFileOfTooManyCharactersIsRefusedWhileItIsRead()
    {
        var path = Path.Combine(Path.GetTempPath(), $"planxml-{Guid.NewGuid():N}.sqlplan");
        try
        {
            // Under the byte ceiling, over the character limit by one.
            File.WriteAllText(path, new string(' ', PlanXml.MaxCharacters + 1));

            var error = Assert.Throws<XmlException>(() => PlanXml.ReadFile(path));

            Assert.Contains("size limit", error.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AUtf16FileAtTheCharacterLimitIsStillRead()
    {
        var path = Path.Combine(Path.GetTempPath(), $"planxml-{Guid.NewGuid():N}.sqlplan");
        try
        {
            // SSMS saves plans as UTF-16: this is 32 MiB on disk, twice the characters.
            File.WriteAllText(path, new string(' ', PlanXml.MaxCharacters), Encoding.Unicode);
            Assert.True(new FileInfo(path).Length > PlanXml.MaxCharacters);

            var text = PlanXml.ReadFile(path);

            Assert.Equal(PlanXml.MaxCharacters, text.Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task StandardInputPastTheCharacterLimitIsRefusedWhileItIsRead()
    {
        using var reader = new StringReader(new string(' ', PlanXml.MaxCharacters + 1));

        var error = await Assert.ThrowsAsync<XmlException>(
            () => PlanXml.ReadLimitedAsync(reader, TestContext.Current.CancellationToken));

        Assert.Contains("size limit", error.Message);
    }

    [Fact]
    public void AFileReadsTheSameAsReadAllText()
    {
        var path = Path.Combine(Path.GetTempPath(), $"planxml-{Guid.NewGuid():N}.sqlplan");
        try
        {
            File.WriteAllText(path, FallbackChain(3), Encoding.Unicode);

            Assert.Equal(File.ReadAllText(path), PlanXml.ReadFile(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
