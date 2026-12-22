using System.Linq;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1003. Which operators and threads a wait is split over, which warnings are spills, what a memory
/// grant's consumers are ranked by, and predicate text inside a string literal. Every plan here is
/// built in the test, so each shape holds only what its case needs.
/// </summary>
public class Issue1003Tests
{
    // ---------------------------------------------------------------
    //  Wait benefit
    // ---------------------------------------------------------------

    /// <summary>The scan was read wholly ahead (or from LOB pages), so it counts for the I/O wait. The
    /// seek that did one physical read has all its wait on one thread, and alone it would make the
    /// benefit the whole wait: (1000 + 100) / (4000 + 100) of 4,000 ms over 4,000 ms is 26.8 percent.</summary>
    [Theory]
    [InlineData("ActualReadAheads")]
    [InlineData("ActualLobPhysicalReads")]
    [InlineData("ActualLobReadAheads")]
    public void IoWait_CountsAScanThatOnlyReadAheadOrLob(string counter)
    {
        var scan = Op(2, "Clustered Index Scan", Workers(1000, 1000, 1000, 1000, extra: counter + "=\"500\""));
        var seek = Op(3, "Index Seek",
            Thread(1, 100, 0, extra: "ActualPhysicalReads=\"1\"") + Thread(2, 0, 0));
        var join = Op(1, "Nested Loops", Workers(0, 0, 0, 0), scan + seek);

        Assert.Equal(26.8, WaitBenefit("PAGEIOLATCH_SH", 4000, 4000, Gather(join, 4000)));
    }

    /// <summary>A spilled sort counts read-ahead pages too, but they are its tempdb spill. They take
    /// no part of a PAGEIOLATCH wait, which stays with the scan: 1000 / 4000 of 4,000 ms.</summary>
    [Fact]
    public void PageIoLatch_IsNotSplitWithASpilledSortsTempDbReads()
    {
        var scan = Op(2, "Clustered Index Scan", Workers(1000, 1000, 1000, 1000, extra: "ActualReadAheads=\"9\""));
        var sort = Op(1, "Sort",
            Thread(1, 2000, 0, extra: "ActualReadAheads=\"9\"") + Thread(2, 0, 0), scan,
            warnings: "<SpillOccurred Detail=\"1\" />");

        Assert.Equal(25.0, WaitBenefit("PAGEIOLATCH_SH", 4000, 4000, Gather(sort, 4000)));
    }

    /// <summary>No spool or spill to hold the latch wait: eight threads that waited 500 ms each in a
    /// 4,000 ms query score one thread's share, not the eight added up.</summary>
    [Fact]
    public void LatchWait_WithNoSpoolOrSpill_IsSplitOverTheWorkers()
    {
        var scan = Op(1, "Clustered Index Scan", Workers(500, 500, 500, 500, 500, 500, 500, 500));
        var stmt = Analyze("LATCH_EX", 4000, 4000, Gather(scan, 4000), dop: 8);

        Assert.Equal(12.5, Assert.Single(stmt.WaitBenefits).MaxBenefitPercent);
        var warning = Assert.Single(stmt.PlanWarnings, w => w.WarningType == "Wait: LATCH_EX");
        Assert.Equal(PlanWarningSeverity.Warning, warning.Severity);
    }

    /// <summary>A Gather Streams' coordinator thread holds the wall clock of the branch. It is not one
    /// of the operators a lock, an unlisted wait or a scheduler yield is split over.</summary>
    [Theory]
    [InlineData("LCK_M_S")]
    [InlineData("LOGBUFFER")]
    [InlineData("SOS_SCHEDULER_YIELD")]
    public void ExchangeAndCoordinatorAreNotInTheSplit(string waitType)
    {
        var scan = Op(1, "Clustered Index Scan",
            string.Concat(Enumerable.Range(1, 4).Select(t => Thread(t, 1100, 100))));

        Assert.Equal(25.0, WaitBenefit(waitType, 4000, 4000, Gather(scan, 4000)));
    }

    /// <summary>A serial-zone aggregate above the gather has the branch inside its own counters. Only
    /// its own 100 ms wait counts: (100 + 1000) / (100 + 4000) of 1,000 ms over 2,000 ms.</summary>
    [Fact]
    public void SerialZoneOperatorCountsItsOwnWaitOnly()
    {
        var scan = Op(2, "Clustered Index Scan", Workers(1000, 1000, 1000, 1000));
        var aggregate = Op(0, "Stream Aggregate", Thread(0, 1100, 0), Gather(scan, 1000, nodeId: 1));

        Assert.Equal(13.4, WaitBenefit("LCK_M_S", 1000, 2000, aggregate));
    }

    /// <summary>A log write belongs to the operator that modifies data, here the serial insert above
    /// the gather, and not to the scan that read the rows.</summary>
    [Fact]
    public void WriteLogWaitGoesToTheDataModification()
    {
        var scan = Op(2, "Clustered Index Scan",
            Workers(1000, 1000, 1000, 1000, extra: "ActualPhysicalReads=\"1\" ActualReadAheads=\"9\""));
        var insert = Op(0, "Clustered Index Insert", Thread(0, 1500, 0), Gather(scan, 1000, nodeId: 1));

        Assert.Equal(5.0, WaitBenefit("WRITELOG", 100, 2000, insert));
    }

    /// <summary>A serial plan's figure is the wait over elapsed, and a client wait is too in a parallel
    /// plan: no operator holds it.</summary>
    [Theory]
    [InlineData("LATCH_EX", 1)]
    [InlineData("LCK_M_S", 1)]
    [InlineData("ASYNC_NETWORK_IO", 4)]
    public void SerialPlanAndClientWait_AreTheWaitOverElapsed(string waitType, int dop)
    {
        var scan = Op(1, "Clustered Index Scan", Workers(1000, 1000, 1000, 1000));

        Assert.Equal(75.0, Assert.Single(
            Analyze(waitType, 3000, 4000, Gather(scan, 4000), dop: dop).WaitBenefits).MaxBenefitPercent);
    }

    /// <summary>7,997 ms over 8 waits is 999.6 ms each, which rounds to a second, so it reads in seconds.</summary>
    [Fact]
    public void EffectiveLatency_TakesItsUnitFromTheRoundedValue()
    {
        var scan = Op(1, "Clustered Index Scan", Workers(1000, 1000, 1000, 1000));
        var stmt = Analyze("PAGEIOLATCH_SH", 7997, 10_000, Gather(scan, 10_000), dop: 4);

        var warning = Assert.Single(stmt.PlanWarnings, w => w.WarningType == "Wait: PAGEIOLATCH_SH");
        Assert.Contains("Effective latency: 1.00 s per wait.", warning.Message);
    }

    // ---------------------------------------------------------------
    //  Spills
    // ---------------------------------------------------------------

    /// <summary>A spill that arrives with no detail element is scored, rated by operator time, and
    /// harmed by the misestimate under it.</summary>
    [Theory]
    [InlineData("<SpillOccurred Detail=\"1\" />", "Spill Occurred")]
    [InlineData("<SpillToTempDb SpillLevel=\"1\" SpilledThreadCount=\"1\" />", "Spill to TempDb")]
    public void SpillWithNoDetailElement_IsASpill(string warningXml, string warningType)
    {
        var scan = Op(1, "Clustered Index Scan", Thread(0, 200, 100, rows: 100_000), estimateRows: 10);
        var sort = Op(0, "Sort", Thread(0, 1000, 500, rows: 100_000), scan,
            estimateRows: 100_000, warnings: warningXml);
        var stmt = Analyze(null, 0, 1000, sort, dop: 1);
        var sortNode = stmt.RootNode!.Children[0];

        var spill = Assert.Single(sortNode.Warnings, w => w.WarningType == warningType);
        Assert.Equal(80.0, spill.MaxBenefitPercent);
        Assert.Equal(PlanWarningSeverity.Critical, spill.Severity);
        Assert.Contains("Operator time: 800ms", spill.Message);

        var mismatch = Assert.Single(sortNode.Children[0].Warnings, w => w.WarningType == "Row Estimate Mismatch");
        Assert.Contains("Sort (Node 0) spilling", mismatch.Message);
        Assert.Equal(80.0, mismatch.MaxBenefitPercent);
    }

    // ---------------------------------------------------------------
    //  Nested Loops and batch zones
    // ---------------------------------------------------------------

    /// <summary>The inner side measured 0 ms under a Compute Scalar with no counters. Its estimated
    /// cost share is not a benefit in an actual plan.</summary>
    [Fact]
    public void NestedLoops_InnerMeasuredAtNoTime_HasNoEstimatedBenefit()
    {
        var outer = Op(1, "Clustered Index Scan", Thread(0, 500, 500, rows: 200_000), cost: 10);
        var seek = Op(3, "Index Seek", Thread(0, 0, 0, rows: 200_000, executions: 200_000), cost: 79);
        var compute = Op(2, "Compute Scalar", "", seek, cost: 80);
        var join = Op(0, "Nested Loops", Thread(0, 600, 600), outer + compute, logicalOp: "Inner Join", cost: 100);
        var stmt = Analyze(null, 0, 600, join, dop: 1);

        var warning = Assert.Single(stmt.RootNode!.Children[0].Warnings,
            w => w.WarningType == "Nested Loops High Executions");
        Assert.Null(warning.MaxBenefitPercent);
    }

    /// <summary>A row-mode Sort over a batch Hash Match over a row-mode exchange: the exchange's time
    /// is below the Sort as much as the batch zone's is.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RowModeParentAboveBatchZone_DoesNotKeepTheExchangeUnderIt(bool serialZone)
    {
        string Counters(int elapsed, int cpu) => serialZone
            ? Thread(0, elapsed, cpu)
            : Thread(1, elapsed, cpu) + Thread(2, elapsed, cpu);

        var scan = Op(3, "Clustered Index Scan", Workers(800, 800));
        var exchange = Op(2, "Parallelism", Counters(800, 30), scan, logicalOp: "Repartition Streams");
        var hash = Op(1, "Hash Match", Counters(100, 50), exchange, mode: "Batch");
        var sort = Op(0, "Sort", Counters(1000, 100), hash);
        var node = Analyze(null, 0, 1000, sort, dop: 2).RootNode!.Children[0];

        Assert.Equal(100, PlanAnalyzer.GetOperatorOwnElapsedMs(node));
        // Serial zone: the producer threads' CPU (0 here) comes off. Parallel: the exchange's, per thread.
        Assert.Equal(serialZone ? 50 : 20, PlanAnalyzer.GetOperatorMaxThreadOwnCpuMs(node));
    }

    // ---------------------------------------------------------------
    //  Memory grant consumers
    // ---------------------------------------------------------------

    /// <summary>A hash join holds its build side and a sort holds its input, whatever either returns.</summary>
    [Fact]
    public void LargeGrantConsumers_AreRankedByWhatTheyHold()
    {
        var smallBuild = Op(3, "Index Scan", Thread(0, 0, 0, rows: 100));
        var smallProbe = Op(4, "Index Scan", Thread(0, 0, 0, rows: 50_000_000));
        var smallBuildJoin = Op(2, "Hash Match", Thread(0, 0, 0, rows: 50_000_000), smallBuild + smallProbe,
            logicalOp: "Inner Join");

        var bigBuild = Op(6, "Index Scan", Thread(0, 0, 0, rows: 5_000_000));
        var bigProbe = Op(7, "Index Scan", Thread(0, 0, 0, rows: 10));
        // A Compute Scalar with no counters on the build side: the rows are the ones below it.
        var bigBuildJoin = Op(5, "Hash Match", Thread(0, 0, 0, rows: 10),
            Op(8, "Compute Scalar", "", bigBuild) + bigProbe, logicalOp: "Right Outer Join");

        var join = Op(1, "Nested Loops", Thread(0, 0, 0), smallBuildJoin + bigBuildJoin, logicalOp: "Inner Join");
        var sort = Op(0, "Sort", Thread(0, 0, 0, rows: 5), join, logicalOp: "Distinct Sort");
        var stmt = Analyze(null, 0, 1000, sort, dop: 1,
            queryPlanExtra: "<MemoryGrantInfo GrantedMemory=\"2097152\" MaxUsedMemory=\"2097152\" />");

        var message = Assert.Single(stmt.PlanWarnings, w => w.WarningType == "Large Memory Grant").Message;
        Assert.Contains(
            "Largest consumers: Hash Match (Node 5, 5,000,000 actual build rows), " +
            "Hash Match (Node 2, 100 actual build rows), Sort (Node 0, 0 actual input rows)", message);
    }

    // ---------------------------------------------------------------
    //  Predicate text
    // ---------------------------------------------------------------

    [Theory]
    [InlineData("charindex('<',[db].[dbo].[t].[Body])>(0)", "Function call (CHARINDEX) on column")]
    [InlineData("charindex(N'a=b''c>',[db].[dbo].[t].[Body])>(0)", "Function call (CHARINDEX) on column")]
    [InlineData("replace([db].[dbo].[t].[a!=b],'x','y')=[@p]", "Function call (REPLACE) on column")]
    [InlineData("CONVERT_IMPLICIT(nvarchar(20),')'+[db].[dbo].[t].[Body],0)=[@p]", "Implicit conversion (CONVERT_IMPLICIT)")]
    [InlineData("[db].[dbo].[t].[Body]+N'upper(' =[@p]", null)]
    [InlineData("[db].[dbo].[t].[Body]=N'CASE WHEN'", null)]
    [InlineData("[db].[dbo].[t].[Body]=upper('a>b')", null)]
    public void TextInsideALiteralOrAName_IsNotReadAsCode(string predicate, string? expected)
    {
        Assert.Equal(expected, PlanAnalyzer.DetectNonSargablePattern(predicate));
    }

    // ---------------------------------------------------------------
    //  Plan builders
    // ---------------------------------------------------------------

    private static string Thread(int thread, long elapsed, long cpu, long rows = 0, long executions = 1,
        string extra = "") =>
        $"<RunTimeCountersPerThread Thread=\"{thread}\" ActualRows=\"{rows}\" ActualExecutions=\"{executions}\" " +
        $"ActualElapsedms=\"{elapsed}\" ActualCPUms=\"{cpu}\" {extra} />";

    /// <summary>Worker threads 1..n with the given elapsed times and no CPU, so each waited that long.</summary>
    private static string Workers(params int[] elapsed) => Workers(elapsed, "");

    private static string Workers(int a, int b, int c, int d, string extra) => Workers([a, b, c, d], extra);

    private static string Workers(int[] elapsed, string extra) =>
        string.Concat(elapsed.Select((ms, i) => Thread(i + 1, ms, 0, extra: extra)));

    private static string Op(int nodeId, string physicalOp, string counters, string children = "",
        string? logicalOp = null, string mode = "Row", double estimateRows = 1, double cost = 1,
        string warnings = "")
    {
        // The parser reads an operator's children from inside its operator-specific element.
        var element = physicalOp switch
        {
            "Nested Loops" => "NestedLoops",
            "Hash Match" => "Hash",
            "Sort" => "Sort",
            "Parallelism" => "Parallelism",
            "Stream Aggregate" => "StreamAggregate",
            "Compute Scalar" => "ComputeScalar",
            "Clustered Index Insert" => "Update",
            _ => "IndexScan",
        };
        var runtime = counters.Length == 0 ? "" : $"<RunTimeInformation>{counters}</RunTimeInformation>";
        var warningsElement = warnings.Length == 0 ? "" : $"<Warnings>{warnings}</Warnings>";
        return
            $"<RelOp NodeId=\"{nodeId}\" PhysicalOp=\"{physicalOp}\" LogicalOp=\"{logicalOp ?? physicalOp}\" " +
            $"EstimateRows=\"{estimateRows}\" EstimateIO=\"0\" EstimateCPU=\"0\" AvgRowSize=\"20\" " +
            $"EstimatedTotalSubtreeCost=\"{cost}\" EstimatedExecutionMode=\"{mode}\">" +
            $"<OutputList />{warningsElement}{runtime}<{element}>{children}</{element}></RelOp>";
    }

    private static string Gather(string child, long wallClockMs, int nodeId = 0) =>
        Op(nodeId, "Parallelism", Thread(0, wallClockMs, 0), child, logicalOp: "Gather Streams");

    private static double? WaitBenefit(string waitType, long waitMs, long elapsedMs, string rootOp) =>
        Assert.Single(Analyze(waitType, waitMs, elapsedMs, rootOp, dop: 4).WaitBenefits).MaxBenefitPercent;

    private static PlanStatement Analyze(string? waitType, long waitMs, long elapsedMs, string rootOp, int dop,
        string queryPlanExtra = "")
    {
        var waits = waitType == null
            ? ""
            : $"<WaitStats><Wait WaitType=\"{waitType}\" WaitTimeMs=\"{waitMs}\" WaitCount=\"8\" /></WaitStats>";
        var xml =
            "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.564\">" +
            "<BatchSequence><Batch><Statements>" +
            "<StmtSimple StatementText=\"SELECT 1\" StatementId=\"1\" StatementType=\"SELECT\" StatementSubTreeCost=\"100\">" +
            $"<QueryPlan DegreeOfParallelism=\"{dop}\">{queryPlanExtra}{waits}" +
            $"<QueryTimeStats CpuTime=\"1000\" ElapsedTime=\"{elapsedMs}\" />{rootOp}" +
            "</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";

        var plan = ShowPlanParser.Parse(xml);
        PlanAnalyzer.Analyze(plan);
        BenefitScorer.Score(plan);
        return PlanStatements.EnumerateAll(plan).Single();
    }
}
