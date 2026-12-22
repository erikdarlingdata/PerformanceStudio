using System.Text;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

public sealed class PlanOperationsTests
{
    [Fact]
    public async Task ParseAsync_ObservesCancellationBeforeCostComputation()
    {
        var xml = await File.ReadAllTextAsync(
            Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan")),
            TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ShowPlanParser.ParseAsync(xml, cancellation.Token, cancellation.Cancel));
    }

    [Fact]
    public void AdmitSnapshot_EnforcesSessionLimitAndReleasesCapacityOnClose()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        for (var index = 0; index < PlanOperations.DefaultMaxSessions; index++)
            operations.AdmitSnapshot(CreateDetachedSession($"snapshot-{index}"), 0, TestContext.Current.CancellationToken);

        Assert.Throws<InvalidOperationException>(
            () => operations.AdmitSnapshot(
                CreateDetachedSession("snapshot-rejected"),
                0,
                TestContext.Current.CancellationToken));
        Assert.True(operations.Close("snapshot-0"));
        operations.AdmitSnapshot(
            CreateDetachedSession("snapshot-replacement"),
            0,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public void AdmitSnapshot_ReleasesRetainedEstimateWhenClosed()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        const long retainedSourceBytes = 15L * 1024 * 1024;
        operations.AdmitSnapshot(
            CreateDetachedSession("retained-1"),
            retainedSourceBytes,
            TestContext.Current.CancellationToken);
        operations.AdmitSnapshot(
            CreateDetachedSession("retained-2"),
            retainedSourceBytes,
            TestContext.Current.CancellationToken);

        Assert.Throws<InvalidOperationException>(
            () => operations.AdmitSnapshot(
                CreateDetachedSession("retained-3"),
                retainedSourceBytes,
                TestContext.Current.CancellationToken));
        Assert.True(operations.Close("retained-1"));
        operations.AdmitSnapshot(
            CreateDetachedSession("retained-3"),
            retainedSourceBytes,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task OpenAsync_LoadsAnalyzesAndRegistersAPlanFile()
    {
        var catalog = new InMemoryPlanCatalog();
        var operations = new PlanOperations(catalog);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));

        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

        Assert.Matches("^row_goal_plan-[0-9a-f]{12}$", opened.SessionId);
        Assert.Equal("row_goal_plan.sqlplan", opened.Label);
        Assert.Equal(1, opened.StatementCount);
        // The plan's one finding is an info finding, which is not counted as a warning (#929).
        Assert.Equal(0, opened.WarningCount);
        var session = catalog.GetSession(opened.SessionId);
        Assert.NotNull(session);
        Assert.Equal("row_goal_plan.sqlplan", session.Source);
        Assert.NotNull(session.Analysis);
        Assert.Empty(session.Plan.Batches);
    }

    [Fact]
    public async Task GetAnalysis_UsesTheSnapshotCapturedAtRegistration()
    {
        var catalog = new InMemoryPlanCatalog();
        var operations = new PlanOperations(catalog);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);
        var session = Assert.IsType<PlanViewer.Core.Models.PlanSession>(catalog.GetSession(opened.SessionId));

        Assert.Empty(session.Plan.Batches);
        var captured = operations.GetAnalysis(session);
        session.Plan.Batches.Clear();
        var afterMutation = operations.GetAnalysis(session);

        Assert.Same(captured, afterMutation);
        Assert.Equal(1, afterMutation.Summary.TotalStatements);
        Assert.Equal(1, afterMutation.Summary.InfoFindings);
    }

    [Fact]
    public async Task GetSummary_ReturnsAConciseTypedProjection()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

        var summary = operations.GetSummary(opened.SessionId);

        Assert.Equal(opened.SessionId, summary.SessionId);
        Assert.Equal(1, summary.TotalStatements);
        Assert.Equal(0, summary.TotalWarnings);
        Assert.Equal(1, summary.InfoFindings);
        Assert.Equal(0, summary.CriticalWarnings);
        Assert.False(summary.HasActualStats);
        Assert.Contains("Row Goal", summary.WarningTypes);
    }

    [Fact]
    public async Task GetWarnings_BoundsTheReturnedItemsAndReportsTruncation()
    {
        var catalog = new InMemoryPlanCatalog();
        var operations = new PlanOperations(catalog);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);
        var session = Assert.IsType<PlanViewer.Core.Models.PlanSession>(catalog.GetSession(opened.SessionId));
        var analysis = Assert.IsType<PlanViewer.Core.Output.AnalysisResult>(session.Analysis);
        var statement = Assert.Single(analysis.Statements);
        statement.Warnings = Enumerable.Range(0, PlanOperations.DefaultMaxWarningResults + 1)
            .Select(index => new PlanViewer.Core.Output.WarningResult
            {
                Type = $"warning-{index}",
                Severity = "Warning",
                Message = new string('x', PlanOperations.DefaultMaxResponseTextLength + 1)
            })
            .ToList();
        statement.OperatorTree = null;

        var result = operations.GetWarnings(session, severity: null, TestContext.Current.CancellationToken);

        Assert.Equal(PlanOperations.DefaultMaxWarningResults + 1, result.WarningCount);
        Assert.Equal(PlanOperations.DefaultMaxWarningResults, result.ReturnedWarningCount);
        Assert.Equal(PlanOperations.DefaultMaxWarningResults, result.Warnings.Count);
        Assert.True(result.Truncated);
        Assert.All(result.Warnings, warning =>
            Assert.True(warning.Message.Length <= PlanOperations.DefaultMaxResponseTextLength + 17));
    }

    [Fact]
    public async Task GetWarnings_FiltersAllStatementAndOperatorWarningsBySeverity()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

        var warnings = operations.GetWarnings(opened.SessionId, "info", TestContext.Current.CancellationToken);

        var warning = Assert.Single(warnings.Warnings);
        // An info finding is counted apart from critical and warning findings (#929).
        Assert.Equal(0, warnings.WarningCount);
        Assert.Equal(0, warnings.ReturnedWarningCount);
        Assert.Equal(1, warnings.InfoCount);
        Assert.Equal(1, warnings.ReturnedInfoCount);
        Assert.False(warnings.Truncated);
        Assert.Equal("Info", warning.Severity);
        Assert.Equal("Row Goal", warning.Type);
        Assert.NotNull(warning.NodeId);
        Assert.NotEmpty(warning.Statement);
    }


    [Fact]
    public async Task GetExpensiveOperators_RanksEstimatedPlansByCostAndHonorsTop()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

        var result = operations.GetExpensiveOperators(opened.SessionId, 1, TestContext.Current.CancellationToken);

        Assert.Equal("estimated_cost", result.RankedBy);
        var item = Assert.Single(result.Operators);
        Assert.Equal("Index Scan", item.PhysicalOp);
        Assert.Equal(80, item.CostPercent);
    }


    [Fact]
    public async Task GetExpensiveOperators_RanksAnEstimatedPlanByOwnCostAcrossStatements()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.GetFullPath(Path.Combine("Plans", "exec_stored_procedure_plan.sqlplan"));
        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

        var result = operations.GetExpensiveOperators(opened.SessionId, 5, TestContext.Current.CancellationToken);

        Assert.Equal("Sort", result.Operators[0].PhysicalOp);
        Assert.True(result.Operators[0].EstimatedCost > 1);
        var costs = result.Operators.Select(item => item.EstimatedCost).ToList();
        Assert.Equal(costs.OrderByDescending(cost => cost), costs);
    }

    [Fact]
    public void GetExpensiveOperators_UsesOwnTimeAndKeepsStableTies()
    {
        var firstTie = new PlanViewer.Core.Output.OperatorResult
        {
            NodeId = 2,
            PhysicalOp = "First tie",
            ActualElapsedMs = 10,
            OwnElapsedMs = 10,
            CostPercent = 1
        };
        var secondTie = new PlanViewer.Core.Output.OperatorResult
        {
            NodeId = 3,
            PhysicalOp = "Second tie",
            ActualElapsedMs = 10,
            OwnElapsedMs = 10,
            CostPercent = 99
        };
        var root = new PlanViewer.Core.Output.OperatorResult
        {
            NodeId = 1,
            PhysicalOp = "Root",
            ActualElapsedMs = 1,
            CostPercent = 100,
            Children = [firstTie, secondTie]
        };
        var session = new PlanViewer.Core.Models.PlanSession
        {
            SessionId = "actual-ranking",
            Label = "actual.sqlplan",
            Source = "actual.sqlplan",
            Plan = new PlanViewer.Core.Models.ParsedPlan(),
            Analysis = new PlanViewer.Core.Output.AnalysisResult
            {
                Statements =
                [
                    new PlanViewer.Core.Output.StatementResult
                    {
                        StatementText = "SELECT 1",
                        OperatorTree = root
                    }
                ]
            }
        };
        var operations = new PlanOperations(new InMemoryPlanCatalog());

        var result = operations.GetExpensiveOperators(session, top: 2, TestContext.Current.CancellationToken);

        Assert.Equal("own_time_ms", result.RankedBy);
        Assert.Equal([2, 3], result.Operators.Select(item => item.NodeId));
    }


    private static async Task<(PlanOperations Operations, PlanViewer.Core.Models.PlanSession Session)> OpenFixtureAsync(string planFile)
    {
        var catalog = new InMemoryPlanCatalog();
        var operations = new PlanOperations(catalog);
        var opened = await operations.OpenAsync(
            Path.GetFullPath(Path.Combine("Plans", planFile)), TestContext.Current.CancellationToken);
        var session = Assert.IsType<PlanViewer.Core.Models.PlanSession>(catalog.GetSession(opened.SessionId));
        return (operations, session);
    }

    private static List<int> ExpensiveOperatorNodeIdsFromText(string text)
    {
        var ids = new List<int>();
        var lines = text.Split('\n');
        var at = Array.FindIndex(lines, l => l.TrimEnd() == "Expensive operators:");
        Assert.True(at >= 0, "no Expensive operators section");
        for (var i = at + 1; i < lines.Length && lines[i].StartsWith("  "); i++)
        {
            var match = System.Text.RegularExpressions.Regex.Match(lines[i], @"^  \S.*\(Node (\d+)\):\s*$");
            if (match.Success)
                ids.Add(int.Parse(match.Groups[1].Value));
        }
        return ids;
    }

    [Theory]
    [InlineData("param-sniffing-posttypeid2.sqlplan")]
    [InlineData("case_predicate_plan.sqlplan")]
    public async Task GetExpensiveOperators_MatchesTheTextSummaryExpensiveOperators(string planFile)
    {
        var (operations, session) = await OpenFixtureAsync(planFile);
        var plan = PlanViewer.Core.Tests.PlanTestHelper.LoadAndAnalyze(planFile);
        var text = PlanViewer.Core.Output.TextFormatter.Format(PlanViewer.Core.Output.ResultMapper.Map(plan, planFile));

        var result = operations.GetExpensiveOperators(session, top: 5, TestContext.Current.CancellationToken);

        var expected = ExpensiveOperatorNodeIdsFromText(text);
        Assert.NotEmpty(expected);
        Assert.Equal("own_time_ms", result.RankedBy);
        Assert.Equal(expected, result.Operators.Select(item => item.NodeId));
        Assert.DoesNotContain(result.Operators, item => item.PhysicalOp == "Parallelism");
    }

    [Fact]
    public async Task GetExpensiveOperators_WorkerOutranksItsCumulativeParents()
    {
        var (operations, session) = await OpenFixtureAsync("case_predicate_plan.sqlplan");

        var result = operations.GetExpensiveOperators(session, top: 5, TestContext.Current.CancellationToken);

        var first = result.Operators[0];
        Assert.Equal(1, first.NodeId);
        Assert.Contains("Clustered Index Scan", first.PhysicalOp);
        Assert.True(first.OwnCpuMs > 0);
        Assert.DoesNotContain(result.Operators, item => item.PhysicalOp == "Parallelism");
    }

    [Fact]
    public async Task GetExpensiveOperators_RanksActualPlansByOwnTimeAndEstimatedPlansByCost()
    {
        var (operations, actual) = await OpenFixtureAsync("case_predicate_plan.sqlplan");
        Assert.Equal("own_time_ms",
            operations.GetExpensiveOperators(actual, top: 3, TestContext.Current.CancellationToken).RankedBy);

        var estimatedCatalog = new InMemoryPlanCatalog();
        var estimatedOps = new PlanOperations(estimatedCatalog);
        var opened = await estimatedOps.OpenAsync(
            Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan")), TestContext.Current.CancellationToken);
        Assert.Equal("estimated_cost",
            estimatedOps.GetExpensiveOperators(opened.SessionId, 3, TestContext.Current.CancellationToken).RankedBy);
    }
    [Fact]
    public async Task GetMissingIndexes_BoundsTheReturnedItemsAndReportsTruncation()
    {
        var catalog = new InMemoryPlanCatalog();
        var operations = new PlanOperations(catalog);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);
        var session = Assert.IsType<PlanViewer.Core.Models.PlanSession>(catalog.GetSession(opened.SessionId));
        var analysis = Assert.IsType<PlanViewer.Core.Output.AnalysisResult>(session.Analysis);
        var statement = Assert.Single(analysis.Statements);
        statement.MissingIndexes = Enumerable.Range(0, PlanOperations.DefaultMaxMissingIndexResults + 1)
            .Select(index => new PlanViewer.Core.Output.MissingIndexResult
            {
                Database = "database",
                SchemaName = "dbo",
                BareTable = $"table-{index}",
                Table = $"database.dbo.table-{index}",
                EqualityColumns = Enumerable.Repeat(new string('c', 600), 100).ToList(),
                CreateStatement = new string('x', PlanOperations.DefaultMaxResponseTextLength + 1)
            })
            .ToList();

        var result = operations.GetMissingIndexes(session, TestContext.Current.CancellationToken);

        Assert.Equal(PlanOperations.DefaultMaxMissingIndexResults + 1, result.MissingIndexCount);
        Assert.Equal(PlanOperations.DefaultMaxMissingIndexResults, result.ReturnedIndexCount);
        Assert.Equal(PlanOperations.DefaultMaxMissingIndexResults, result.Indexes.Count);
        Assert.True(result.Truncated);
        Assert.All(result.Indexes, index =>
        {
            Assert.True(index.CreateStatement.Length <= PlanOperations.DefaultMaxResponseTextLength + 17);
            Assert.True(index.EqualityColumns.Count <= 64);
            Assert.All(index.EqualityColumns, column => Assert.True(column.Length <= 512 + 17));
        });
    }

    [Fact]
    public async Task GetMissingIndexes_ReportsColumnTruncation()
    {
        var catalog = new InMemoryPlanCatalog();
        var operations = new PlanOperations(catalog);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);
        var session = Assert.IsType<PlanViewer.Core.Models.PlanSession>(catalog.GetSession(opened.SessionId));
        var statement = Assert.Single(Assert.IsType<PlanViewer.Core.Output.AnalysisResult>(session.Analysis).Statements);
        statement.MissingIndexes =
        [
            new PlanViewer.Core.Output.MissingIndexResult
            {
                BareTable = "wide-index",
                EqualityColumns = Enumerable.Range(0, 65).Select(index => $"column-{index}").ToList()
            }
        ];

        var result = operations.GetMissingIndexes(session, TestContext.Current.CancellationToken);

        Assert.True(result.Truncated);
        var item = Assert.Single(result.Indexes);
        Assert.True(item.ColumnsTruncated);
        Assert.Equal(64, item.EqualityColumns.Count);
    }

    [Fact]
    public async Task GetMissingIndexes_ReturnsStructuredSuggestions()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.GetFullPath(Path.Combine("Plans", "top_above_scan_plan.sqlplan"));
        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

        var result = operations.GetMissingIndexes(opened.SessionId, TestContext.Current.CancellationToken);

        Assert.Equal(opened.SessionId, result.SessionId);
        Assert.Equal(result.Indexes.Count, result.MissingIndexCount);
        var index = Assert.Single(result.Indexes);
        Assert.NotEmpty(index.Table);
        Assert.Contains("CREATE", index.CreateStatement, StringComparison.OrdinalIgnoreCase);
    }


    [Fact]
    public async Task OpenAsync_UsesUniqueSessionIdsForTheSameFile()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));

        var first = await operations.OpenAsync(path, TestContext.Current.CancellationToken);
        var second = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

        Assert.Matches("^row_goal_plan-[0-9a-f]{12}$", first.SessionId);
        Assert.Matches("^row_goal_plan-[0-9a-f]{12}$", second.SessionId);
        Assert.NotEqual(first.SessionId, second.SessionId);
    }

    [Fact]
    public async Task OpenAsync_BoundsTheHumanReadableSessionIdentity()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var source = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var directory = Directory.CreateTempSubdirectory("plan-long-id-");
        var path = Path.Combine(directory.FullName, $"{new string('a', 180)}.sqlplan");
        try
        {
            File.Copy(source, path);

            var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

            Assert.True(opened.SessionId.Length <= 61, opened.SessionId);
            Assert.Matches("^[a-z]{1,48}-[0-9a-f]{12}$", opened.SessionId);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OpenAsync_UsesPlanFallbackWhenTheTruncatedLabelHasNoReadableCharacters()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        var opened = await operations.OpenAsync(
            stream,
            $"{new string('.', 60)}.sqlplan",
            TestContext.Current.CancellationToken);

        Assert.Matches("^plan-[0-9a-f]{12}$", opened.SessionId);
    }

    [Fact]
    public async Task OpenAsync_RejectsMissingFiles()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var missing = Path.GetFullPath(Path.Combine("Plans", "missing.sqlplan"));

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => operations.OpenAsync(missing, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FiltersAndTop_RejectInvalidValues()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

        Assert.Throws<ArgumentException>(() => operations.GetWarnings(opened.SessionId, "urgent", TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentOutOfRangeException>(() => operations.GetExpensiveOperators(opened.SessionId, 0, TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentOutOfRangeException>(() => operations.GetExpensiveOperators(opened.SessionId, 101, TestContext.Current.CancellationToken));
    }


    [Fact]
    public async Task OpenAsync_AllocatesUniqueIdsAcrossConcurrentAdmissionWaves()
    {
        var catalog = new InMemoryPlanCatalog();
        var operations = new PlanOperations(catalog);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var sessionIds = new HashSet<string>(StringComparer.Ordinal);

        for (var wave = 0; wave < 4; wave++)
        {
            var opened = await Task.WhenAll(
                operations.OpenAsync(path, TestContext.Current.CancellationToken),
                operations.OpenAsync(path, TestContext.Current.CancellationToken));
            Assert.All(opened, result => Assert.True(sessionIds.Add(result.SessionId), result.SessionId));
        }

        Assert.Equal(8, sessionIds.Count);
        Assert.Equal(8, catalog.GetAllSessions().Count);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("list")]
    public async Task OpenAsync_ReservesLiteralCommandNamesInSessionIds(string reservedName)
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var source = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var directory = Directory.CreateTempSubdirectory("plan-id-");
        var path = Path.Combine(directory.FullName, $"{reservedName}.sqlplan");
        try
        {
            File.Copy(source, path);

            var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

            Assert.Matches($"^plan-{reservedName}-[0-9a-f]{{12}}$", opened.SessionId);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OpenAsync_SurfacesTheParserErrorForMalformedXml()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.Combine(Path.GetTempPath(), $"malformed-{Guid.NewGuid():N}.sqlplan");
        try
        {
            await File.WriteAllTextAsync(path, "<ShowPlanXML>", TestContext.Current.CancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => operations.OpenAsync(path, TestContext.Current.CancellationToken));

            Assert.Contains("XML", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Could not parse any statements", exception.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpenAsync_HonorsCancellationWithoutRegisteringASession()
    {
        var catalog = new InMemoryPlanCatalog();
        var operations = new PlanOperations(catalog);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => operations.OpenAsync(path, cancellation.Token));

        Assert.Empty(catalog.GetAllSessions());
    }

    [Fact]
    public async Task OpenAsync_RejectsPlansOverTheStatementComplexityBudget()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.Combine(Path.GetTempPath(), $"complex-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new System.Text.StringBuilder(
                "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements>");
            for (var id = 0; id <= PlanOperations.DefaultMaxStatements; id++)
            {
                xml.Append($"<StmtSimple StatementId=\"{id}\" StatementText=\"SELECT 1\" StatementSubTreeCost=\"0\" />");
            }
            xml.Append("</Statements></Batch></BatchSequence></ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => operations.OpenAsync(path, TestContext.Current.CancellationToken));

            Assert.Contains("statement complexity", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpenAsync_DoesNotReuseAClosedSessionIdentity()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var first = await operations.OpenAsync(path, TestContext.Current.CancellationToken);
        Assert.True(operations.Close(first.SessionId));

        var second = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

        Assert.NotEqual(first.SessionId, second.SessionId);
    }

    [Fact]
    public async Task OpenAsync_CountsNestedUdfStatementsAgainstTheComplexityBudget()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.Combine(Path.GetTempPath(), $"nested-complex-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new System.Text.StringBuilder(
                """<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan"><BatchSequence><Batch><Statements><StmtSimple StatementId="1" StatementText="SELECT dbo.f()"><QueryPlan /><UDF ProcName="f"><Statements>""");
            for (var id = 0; id < PlanOperations.DefaultMaxStatements; id++)
            {
                xml.Append($"""<StmtSimple StatementId="{id + 2}" StatementText="SELECT 1" StatementSubTreeCost="0" />""");
            }
            xml.Append("</Statements></UDF></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => operations.OpenAsync(path, TestContext.Current.CancellationToken));

            Assert.Contains("statement complexity", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpenAsync_RejectsFilesLargerThanTheDefaultBudget()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.Combine(Path.GetTempPath(), $"oversized-{Guid.NewGuid():N}.sqlplan");
        try
        {
            await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.SetLength(16 * 1024 * 1024 + 1);
            }

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => operations.OpenAsync(path, TestContext.Current.CancellationToken));

            Assert.Contains("exceeds", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpenAsync_RejectsMoreThanTheDefaultSessionBudget()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));

        for (var index = 0; index < 32; index++)
            await operations.OpenAsync(path, TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => operations.OpenAsync(path, TestContext.Current.CancellationToken));

        Assert.Contains("session limit", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsync_EnforcesTheSessionBudgetAtomicallyUnderConcurrency()
    {
        var catalog = new InMemoryPlanCatalog();
        var operations = new PlanOperations(catalog);
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        for (var index = 0; index < PlanOperations.DefaultMaxSessions - 1; index++)
        {
            catalog.Register(new PlanViewer.Core.Models.PlanSession
            {
                SessionId = $"seed-{index}",
                Label = $"seed-{index}.sqlplan",
                Source = $"seed-{index}.sqlplan",
                Plan = new PlanViewer.Core.Models.ParsedPlan()
            });
        }

        var admitted = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            try
            {
                await operations.OpenAsync(path, TestContext.Current.CancellationToken);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }));

        Assert.Single(admitted, value => value);
        Assert.Equal(PlanOperations.DefaultMaxSessions, catalog.GetAllSessions().Count);
    }

    [Fact]
    public async Task OpenAsync_BoundsEstimatedRetainedAnalysisMemoryByComplexity()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.Combine(Path.GetTempPath(), $"retained-complexity-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new System.Text.StringBuilder(
                "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements>");
            for (var id = 0; id < PlanOperations.DefaultMaxStatements; id++)
            {
                xml.Append($"<StmtSimple StatementId=\"{id}\" StatementText=\"SELECT 1\" StatementSubTreeCost=\"0\" />");
            }
            xml.Append("</Statements></Batch></BatchSequence></ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            var first = await operations.OpenAsync(path, TestContext.Current.CancellationToken);
            await operations.OpenAsync(path, TestContext.Current.CancellationToken);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => operations.OpenAsync(path, TestContext.Current.CancellationToken));

            Assert.Contains("retained-analysis", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(operations.Close(first.SessionId));
            await operations.OpenAsync(path, TestContext.Current.CancellationToken);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpenAsync_RejectsHighCardinalityAuxiliaryElementsByRetainedEstimate()
    {
        const int auxiliaryElementCount = 245_000;
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var path = Path.Combine(Path.GetTempPath(), $"retained-elements-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new System.Text.StringBuilder(
                "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements><StmtUseDb Database=\"db\">");
            for (var index = 0; index < auxiliaryElementCount; index++)
                xml.Append("<Element />");
            xml.Append("</StmtUseDb></Statements></Batch></BatchSequence></ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            var exception = await Assert.ThrowsAsync<PlanTooLargeException>(
                () => operations.OpenAsync(path, TestContext.Current.CancellationToken));

            Assert.Contains("retained-analysis", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpenAsync_RejectsFilesWithoutSqlPlanExtension()
    {
        var operations = new PlanOperations(new InMemoryPlanCatalog());
        var source = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var path = Path.Combine(Path.GetTempPath(), $"plan-{Guid.NewGuid():N}.xml");
        try
        {
            File.Copy(source, path);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => operations.OpenAsync(path, TestContext.Current.CancellationToken));

            Assert.Contains(".sqlplan", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static PlanViewer.Core.Models.PlanSession CreateDetachedSession(string sessionId) => new()
    {
        SessionId = sessionId,
        Label = $"{sessionId}.sqlplan",
        Source = "query-store",
        Plan = new PlanViewer.Core.Models.ParsedPlan(),
        Analysis = new PlanViewer.Core.Output.AnalysisResult { PlanSource = "query-store" }
    };

}
