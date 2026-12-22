using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.LogicalTree;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #835: benefit scores, statement text, line breaks and operators that waited.
/// </summary>
public class ReportsAndAdviceTests
{
    // ---- statement level UDF findings get a benefit ----------------------------------------------

    [Theory]
    [InlineData(950, 95.0)]
    [InlineData(1500, 100.0)]
    public void StatementLevelUdfFinding_IsScoredFromTheUdfsElapsedTime(long udfElapsedMs, double expected)
    {
        var stmt = new PlanStatement
        {
            StatementText = "SELECT dbo.f(c) FROM dbo.t;",
            QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = 1000, CpuTimeMs = 900 },
            QueryUdfElapsedTimeMs = udfElapsedMs,
            QueryUdfCpuTimeMs = 100
        };
        var plan = PlanOf(stmt);
        PlanAnalyzer.Analyze(plan);
        BenefitScorer.Score(plan);

        var warning = Assert.Single(stmt.PlanWarnings, w => w.WarningType == "UDF Execution");
        Assert.Equal(expected, warning.MaxBenefitPercent);
    }

    // ---- RESERVED_MEMORY_ALLOCATION_EXT is an external wait --------------------------------------

    [Theory]
    [InlineData("MEMORY_ALLOCATION_EXT")]
    [InlineData("RESERVED_MEMORY_ALLOCATION_EXT")]
    public void MemoryAllocationWaits_CountAsExternal(string waitType)
    {
        var stmt = new PlanStatement
        {
            StatementText = "SELECT 1;",
            QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = 1000, CpuTimeMs = 900 },
            WaitStats = { new WaitStatInfo { WaitType = waitType, WaitTimeMs = 250, WaitCount = 10 } }
        };

        var result = ResultMapper.Map(PlanOf(stmt), "x");

        Assert.Equal(250, result.Statements[0].QueryTime!.ExternalWaitMs);
    }

    // ---- the text report has real line breaks ----------------------------------------------------

    private static string MultiLineReport()
    {
        var stmt = new PlanStatement { StatementText = "SELECT 1;" };
        stmt.PlanWarnings.Add(new PlanWarning
        {
            WarningType = "Some Finding",
            Severity = PlanWarningSeverity.Warning,
            Message = "First line.\nPredicate: a = 1\n\nLast line.",
            ActionableFix = "Do this.\r\nThen that."
        });
        return TextFormatter.Format(ResultMapper.Map(PlanOf(stmt), "x"));
    }

    [Fact]
    public void TextReport_BreaksAMultiLineFindingIntoIndentedLines()
    {
        var text = MultiLineReport();

        Assert.DoesNotContain('\x1F', text);
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var head = lines.FindIndex(l => l.EndsWith("Some Finding: First line.", StringComparison.Ordinal));
        Assert.True(head >= 0, text);
        var indent = TextFormatter.ContinuationIndent;
        Assert.Equal(
            new[]
            {
                indent + "Predicate: a = 1",
                indent,
                indent + "Last line.",
                "    Fix: Do this.",
                indent + "Then that."
            },
            lines.GetRange(head + 1, 5));
    }

    [Fact]
    public void TextRenderer_KeepsAMultiLineFindingInOneBlock()
    {
        var report = MultiLineReport();

        HeadlessUi.Run(() =>
        {
            var panel = AdviceContentBuilder.Build(report);

            var finding = Assert.Single(
                panel.GetLogicalDescendants().OfType<Border>()
                    .Select(b => b.Child).OfType<SelectableTextBlock>(),
                b => InlineText(b).Contains("Some Finding", StringComparison.Ordinal));
            Assert.Contains("First line.\nPredicate: a = 1\nLast line.", InlineText(finding));
        });
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void TextReport_UsesTheWritersOwnLineBreakInsideAFinding(string newLine)
    {
        var stmt = new PlanStatement { StatementText = "SELECT 1;" };
        stmt.PlanWarnings.Add(new PlanWarning
        {
            WarningType = "Some Finding",
            Severity = PlanWarningSeverity.Warning,
            Message = "First line.\r\nSecond line.\nThird line.",
            ActionableFix = "Do this.\nThen that."
        });
        var result = ResultMapper.Map(PlanOf(stmt), "x");
        var warning = Assert.Single(result.Statements[0].Warnings);
        warning.IsSuppressed = true;
        warning.SuppressionReason = "Known.\r\nAccepted.";
        using var writer = new StringWriter { NewLine = newLine };

        TextFormatter.WriteText(result, writer);

        var text = writer.ToString();
        Assert.Equal(text, text.Replace("\r\n", "\n").Replace("\n", newLine));
        Assert.Contains("[suppressed: Known. Accepted.]", text);
        Assert.Contains("Second line." + newLine + TextFormatter.ContinuationIndent + "Third line.", text);
    }

    private static string InlineText(SelectableTextBlock block) =>
        string.Concat(block.Inlines?.OfType<Run>().Select(r => r.Text) ?? []);

    // ---- a caller's text is never shown as a statement's full text -------------------------------

    private static readonly string LongStatement =
        "SELECT c FROM dbo.t WHERE name = '" + new string('x', PlanStatement.TruncationLengthThreshold);

    [Theory]
    [InlineData("EXEC dbo.p;")]
    [InlineData("SELECT something_else FROM dbo.t;")]
    public void TruncatedProcedureStatement_KeepsItsOwnText(string captured)
    {
        var plan = Analyzed(new PlanStatement { StatementText = LongStatement });

        var statement = Assert.Single(
            ResultMapper.Map(plan, "x", capturedQueryText: captured).Statements);

        Assert.Equal(LongStatement, statement.StatementText);
        var warning = Assert.Single(statement.Warnings, w => w.Type == "Truncated Query Text");
        Assert.DoesNotContain("complete query", warning.Message);
    }

    [Fact]
    public void TruncatedStatement_IsRecoveredFromABatchThatHoldsIt()
    {
        var plan = Analyzed(new PlanStatement { StatementText = LongStatement.Replace(" WHERE", "\nWHERE") });
        var captured = "SET NOCOUNT ON;\r\n" + LongStatement.Replace(" WHERE", "\r\nWHERE") + "';";

        var statement = Assert.Single(
            ResultMapper.Map(plan, "x", capturedQueryText: captured).Statements);

        Assert.Equal(captured, statement.StatementText);
    }

    /// <summary>
    /// A plan as SQL Server 2022 returned it, with the batch that ran. The server cut the statement
    /// at 3,999 characters, in the middle of a comment, and changed nothing else in it. The batch has
    /// quotes, markup characters, accents, tabs and trailing spaces.
    /// </summary>
    [Fact]
    public void ARealTruncatedPlan_IsRecoveredFromTheBatchThatRan()
    {
        var batch = File.ReadAllText(Path.Combine("Plans", "Truncated", "long_statement.sql"));
        var plan = PlanTestHelper.LoadAndAnalyze(Path.Combine("Truncated", "long_statement.sqlplan"));
        Assert.Equal(3999, PlanTestHelper.FirstStatement(plan).StatementText.Length);

        var statement = Assert.Single(
            ResultMapper.Map(plan, "x", capturedQueryText: batch).Statements);

        Assert.Equal(batch, statement.StatementText);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("EXEC dbo.p; --", false)]
    public void ForcedParameterizedStatement_IsRecoveredOnlyFromABatchThatRunsNothingElse(
        string lead, bool recovered)
    {
        var planText = "select c from dbo . t where id = @0 " + new string('x', PlanStatement.TruncationLengthThreshold);
        var stmt = new PlanStatement { StatementText = planText };
        stmt.Parameters.Add(new PlanParameter { Name = "@0", CompiledValue = "(5)" });
        var batch = "SELECT c FROM dbo.t WHERE id = 5 /* " + new string('y', planText.Length) + " */";
        var captured = lead.Length == 0 ? batch : "EXEC dbo.p;\n" + batch;

        var statement = Assert.Single(
            ResultMapper.Map(Analyzed(stmt), "x", capturedQueryText: captured).Statements);

        Assert.Equal(recovered, statement.StatementText == captured);
    }

    // ---- a recovered batch keeps its own declarations --------------------------------------------

    [Theory]
    [InlineData("DECLARE @id int = 5;\n")]
    [InlineData("DECLARE @other int, @id int;\nSET @id = 5;\n")]
    [InlineData("declare @other numeric(10, 2) = (select max(c) from dbo.t) declare @id as int = 5\n")]
    public void RecoveredBatch_KeepsTheDeclarationOfAParameter(string declarations)
    {
        var planText = "SELECT c FROM dbo.t WHERE id = @id AND name = '" + new string('x', PlanStatement.TruncationLengthThreshold);
        var stmt = new PlanStatement { StatementText = planText };
        stmt.Parameters.Add(new PlanParameter { Name = "@id", CompiledValue = "(5)", RuntimeValue = "(5)" });
        var captured = declarations + planText + "';";

        var statement = Assert.Single(
            ResultMapper.Map(Analyzed(stmt), "x", capturedQueryText: captured).Statements);

        Assert.Equal(captured, statement.StatementText);
        Assert.Null(statement.ParameterizedStatementText);
    }

    [Fact]
    public void RecoveredBatch_StillGetsValuesForNamesItDoesNotDeclare()
    {
        var planText = "SELECT c, @p FROM dbo.t WHERE id = @id AND name = '" + new string('x', PlanStatement.TruncationLengthThreshold);
        var stmt = new PlanStatement { StatementText = planText };
        stmt.Parameters.Add(new PlanParameter { Name = "@id", CompiledValue = "(5)" });
        stmt.Parameters.Add(new PlanParameter { Name = "@p", CompiledValue = "(7)" });
        // @p follows @id in a SELECT, not in the DECLARE list.
        var captured = "DECLARE @id int = 5 SELECT @id, @p;\n" + planText + "';";

        var statement = Assert.Single(
            ResultMapper.Map(Analyzed(stmt), "x", capturedQueryText: captured).Statements);

        Assert.Equal(captured.Replace("@p", "7"), statement.StatementText);
    }

    // ---- an operator that waited is an expensive operator ----------------------------------------

    private static PlanStatement BlockedSeek()
    {
        var seek = new PlanNode
        {
            NodeId = 1,
            PhysicalOp = "Clustered Index Seek",
            LogicalOp = "Clustered Index Seek",
            HasActualStats = true,
            ActualExecutions = 1,
            ActualRows = 1,
            ActualElapsedMs = 30_000,
            ActualCPUMs = 0
        };
        return new PlanStatement
        {
            StatementText = "SELECT 1;",
            RootNode = seek,
            QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = 30_001, CpuTimeMs = 1 }
        };
    }

    [Fact]
    public void ExpensiveOperators_IncludeAnOperatorThatOnlyWaited()
    {
        var result = ResultMapper.Map(PlanOf(BlockedSeek()), "x");

        var text = TextFormatter.Format(result, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("Expensive operators:", text);
        Assert.Contains("30,000ms elapsed", text);

        var card = Assert.Single(AdviceContentBuilder.ExpensiveOperatorLines(result.Statements[0]));
        Assert.Contains("Clustered Index Seek", card.Item1);

        var session = new PlanSession
        {
            SessionId = "blocked",
            Label = "blocked.sqlplan",
            Source = "blocked.sqlplan",
            Plan = new ParsedPlan(),
            Analysis = result
        };
        var ranked = new PlanOperations(new InMemoryPlanCatalog())
            .GetExpensiveOperators(session, top: 5, TestContext.Current.CancellationToken);
        Assert.Equal("own_time_ms", ranked.RankedBy);
        Assert.Equal(1, Assert.Single(ranked.Operators).NodeId);
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static ParsedPlan PlanOf(PlanStatement statement) =>
        new() { Batches = [new PlanBatch { Statements = [statement] }] };

    private static ParsedPlan Analyzed(PlanStatement statement)
    {
        var plan = PlanOf(statement);
        PlanAnalyzer.Analyze(plan);
        return plan;
    }
}
