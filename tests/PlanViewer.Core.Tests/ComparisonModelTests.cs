using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using PlanViewer.Core.Output;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The structure behind the comparison: what each metric row says changed, and — the part that
/// cannot be read off a sign — which way that counts as having gone.
///
/// <para><b>Why direction is tested this hard.</b> The obvious implementation is
/// <c>b &lt; a ? better : worse</c>, and it is wrong twice over. It calls two identical plans a
/// regression, because equality falls through to the worse branch — which is exactly what the text
/// report has always printed, and exactly what must NOT reach a red chip. And it colours estimated
/// rows, where falling is not an improvement at all: the optimizer estimating fewer rows is very
/// often the estimate getting worse. Every metric states its own polarity and these pin it.</para>
///
/// <para>Plans are built by hand rather than loaded from fixtures. The arithmetic under test wants
/// a 100ms statement against a 50ms one and a warning count of exactly three; hunting for a fixture
/// pair that happens to produce those would test the fixtures.</para>
/// </summary>
public class ComparisonModelTests
{
    // --- Delta arithmetic ----------------------------------------------------------------------

    [Fact]
    public void AHalvedRuntimeIsFiftyPercentFasterAndCountsAsBetter()
    {
        var metric = Metric(
            Compare(Plan(Statement(elapsedMs: 100)), Plan(Statement(elapsedMs: 50))),
            "Runtime");

        Assert.Equal(100d, metric.ValueA);
        Assert.Equal(50d, metric.ValueB);
        Assert.Equal(50d, metric.DeltaPercent);
        Assert.Equal("50.0% faster", metric.DeltaLabel);
        Assert.Equal(ComparisonDirection.Better, metric.Direction);
    }

    [Fact]
    public void AMultipliedRuntimeIsAPercentageOfPlanANotOfPlanB()
    {
        /* 100 -> 1,486 is 1,386% more than A, and 93% less than B. The report has always spoken in
           terms of A, which is what makes "1,386% slower" mean "took fourteen times as long". */
        var metric = Metric(
            Compare(Plan(Statement(elapsedMs: 100)), Plan(Statement(elapsedMs: 1486))),
            "Runtime");

        Assert.Equal(1386d, metric.DeltaPercent);
        Assert.Equal("1,386% slower", metric.DeltaLabel);
        Assert.Equal(ComparisonDirection.Worse, metric.Direction);
    }

    [Fact]
    public void ARunawayPercentageIsCappedRatherThanPrinted()
    {
        // 1ms -> 10 minutes is 59,999,900%. A chip that wide is not a fact, it is a layout bug.
        var metric = Metric(
            Compare(Plan(Statement(elapsedMs: 1)), Plan(Statement(elapsedMs: 600_000))),
            "Runtime");

        Assert.Equal(9999d, metric.DeltaPercent);
        Assert.Equal("more than 9,999% slower", metric.DeltaLabel);
    }

    [Fact]
    public void PercentagesKeepADecimalUntilTheyReachThreeDigits()
    {
        Assert.Equal("99.3% faster", Metric(
            Compare(Plan(Statement(elapsedMs: 1000)), Plan(Statement(elapsedMs: 7))), "Runtime").DeltaLabel);

        Assert.Equal("100% slower", Metric(
            Compare(Plan(Statement(elapsedMs: 50)), Plan(Statement(elapsedMs: 100))), "Runtime").DeltaLabel);
    }

    // --- Direction is per metric, never inferred from the sign ---------------------------------

    [Fact]
    public void TwoIdenticalPlansAreNeutralAndSayNoChange()
    {
        var statement = Compare(Plan(Statement(cost: 12.5, elapsedMs: 80)), Plan(Statement(cost: 12.5, elapsedMs: 80)))
            .Statements.Single();

        Assert.Equal("no change", statement.Metrics.Single(m => m.Label == "Estimated cost").DeltaLabel);
        Assert.All(statement.Metrics, metric =>
            Assert.Equal(ComparisonDirection.Neutral, metric.Direction));
        Assert.Equal(ComparisonDirection.Neutral, statement.NetDirection);
    }

    [Theory]
    [InlineData(10d, 1000d)]
    [InlineData(1000d, 10d)]
    public void EstimatedRowsMovingEitherWayIsNeverAVerdict(double rowsA, double rowsB)
    {
        /* The trap the whole polarity enum exists for. Fewer estimated rows is not less work — it
           is frequently a worse estimate — so the size of the change is reported and the judgement
           is withheld. */
        var metric = Metric(Compare(Plan(Statement(rows: rowsA)), Plan(Statement(rows: rowsB))), "Estimated rows");

        Assert.Equal(ComparisonPolarity.None, metric.Polarity);
        Assert.Equal(ComparisonDirection.Neutral, metric.Direction);
        Assert.NotNull(metric.DeltaPercent);
    }

    [Fact]
    public void DopIsShownRawWithNoDeltaAndNoVerdict()
    {
        var metric = Metric(
            Compare(Plan(Statement(dop: 1, runtime: true)), Plan(Statement(dop: 8, runtime: true))), "DOP");

        Assert.Equal("1", metric.DisplayA);
        Assert.Equal("8", metric.DisplayB);
        Assert.Null(metric.DeltaLabel);
        Assert.Null(metric.DeltaPercent);
        Assert.Equal(ComparisonDirection.Neutral, metric.Direction);
    }

    /// <summary>#651: the Warnings metric is a count, so suppressed warnings are left out of it.</summary>
    [Fact]
    public void TheWarningsMetricDoesNotCountSuppressedWarnings()
    {
        var withSuppressed = Statement(warnings: 3);
        withSuppressed.Warnings[0].IsSuppressed = true;
        withSuppressed.Warnings[1].IsSuppressed = true;

        var metric = Metric(Compare(Plan(Statement(warnings: 3)), Plan(withSuppressed)), "Warnings");

        Assert.Equal("2 resolved", metric.DeltaLabel);
    }

    [Fact]
    public void FewerWarningsIsBetterAndMoreIsWorse_WithoutInventingAPercentage()
    {
        var resolved = Metric(Compare(Plan(Statement(warnings: 3)), Plan(Statement(warnings: 1))), "Warnings");
        Assert.Equal("2 resolved", resolved.DeltaLabel);
        Assert.Equal(ComparisonDirection.Better, resolved.Direction);
        Assert.Null(resolved.DeltaPercent);

        var added = Metric(Compare(Plan(Statement(warnings: 1)), Plan(Statement(warnings: 3))), "Warnings");
        Assert.Equal("2 new", added.DeltaLabel);
        Assert.Equal(ComparisonDirection.Worse, added.Direction);

        var same = Metric(Compare(Plan(Statement(warnings: 2)), Plan(Statement(warnings: 2))), "Warnings");
        Assert.Equal("no change", same.DeltaLabel);
        Assert.Equal(ComparisonDirection.Neutral, same.Direction);
    }

    /// <summary>A count is exact: the threshold for a measured change does not reach it.</summary>
    [Theory]
    [InlineData(5000, 5001, "1 new", ComparisonDirection.Worse)]
    [InlineData(5001, 5000, "1 resolved", ComparisonDirection.Better)]
    public void ACountOneApartIsAChangeHoweverLargeItIs(
        int countA, int countB, string label, ComparisonDirection direction)
    {
        var metric = Metric(
            Compare(Plan(Statement(warnings: countA)), Plan(Statement(warnings: countB))), "Warnings");

        Assert.Equal(label, metric.DeltaLabel);
        Assert.Equal(direction, metric.Direction);
    }

    [Fact]
    public void AMetricArrivingFromNothingIsWorseAndOneGoingToNothingIsBetter()
    {
        // Both sides carry runtime figures, so a zero grant is a measured zero and the change is real.
        var appeared = Metric(
            Compare(Plan(Statement(runtime: true)), Plan(Statement(grantKb: 4096, runtime: true))), "Memory grant");
        Assert.Equal("new", appeared.DeltaLabel);
        Assert.Null(appeared.DeltaPercent);
        Assert.Equal(ComparisonDirection.Worse, appeared.Direction);

        var gone = Metric(
            Compare(Plan(Statement(grantKb: 4096, runtime: true)), Plan(Statement(runtime: true))), "Memory grant");
        Assert.Equal("eliminated", gone.DeltaLabel);
        Assert.Equal(ComparisonDirection.Better, gone.Direction);
    }

    [Fact]
    public void AMetricOnlyOnePlanHasClaimsNothingAtAll()
    {
        // An actual plan against an estimated one. There is no runtime on the other side to have
        // changed from, so the row shows both cells and withholds everything else.
        var result = Compare(Plan(Statement(elapsedMs: 900)), Plan(Statement()));
        var metric = Metric(result, "Runtime");

        Assert.Equal("900ms", metric.DisplayA);
        Assert.Equal("N/A", metric.DisplayB);
        Assert.Null(metric.DeltaLabel);
        Assert.Null(metric.DeltaPercent);
        Assert.Equal(ComparisonDirection.Neutral, metric.Direction);

        Assert.Equal(
            "Note: Plan B is an estimated plan. Runtime metrics only available for the actual plan.",
            result.EstimatedPlanNote);
    }

    [Fact]
    public void AMetricThatIsZeroInBothPlansIsNotARow()
    {
        var statement = Compare(Plan(Statement(cost: 0, rows: 0)), Plan(Statement(cost: 0, rows: 0)))
            .Statements.Single();

        Assert.DoesNotContain(statement.Metrics, metric => metric.Label == "Estimated cost");
        Assert.DoesNotContain(statement.Metrics, metric => metric.Label == "Estimated rows");
        Assert.Empty(statement.Metrics);
    }

    [Fact]
    public void ReadsComeFromTheWholeOperatorTreeNotJustItsRoot()
    {
        var result = Compare(
            Plan(Statement(io: (Logical: 400, Physical: 10))),
            Plan(Statement(io: (Logical: 100, Physical: 10))));

        var logical = Metric(result, "Logical reads");
        Assert.Equal("400", logical.DisplayA);
        Assert.Equal("100", logical.DisplayB);
        Assert.Equal(ComparisonDirection.Better, logical.Direction);

        // Equal on both sides, so it is a row that exists and says nothing happened.
        Assert.Equal(ComparisonDirection.Neutral, Metric(result, "Physical reads").Direction);
    }

    [Fact]
    public void ReadsAndGrantAgainstAPlanWithNoRuntimeDataClaimNothingAtAll()
    {
        // Plan B is an estimated plan: no operator carries runtime figures. It did not read zero
        // pages and was not granted zero memory, so there is nothing to call "eliminated" or "new".
        var result = Compare(
            Plan(Statement(io: (Logical: 400, Physical: 10), grantKb: 4096)),
            Plan(Statement()));

        foreach (var label in new[] { "Logical reads", "Physical reads", "Memory grant" })
        {
            var metric = Metric(result, label);
            Assert.NotEqual("N/A", metric.DisplayA);
            Assert.Equal("N/A", metric.DisplayB);
            Assert.Null(metric.DeltaLabel);
            Assert.Null(metric.DeltaPercent);
            Assert.Equal(ComparisonDirection.Neutral, metric.Direction);
        }

        // And the other way round: the estimated plan on the left.
        var reversed = Compare(
            Plan(Statement()),
            Plan(Statement(io: (Logical: 400, Physical: 10), grantKb: 4096)));

        foreach (var label in new[] { "Logical reads", "Physical reads", "Memory grant" })
        {
            var metric = Metric(reversed, label);
            Assert.Equal("N/A", metric.DisplayA);
            Assert.Null(metric.DeltaLabel);
            Assert.Equal(ComparisonDirection.Neutral, metric.Direction);
        }
    }

    [Fact]
    public void AnActualPlanWithNoQueryTimeStillComparesItsReadsAgainstAnotherActualPlan()
    {
        // Runtime data is judged by operator presence, not by QueryTimeStats: a plan from before
        // SQL Server 2016 has per-operator reads and no statement-level times.
        var a = Statement(io: (Logical: 400, Physical: 10));
        var b = Statement(io: (Logical: 100, Physical: 10));
        Assert.Null(a.QueryTime);
        Assert.Null(b.QueryTime);

        var logical = Metric(Compare(Plan(a), Plan(b)), "Logical reads");

        Assert.Equal("75.0% fewer", logical.DeltaLabel);
        Assert.Equal(ComparisonDirection.Better, logical.Direction);
    }

    [Fact]
    public void TheWarningsMetricCountsOperatorWarningsAndLeavesOutSuppressedOnes()
    {
        // Three findings on operators, one of them below the root and one more suppressed.
        var before = Statement(io: (Logical: 400, Physical: 10));
        before.OperatorTree!.Warnings.Add(Finding("Implicit Conversion"));
        before.OperatorTree.Children[0].Warnings.Add(Finding("Key Lookup"));
        before.OperatorTree.Children[0].Warnings.Add(Finding("Spill"));
        var suppressed = Finding("Scan With Predicate");
        suppressed.IsSuppressed = true;
        before.OperatorTree.Children[0].Warnings.Add(suppressed);

        var metric = Metric(
            Compare(Plan(before), Plan(Statement(io: (Logical: 400, Physical: 10)))), "Warnings");

        Assert.Equal("3", metric.DisplayA);
        Assert.Equal("0", metric.DisplayB);
        Assert.Equal("3 resolved", metric.DeltaLabel);
        Assert.Equal(ComparisonDirection.Better, metric.Direction);
    }

    [Fact]
    public void TheWarningsMetricLeavesOutTheWaitFindingsThatHaveTheirOwnRows()
    {
        var waited = Statement(warnings: 1, waits: [("CXPACKET", 1)]);
        waited.Warnings.Add(Finding("Wait: CXPACKET"));

        var metric = Metric(Compare(Plan(Statement(warnings: 1)), Plan(waited)), "Warnings");

        Assert.Equal("1", metric.DisplayB);
        Assert.Equal("no change", metric.DeltaLabel);
    }

    [Fact]
    public void InfoFindingsHaveTheirOwnRow_AndAreNotCountedAsWarnings()
    {
        var informed = Statement(warnings: 1);
        informed.Warnings.Add(new() { Type = "Note", Severity = "Info", Message = "x" });

        var result = Compare(Plan(Statement(warnings: 1)), Plan(informed));

        Assert.Equal("1", Metric(result, "Warnings").DisplayB);
        Assert.Equal("no change", Metric(result, "Warnings").DeltaLabel);
        Assert.Equal("0", Metric(result, "Info findings").DisplayA);
        Assert.Equal("1", Metric(result, "Info findings").DisplayB);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(2, 0)]
    public void TheWarningsMetricClaimsNoChangeBetweenAnEstimatedAndAnActualPlan(
        int estimatedWarnings, int actualWarnings)
    {
        var estimated = Plan(Statement(warnings: estimatedWarnings));
        var actual = Plan(Statement(warnings: actualWarnings, elapsedMs: 100, runtime: true));

        foreach (var (a, b) in new[] { (estimated, actual), (actual, estimated) })
        {
            var metric = Metric(Compare(a, b), "Warnings");

            Assert.NotNull(metric.ValueA);
            Assert.NotNull(metric.ValueB);
            Assert.Null(metric.DeltaLabel);
            Assert.Equal(ComparisonDirection.Neutral, metric.Direction);
        }

        Assert.Contains(
            $"Warnings:           {estimatedWarnings} -> {actualWarnings}{Environment.NewLine}",
            ComparisonFormatter.Compare(estimated, actual, "A", "B"));
    }

    // --- Statement pairing ---------------------------------------------------------------------

    [Fact]
    public void AStatementWithNoHashThatMovedStillPairsWithItsOwnText()
    {
        // A = [select, SET], B = [SET, select]. The select pairs on its hash. The SET has no hash,
        // so it used to be paired by absolute index: B's SET (index 0) against nothing, A's SET
        // (index 1) against nothing, two "only in" blocks for one unchanged statement.
        var result = Compare(
            Plan(
                Statement(hash: "0xAA", text: "select 1;"),
                Statement(hash: "", text: "SET NOCOUNT ON;")),
            Plan(
                Statement(hash: "", text: "SET NOCOUNT ON;"),
                Statement(hash: "0xAA", text: "select 1;")));

        Assert.Equal(2, result.Statements.Count);
        Assert.All(result.Statements, statement => Assert.Equal(StatementPresence.Both, statement.Presence));
        Assert.Equal(
            ["select 1;", "SET NOCOUNT ON;"],
            result.Statements.Select(statement => statement.StatementText));
    }

    [Fact]
    public void StatementsWhoseHashChangedPairOnEqualTextBeforeFallingBackToPosition()
    {
        // Both statements swapped places and both hashes changed. Position alone would put "select
        // a" (cost 10) against "select b" (cost 20); pairing on text puts each against itself.
        var result = Compare(
            Plan(
                Statement(hash: "0x01", text: "select a from t;", cost: 10),
                Statement(hash: "0x02", text: "select b from t;", cost: 20)),
            Plan(
                Statement(hash: "0x12", text: "select b from t;", cost: 20),
                Statement(hash: "0x11", text: "select a from t;", cost: 10)));

        Assert.Equal(2, result.Statements.Count);
        Assert.All(result.Statements, statement => Assert.Equal(StatementPresence.Both, statement.Presence));
        Assert.Equal(
            ["select a from t;", "select b from t;"],
            result.Statements.Select(statement => statement.StatementText));
        Assert.All(
            result.Statements,
            statement =>
            {
                var cost = statement.Metrics.Single(metric => metric.Label == "Estimated cost");
                Assert.Equal(cost.DisplayA, cost.DisplayB);
            });
    }

    [Fact]
    public void StatementsWithNothingInCommonStillPairInOrder()
    {
        var result = Compare(
            Plan(Statement(hash: "0x01", text: "select a from t;")),
            Plan(Statement(hash: "0x11", text: "select z from u;")));

        var only = Assert.Single(result.Statements);
        Assert.Equal(StatementPresence.Both, only.Presence);
    }

    [Fact]
    public void ARewrittenStatementStillPairsWhenTheOtherPlanHasMovedOrAddedOne()
    {
        // The unchanged statement moved, so the two rewritten ones sit at different positions.
        var moved = Compare(
            Plan(
                Statement(hash: "0x01", text: "select a from t;"),
                Statement(hash: "0xAA", text: "select 1;")),
            Plan(
                Statement(hash: "0xAA", text: "select 1;"),
                Statement(hash: "0x11", text: "select a from t2;")));

        Assert.Equal(2, moved.Statements.Count);
        Assert.All(moved.Statements, statement => Assert.Equal(StatementPresence.Both, statement.Presence));

        // Plan B gained a SET ahead of the rewritten query. The query is not paired with the SET.
        var added = Compare(
            Plan(Statement(hash: "0x01", text: "select a from t;")),
            Plan(
                Statement(hash: "", text: "SET NOCOUNT ON;", kind: "SET ON/OFF"),
                Statement(hash: "0x11", text: "select a from t2;")));

        Assert.Equal(
            [StatementPresence.Both, StatementPresence.OnlyInB],
            added.Statements.Select(statement => statement.Presence));
        Assert.Equal("select a from t;", added.Statements[0].StatementText);
        Assert.Equal("SET NOCOUNT ON;", added.Statements[1].StatementText);
    }

    [Fact]
    public void StatementsOfDifferentKindsAreLeftUnpaired()
    {
        var result = Compare(
            Plan(Statement(hash: "0x01", text: "select a from t;")),
            Plan(Statement(hash: "0x11", text: "update t set a = 1;", kind: "UPDATE")));

        Assert.Equal(
            [StatementPresence.OnlyInA, StatementPresence.OnlyInB],
            result.Statements.Select(statement => statement.Presence));
        Assert.Null(result.Verdict);
    }

    [Fact]
    public void ALeftoverWithNoPartnerOfItsKindLeftIsOnlyInItsOwnPlan()
    {
        var result = Compare(
            Plan(
                Statement(hash: "0x01", text: "select a from t;", cost: 10),
                Statement(hash: "0x02", text: "select b from t;", cost: 20)),
            Plan(Statement(hash: "0x11", text: "select z from u;", cost: 5)));

        Assert.Equal(
            [StatementPresence.Both, StatementPresence.OnlyInA],
            result.Statements.Select(statement => statement.Presence));
        Assert.Equal("select b from t;", result.Statements[1].StatementText);

        var cost = result.Statements[0].Metrics.Single(metric => metric.Label == "Estimated cost");
        Assert.Equal("10", cost.DisplayA);
        Assert.Equal("5", cost.DisplayB);
    }

    [Fact]
    public void LeftoverStatementTypesPairWhateverTheirCase()
    {
        var result = Compare(
            Plan(Statement(hash: "0x01", text: "select a from t;", kind: "Select")),
            Plan(Statement(hash: "0x11", text: "select z from u;", kind: "SELECT")));

        var only = Assert.Single(result.Statements);
        Assert.Equal(StatementPresence.Both, only.Presence);
    }

    [Fact]
    public void StatementsOnlyInPlanBComeAfterThePlanAEntries()
    {
        // Plan B's unpaired INSERT is its first statement and still lists last.
        var result = Compare(
            Plan(
                Statement(hash: "0x01", text: "select a from t;"),
                Statement(hash: "0x02", text: "update t set a = 1;", kind: "UPDATE")),
            Plan(
                Statement(hash: "0x11", text: "insert u values (1);", kind: "INSERT"),
                Statement(hash: "0x12", text: "select z from u;")));

        Assert.Equal(
            [StatementPresence.Both, StatementPresence.OnlyInA, StatementPresence.OnlyInB],
            result.Statements.Select(statement => statement.Presence));
        Assert.Equal(
            ["select a from t;", "update t set a = 1;", "insert u values (1);"],
            result.Statements.Select(statement => statement.StatementText));
    }

    // --- Waits ---------------------------------------------------------------------------------

    [Fact]
    public void WaitsAgainstAPlanWithNoRuntimeDataReadAsNotMeasured()
    {
        var actual = Plan(Statement(elapsedMs: 100, runtime: true, waits: [("CXPACKET", 400)]));
        var estimated = Plan(Statement());

        var forward = Assert.Single(Compare(actual, estimated).Statements.Single().Waits);
        Assert.Equal("not measured", forward.DisplayB);
        Assert.Null(forward.WaitTimeMsB);
        Assert.Null(forward.DeltaLabel);
        Assert.Null(forward.DeltaPercent);
        Assert.Equal(ComparisonDirection.Neutral, forward.Direction);

        var reversed = Assert.Single(Compare(estimated, actual).Statements.Single().Waits);
        Assert.Equal("not measured", reversed.DisplayA);
        Assert.Null(reversed.DeltaLabel);
        Assert.Equal(ComparisonDirection.Neutral, reversed.Direction);

        Assert.Contains("Plan B: not measured", ComparisonFormatter.Compare(actual, estimated, "A", "B"));
        Assert.Contains("Plan A: not measured", ComparisonFormatter.Compare(estimated, actual, "A", "B"));
    }

    [Fact]
    public void AWaitMissingFromARunThatWasMeasuredIsStillEliminated()
    {
        var wait = Assert.Single(Compare(
            Plan(Statement(elapsedMs: 500, runtime: true, waits: [("CXPACKET", 400)])),
            Plan(Statement(elapsedMs: 100, runtime: true)))
            .Statements.Single().Waits);

        Assert.Equal("eliminated", wait.DeltaLabel);
        Assert.Equal(ComparisonDirection.Better, wait.Direction);
    }

    [Fact]
    public void WaitsAgainstAnActualPlanWithNoQueryTimesReadAsNotMeasured()
    {
        // A plan from before SQL Server 2016 SP1 can have operator figures, no query times and no waits.
        var newer = Plan(Statement(elapsedMs: 500, runtime: true, waits: [("CXPACKET", 400)]));
        var older = Plan(Statement(runtime: true));

        var wait = Assert.Single(Compare(newer, older).Statements.Single().Waits);

        Assert.Equal("not measured", wait.DisplayB);
        Assert.Null(wait.DeltaLabel);
        Assert.Equal(ComparisonDirection.Neutral, wait.Direction);
    }

    [Theory]
    [InlineData("11.0.7001.0", false)] // 2012 SP4: query times, no waits
    [InlineData("12.0.6024.0", false)] // 2014 SP3: query times, no waits
    [InlineData("12.0.2000.8", true)]  // Azure SQL Database
    [InlineData("13.0.1601.5", false)] // 2016 RTM
    [InlineData("13.0.2218.0", false)] // 2016 RTM, last updates
    [InlineData("13.0.4001.0", true)]  // 2016 SP1
    [InlineData("16.0.4255.1", true)]
    [InlineData(null, true)]
    [InlineData("13.0", true)]
    [InlineData("not a build", true)]
    public void AnActualPlanWithNoWaitsMeasuredThemOnlyWhenItsServerRecordsThem(string? build, bool records)
    {
        var newer = Plan(Statement(elapsedMs: 500, runtime: true, waits: [("SOS_SCHEDULER_YIELD", 400)]));
        newer.SqlServerBuild = "16.0.4255.1";
        var other = Plan(Statement(elapsedMs: 100, runtime: true));
        other.SqlServerBuild = build;

        var forward = Assert.Single(Compare(newer, other).Statements.Single().Waits);
        Assert.Equal(records ? "eliminated" : null, forward.DeltaLabel);
        Assert.Equal(records, forward.DisplayB != "not measured");

        var reversed = Assert.Single(Compare(other, newer).Statements.Single().Waits);
        Assert.Equal(records ? "new" : null, reversed.DeltaLabel);
        Assert.Equal(records, reversed.DisplayA != "not measured");
    }

    [Theory]
    [InlineData("13.0.4001.0", false)] // 2016 SP1
    [InlineData("13.0.5026.0", true)]  // 2016 SP2
    [InlineData("14.0.1000.169", false)] // 2017 RTM
    [InlineData("14.0.3008.27", false)]  // 2017 CU2
    [InlineData("14.0.3015.40", true)]   // 2017 CU3
    [InlineData("12.0.2000.8", true)]    // Azure SQL Database
    [InlineData(null, true)]
    public void ABuildThatLeavesParallelismWaitsOutDidNotMeasureThem(string? build, bool records)
    {
        var newer = Plan(Statement(elapsedMs: 500, runtime: true,
            waits: [("CXPACKET", 400), ("PAGEIOLATCH_SH", 70)]));
        newer.SqlServerBuild = "16.0.4255.1";
        var other = Plan(Statement(elapsedMs: 100, runtime: true, waits: [("SOS_SCHEDULER_YIELD", 20)]));
        other.SqlServerBuild = build;

        var waits = Compare(newer, other).Statements.Single().Waits;
        var parallelism = waits.Single(w => w.WaitType == "CXPACKET");
        Assert.Equal(records ? "eliminated" : null, parallelism.DeltaLabel);
        Assert.Equal(records, parallelism.DisplayB != "not measured");
        Assert.Equal(records ? ComparisonDirection.Better : ComparisonDirection.Neutral, parallelism.Direction);

        // Only the types the build leaves out are unknown: the others are still compared.
        Assert.Equal("eliminated", waits.Single(w => w.WaitType == "PAGEIOLATCH_SH").DeltaLabel);
        Assert.Equal("new", waits.Single(w => w.WaitType == "SOS_SCHEDULER_YIELD").DeltaLabel);

        var reversed = Compare(other, newer).Statements.Single().Waits.Single(w => w.WaitType == "CXPACKET");
        Assert.Equal(records ? "new" : null, reversed.DeltaLabel);
    }

    [Fact]
    public void WaitsArePairedByTypeAndTheUnsharedOnesStillGetARow()
    {
        var statement = Compare(
            Plan(Statement(waits: [("CXPACKET", 400), ("SOS_SCHEDULER_YIELD", 20)])),
            Plan(Statement(waits: [("CXPACKET", 100), ("PAGEIOLATCH_SH", 70)])))
            .Statements.Single();

        var shared = statement.Waits.Single(w => w.WaitType == "CXPACKET");
        Assert.Equal(400, shared.WaitTimeMsA);
        Assert.Equal(100, shared.WaitTimeMsB);
        Assert.Equal("75.0% less", shared.DeltaLabel);
        Assert.Equal(ComparisonDirection.Better, shared.Direction);

        var onlyA = statement.Waits.Single(w => w.WaitType == "SOS_SCHEDULER_YIELD");
        Assert.Equal("eliminated", onlyA.DeltaLabel);
        Assert.Null(onlyA.WaitTimeMsB);
        Assert.Equal(ComparisonDirection.Better, onlyA.Direction);

        var onlyB = statement.Waits.Single(w => w.WaitType == "PAGEIOLATCH_SH");
        Assert.Equal("new", onlyB.DeltaLabel);
        Assert.Null(onlyB.WaitTimeMsA);
        Assert.Equal(ComparisonDirection.Worse, onlyB.Direction);

        // Plan A's waits first, longest first, then the types only Plan B waited on.
        Assert.Equal(
            ["CXPACKET", "SOS_SCHEDULER_YIELD", "PAGEIOLATCH_SH"],
            statement.Waits.Select(w => w.WaitType));
    }

    [Fact]
    public void TheOrderedWaitListsAreWhatTheTextReportPrints()
    {
        var statement = Compare(
            Plan(Statement(waits: [("LATCH_EX", 5), ("CXPACKET", 400)])),
            Plan(Statement()))
            .Statements.Single();

        Assert.Equal(["CXPACKET", "LATCH_EX"], statement.OrderedWaitsA.Select(w => w.WaitType));
        Assert.Empty(statement.OrderedWaitsB);
    }

    [Fact]
    public void APairSaysWhatMadeItAPair()
    {
        var statements = Compare(
            Plan(
                Statement(hash: "0xAA", text: "select 1;"),
                Statement(hash: "", text: "set nocount on;", kind: "SET ON/OFF"),
                Statement(hash: "0xCC", text: "select 3;"),
                Statement(hash: "0xEE", text: "delete from t;", kind: "DELETE")),
            Plan(
                Statement(hash: "0xAA", text: "select 1;"),
                Statement(hash: "", text: "set nocount on;", kind: "SET ON/OFF"),
                Statement(hash: "0xDD", text: "select 4;")))
            .Statements;

        Assert.Equal(
            [StatementMatchBasis.QueryHash, StatementMatchBasis.StatementText, StatementMatchBasis.Position, null],
            statements.Select(statement => statement.MatchedBy));
        Assert.Equal([null, null, "select 4;", null], statements.Select(statement => statement.StatementTextB));
        Assert.Equal([false, false, true, false], statements.Select(statement => statement.PairingNote != null));
    }

    // --- Statement-level verdict ---------------------------------------------------------------

    [Fact]
    public void AStatementIsJudgedOnElapsedTimeWhenBothPlansMeasuredOne()
    {
        // Cost says B is worse, the clock says B is better. The clock wins, because it happened.
        var statement = Compare(
            Plan(Statement(cost: 1, elapsedMs: 1000)),
            Plan(Statement(cost: 900, elapsedMs: 10)))
            .Statements.Single();

        Assert.Equal("elapsed time", statement.NetBasis);
        Assert.Equal(ComparisonDirection.Better, statement.NetDirection);
    }

    [Fact]
    public void AStatementFallsBackToCostAndSaysSo()
    {
        var statement = Compare(Plan(Statement(cost: 900)), Plan(Statement(cost: 1))).Statements.Single();

        Assert.Equal("estimated cost", statement.NetBasis);
        Assert.Equal(ComparisonDirection.Better, statement.NetDirection);
    }

    [Fact]
    public void AStatementInOnlyOnePlanIsCarriedWithoutAComparison()
    {
        var result = Compare(
            Plan(Statement(hash: "0xAA"), Statement(hash: "0xBB", text: "select 2;")),
            Plan(Statement(hash: "0xAA")));

        Assert.Equal(2, result.Statements.Count);
        Assert.Equal(StatementPresence.Both, result.Statements[0].Presence);

        var orphan = result.Statements[1];
        Assert.Equal(StatementPresence.OnlyInA, orphan.Presence);
        Assert.Equal("select 2;", orphan.StatementText);
        Assert.Empty(orphan.Metrics);
        Assert.Null(orphan.NetBasis);
        Assert.Equal(ComparisonDirection.Neutral, orphan.NetDirection);
    }

    // --- Overall verdict -----------------------------------------------------------------------

    [Fact]
    public void TheVerdictUsesRuntimeWhenEveryMatchedStatementWasTimedOnBothSides()
    {
        var verdict = Compare(
            Plan(Statement(hash: "0xAA", elapsedMs: 700), Statement(hash: "0xBB", elapsedMs: 300)),
            Plan(Statement(hash: "0xAA", elapsedMs: 400), Statement(hash: "0xBB", elapsedMs: 170)))
            .Verdict;

        Assert.NotNull(verdict);
        Assert.Equal("elapsed time", verdict.Basis);
        Assert.Equal("Plan B is 43.0% faster overall", verdict.Text);
        Assert.Equal(ComparisonDirection.Better, verdict.Direction);
    }

    [Fact]
    public void TheVerdictFallsBackToCostAndLabelsItAsAnEstimate()
    {
        var verdict = Compare(Plan(Statement(cost: 100)), Plan(Statement(cost: 143))).Verdict;

        Assert.NotNull(verdict);
        Assert.Equal("estimated cost", verdict.Basis);
        Assert.Equal("Plan B is 43.0% costlier overall (estimated cost)", verdict.Text);
        Assert.Equal(ComparisonDirection.Worse, verdict.Direction);
    }

    [Fact]
    public void AnActualPlanAgainstAnEstimatedOneNeverGetsARuntimeVerdict()
    {
        /* Half a measurement is not a measurement. Plan A ran for ten seconds and Plan B was never
           executed; a "Plan B is 100% faster" here would be a sentence invented out of a null. */
        var verdict = Compare(Plan(Statement(cost: 100, elapsedMs: 10_000)), Plan(Statement(cost: 50))).Verdict;

        Assert.NotNull(verdict);
        Assert.Equal("estimated cost", verdict.Basis);
        Assert.Contains("(estimated cost)", verdict.Text);
    }

    [Fact]
    public void AVerdictThatWouldRoundToZeroSaysTheyAreTheSameInstead()
    {
        var verdict = Compare(Plan(Statement(elapsedMs: 100_000)), Plan(Statement(elapsedMs: 100_020))).Verdict;

        Assert.NotNull(verdict);
        Assert.Equal("Plan A and Plan B are effectively the same overall", verdict.Text);
        Assert.Equal(ComparisonDirection.Neutral, verdict.Direction);
    }

    [Fact]
    public void AVerdictNamesItsScopeWhenThePlansDoNotHoldTheSameStatements()
    {
        var verdict = Compare(
            Plan(Statement(hash: "0xAA", elapsedMs: 100), Statement(hash: "0xBB", elapsedMs: 900, text: "select 2;")),
            Plan(Statement(hash: "0xAA", elapsedMs: 50)))
            .Verdict;

        Assert.NotNull(verdict);
        Assert.Equal("Plan B is 50.0% faster across the 1 paired statement", verdict.Text);
    }

    [Fact]
    public void NothingToMeasureMeansNoVerdictRatherThanAManufacturedOne()
    {
        // Nothing to be a percentage of.
        Assert.Null(Compare(Plan(Statement(cost: 0)), Plan(Statement(cost: 0))).Verdict);

        // Nothing at all.
        Assert.Null(Compare(Plan(), Plan()).Verdict);

        /* And nothing PAIRED. Note that two SELECTs with different query hashes still pair,
           in order, which is the fallback working as intended — it takes a plan with no
           counterpart at all to leave the verdict without a basis. */
        Assert.Null(Compare(Plan(Statement()), Plan()).Verdict);
    }

    [Fact]
    public void RenderingAnAlreadyBuiltComparisonGivesTheSameBytes()
    {
        /* The overload the window's Copy report uses. If it could ever differ from the four-argument
           call, the button would hand somebody a report for a comparison other than the one they
           are looking at — and the MCP tool and the clipboard would drift apart. */
        var planA = Plan(Statement(hash: "0xAA", cost: 12, elapsedMs: 900, warnings: 2, waits: [("CXPACKET", 40)]));
        var planB = Plan(Statement(hash: "0xAA", cost: 3, elapsedMs: 120, warnings: 1));

        Assert.Equal(
            ComparisonFormatter.Compare(planA, planB, "before", "after"),
            ComparisonFormatter.Compare(ComparisonFormatter.Build(planA, planB, "before", "after")));
    }

    [Fact]
    public void TwoPlansWithNoStatementsStillRenderTheirReport()
    {
        // The one text branch the fixture baseline cannot reach: no committed plan is empty.
        var text = ComparisonFormatter.Compare(Plan(), Plan(), "before", "after");

        Assert.Contains("No statements to compare.", text);
        Assert.Contains("Plan A: before", text);
        Assert.Empty(Compare(Plan(), Plan()).Statements);
    }

    // --- Ordering ------------------------------------------------------------------------------

    [Fact]
    public void WorstFirstPutsTheBiggestRegressionAtTheTopAndImprovementsAtTheBottom()
    {
        var statement = Compare(
            Plan(Statement(cost: 10, rows: 100, elapsedMs: 100, cpuMs: 100, warnings: 1)),
            Plan(Statement(cost: 12, rows: 100, elapsedMs: 900, cpuMs: 40, warnings: 3)))
            .Statements.Single();

        var ordered = ComparisonOrdering.WorstFirst(statement.Metrics);

        Assert.Equal(
            [
                "Runtime",          // 800% worse
                "Estimated cost",   //  20% worse
                "Warnings",         // worse, but a count has no percentage to rank by
                "Estimated rows",   // no verdict at all
                "CPU time"          // the one improvement
            ],
            ordered.Select(metric => metric.Label));
    }

    [Fact]
    public void WorstFirstLeavesTheVerdictlessMetricsInTheOrderTheReportPrintedThem()
    {
        /* An unchanged cost, a 50x row estimate and a DOP that went from serial to eight are all
           Neutral, for three different reasons. Sorting them against each other by size would
           shuffle three rows for no reason a reader could name, so they keep report order. */
        var statement = Compare(
            Plan(Statement(rows: 10, dop: 1, runtime: true)),
            Plan(Statement(rows: 5000, dop: 8, runtime: true)))
            .Statements.Single();

        var neutral = ComparisonOrdering.WorstFirst(statement.Metrics)
            .Where(metric => metric.Direction == ComparisonDirection.Neutral)
            .Select(metric => metric.Label);

        Assert.Equal(["Estimated cost", "Estimated rows", "DOP"], neutral);
    }

    // --- Construction --------------------------------------------------------------------------

    private static WarningResult Finding(string type) =>
        new() { Type = type, Severity = "Warning", Message = "x" };

    private static ComparisonMetric Metric(ComparisonResult result, string label) =>
        result.Statements.Single().Metrics.Single(metric => metric.Label == label);

    /// <summary>
    /// Builds under the invariant culture, because every display and delta string is produced here
    /// and half of them go through "N0"/"N1". A developer on a comma-decimal machine should not see
    /// a different suite than CI does.
    /// </summary>
    private static ComparisonResult Compare(AnalysisResult planA, AnalysisResult planB)
    {
        var previous = CultureInfo.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return ComparisonFormatter.Build(planA, planB, "A", "B");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    private static AnalysisResult Plan(params StatementResult[] statements) =>
        new()
        {
            PlanSource = "test",
            Statements = statements.ToList(),
            Summary = new AnalysisSummary
            {
                TotalStatements = statements.Length,
                HasActualStats = statements.Any(statement => statement.QueryTime != null)
            }
        };

    private static StatementResult Statement(
        string hash = "0xAA",
        double cost = 1,
        double rows = 10,
        long? elapsedMs = null,
        long? cpuMs = null,
        long grantKb = 0,
        int dop = 0,
        int warnings = 0,
        int missingIndexes = 0,
        (string Type, long Ms)[]? waits = null,
        (long Logical, long Physical)? io = null,
        bool runtime = false,
        string text = "select 1;",
        string kind = "SELECT")
    {
        var statement = new StatementResult
        {
            StatementText = text,
            StatementType = kind,
            QueryHash = hash,
            EstimatedCost = cost,
            EstimatedRows = rows,
            DegreeOfParallelism = dop
        };

        if (elapsedMs.HasValue || cpuMs.HasValue)
        {
            statement.QueryTime = new QueryTimeResult
            {
                ElapsedTimeMs = elapsedMs ?? 0,
                CpuTimeMs = cpuMs ?? elapsedMs ?? 0
            };
        }

        if (grantKb > 0)
            statement.MemoryGrant = new MemoryGrantResult { GrantedKB = grantKb, RequestedKB = grantKb };

        for (int i = 0; i < warnings; i++)
            statement.Warnings.Add(new WarningResult { Type = $"Warning{i}", Severity = "Warning", Message = "x" });

        for (int i = 0; i < missingIndexes; i++)
            statement.MissingIndexes.Add(new MissingIndexResult { Table = $"T{i}", Impact = 50 });

        foreach (var (type, ms) in waits ?? [])
            statement.WaitStats.Add(new WaitStatResult { WaitType = type, WaitTimeMs = ms, WaitCount = 1 });

        if (io.HasValue)
        {
            /* Split across a parent and a child on purpose: the reads are summed over the whole
               operator tree, and a single-node tree would pass whether they are or not. */
            statement.OperatorTree = new OperatorResult
            {
                NodeId = 0,
                PhysicalOp = "Select",
                ActualRows = 1,
                ActualLogicalReads = io.Value.Logical / 4,
                ActualPhysicalReads = io.Value.Physical / 2,
                Children =
                {
                    new OperatorResult
                    {
                        NodeId = 1,
                        PhysicalOp = "Index Scan",
                        ActualRows = 1,
                        ActualLogicalReads = io.Value.Logical - (io.Value.Logical / 4),
                        ActualPhysicalReads = io.Value.Physical - (io.Value.Physical / 2)
                    }
                }
            };
        }

        // An operator with ActualRows is how the mapper marks "this plan carries RunTimeInformation".
        if (runtime && statement.OperatorTree == null)
            statement.OperatorTree = new OperatorResult { NodeId = 0, PhysicalOp = "Select", ActualRows = 0 };

        return statement;
    }
}
