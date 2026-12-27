using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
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

    /// <summary>The operator list of the report and of the advice window gives an operator the share that
    /// its finding gives, and names the same time. Sort at node 11: 24,938 ms of 26,819 elapsed, or of
    /// 27,819 with the grant wait.</summary>
    [Theory]
    [InlineData("memory_grant_wait_plan.sqlplan", "90", "27,819")]
    [InlineData("spill_plan.sqlplan", "93", "")]
    public void OperatorList_GivesTheShareThatTheFindingGives(string file, string percent, string waited)
    {
        var plan = PlanTestHelper.LoadAndAnalyze(file);
        var spill = Assert.Single(
            Nodes(PlanTestHelper.FirstStatement(plan)).Single(n => n.NodeId == 11).Warnings, PlanAnalyzer.IsSpillWarning);

        AssertSortShares(plan, 11, spill, percent, waited);
    }

    /// <summary>3,000 ms of compile and a sort that was the whole 1,000 ms of run.</summary>
    [Fact]
    public void OperatorList_CountsACompileAsTheFindingDoes()
    {
        var sort = Op(0, "Sort", Thread(0, 1000, 1000), warnings: "<SpillToTempDb SpillLevel=\"1\" />");
        var stmt = Analyze(sort, elapsedMs: 1000, dop: 1, planAttributes: "CompileTime=\"3000\" CompileCPU=\"1500\"",
            statementAttributes: FromCache(false));
        var plan = new ParsedPlan { Batches = { new PlanBatch { Statements = { stmt } } } };

        AssertSortShares(plan, 0, Assert.Single(Nodes(stmt).SelectMany(n => n.Warnings), PlanAnalyzer.IsSpillWarning),
            "25", "4,000");
    }

    /// <summary>A result shared before the time waited was in it has elapsed time only.</summary>
    [Fact]
    public void OperatorList_OfAnOldSharedResult_IsAShareOfElapsed()
    {
        var result = ResultMapper.Map(PlanTestHelper.LoadAndAnalyze("memory_grant_wait_plan.sqlplan"), "p");
        Assert.Equal(27_819, result.Statements[0].QueryTime!.WaitedMs);

        result.Statements[0].QueryTime!.WaitedMs = null;

        Assert.Equal(("93", ""), ElapsedShare(ReportLine(TextFormatter.Format(result), 11)));
    }

    private static void AssertSortShares(ParsedPlan plan, int nodeId, PlanWarning finding, string percent, string waited)
    {
        var result = ResultMapper.Map(plan, "p");
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            var card = Assert.Single(AdviceContentBuilder.ExpensiveOperatorLines(result.Statements[0]),
                line => line.Operator.Contains($"(Node {nodeId})")).Timing!;

            Assert.Equal((percent, waited), ElapsedShare(ReportLine(TextFormatter.Format(result), nodeId)));
            Assert.Equal((percent, waited), ElapsedShare(card));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        var said = Regex.Match(finding.Message, @"\((\d+)% (?:of the ([\d,]+)ms waited|of statement)\)");
        Assert.True(said.Success, finding.Message);
        Assert.Equal((percent, waited), (said.Groups[1].Value, said.Groups[2].Value));
    }

    /// <summary>The timing line under an operator in the report's list.</summary>
    private static string ReportLine(string report, int nodeId)
    {
        var lines = report.Split('\n');
        return lines[System.Array.FindIndex(lines, l => l.TrimEnd().EndsWith($"(Node {nodeId}):")) + 1];
    }

    private static (string Percent, string Waited) ElapsedShare(string timing)
    {
        var share = Regex.Match(timing, @"ms elapsed \((\d+)%(?: of the ([\d,]+)ms waited)?\)");
        Assert.True(share.Success, timing);
        return (share.Groups[1].Value, share.Groups[2].Value);
    }

    // ---------------------------------------------------------------
    //  Compile time
    // ---------------------------------------------------------------

    /// <summary>A fresh compile is its wall time over compile plus run. A cached plan does not say
    /// that this run compiled it, nor does one with no RetrievedFromCache, and an estimated plan has no
    /// run: none of them gets a figure.</summary>
    [Theory]
    [InlineData(false, true, 75.0)]
    [InlineData(true, true, null)]
    [InlineData(null, true, null)]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    [InlineData(null, false, null)]
    public void CompileBenefit_IsForARunThatCompiled(bool? cached, bool actual, double? expected)
    {
        var stmt = Compile(cached, actual);

        Assert.Equal(expected, CompileWarning(stmt).MaxBenefitPercent);
    }

    [Fact]
    public void CompileNote_SaysWhatThePlanKnowsOfTheCompile()
    {
        var fresh = CompileWarning(Compile(cached: false, actual: true)).Message;
        var reused = CompileWarning(Compile(cached: true, actual: true)).Message;
        var unknown = CompileWarning(Compile(cached: null, actual: true)).Message;
        var estimated = CompileWarning(Compile(cached: true, actual: false)).Message;

        Assert.Equal(4, new HashSet<string> { fresh, reused, unknown, estimated }.Count);
        Assert.All(new[] { fresh, reused, unknown, estimated }, m => Assert.Contains("1,500ms", m));
        // The figure beside a fresh compile comes from its 3,000 ms on the clock.
        Assert.Contains("3,000ms", fresh);
        Assert.All(new[] { reused, unknown, estimated }, m => Assert.DoesNotContain("3,000ms", m));
        Assert.Equal(estimated, CompileWarning(Compile(cached: null, actual: false)).Message);
    }

    /// <summary>3,000 ms of compile and 1,000 ms of run: the user waited 4,000 ms when this run compiled,
    /// and nothing else says that it did.</summary>
    [Theory]
    [InlineData(false, 25.0)]
    [InlineData(true, 100.0)]
    [InlineData(null, 100.0)]
    public void SpillAfterACompile_IsAShareOfBothWhenThisRunCompiled(bool? cached, double expected)
    {
        var stmt = Analyze(Op(0, "Sort", Thread(0, 1000, 1000), warnings: "<SpillToTempDb SpillLevel=\"1\" />"),
            elapsedMs: 1000, dop: 1, planAttributes: "CompileTime=\"3000\" CompileCPU=\"1500\"",
            statementAttributes: FromCache(cached));

        Assert.Equal(expected, Assert.Single(Nodes(stmt).SelectMany(n => n.Warnings),
            PlanAnalyzer.IsSpillWarning).MaxBenefitPercent);
    }

    /// <summary>A grant wait and a wait for memory to compile with, 3,000 ms each, and 1,000 ms of run:
    /// 3,000 of 7,000 ms for both. CompileTime holds its own memory wait, so it adds only what is above it.</summary>
    [Theory]
    [InlineData(null, 0, 42.9)]
    [InlineData(true, 4000, 42.9)]
    [InlineData(false, 3000, 42.9)]
    [InlineData(false, 4000, 37.5)]
    public void GrantWaitAndCompileMemoryWait_AreSharesOfTheSameTime(bool? cached, int compileMs, double expected)
    {
        var stmt = Analyze(Op(0, "Table Scan", Thread(0, 1000, 1000)), elapsedMs: 1000, dop: 1,
            waitType: "RESOURCE_SEMAPHORE_QUERY_COMPILE", waitMs: 3000,
            queryPlanExtra: "<MemoryGrantInfo GrantWaitTime=\"3000\" />",
            planAttributes: $"CompileTime=\"{compileMs}\"", statementAttributes: FromCache(cached));

        Assert.Equal(expected, Assert.Single(stmt.WaitBenefits).MaxBenefitPercent);
        Assert.Equal(expected, Assert.Single(stmt.PlanWarnings,
            w => w.WarningType == "Memory Grant Wait").MaxBenefitPercent);
    }

    /// <summary>With 3,000 ms of grant wait, the number in the text, the severity and the benefit of an
    /// operator that was the whole 1,000 ms of run all say 25 percent of 4,000 ms.</summary>
    [Theory]
    [InlineData("Expensive Operator")]
    [InlineData("Sort Spill")]
    public void TextAndSeverity_UseTheShareThatIsShown(string finding)
    {
        var op = finding == "Sort Spill"
            ? Op(0, "Sort", Thread(0, 1000, 1000), warnings: "<SpillToTempDb SpillLevel=\"1\" />")
            : Op(0, "Stream Aggregate", Thread(0, 1000, 1000));
        var stmt = Analyze(op, elapsedMs: 1000, dop: 1, queryPlanExtra: "<MemoryGrantInfo GrantWaitTime=\"3000\" />");

        var warning = Assert.Single(Nodes(stmt).SelectMany(n => n.Warnings));
        Assert.Equal(25.0, warning.MaxBenefitPercent);
        Assert.Equal(PlanWarningSeverity.Warning, warning.Severity);
        Assert.Contains("25", warning.Message);
        Assert.Contains("4,000ms", warning.Message);
    }

    [Fact]
    public void KeyLookupGrade_UsesTheTimeWaited()
    {
        var stmt = Analyze(Op(0, "Stream Aggregate", Thread(0, 1000, 1000)), elapsedMs: 1000, dop: 1,
            queryPlanExtra: "<MemoryGrantInfo GrantWaitTime=\"3000\" />");

        var (severity, line) = PlanAnalyzer.GradeKeyLookup(Nodes(stmt).Single(n => n.NodeId == 0), stmt);

        Assert.Equal(PlanWarningSeverity.Warning, severity);
        Assert.Contains("25%", line);
        Assert.Contains("4,000ms", line);
    }

    /// <summary>The tip on a wait's "up to 25%" names the 4,000 ms that it is a share of.</summary>
    [Fact]
    public void WaitTip_NamesTheTimeWaited()
    {
        var stmt = Analyze(Op(0, "Table Scan", Thread(0, 1000, 0)), elapsedMs: 1000, dop: 1,
            waitType: "LCK_M_S", waitMs: 1000, queryPlanExtra: "<MemoryGrantInfo GrantWaitTime=\"3000\" />");
        var tips = new List<string>();

        HeadlessUi.Run(() =>
        {
            var control = new PlanViewerControl();
            typeof(PlanViewerControl).GetMethod("ShowWaitStats", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(control, [stmt]);
            tips.AddRange(control.GetLogicalDescendants().OfType<TextBlock>()
                .Where(t => t.Text == "up to 25%").Select(t => ToolTip.GetTip(t) as string ?? ""));
        });

        var tip = Assert.Single(tips);
        Assert.Contains("LCK_M_S", tip);
        Assert.Contains("4,000", tip);
    }

    /// <summary>The scan was the whole run and a quarter of the time waited, so it does not dominate.</summary>
    [Fact]
    public void ScanShare_UsesTheTimeWaited()
    {
        PlanWarning Scan(string extra) => Assert.Single(Nodes(Analyze(
                Op(0, "Table Scan", Thread(0, 1000, 1000, rows: 10, rowsRead: 1_000_000),
                    "<Predicate><ScalarOperator ScalarString=\"[t].[c]=(1)\" /></Predicate>"),
                elapsedMs: 1000, dop: 1, queryPlanExtra: extra))
            .SelectMany(n => n.Warnings), w => w.WarningType == "Scan With Predicate");

        Assert.Equal(PlanWarningSeverity.Critical, Scan("").Severity);
        var waited = Scan("<MemoryGrantInfo GrantWaitTime=\"3000\" />");
        Assert.Equal(PlanWarningSeverity.Warning, waited.Severity);
        Assert.Equal(25.0, waited.MaxBenefitPercent);
    }

    private static string FromCache(bool? cached) =>
        cached is { } value ? $"RetrievedFromCache=\"{(value ? "true" : "false")}\"" : "";

    private static PlanStatement Compile(bool? cached, bool actual) =>
        Analyze(Op(0, "Table Scan", actual ? Thread(0, 1000, 1000) : ""), elapsedMs: actual ? 1000 : null, dop: 1,
            planAttributes: "CompileTime=\"3000\" CompileCPU=\"1500\"",
            statementAttributes: FromCache(cached));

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

    /// <summary>Every committed plan, as the path below Plans that the test helper takes.</summary>
    private static List<string> PlanFiles() =>
        new[] { "Plans", Path.Combine("Plans", "Parser") }
            .SelectMany(folder => Directory.GetFiles(folder, "*.sqlplan"))
            .Select(file => Path.GetRelativePath("Plans", file))
            .ToList();

    /// <summary>No thread waited longer in a row-mode operator than it did in that operator and all
    /// below it, on every committed actual plan.</summary>
    [Fact]
    public void OwnWait_IsNeverAboveTheThreadsElapsedLessCpu()
    {
        var measured = 0;
        foreach (var file in PlanFiles())
        {
            foreach (var stmt in PlanStatements.EnumerateAll(PlanTestHelper.LoadAndAnalyze(file)))
            {
                if (stmt.RootNode == null)
                    continue;

                foreach (var node in Nodes(stmt).Where(n => n.PerThreadStats.Count > 0
                    && (n.ActualExecutionMode ?? n.ExecutionMode) != "Batch"))
                {
                    var workers = node.PerThreadStats.Where(t => t.ThreadId > 0).ToList();
                    var threads = workers.Count > 0 ? workers : node.PerThreadStats;
                    var own = PlanAnalyzer.GetOwnWaitByThreadMs(node);

                    Assert.Equal(threads.Count, own.Count);
                    foreach (var (thread, ownMs) in threads.Zip(own))
                    {
                        measured++;
                        var allMs = System.Math.Max(0, thread.ActualElapsedMs - thread.ActualCPUMs);
                        Assert.True(ownMs <= allMs,
                            $"{file} node {node.NodeId} thread {thread.ThreadId}: {ownMs} ms of own wait, {allMs} ms with its children");
                    }
                }
            }
        }

        Assert.True(measured > 200, $"only {measured} threads had counters");
    }

    /// <summary>The CPU of the exchange is in the elapsed time of the operator above it, and is no wait.
    /// Spilling: 1,000 ms less the producer's 300 and 500 of CPU, 200 of them the exchange's. A serial
    /// one: the same on thread 0, through a Compute Scalar.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExchangeCpu_IsNoWaitOfTheOperatorAboveIt(bool parallel)
    {
        var scan = Op(3, "Table Scan", Thread(1, 300, 100) + Thread(2, 300, 100));
        var stmt = Analyze(
            parallel
                ? Op(0, "Sort", Thread(1, 1000, 500) + Thread(2, 1000, 500),
                    Exchange(2, "Repartition Streams", Thread(1, 600, 200) + Thread(2, 600, 200), scan),
                    warnings: "<SpillToTempDb SpillLevel=\"1\" />")
                : Op(0, "Stream Aggregate", Thread(0, 1000, 500),
                    Op(1, "Compute Scalar", "", Exchange(2, "Gather Streams", Thread(0, 600, 200), scan))),
            elapsedMs: 1000, dop: 2);

        var own = PlanAnalyzer.GetOwnWaitByThreadMs(Nodes(stmt).Single(n => n.NodeId == 0));
        Assert.All(own, ms => Assert.Equal(200, ms));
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

    /// <summary>A parallel plan that ran with no workers has all its work on thread 0, so the gather's
    /// counter holds the scan's 500 ms and 20 of its own, and the operator above takes both off.</summary>
    [Fact]
    public void GatherCpu_WithNoWorkers_ComesOffItsParent()
    {
        var scan = Op(2, "Table Scan", Thread(0, 800, 500));
        var top = Op(0, "Top", Thread(0, 900, 600), Exchange(1, "Gather Streams", Thread(0, 850, 520), scan));
        var stmt = Analyze(top, elapsedMs: 900, dop: 2);

        AssertOwnCpu(stmt, 2, total: 500, busiest: 500);
        AssertOwnCpu(stmt, 1, total: 20, busiest: 20);
        AssertOwnCpu(stmt, 0, total: 80, busiest: 80);
    }

    /// <summary>Own CPU over all operators is never more than the statement's, on every committed
    /// actual plan.</summary>
    [Fact]
    public void OwnCpu_SumsToNoMoreThanTheStatements()
    {
        var measured = 0;
        foreach (var file in PlanFiles())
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

    /// <summary>TOP (10) WITH TIES over 20,000 rows with one value to sort by, from SQL Server 2022. The
    /// plan has a plain Sort under the Top, and it holds and returns every row.</summary>
    [Fact]
    public void TopWithTies_OnARealPlan_HoldsItsWholeInput()
    {
        var plan = ShowPlanParser.Parse(File.ReadAllText(
            Path.Combine("Plans", "Parser", "top_with_ties_sort_plan.sqlplan")));
        var stmt = PlanTestHelper.FirstStatement(plan);
        stmt.MemoryGrant!.GrantedMemoryKB = 2097152;
        PlanAnalyzer.Analyze(plan);

        Assert.True(stmt.RootNode!.Children[0].WithTies);
        Assert.Contains("Sort (Node 1, 20,000 actual input rows)", Assert.Single(stmt.PlanWarnings,
            w => w.WarningType == "Large Memory Grant").Message);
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
        Assert.Contains("(Node 3, 100 actual input rows per execution)", message);
        Assert.Contains("(Node 1, 5,000 actual input rows)", message);
    }

    /// <summary>Threads hold their rows together: 100 a run on one and 300 a run on the other. The
    /// coordinator's row is no thread that holds any.</summary>
    [Fact]
    public void RepeatedParallelSort_HoldsTheSumOfItsThreads()
    {
        var scan = Op(2, "Table Scan", Thread(0, 0, 0, rows: 0, executions: 0)
            + Thread(1, 0, 0, rows: 1000, executions: 10) + Thread(2, 0, 0, rows: 600, executions: 2));
        var sort = Op(1, "Sort", Thread(1, 0, 0, executions: 10) + Thread(2, 0, 0, executions: 2), scan);

        Assert.Contains("(Node 1, 400 actual input rows per execution)", GrantMessage(Op(0, "Nested Loops", Thread(0, 0, 0), sort)));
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

    private static string Thread(int id, long elapsedMs, long cpuMs, long rows = 0, long executions = 1, long? rowsRead = null) =>
        $"<RunTimeCountersPerThread Thread=\"{id}\" ActualRows=\"{rows}\" ActualExecutions=\"{executions}\" " +
        (rowsRead is { } read ? $"ActualRowsRead=\"{read}\" " : "") +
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
