using System.Collections.Generic;
using System.IO;
using System.Linq;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1057: the time base of the benefit percents, compile time on a cached plan, waits and CPU counted
/// once across operators, and how many rows a memory consumer holds at a time.
/// </summary>
public class Issue1057Tests
{
    private const string BigGrant = "<MemoryGrantInfo GrantedMemory=\"2097152\" MaxUsedMemory=\"2097152\" />";

    // ---------------------------------------------------------------
    //  One time base
    // ---------------------------------------------------------------

    /// <summary>3,000 ms of grant wait and 1,000 ms of run: the user waited 4,000 ms, and the sort that
    /// was the whole run is a quarter of it. With no grant figure the wait stats' own time counts.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SpillAndGrantWait_AreSharesOfTheSameTime(bool grantFigure)
    {
        var sort = Op(0, "Sort", Thread(0, 1000, 1000), warnings: "<SpillToTempDb SpillLevel=\"1\" />");
        var stmt = Analyze(sort, elapsedMs: 1000, dop: 1, waitType: "RESOURCE_SEMAPHORE", waitMs: 3000,
            queryPlanExtra: grantFigure ? "<MemoryGrantInfo GrantWaitTime=\"3000\" />" : "");

        var spill = Assert.Single(Nodes(stmt).SelectMany(n => n.Warnings), PlanAnalyzer.IsSpillWarning);
        Assert.Equal(25.0, spill.MaxBenefitPercent);
        Assert.Equal(75.0, Assert.Single(stmt.WaitBenefits).MaxBenefitPercent);
    }

    [Theory]
    [InlineData("LCK_M_S", 1, 1000, 25.0)]
    [InlineData("LCK_M_S", 4, 1000, 25.0)]
    // The gap to a perfect run is 1,000 less 1,000 ms of CPU over 4 threads.
    [InlineData("CXPACKET", 4, 9000, 18.8)]
    public void OperatorWait_IsAShareOfElapsedPlusGrantWait(string waitType, int dop, long waitMs, double expected)
    {
        var stmt = Analyze(Op(0, "Table Scan", Thread(1, 1000, 0)), elapsedMs: 1000, dop: dop,
            waitType: waitType, waitMs: waitMs, queryPlanExtra: "<MemoryGrantInfo GrantWaitTime=\"3000\" />");

        Assert.Equal(expected, Assert.Single(stmt.WaitBenefits).MaxBenefitPercent);
    }

    [Fact]
    public void ExpensiveOperatorAndUdf_AreSharesOfElapsedPlusGrantWait()
    {
        var stmt = Analyze(Op(0, "Stream Aggregate", Thread(0, 1000, 1000)), elapsedMs: 1000, dop: 1,
            queryPlanExtra: "<MemoryGrantInfo GrantWaitTime=\"3000\" />",
            timeExtra: "UdfCpuTime=\"400\" UdfElapsedTime=\"400\"");

        Assert.Equal(25.0, Assert.Single(Nodes(stmt).SelectMany(n => n.Warnings),
            w => w.WarningType == "Expensive Operator").MaxBenefitPercent);
        Assert.Equal(10.0, Assert.Single(stmt.PlanWarnings,
            w => w.WarningType == "UDF Execution").MaxBenefitPercent);
    }

    // ---------------------------------------------------------------
    //  Compile time
    // ---------------------------------------------------------------

    /// <summary>A fresh compile is its wall time over compile plus run. A cached plan does not say
    /// that this run compiled it, and an estimated plan has no run: neither gets a figure.</summary>
    [Theory]
    [InlineData(false, true, 75.0)]
    [InlineData(true, true, null)]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    public void CompileBenefit_IsForARunThatCompiled(bool cached, bool actual, double? expected)
    {
        var stmt = Compile(cached, actual);

        Assert.Equal(expected, CompileWarning(stmt).MaxBenefitPercent);
    }

    [Fact]
    public void CompileNote_DiffersOnlyForACachedActualPlan()
    {
        var fresh = CompileWarning(Compile(cached: false, actual: true)).Message;

        Assert.NotEqual(fresh, CompileWarning(Compile(cached: true, actual: true)).Message);
        Assert.Equal(fresh, CompileWarning(Compile(cached: true, actual: false)).Message);
        Assert.Contains("1,500ms", CompileWarning(Compile(cached: true, actual: true)).Message);
    }

    private static PlanStatement Compile(bool cached, bool actual) =>
        Analyze(Op(0, "Table Scan", actual ? Thread(0, 1000, 1000) : ""), elapsedMs: actual ? 1000 : null, dop: 1,
            planAttributes: "CompileTime=\"3000\" CompileCPU=\"1500\"",
            statementAttributes: $"RetrievedFromCache=\"{(cached ? "true" : "false")}\"");

    private static PlanWarning CompileWarning(PlanStatement stmt) =>
        Assert.Single(stmt.PlanWarnings, w => w.WarningType == "High Compile CPU");

    // ---------------------------------------------------------------
    //  Waits, counted once
    // ---------------------------------------------------------------

    /// <summary>The scan waited 1,000 and 200 ms. The row-mode aggregate above it holds those and 800 ms
    /// of its own on thread 2: the split is (1000 + 800) / 2000 of 2,000 ms over 4,000 ms. A batch
    /// operator's counters are its own already: (1000 + 1000) / 3200.</summary>
    [Theory]
    [InlineData("Row", 45.0)]
    [InlineData("Batch", 31.2)]
    public void ParallelWait_IsCountedInTheOperatorThatWaited(string mode, double expected)
    {
        var scan = Op(2, "Table Scan", Thread(1, 1000, 0) + Thread(2, 200, 0));
        var aggregate = Op(1, "Stream Aggregate", Thread(1, 1000, 0) + Thread(2, 1000, 0), scan, mode: mode);
        var stmt = Analyze(Exchange(0, "Gather Streams", Thread(0, 1000, 0), aggregate), elapsedMs: 4000, dop: 2,
            waitType: "LCK_M_S", waitMs: 2000);

        Assert.Equal(expected, Assert.Single(stmt.WaitBenefits).MaxBenefitPercent);
    }

    // ---------------------------------------------------------------
    //  The CPU of an exchange
    // ---------------------------------------------------------------

    /// <summary>A gather's CPU on the coordinator is its own, and comes off the serial operator above it,
    /// through a Compute Scalar and with two gathers under one join.</summary>
    [Fact]
    public void GatherCpu_IsItsOwnAndNotItsSerialParents()
    {
        string Branch(int id, int cpu) => Exchange(id, "Gather Streams", Thread(0, 800, cpu),
            Op(id + 1, "Table Scan", Thread(1, 800, 500) + Thread(2, 800, 500)));
        var join = Op(0, "Nested Loops", Thread(0, 1900, 100),
            Op(1, "Compute Scalar", "", Branch(2, 20)) + Branch(4, 30), logicalOp: "Inner Join");
        var stmt = Analyze(join, elapsedMs: 1900, dop: 2);

        AssertOwnCpu(stmt, 0, total: 50, busiest: 50);
        AssertOwnCpu(stmt, 2, total: 20, busiest: 20);
        AssertOwnCpu(stmt, 4, total: 30, busiest: 30);
    }

    /// <summary>The threads that feed an exchange are others than the ones that read it, whatever their
    /// numbers are, so what they burned is not in the exchange's counters.</summary>
    [Theory]
    [InlineData("Repartition Streams", 1)]
    [InlineData("Distribute Streams", 0)]
    public void ExchangeCpu_TakesNothingOffForItsProducers(string kind, int producerThread)
    {
        var scan = Op(2, "Table Scan", Thread(producerThread, 800, 25));
        var exchange = Exchange(1, kind, Thread(0, 0, 0) + Thread(1, 800, 30) + Thread(2, 800, 10), scan);
        var sort = Op(0, "Sort", Thread(0, 0, 0) + Thread(1, 900, 100) + Thread(2, 900, 100), exchange);
        var stmt = Analyze(sort, elapsedMs: 900, dop: 2);

        AssertOwnCpu(stmt, 1, total: 40, busiest: 30);
        AssertOwnCpu(stmt, 0, total: 160, busiest: 90);
    }

    [Fact]
    public void GatherWithNoCounters_HasNoCpuAndTakesNoneFromItsParent()
    {
        var scan = Op(2, "Table Scan", Thread(1, 800, 500));
        var top = Op(0, "Top", Thread(0, 900, 90), Exchange(1, "Gather Streams", "", scan));
        var stmt = Analyze(top, elapsedMs: 900, dop: 2);

        AssertOwnCpu(stmt, 1, total: 0, busiest: 0);
        AssertOwnCpu(stmt, 0, total: 90, busiest: 90);
    }

    /// <summary>Own CPU over all operators is never more than the statement's, on every committed
    /// actual plan.</summary>
    [Fact]
    public void OwnCpu_SumsToNoMoreThanTheStatements()
    {
        var measured = 0;
        foreach (var file in Directory.GetFiles("Plans", "*.sqlplan").Select(f => Path.GetFileName(f)))
        {
            foreach (var stmt in PlanStatements.EnumerateAll(PlanTestHelper.LoadAndAnalyze(file)))
            {
                if (stmt.QueryTimeStats is not { } time || stmt.RootNode == null)
                    continue;

                measured++;
                var own = Nodes(stmt).Sum(PlanAnalyzer.GetOperatorOwnCpuMs);
                Assert.True(own <= time.CpuTimeMs, $"{file}: {own} ms of own CPU, {time.CpuTimeMs} ms in the statement");
            }
        }

        Assert.True(measured > 40, $"only {measured} statements had run times");
    }

    /// <summary>The Repartition at node 2 of a real plan: the threads that read it burned 15,003 ms in
    /// it. The scan that feeds it has the same thread numbers and 2,942 ms, which is not in there.</summary>
    [Fact]
    public void RepartitionCpu_OnARealPlan_IsItsWholeCounter()
    {
        var stmt = PlanTestHelper.FirstStatement(PlanTestHelper.LoadAndAnalyze("excellent-parallel-spill.sqlplan"));

        Assert.Equal(15_003, PlanAnalyzer.GetOperatorOwnCpuMs(Nodes(stmt).Single(n => n.NodeId == 2)));
    }

    private static void AssertOwnCpu(PlanStatement stmt, int nodeId, long total, long busiest)
    {
        var node = Nodes(stmt).Single(n => n.NodeId == nodeId);
        Assert.Equal(total, PlanAnalyzer.GetOperatorOwnCpuMs(node));
        Assert.Equal(busiest, PlanAnalyzer.GetOperatorMaxThreadOwnCpuMs(node));
    }

    // ---------------------------------------------------------------
    //  Memory grant consumers
    // ---------------------------------------------------------------

    /// <summary>A Top N Sort of 100 rows or fewer keeps N rows on each thread. Above that it holds its
    /// whole input. The estimate does not decide: the small sort here is estimated at 5,000 rows and the
    /// large one at 1.</summary>
    [Theory]
    [InlineData("TopN Sort", 10, 5000, false, "10 actual rows")]
    [InlineData("Top N Sort", 100, 5000, false, "100 actual rows")]
    [InlineData("TopN Sort", 10, 5000, true, "20 actual rows")]
    [InlineData("TopN Sort", 101, 1, false, "2,000,000 actual input rows")]
    public void TopNSort_HoldsTheRowsItKeeps(string logicalOp, int topRows, double estimate, bool parallel, string held)
    {
        var scan = Op(2, "Table Scan", parallel
            ? Thread(1, 0, 0, rows: 1_000_000) + Thread(2, 0, 0, rows: 1_000_000)
            : Thread(0, 0, 0, rows: 2_000_000));
        var top = Op(1, "Sort", parallel ? Thread(1, 0, 0, rows: 7) + Thread(2, 0, 0) : Thread(0, 0, 0, rows: 7),
            scan, logicalOp: logicalOp, estimateRows: estimate, topRows: topRows);

        Assert.Contains($"Sort (Node 1, {held})", GrantMessage(Op(0, "Top", Thread(0, 0, 0), top)));
    }

    /// <summary>A Top N Sort is ranked by what it keeps, below a sort that holds more.</summary>
    [Fact]
    public void TopNSort_RanksBelowASortThatHoldsMore()
    {
        var top = Op(1, "Sort", Thread(0, 0, 0, rows: 10), Op(2, "Table Scan", Thread(0, 0, 0, rows: 5_000_000)),
            logicalOp: "TopN Sort", topRows: 10);
        var full = Op(3, "Sort", Thread(0, 0, 0, rows: 1000), Op(4, "Table Scan", Thread(0, 0, 0, rows: 1000)));

        AssertOrder(GrantMessage(Op(0, "Nested Loops", Thread(0, 0, 0), top + full)), "(Node 3,", "(Node 1,");
    }

    /// <summary>A sort run once per outer row lets its rows go before the next run. A sort's rewind runs
    /// nothing below it, so the input's own executions are the runs there were.</summary>
    [Fact]
    public void RepeatedSort_IsRankedByTheRowsOfOneRun()
    {
        var full = Op(1, "Sort", Thread(0, 0, 0, rows: 5000), Op(2, "Table Scan", Thread(0, 0, 0, rows: 5000)));
        var inner = Op(3, "Sort", Thread(0, 0, 0, rows: 200_000_000, executions: 2_000_000),
            Op(4, "Table Scan", Thread(0, 0, 0, rows: 100_000_000, executions: 1_000_000)));

        var message = GrantMessage(Op(0, "Nested Loops", Thread(0, 0, 0), full + inner));
        AssertOrder(message, "(Node 1,", "(Node 3,");
        Assert.Contains("(Node 3, 100 actual input rows", message);
    }

    /// <summary>Threads hold their rows together: 100 a run on one and 300 a run on the other. The
    /// coordinator's row is no thread that holds any.</summary>
    [Fact]
    public void RepeatedParallelSort_HoldsTheSumOfItsThreads()
    {
        var scan = Op(2, "Table Scan", Thread(0, 0, 0, rows: 0, executions: 0)
            + Thread(1, 0, 0, rows: 1000, executions: 10) + Thread(2, 0, 0, rows: 600, executions: 2));
        var sort = Op(1, "Sort", Thread(1, 0, 0, executions: 10) + Thread(2, 0, 0, executions: 2), scan);

        Assert.Contains("(Node 1, 400 actual input rows", GrantMessage(Op(0, "Nested Loops", Thread(0, 0, 0), sort)));
    }

    private static string GrantMessage(string rootOp) =>
        Assert.Single(Analyze(rootOp, elapsedMs: 1000, dop: 2, queryPlanExtra: BigGrant).PlanWarnings,
            w => w.WarningType == "Large Memory Grant").Message;

    private static void AssertOrder(string message, string first, string second)
    {
        Assert.Contains(first, message);
        Assert.Contains(second, message);
        Assert.True(message.IndexOf(first) < message.IndexOf(second), message);
    }

    // ---------------------------------------------------------------
    //  Plan builders
    // ---------------------------------------------------------------

    private static IEnumerable<PlanNode> Nodes(PlanStatement stmt)
    {
        static IEnumerable<PlanNode> Walk(PlanNode n) => n.Children.SelectMany(Walk).Prepend(n);
        return Walk(stmt.RootNode!);
    }

    private static string Thread(int id, long elapsedMs, long cpuMs, long rows = 0, long executions = 1) =>
        $"<RunTimeCountersPerThread Thread=\"{id}\" ActualRows=\"{rows}\" ActualExecutions=\"{executions}\" " +
        $"ActualElapsedms=\"{elapsedMs}\" ActualCPUms=\"{cpuMs}\" />";

    private static string Exchange(int nodeId, string kind, string counters, string child) =>
        Op(nodeId, "Parallelism", counters, child, logicalOp: kind);

    private static string Op(int nodeId, string physicalOp, string counters, string children = "",
        string? logicalOp = null, string mode = "Row", double estimateRows = 1, int topRows = 0, string warnings = "")
    {
        var element = physicalOp switch
        {
            "Nested Loops" => "NestedLoops",
            "Sort" => topRows > 0 ? "TopSort" : "Sort",
            "Parallelism" => "Parallelism",
            "Stream Aggregate" => "StreamAggregate",
            "Top" => "Top",
            "Compute Scalar" => "ComputeScalar",
            _ => "TableScan",
        };
        var rowsAttribute = topRows > 0 ? $" Distinct=\"0\" Rows=\"{topRows}\"" : "";
        var runtime = counters.Length == 0 ? "" : $"<RunTimeInformation>{counters}</RunTimeInformation>";
        var warningsElement = warnings.Length == 0 ? "" : $"<Warnings>{warnings}</Warnings>";
        return
            $"<RelOp NodeId=\"{nodeId}\" PhysicalOp=\"{physicalOp}\" LogicalOp=\"{logicalOp ?? physicalOp}\" " +
            $"EstimateRows=\"{estimateRows}\" EstimateIO=\"0\" EstimateCPU=\"0\" AvgRowSize=\"20\" " +
            $"EstimatedTotalSubtreeCost=\"1\" EstimatedExecutionMode=\"{mode}\">" +
            $"<OutputList />{warningsElement}{runtime}<{element}{rowsAttribute}>{children}</{element}></RelOp>";
    }

    private static PlanStatement Analyze(string rootOp, long? elapsedMs, int dop, string? waitType = null,
        long waitMs = 0, string queryPlanExtra = "", string planAttributes = "", string statementAttributes = "",
        string timeExtra = "")
    {
        var waits = waitType == null
            ? ""
            : $"<WaitStats><Wait WaitType=\"{waitType}\" WaitTimeMs=\"{waitMs}\" WaitCount=\"8\" /></WaitStats>";
        var time = elapsedMs == null ? "" : $"<QueryTimeStats CpuTime=\"1000\" ElapsedTime=\"{elapsedMs}\" {timeExtra} />";
        var plan = ShowPlanParser.Parse(
            "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.564\">" +
            "<BatchSequence><Batch><Statements>" +
            $"<StmtSimple StatementText=\"SELECT 1\" StatementId=\"1\" StatementType=\"SELECT\" StatementSubTreeCost=\"100\" {statementAttributes}>" +
            $"<QueryPlan DegreeOfParallelism=\"{dop}\" {planAttributes}>{queryPlanExtra}{waits}{time}{rootOp}</QueryPlan>" +
            "</StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>");
        PlanAnalyzer.Analyze(plan);
        BenefitScorer.Score(plan);
        return PlanStatements.EnumerateAll(plan).Single();
    }
}
