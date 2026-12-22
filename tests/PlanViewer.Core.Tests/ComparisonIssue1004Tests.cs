using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Web;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1004: the comparison headline, pairing statements that share a query hash, read-ahead reads,
/// the memory grant as a share of a server's memory, and numbers that round up into the next unit.
/// </summary>
public class ComparisonIssue1004Tests
{
    // --- 1 and 2: the headline -----------------------------------------------------------------

    [Theory]
    // Plan A ran in under 1ms. The estimate says B is cheaper, and B ran for five seconds.
    [InlineData(0, 5000, "Plan B is slower overall", ComparisonDirection.Worse)]
    [InlineData(5000, 0, "Plan B is 100% faster overall", ComparisonDirection.Better)]
    [InlineData(0, 0, "Plan A and Plan B are effectively the same overall", ComparisonDirection.Neutral)]
    public void TheHeadlineStaysOnElapsedTimeWhenAPlanRanInNoTime(
        long elapsedA, long elapsedB, string expected, ComparisonDirection direction)
    {
        var result = Compare(
            Plan(Statement("0xAA", "select a;", cost: 100, elapsedMs: elapsedA)),
            Plan(Statement("0xAA", "select a;", cost: 60, elapsedMs: elapsedB)));

        Assert.Equal(expected, result.Verdict!.Text);
        Assert.Equal("elapsed time", result.Verdict.Basis);
        Assert.Equal(direction, result.Verdict.Direction);
        Assert.Equal(direction, result.Statements.Single().NetDirection);
    }

    [Fact]
    public void AStatementNeitherPlanTimedIsLeftOutOfTheHeadlineAndTheHeadlineSaysSo()
    {
        // The assignment SELECT has no query times. Its cost would turn the headline around.
        var result = Compare(
            Plan(
                Statement("0xAA", "select a;", cost: 1, elapsedMs: 200),
                Statement("0xBB", "select @b = 1;", cost: 1)),
            Plan(
                Statement("0xAA", "select a;", cost: 1, elapsedMs: 100),
                Statement("0xBB", "select @b = 1;", cost: 500)));

        Assert.Equal("Plan B is 50.0% faster across the 1 timed statement", result.Verdict!.Text);
        Assert.Equal("elapsed time", result.Verdict.Basis);
    }

    [Fact]
    public void ATimedSubsetNamesThePairsMatchedByPositionAmongIt()
    {
        var onlyPosition = Compare(
            Plan(Statement("0xA1", "select a1;", elapsedMs: 100), Statement("0xBB", "select @b = 1;")),
            Plan(Statement("0xA2", "select a2;", elapsedMs: 150), Statement("0xBB", "select @b = 1;")));
        Assert.Equal(
            "Plan B is 50.0% slower across the 1 timed statement paired by position",
            onlyPosition.Verdict!.Text);

        var some = Compare(
            Plan(
                Statement("0xA1", "select a1;", elapsedMs: 100),
                Statement("0xCC", "select c;", elapsedMs: 100),
                Statement("0xBB", "select @b = 1;")),
            Plan(
                Statement("0xA2", "select a2;", elapsedMs: 150),
                Statement("0xCC", "select c;", elapsedMs: 100),
                Statement("0xBB", "select @b = 1;")));
        Assert.Equal(
            "Plan B is 25.0% slower across the 2 timed statements, 1 of them paired by position",
            some.Verdict!.Text);
    }

    [Fact]
    public void NoStatementTimedByEitherPlanLeavesTheHeadlineOnEstimatedCost()
    {
        var verdict = Compare(
            Plan(Statement("0xBB", "select @b = 1;", cost: 2)),
            Plan(Statement("0xBB", "select @b = 1;", cost: 1))).Verdict!;

        Assert.Equal("Plan B is 50.0% cheaper overall (estimated cost)", verdict.Text);
    }

    [Fact]
    public void APairTimedOnOneSideMovesTheHeadlineToCostWhenTheTimedPairsAgree()
    {
        var verdict = Compare(
            Plan(
                Statement("0xAA", "select a;", cost: 1, elapsedMs: 100),
                Statement("0xBB", "select b;", cost: 1, elapsedMs: 5)),
            Plan(
                Statement("0xAA", "select a;", cost: 2, elapsedMs: 300),
                Statement("0xBB", "select b;", cost: 1))).Verdict!;

        Assert.Equal("Plan B is 50.0% costlier overall (estimated cost)", verdict.Text);
    }

    [Theory]
    // Cost says cheaper, the timed statement says slower.
    [InlineData(1, 300)]
    // Cost says costlier, the timed statement says faster.
    [InlineData(20, 50)]
    // Cost says the same, the timed statement says slower.
    [InlineData(10, 300)]
    // Cost says cheaper, the timed statement says nothing changed.
    [InlineData(1, 100)]
    public void NoHeadlineWhenCostGoesAgainstTheStatementsThatWereTimed(double costB, long elapsedB)
    {
        var result = Compare(
            Plan(
                Statement("0xAA", "select a;", cost: 10, elapsedMs: 100),
                Statement("0xBB", "select b;", cost: 10, elapsedMs: 5)),
            Plan(
                Statement("0xAA", "select a;", cost: costB, elapsedMs: elapsedB),
                Statement("0xBB", "select b;", cost: 10)));

        Assert.Null(result.Verdict);
        Assert.Equal(2, result.Statements.Count);
    }

    // --- 3: statements that share a query hash -------------------------------------------------

    [Fact]
    public void EqualTextsPairFirstInsideOneQueryHash()
    {
        const string one = "select c from dbo.t where id = 1;";
        const string two = "select c from dbo.t where id = 2;";

        var swapped = Compare(
            Plan(Statement("0xAA", one), Statement("0xAA", two)),
            Plan(Statement("0xAA", two), Statement("0xAA", one)));

        Assert.Equal([one, two], swapped.Statements.Select(s => s.StatementText));
        Assert.All(swapped.Statements, s => Assert.Null(s.StatementTextB));
        Assert.All(swapped.Statements, s => Assert.Equal(StatementMatchBasis.QueryHash, s.MatchedBy));

        var fewer = Compare(
            Plan(Statement("0xAA", one), Statement("0xAA", two)),
            Plan(Statement("0xAA", "select c\r\n  from dbo.t where id = 2;")));

        var paired = Assert.Single(fewer.Statements, s => s.Presence == StatementPresence.Both);
        Assert.Equal(two, paired.StatementText);
        Assert.Null(paired.StatementTextB);
        Assert.Equal(one, Assert.Single(fewer.Statements, s => s.Presence == StatementPresence.OnlyInA).StatementText);
    }

    [Fact]
    public void WhatHasNoEqualTextStillPairsInOrderInsideItsHash()
    {
        var result = Compare(
            Plan(
                Statement("0xAA", "select 1 where id = 1;"),
                Statement("0xAA", "select 1 where id = 2;"),
                Statement("0xAA", "select 1 where id = 3;")),
            Plan(
                Statement("0xAA", "select 1 where id = 9;"),
                Statement("0xAA", "select 1 where id = 1;"),
                Statement("0xAA", "select 1 where id = 8;")));

        Assert.Equal(3, result.Statements.Count);
        Assert.Null(result.Statements[0].StatementTextB);
        Assert.Equal("select 1 where id = 9;", result.Statements[1].StatementTextB);
        Assert.Equal("select 1 where id = 8;", result.Statements[2].StatementTextB);
    }

    [Fact]
    public void ThousandsOfStatementsOfOneHashEachFindTheirOwnText()
    {
        var texts = Enumerable.Range(0, 5000).Select(i => $"select 1 where id = {i};").ToList();

        var result = Compare(
            Plan(texts.Select(t => Statement("0xAA", t)).ToArray()),
            Plan(texts.AsEnumerable().Reverse().Select(t => Statement("0xAA", t)).ToArray()));

        Assert.Equal(5000, result.Statements.Count);
        Assert.All(result.Statements, s => Assert.Null(s.StatementTextB));
    }

    // --- 4: read-ahead reads -------------------------------------------------------------------

    [Fact]
    public void AColdScanAndAWarmOneDifferInTheirReadAheadRow()
    {
        var result = Compare(
            Plan(Reads(physical: 0, readAheads: 40_000)),
            Plan(Reads(physical: 0, readAheads: 0)));

        var metrics = result.Statements.Single().Metrics;
        var row = metrics.Single(m => m.Label == "Read-ahead reads");
        Assert.Equal("40,000", row.DisplayA);
        Assert.Equal("0", row.DisplayB);
        Assert.Equal("eliminated", row.DeltaLabel);
        Assert.Equal(ComparisonDirection.Better, row.Direction);
        // The physical figure is what it was: neither side counted a physical read.
        Assert.DoesNotContain(metrics, m => m.Label == "Physical reads");
        Assert.Contains("Read-ahead reads:   40,000 -> 0", ComparisonFormatter.Compare(result));
    }

    [Fact]
    public void ReadAheadsReachTheJsonAndTheTextReport()
    {
        var result = ResultMapper.Map(
            PlanTestHelper.LoadAndAnalyze("memory_grant_wait_plan.sqlplan"), "memory_grant_wait_plan.sqlplan");

        using var json = JsonDocument.Parse(
            JsonSerializer.Serialize(result, AnalysisJson.Indented),
            new JsonDocumentOptions { MaxDepth = AnalysisJson.MaxDepth });
        var operators = JsonOperators(json.RootElement.GetProperty("statements")[0].GetProperty("operator_tree"))
            .ToList();

        Assert.Equal(1_512_936, operators.Sum(o => ReadCount(o, "actual_read_aheads")));
        Assert.Equal(0, operators.Sum(o => ReadCount(o, "actual_physical_reads")));
        Assert.Contains("read-ahead reads", TextFormatter.Format(result));

        HeadlessUi.Run(() =>
            Assert.Contains(AdviceLines(result), line => line.Contains("read-ahead reads")));
    }

    [Fact]
    public void TheWebTooltipListsReadAheadReads()
    {
        var node = new PlanNode { HasActualStats = true, ActualReadAheads = 12 };

        var tooltip = Invariant(() => PlanViewFormat.BuildTooltip(node));

        Assert.Contains("Read-ahead reads: 12", tooltip);
    }

    // --- 5: the memory grant's share -----------------------------------------------------------

    [Theory]
    // The default setting, on a server with 128 GB.
    [InlineData(2147483647, 131072, "7.8% of physical memory")]
    // Set, but above what the server has.
    [InlineData(200000, 131072, "7.8% of physical memory")]
    // Set below physical memory.
    [InlineData(102400, 131072, "10.0% of max server memory")]
    // Physical memory unreadable: the setting is still a limit, the default is not one.
    [InlineData(102400, 0, "10.0% of max server memory")]
    [InlineData(2147483647, 0, null)]
    [InlineData(0, 131072, null)]
    public void TheGrantIsAShareOfTheMemoryThatLimitsIt(long maxServerMB, long physicalMB, string? share)
    {
        var result = new AnalysisResult
        {
            ServerContext = new ServerContextResult { MaxServerMemoryMB = maxServerMB, PhysicalMemoryMB = physicalMB },
            Statements =
            {
                new StatementResult
                {
                    StatementText = "select 1;",
                    MemoryGrant = new MemoryGrantResult { GrantedKB = 10L * 1024 * 1024, MaxUsedKB = 1024 }
                }
            }
        };

        var report = Invariant(() => TextFormatter.Format(result));
        var grantLine = report.Split('\n').Single(line => line.StartsWith("Memory grant:", StringComparison.Ordinal));
        var expected = share == null ? "utilized)" : $"utilized, {share})";
        Assert.EndsWith(expected, grantLine.TrimEnd());

        HeadlessUi.Run(() => Invariant(() =>
        {
            var line = AdviceLines(result).Single(l => l.StartsWith("Memory grant: ", StringComparison.Ordinal));
            Assert.EndsWith(expected, line);
            return true;
        }));
    }

    // --- 6: numbers that round into the next unit ----------------------------------------------

    [Theory]
    [InlineData(59_949, "59.9s")]
    [InlineData(59_950, "1m 0s")]
    [InlineData(59_999, "1m 0s")]
    [InlineData(60_000, "1m 0s")]
    [InlineData(61_000, "1m 1s")]
    public void ADurationNeverReadsSixtySeconds(long ms, string expected)
    {
        Assert.Equal(expected, MetricFormatter.FormatDuration(ms, CultureInfo.InvariantCulture));
        Assert.Equal(expected, MetricFormatter.FormatDuration((double)ms, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(0.00994, "9.9 ms/sec")]
    [InlineData(0.00996, "10 ms/sec")]
    [InlineData(0.9994, "999 ms/sec")]
    [InlineData(0.9996, "1.0 s/sec")]
    [InlineData(59.94, "59.9 s/sec")]
    [InlineData(59.96, "1.0 min/sec")]
    public void AWaitRatioTakesTheUnitOfTheNumberItPrints(double ratio, string expected)
    {
        Assert.Equal(expected, Invariant(() => WaitRatioFormatter.Format(ratio)));
    }

    [Theory]
    [InlineData(1_048_524, "1,023.9 MB")]
    [InlineData(1_048_525, "1.00 GB")]
    [InlineData(1_048_575, "1.00 GB")]
    public void AKilobyteSizeNeverReadsAThousandAndTwentyFourMegabytes(long kb, string expected)
    {
        Assert.Equal(expected, TextFormatter.FormatMemoryGrantKB(kb, CultureInfo.InvariantCulture));
        Assert.Equal(expected, Invariant(() => PlanViewFormat.FormatKB(kb)));

        var result = new AnalysisResult
        {
            Statements =
            {
                new StatementResult
                {
                    StatementText = "select 1;",
                    MemoryGrant = new MemoryGrantResult { GrantedKB = kb, MaxUsedKB = 1 }
                }
            }
        };
        Assert.Contains(expected + " granted", Invariant(() => HtmlExporter.Export(result, "")));
    }

    [Fact]
    public void TheAppsOwnSizesRoundIntoTheNextUnitToo()
    {
        Invariant(() =>
        {
            Assert.Equal("1,023", QueryStoreOverviewControl.FormatMegabytes(1023.4).Replace(" MB", ""));
            Assert.Equal("1 GB", QueryStoreOverviewControl.FormatMegabytes(1023.6));
            Assert.Equal("1 TB", QueryStoreOverviewControl.FormatMegabytes(1024 * 1024 - 1));

            Assert.Equal("1 KB", PlanViewerControl.FormatBytes(1023.6));
            Assert.Equal("1 MB", PlanViewerControl.FormatBytes(1_048_575));
            Assert.Equal("1.0 GB", PlanViewerControl.FormatBytes(1024d * 1024 * 1024 - 1));
            return true;
        });
    }

    // --- Construction --------------------------------------------------------------------------

    private static T Invariant<T>(Func<T> read)
    {
        var previous = CultureInfo.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return read();
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    private static ComparisonResult Compare(AnalysisResult planA, AnalysisResult planB) =>
        Invariant(() => ComparisonFormatter.Build(planA, planB, "A", "B"));

    private static AnalysisResult Plan(params StatementResult[] statements) =>
        new() { Statements = statements.ToList() };

    private static StatementResult Statement(string hash, string text, double cost = 1, long? elapsedMs = null) =>
        new()
        {
            StatementText = text,
            StatementType = "SELECT",
            QueryHash = hash,
            EstimatedCost = cost,
            QueryTime = elapsedMs is { } elapsed
                ? new QueryTimeResult { ElapsedTimeMs = elapsed, CpuTimeMs = elapsed }
                : null
        };

    private static StatementResult Reads(long physical, long readAheads)
    {
        var statement = Statement("0xAA", "select a;");
        statement.OperatorTree = new OperatorResult
        {
            PhysicalOp = "Clustered Index Scan",
            ActualRows = 1,
            ActualPhysicalReads = physical,
            ActualReadAheads = readAheads
        };
        return statement;
    }

    private static IEnumerable<JsonElement> JsonOperators(JsonElement node)
    {
        yield return node;
        foreach (var child in node.GetProperty("children").EnumerateArray())
            foreach (var descendant in JsonOperators(child))
                yield return descendant;
    }

    private static long ReadCount(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : 0;

    private static List<string> AdviceLines(AnalysisResult result) =>
        AdviceContentBuilder.Build("", result)
            .GetLogicalDescendants().OfType<SelectableTextBlock>()
            .Select(b => b.Inlines?.Text ?? b.Text ?? "")
            .ToList();
}
