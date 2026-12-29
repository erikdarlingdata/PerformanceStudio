using System.Globalization;
using System.IO;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Output;

/// <summary>
/// Compares two analysed plans, as a structure (<see cref="Build"/>) or as the text report
/// (<see cref="Compare"/>) that is rendered from it.
///
/// <para><b>The text is a contract.</b> <c>compare_plans</c> returns it to a model over MCP
/// verbatim, and people copy it out of the comparison window. Its bytes are pinned by
/// <c>ComparisonTextCharacterizationTests</c> against a recorded baseline; a change to any format
/// string, pad width or rounding rule below is a change to what those consumers see, and the
/// baseline exists so that it has to be a decision rather than a side effect.</para>
///
/// <para>Everything a reader needs is therefore computed once, into <see cref="ComparisonResult"/>,
/// and the report is a layout pass over that. The comparison window draws the same structure with
/// colour instead of parentheses, so the two views cannot disagree about the numbers.</para>
/// </summary>
public static class ComparisonFormatter
{
    /// <summary>
    /// The text comparison report. Numbers are formatted with <paramref name="provider"/>, the
    /// invariant culture when null: this text goes to the CLI and to MCP clients, and it must read
    /// the same whatever the machine's regional settings are. A caller drawing the report on screen
    /// for the person at the keyboard passes <see cref="CultureInfo.CurrentCulture"/>.
    /// </summary>
    public static string Compare(
        AnalysisResult planA, AnalysisResult planB,
        string labelA, string labelB,
        IFormatProvider? provider = null) =>
        Compare(Build(planA, planB, labelA, labelB, provider));

    /// <summary>
    /// The text report for a comparison that has already been built — for a caller holding the
    /// structure, so copying the report cannot re-derive it and cannot hand back bytes describing
    /// anything other than what is on screen.
    /// </summary>
    public static string Compare(ComparisonResult result)
    {
        using var writer = new StringWriter();
        WriteReport(result, writer);
        return writer.ToString();
    }

    /// <summary>
    /// The same comparison as a structure: per-statement metric rows carrying both sides, the size
    /// of each change and which way it went, waits paired by type, and an overall verdict when the
    /// numbers support one.
    /// </summary>
    public static ComparisonResult Build(
        AnalysisResult planA, AnalysisResult planB,
        string labelA, string labelB,
        IFormatProvider? provider = null)
    {
        provider ??= CultureInfo.InvariantCulture;

        string? note = null;
        if (planA.Summary.HasActualStats != planB.Summary.HasActualStats)
        {
            var estimatedSide = planA.Summary.HasActualStats ? "Plan B" : "Plan A";
            note = $"Note: {estimatedSide} is an estimated plan. " +
                   "Runtime metrics only available for the actual plan.";
        }

        var statements = new List<ComparisonStatement>();
        var matchedPairs = new List<VerdictPair>();

        int index = 0;
        foreach (var match in MatchStatements(planA, planB))
        {
            index++;

            if (match.A != null && match.B != null)
            {
                var statement = BuildStatement(
                    match.A, match.B, match.By!.Value, index,
                    planA.SqlServerBuild, planB.SqlServerBuild, provider);
                statements.Add(statement);
                matchedPairs.Add(new VerdictPair(match.A, match.B, statement.PairingNote != null));
            }
            else if (match.A != null)
            {
                statements.Add(BuildOneSidedStatement(match.A, index, StatementPresence.OnlyInA));
            }
            else if (match.B != null)
            {
                statements.Add(BuildOneSidedStatement(match.B, index, StatementPresence.OnlyInB));
            }
        }

        return new ComparisonResult
        {
            LabelA = labelA,
            LabelB = labelB,
            EstimatedPlanNote = note,
            Statements = statements,
            Verdict = BuildVerdict(matchedPairs, statements.Count, provider),
            FormatProvider = provider
        };
    }

    // --- Text rendering ------------------------------------------------------------------------

    private static void WriteReport(ComparisonResult result, TextWriter writer)
    {
        writer.WriteLine("=== Plan Comparison ===");
        writer.WriteLine($"Plan A: {result.LabelA}");
        writer.WriteLine($"Plan B: {result.LabelB}");

        // The headline, so a copied report says what the window says above its cards.
        if (result.Verdict != null)
        {
            writer.WriteLine();
            writer.WriteLine(result.Verdict.Text);
        }

        // Note estimated vs actual mismatch
        if (result.EstimatedPlanNote != null)
        {
            writer.WriteLine();
            writer.WriteLine(result.EstimatedPlanNote);
        }

        writer.WriteLine();

        if (result.Statements.Count == 0)
        {
            writer.WriteLine("No statements to compare.");
            return;
        }

        foreach (var statement in result.Statements)
        {
            if (statement.Presence == StatementPresence.Both)
            {
                WriteStatementComparison(statement, writer, result.FormatProvider);
                continue;
            }

            var side = statement.Presence == StatementPresence.OnlyInA ? "A" : "B";
            writer.WriteLine($"--- Statement {statement.Index} (only in Plan {side}) ---");
            writer.WriteLine(statement.StatementText);
            writer.WriteLine("  (no comparison available)");
            writer.WriteLine();
        }
    }

    private static void WriteStatementComparison(
        ComparisonStatement statement, TextWriter writer, IFormatProvider provider)
    {
        writer.WriteLine($"--- Statement {statement.Index} ---");
        if (statement.PairingNote != null)
            writer.WriteLine(statement.PairingNote);

        if (statement.StatementTextB == null)
        {
            writer.WriteLine(statement.StatementText);
        }
        else
        {
            writer.WriteLine($"Plan A: {statement.StatementText}");
            writer.WriteLine($"Plan B: {statement.StatementTextB}");
        }

        writer.WriteLine();

        foreach (var metric in statement.Metrics)
        {
            // 22 columns puts "Missing indexes:" two spaces clear of the values, so every "A -> B"
            // in the block starts in the same column. "LOB read-ahead reads:" is wider than that and
            // keeps the one space.
            var label = $"  {metric.Label}: ".PadRight(22);
            writer.WriteLine(metric.DeltaLabel == null
                ? $"{label}{metric.DisplayA} -> {metric.DisplayB}"
                : $"{label}{metric.DisplayA} -> {metric.DisplayB}  ({metric.DeltaLabel})");
        }

        if (statement.OrderedWaitsA.Count > 0 || statement.OrderedWaitsB.Count > 0)
        {
            writer.WriteLine();
            writer.WriteLine("  Wait stats:");

            // A side that measured no waits says so. A missing list would read as "it did not wait".
            var aNotRecorded = statement.Waits.Any(w => w.DisplayA == NotRecordedValue);
            var bNotRecorded = statement.Waits.Any(w => w.DisplayB == NotRecordedValue);

            if (statement.OrderedWaitsA.Count > 0)
            {
                writer.WriteLine("    Plan A:");
                foreach (var wait in statement.OrderedWaitsA)
                    writer.WriteLine($"      - {wait.WaitType} {MetricFormatter.FormatDuration(wait.WaitTimeMs, provider)}");
                if (statement.WaitsCutNoteA != null)
                    writer.WriteLine($"      {statement.WaitsCutNoteA}");
            }
            else if (aNotRecorded)
            {
                writer.WriteLine($"    Plan A: {NotRecordedValue}");
            }
            if ((statement.OrderedWaitsA.Count > 0 || aNotRecorded) &&
                (statement.OrderedWaitsB.Count > 0 || bNotRecorded))
                writer.WriteLine();
            if (statement.OrderedWaitsB.Count > 0)
            {
                writer.WriteLine("    Plan B:");
                foreach (var wait in statement.OrderedWaitsB)
                    writer.WriteLine($"      - {wait.WaitType} {MetricFormatter.FormatDuration(wait.WaitTimeMs, provider)}");
                if (statement.WaitsCutNoteB != null)
                    writer.WriteLine($"      {statement.WaitsCutNoteB}");
            }
            else if (bNotRecorded)
            {
                writer.WriteLine($"    Plan B: {NotRecordedValue}");
            }
        }

        writer.WriteLine();
    }

    // --- Statement building --------------------------------------------------------------------

    private static ComparisonStatement BuildOneSidedStatement(
        StatementResult statement, int index, StatementPresence presence) =>
        new()
        {
            Index = index,
            StatementText = TruncateText(statement.StatementText, TextLimit),
            Presence = presence
        };

    private static ComparisonStatement BuildStatement(
        StatementResult a, StatementResult b, StatementMatchBasis matchedBy, int index,
        string? aBuild, string? bBuild, IFormatProvider provider)
    {
        var metrics = new List<ComparisonMetric>();

        // Estimated metrics (always available)
        AddMetric(metrics, "Estimated cost", a.EstimatedCost, b.EstimatedCost,
            v => FormatCost(v, provider), "cheaper", "costlier", ComparisonPolarity.LowerIsBetter, provider);

        /* Rows carry no verdict. The report has always said "fewer"/"more" and still does, but a
           plan estimating fewer rows is not a plan doing less work — very often it is the estimate
           getting worse, which is the opposite of an improvement. Size shown, colour withheld. */
        AddMetric(metrics, "Estimated rows", a.EstimatedRows, b.EstimatedRows,
            v => FormatCount(v, provider), "fewer", "more", ComparisonPolarity.None, provider);

        // Runtime (actual plans only)
        if (a.QueryTime != null || b.QueryTime != null)
        {
            AddMetric(metrics, "Runtime", a.QueryTime?.ElapsedTimeMs, b.QueryTime?.ElapsedTimeMs,
                v => FormatDuration(v, provider), "faster", "slower", ComparisonPolarity.LowerIsBetter, provider,
                isDuration: true);
            AddMetric(metrics, "CPU time", a.QueryTime?.CpuTimeMs, b.QueryTime?.CpuTimeMs,
                v => FormatDuration(v, provider), "faster", "slower", ComparisonPolarity.LowerIsBetter, provider,
                isDuration: true);
        }

        /* Reads and the memory grant are runtime figures. A side that carries none (an estimated
           plan, or a statement with no operator RunTimeInformation) did not read zero pages or get
           a zero grant: it measured nothing. Passing zero for it printed "eliminated" or "new" with
           a better/worse verdict for a change that never happened. A side without runtime data
           passes null instead, which AddMetric shows as N/A with no change claimed.

           "Has runtime data" is operator presence (an operator with ActualRows), not QueryTime:
           an actual plan from before SQL Server 2016 has per-operator figures and no
           QueryTimeStats, and its real reads must still be compared. */
        var aHasRuntime = HasOperatorRuntimeData(a.OperatorTree);
        var bHasRuntime = HasOperatorRuntimeData(b.OperatorTree);

        /* A plan can have ActualRows and no read counters: the last known actual plan of a query has
           none. One scan without its counter makes the whole sum unknown. */
        var aNoReads = ReadsNotRecorded(a.OperatorTree);
        var bNoReads = ReadsNotRecorded(b.OperatorTree);

        // I/O from operator tree
        var (aLogical, aPhysical, aReadAhead, aLobLogical, aLobPhysical, aLobReadAhead) = SumTreeIO(a.OperatorTree);
        var (bLogical, bPhysical, bReadAhead, bLobLogical, bLobPhysical, bLobReadAhead) = SumTreeIO(b.OperatorTree);
        if (aLogical > 0 || bLogical > 0)
            AddMetric(metrics, "Logical reads",
                ReadsOf(aLogical, aHasRuntime, aNoReads, ReadCounters.Logical),
                ReadsOf(bLogical, bHasRuntime, bNoReads, ReadCounters.Logical),
                v => FormatCount(v, provider), "fewer", "more", ComparisonPolarity.LowerIsBetter, provider,
                missingA: Missing(aHasRuntime), missingB: Missing(bHasRuntime));
        if (aPhysical > 0 || bPhysical > 0)
            AddMetric(metrics, "Physical reads",
                ReadsOf(aPhysical, aHasRuntime, aNoReads, ReadCounters.Physical),
                ReadsOf(bPhysical, bHasRuntime, bNoReads, ReadCounters.Physical),
                v => FormatCount(v, provider), "fewer", "more", ComparisonPolarity.LowerIsBetter, provider,
                missingA: Missing(aHasRuntime), missingB: Missing(bHasRuntime));
        /* A row of its own: pages a scan reads ahead are read from disk and are not in the physical
           figure, so a cold scan can show few or no physical reads. */
        if (aReadAhead > 0 || bReadAhead > 0)
            AddMetric(metrics, "Read-ahead reads",
                ReadsOf(aReadAhead, aHasRuntime, aNoReads, ReadCounters.ReadAhead),
                ReadsOf(bReadAhead, bHasRuntime, bNoReads, ReadCounters.ReadAhead),
                v => FormatCount(v, provider), "fewer", "more", ComparisonPolarity.LowerIsBetter, provider,
                missingA: Missing(aHasRuntime), missingB: Missing(bHasRuntime));
        /* Large object reads are in none of the three figures above, and a columnstore scan can have
           no other reads. A plan pair with none of them gets no rows. */
        if (aLobLogical > 0 || bLobLogical > 0 || aLobPhysical > 0 || bLobPhysical > 0
            || aLobReadAhead > 0 || bLobReadAhead > 0)
        {
            AddMetric(metrics, "LOB logical reads",
                ReadsOf(aLobLogical, aHasRuntime, aNoReads, ReadCounters.LobLogical),
                ReadsOf(bLobLogical, bHasRuntime, bNoReads, ReadCounters.LobLogical),
                v => FormatCount(v, provider), "fewer", "more", ComparisonPolarity.LowerIsBetter, provider,
                missingA: Missing(aHasRuntime), missingB: Missing(bHasRuntime));
            AddMetric(metrics, "LOB physical reads",
                ReadsOf(aLobPhysical, aHasRuntime, aNoReads, ReadCounters.LobPhysical),
                ReadsOf(bLobPhysical, bHasRuntime, bNoReads, ReadCounters.LobPhysical),
                v => FormatCount(v, provider), "fewer", "more", ComparisonPolarity.LowerIsBetter, provider,
                missingA: Missing(aHasRuntime), missingB: Missing(bHasRuntime));
            AddMetric(metrics, "LOB read-ahead reads",
                ReadsOf(aLobReadAhead, aHasRuntime, aNoReads, ReadCounters.LobReadAhead),
                ReadsOf(bLobReadAhead, bHasRuntime, bNoReads, ReadCounters.LobReadAhead),
                v => FormatCount(v, provider), "fewer", "more", ComparisonPolarity.LowerIsBetter, provider,
                missingA: Missing(aHasRuntime), missingB: Missing(bHasRuntime));
        }

        // Memory grant
        if ((a.MemoryGrant != null && a.MemoryGrant.GrantedKB > 0) ||
            (b.MemoryGrant != null && b.MemoryGrant.GrantedKB > 0))
        {
            double? aGrantMB = !aHasRuntime ? null : (a.MemoryGrant?.GrantedKB ?? 0) / 1024.0;
            double? bGrantMB = !bHasRuntime ? null : (b.MemoryGrant?.GrantedKB ?? 0) / 1024.0;
            // Fixed at MB on both sides: a per-side scale would put "512 KB" opposite "2.1 GB"
            // and make the one line whose whole job is a side-by-side unreadable.
            AddMetric(metrics, "Memory grant", aGrantMB, bGrantMB,
                v => FormatMegabytes(v, provider), "less", "more", ComparisonPolarity.LowerIsBetter, provider);
        }

        /* The wait for that grant. It is a row of its own because the elapsed time leaves it out. */
        var aGrantWait = GrantWaitOf(a);
        var bGrantWait = GrantWaitOf(b);
        if (aGrantWait != 0 || bGrantWait != 0)
        {
            var aRan = aHasRuntime || a.QueryTime != null;
            var bRan = bHasRuntime || b.QueryTime != null;
            AddMetric(metrics, "Grant wait", aRan ? aGrantWait : null, bRan ? bGrantWait : null,
                v => FormatDuration(v, provider), "less", "more", ComparisonPolarity.LowerIsBetter, provider,
                missingA: Missing(aRan), missingB: Missing(bRan));
        }

        /* DOP — show raw values, no percentage. It is a runtime figure here: a side that did not
           run is N/A, whatever its plan XML carries. A run time on the statement is a run too, with
           or without operator figures. */
        int? aDop = aHasRuntime || a.QueryTime != null ? a.DegreeOfParallelism : null;
        int? bDop = bHasRuntime || b.QueryTime != null ? b.DegreeOfParallelism : null;
        if (aDop > 0 || bDop > 0)
        {
            metrics.Add(new ComparisonMetric
            {
                Label = "DOP",
                ValueA = aDop,
                ValueB = bDop,
                DisplayA = aDop?.ToString(provider) ?? "N/A",
                DisplayB = bDop?.ToString(provider) ?? "N/A",
                Direction = ComparisonDirection.Neutral,
                Polarity = ComparisonPolarity.None
            });
        }

        /* Warning and missing index counts. Some findings need runtime figures (spills, row estimate
           mismatches) and some are raised only without them, so between an actual and an estimated
           statement a difference in the warning count is not a change to claim. The findings need
           operator figures, so those are the test here, and not the query times that the waits
           below and the page note go by. Some findings also need the read counters. */
        var sameFindings = aHasRuntime == bHasRuntime && aNoReads == bNoReads;
        AddCount(metrics, "Warnings", CountFindings(a, info: false), CountFindings(b, info: false), provider,
            comparable: sameFindings);
        AddCount(metrics, "Info findings", CountFindings(a, info: true), CountFindings(b, info: true), provider,
            comparable: sameFindings);
        AddCount(metrics, "Missing indexes", a.MissingIndexes.Count, b.MissingIndexes.Count, provider);

        var orderedWaitsA = a.WaitStats.OrderByDescending(w => w.WaitTimeMs).ToList();
        var orderedWaitsB = b.WaitStats.OrderByDescending(w => w.WaitTimeMs).ToList();

        /* Waits are runtime figures too, but operator runtime data does not show that the server
           records them. A side that lists some has measured them. A side that lists none measured
           them only when it has the statement's query times and its build writes wait stats: the
           plan XML leaves the element out when there is no wait to report. The last known actual
           plan of a query has query times on any build and never has waits. */
        var aMeasuredWaits = orderedWaitsA.Count > 0
            || (a.QueryTime != null && RecordsWaitStats(aBuild) && aNoReads == ReadCounters.None && aGrantWait != null);
        var bMeasuredWaits = orderedWaitsB.Count > 0
            || (b.QueryTime != null && RecordsWaitStats(bBuild) && bNoReads == ReadCounters.None && bGrantWait != null);

        var aLimit = ShortestOfFullList(orderedWaitsA);
        var bLimit = ShortestOfFullList(orderedWaitsB);
        var waits = MergeWaits(orderedWaitsA, orderedWaitsB,
            type => aMeasuredWaits && RecordsWaitType(aBuild, type),
            type => bMeasuredWaits && RecordsWaitType(bBuild, type), aLimit, bLimit, provider);

        var (netDirection, netBasis) = NetOf(a, b);

        /* Judged on the whole texts: two that part after the cut still differ. Most pairs are one
           text twice, and the ordinal compare spares those the normalising. */
        var textsDiffer = !string.Equals(a.StatementText, b.StatementText, StringComparison.Ordinal)
            && NormalizeStatementText(a.StatementText) != NormalizeStatementText(b.StatementText);
        var (shownA, shownB) = textsDiffer
            ? ShownTexts(a.StatementText, b.StatementText)
            : (TruncateText(a.StatementText, TextLimit), null);

        return new ComparisonStatement
        {
            Index = index,
            StatementText = shownA,
            StatementTextB = shownB,
            Presence = StatementPresence.Both,
            MatchedBy = matchedBy,
            PairingNote = textsDiffer && matchedBy == StatementMatchBasis.Position ? PositionNote : null,
            Metrics = metrics,
            OrderedWaitsA = orderedWaitsA,
            OrderedWaitsB = orderedWaitsB,
            WaitsCutNoteA = waits.Any(w => w.WaitTimeMsA == null && w.DisplayA != NotRecordedValue)
                ? WaitsCutNote(aLimit, provider) : null,
            WaitsCutNoteB = waits.Any(w => w.WaitTimeMsB == null && w.DisplayB != NotRecordedValue)
                ? WaitsCutNote(bLimit, provider) : null,
            Waits = waits,
            NetDirection = netDirection,
            NetBasis = netBasis
        };
    }

    /// <summary>
    /// Whether the statement as a whole got better or worse. Elapsed time when both plans measured
    /// one, because that is the only number here that was observed rather than predicted; the
    /// optimizer's cost otherwise, named so nobody mistakes the one for the other.
    /// </summary>
    private static (ComparisonDirection Direction, string Basis) NetOf(StatementResult a, StatementResult b)
    {
        if (a.QueryTime != null && b.QueryTime != null)
        {
            var (timeA, timeB, grantWait) = TimesOf([new VerdictPair(a, b, ByPosition: false)]);
            return (
                DirectionOf(timeA, timeB, ComparisonPolarity.LowerIsBetter),
                grantWait == GrantWaitUse.Added ? ElapsedAndGrantWait : "elapsed time");
        }

        return (DirectionOf(a.EstimatedCost, b.EstimatedCost, ComparisonPolarity.LowerIsBetter), "estimated cost");
    }

    private const string ElapsedAndGrantWait = "elapsed time and grant wait";

    /// <summary>What the times of <see cref="TimesOf"/> do with the memory grant waits.</summary>
    private enum GrantWaitUse
    {
        /// <summary>No statement waited for a grant.</summary>
        None,
        Added,

        /// <summary>A plan has a grant and does not record how long the wait for it was.</summary>
        LeftOut
    }

    /// <summary>
    /// How long the user waited for the timed pairs. The elapsed time leaves out the wait for a memory
    /// grant on every version from 2016 to 2025, so the wait is added to it. It is added to both sums
    /// or to neither: with one plan's wait unknown, only the elapsed times compare.
    /// </summary>
    private static (double A, double B, GrantWaitUse GrantWait) TimesOf(IReadOnlyList<VerdictPair> timed)
    {
        double a = timed.Sum(pair => (double)pair.A.QueryTime!.ElapsedTimeMs);
        double b = timed.Sum(pair => (double)pair.B.QueryTime!.ElapsedTimeMs);

        var waits = timed
            .Select(pair => (A: GrantWaitOf(pair.A), B: GrantWaitOf(pair.B)))
            .ToList();
        if (waits.Any(wait => wait.A == null || wait.B == null))
            return (a, b, GrantWaitUse.LeftOut);
        if (waits.All(wait => wait.A == 0 && wait.B == 0))
            return (a, b, GrantWaitUse.None);

        return (a + waits.Sum(wait => (double)wait.A!), b + waits.Sum(wait => (double)wait.B!), GrantWaitUse.Added);
    }

    /// <summary>The wait for a memory grant in ms as <see cref="BenefitScorer"/> reads it, 0 for a
    /// statement that has none, or null when the plan does not record it.</summary>
    private static long? GrantWaitOf(StatementResult statement)
    {
        var ms = BenefitScorer.MemoryGrantWaitMs(
            statement.MemoryGrant?.GrantWaitMs, statement.WaitStats.Select(w => (w.WaitType, w.WaitTimeMs)));
        return ms == 0 && statement.MemoryGrant is { GrantWaitMs: null, GrantedKB: > 0 } ? null : ms;
    }

    // --- Metric rows ---------------------------------------------------------------------------

    /// <param name="lowerWord">The word the report prints when B is the smaller of the two —
    /// "cheaper", "faster", "fewer", "less".</param>
    /// <param name="higherWord">And when it is the larger. A change under
    /// <see cref="UnchangedBelowPercent"/>, equal values included, takes neither word and reads
    /// "no change".</param>
    /// <param name="isDuration">A time in whole milliseconds, where 0 means under 1ms. Against a 0
    /// the other side is only "faster" or "slower": "new" and "eliminated" would say that one of
    /// them took no time at all.</param>
    /// <param name="missingA">What Plan A shows when it has no value.</param>
    private static void AddMetric(
        List<ComparisonMetric> metrics,
        string label,
        double? valueA, double? valueB,
        Func<double, string> formatValue,
        string lowerWord, string higherWord,
        ComparisonPolarity polarity,
        IFormatProvider provider,
        bool isDuration = false,
        string missingA = "N/A", string missingB = "N/A")
    {
        if (!valueA.HasValue && !valueB.HasValue) return;

        var displayA = valueA.HasValue ? formatValue(valueA.Value) : missingA;
        var displayB = valueB.HasValue ? formatValue(valueB.Value) : missingB;

        if (!valueA.HasValue || !valueB.HasValue)
        {
            // One side does not have this metric at all. Both values are shown; no change is
            // claimed, because there is nothing to have changed from.
            metrics.Add(new ComparisonMetric
            {
                Label = label,
                ValueA = valueA,
                ValueB = valueB,
                DisplayA = displayA,
                DisplayB = displayB,
                Direction = ComparisonDirection.Neutral,
                Polarity = polarity
            });
            return;
        }

        var a = valueA.Value;
        var b = valueB.Value;

        if (a == 0 && b == 0)
        {
            // Both zero — skip entirely, not useful
            return;
        }

        string deltaLabel;
        double? deltaPercent = null;

        if (a == 0)
        {
            deltaLabel = isDuration ? higherWord : "new";
        }
        else if (b == 0)
        {
            deltaLabel = isDuration ? lowerWord : "eliminated";
        }
        else
        {
            var pct = Math.Abs((b - a) / a) * 100;
            deltaPercent = Math.Min(pct, PercentLimit);
            deltaLabel = IsUnchanged(a, b)
                ? "no change"
                : $"{FormatChange(pct, provider)} {(b < a ? lowerWord : higherWord)}";
        }

        metrics.Add(new ComparisonMetric
        {
            Label = label,
            ValueA = a,
            ValueB = b,
            DisplayA = displayA,
            DisplayB = displayB,
            DeltaLabel = deltaLabel,
            DeltaPercent = deltaPercent,
            Direction = DirectionOf(a, b, polarity),
            Polarity = polarity
        });
    }

    /// <summary>
    /// A count of findings. No percentage: one warning becoming three is not usefully "200% more",
    /// and a chip saying so would be the loudest thing on a card that has real percentages on it.
    /// A count is exact, so only equal counts are unchanged.
    /// </summary>
    /// <param name="comparable">False when the two counts do not come from the same kind of plan.
    /// Both are shown and no change is claimed.</param>
    private static void AddCount(
        List<ComparisonMetric> metrics, string label, int countA, int countB, IFormatProvider provider,
        bool comparable = true)
    {
        if (countA == 0 && countB == 0) return;

        var difference = countB - countA;
        var deltaLabel =
            difference == 0 ? "no change"
            : difference < 0 ? $"{Math.Abs(difference).ToString(provider)} resolved"
            : $"{difference.ToString(provider)} new";

        metrics.Add(new ComparisonMetric
        {
            Label = label,
            ValueA = countA,
            ValueB = countB,
            DisplayA = countA.ToString(provider),
            DisplayB = countB.ToString(provider),
            DeltaLabel = comparable ? deltaLabel : null,
            Direction = !comparable || difference == 0 ? ComparisonDirection.Neutral
                : difference < 0 ? ComparisonDirection.Better
                : ComparisonDirection.Worse,
            Polarity = ComparisonPolarity.LowerIsBetter
        });
    }

    /// <summary>
    /// The one place better/worse is decided, and it decides from the metric's declared polarity
    /// rather than from the sign of the change. Unchanged values and polarity-free metrics are
    /// Neutral.
    /// </summary>
    private static ComparisonDirection DirectionOf(double a, double b, ComparisonPolarity polarity)
    {
        if (polarity == ComparisonPolarity.None || IsUnchanged(a, b))
            return ComparisonDirection.Neutral;

        var fell = b < a;
        return polarity == ComparisonPolarity.LowerIsBetter
            ? (fell ? ComparisonDirection.Better : ComparisonDirection.Worse)
            : (fell ? ComparisonDirection.Worse : ComparisonDirection.Better);
    }

    /// <summary>
    /// Equal, or apart by less of Plan A than <see cref="UnchangedBelowPercent"/>. The headline,
    /// the statement's badge and every measured row go by this, so none of them calls a regression
    /// what another calls the same. Counts of findings are exact and do not.
    /// </summary>
    private static bool IsUnchanged(double a, double b) =>
        a == b || (a != 0 && Math.Abs((b - a) / a) * 100 < UnchangedBelowPercent);

    // --- Waits ---------------------------------------------------------------------------------

    /// <summary>
    /// Pairs the two plans' waits by type for a side-by-side view. Plan A's waits keep their order,
    /// longest first; types only Plan B waited on follow, in theirs. A side that did not measure a
    /// type reads "not recorded", and nothing is claimed to be new or eliminated against it. Neither
    /// is anything against a full list, where the type can have been cut.
    /// </summary>
    /// <param name="aLimit">The shortest wait of Plan A's list when that list is full, else null.</param>
    private static List<ComparisonWait> MergeWaits(
        IReadOnlyList<WaitStatResult> orderedA, IReadOnlyList<WaitStatResult> orderedB,
        Func<string, bool> aMeasured, Func<string, bool> bMeasured,
        long? aLimit, long? bLimit, IFormatProvider provider)
    {
        var totalsA = TotalsByType(orderedA);
        var totalsB = TotalsByType(orderedB);

        var waits = new List<ComparisonWait>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var wait in orderedA.Concat(orderedB))
        {
            if (seen.Add(wait.WaitType))
                waits.Add(BuildWait(wait.WaitType, totalsA, totalsB,
                    aMeasured(wait.WaitType), bMeasured(wait.WaitType), aLimit, bLimit, provider));
        }

        return waits;
    }

    private static Dictionary<string, long> TotalsByType(IReadOnlyList<WaitStatResult> waits) =>
        waits
            .GroupBy(wait => wait.WaitType, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(wait => wait.WaitTimeMs), StringComparer.Ordinal);

    private static ComparisonWait BuildWait(
        string waitType, Dictionary<string, long> totalsA, Dictionary<string, long> totalsB,
        bool aMeasured, bool bMeasured, long? aLimit, long? bLimit, IFormatProvider provider)
    {
        var hasA = totalsA.TryGetValue(waitType, out var msA);
        var hasB = totalsB.TryGetValue(waitType, out var msB);
        // A side that lists the type measured it, whatever its build says.
        aMeasured |= hasA;
        bMeasured |= hasB;

        string? deltaLabel = null;
        double? deltaPercent = null;
        var direction = ComparisonDirection.Neutral;

        if (!aMeasured || !bMeasured)
        {
            // Nothing to have changed from, as with the metric rows.
        }
        else if ((!hasA && aLimit != null) || (!hasB && bLimit != null))
        {
            // Cut from the other plan's list, or not waited on there: the plan does not say which.
        }
        else if (hasA && hasB)
        {
            if (IsUnchanged(msA, msB))
            {
                deltaLabel = "no change";
                deltaPercent = msA == 0 ? 0 : Math.Abs((double)(msB - msA) / msA) * 100;
            }
            else if (msA == 0)
            {
                deltaLabel = "new";
                direction = ComparisonDirection.Worse;
            }
            else if (msB == 0)
            {
                deltaLabel = "eliminated";
                direction = ComparisonDirection.Better;
            }
            else
            {
                var pct = Math.Abs((double)(msB - msA) / msA) * 100;
                deltaPercent = Math.Min(pct, PercentLimit);
                deltaLabel = $"{FormatChange(pct, provider)} {(msB < msA ? "less" : "more")}";
                direction = DirectionOf(msA, msB, ComparisonPolarity.LowerIsBetter);
            }
        }
        else if (hasA)
        {
            deltaLabel = "eliminated";
            direction = ComparisonDirection.Better;
        }
        else
        {
            deltaLabel = "new";
            direction = ComparisonDirection.Worse;
        }

        return new ComparisonWait
        {
            WaitType = waitType,
            WaitTimeMsA = hasA ? msA : null,
            WaitTimeMsB = hasB ? msB : null,
            DisplayA = hasA ? MetricFormatter.FormatDuration(msA, provider)
                : AbsentWait(aMeasured, aLimit, provider),
            DisplayB = hasB ? MetricFormatter.FormatDuration(msB, provider)
                : AbsentWait(bMeasured, bLimit, provider),
            DeltaLabel = deltaLabel,
            DeltaPercent = deltaPercent,
            Direction = direction
        };
    }

    private static string AbsentWait(bool measured, long? limit, IFormatProvider provider) =>
        !measured ? NotRecordedValue
            : limit is { } ms ? $"not in top {WaitListLimit}, max {MetricFormatter.FormatDuration(ms, provider)}"
            : AbsentValue;

    /// <summary>The most wait types a plan lists for one statement, the longest ones.</summary>
    private const int WaitListLimit = 10;

    /// <summary>The shortest wait of a full list. A type that was cut from it took no longer.</summary>
    private static long? ShortestOfFullList(IReadOnlyList<WaitStatResult> ordered) =>
        ordered.Count >= WaitListLimit ? ordered[^1].WaitTimeMs : null;

    private static string? WaitsCutNote(long? limit, IFormatProvider provider) =>
        limit is { } ms
            ? $"(only the top {WaitListLimit} waits are recorded, any other took at most {MetricFormatter.FormatDuration(ms, provider)})"
            : null;

    // --- Verdict -------------------------------------------------------------------------------

    /// <summary>Two statements that were matched, and whether only their position matched them
    /// (<see cref="ComparisonStatement.PairingNote"/>).</summary>
    private readonly record struct VerdictPair(StatementResult A, StatementResult B, bool ByPosition);

    /// <summary>
    /// The headline, when the numbers honestly support one.
    ///
    /// <para>It compares elapsed time, and any wait for a memory grant with it, when no matched pair
    /// was timed on one side only. A pair that
    /// neither plan timed (a SELECT that only assigns a variable carries no query times) is left out
    /// of the sum, and the sentence then says it covers the timed statements.</para>
    ///
    /// <para>A pair timed on one side only has no elapsed time to compare, so the sum is of
    /// estimated cost and says so: an actual plan against an estimated one. Where other pairs were
    /// timed on both sides, and their elapsed time does not go the way the cost does, there is no
    /// headline: it would contradict the statements below it.</para>
    ///
    /// <para>No matched pair gives no verdict, and neither does estimated cost summing to zero in
    /// Plan A. Elapsed time summing to zero in Plan A gives one without a percentage.</para>
    /// </summary>
    private static ComparisonVerdict? BuildVerdict(
        IReadOnlyList<VerdictPair> matchedPairs, int totalStatements, IFormatProvider provider)
    {
        if (matchedPairs.Count == 0) return null;

        var timed = matchedPairs.Where(pair => pair.A.QueryTime != null && pair.B.QueryTime != null).ToList();
        var (elapsedA, elapsedB, grantWait) = TimesOf(timed);
        var timedOnOneSide = matchedPairs.Any(pair => (pair.A.QueryTime == null) != (pair.B.QueryTime == null));

        IReadOnlyList<VerdictPair> summed;
        string basis, betterWord, worseWord;
        double valueA, valueB;

        if (timed.Count > 0 && !timedOnOneSide)
        {
            summed = timed;
            (basis, betterWord, worseWord) =
                (grantWait == GrantWaitUse.Added ? ElapsedAndGrantWait : "elapsed time", "faster", "slower");
            (valueA, valueB) = (elapsedA, elapsedB);
        }
        else
        {
            summed = matchedPairs;
            (basis, betterWord, worseWord) = ("estimated cost", "cheaper", "costlier");
            valueA = matchedPairs.Sum(pair => pair.A.EstimatedCost);
            valueB = matchedPairs.Sum(pair => pair.B.EstimatedCost);

            if (valueA <= 0) return null;

            if (timed.Count > 0
                && DirectionOf(valueA, valueB, ComparisonPolarity.LowerIsBetter)
                    != DirectionOf(elapsedA, elapsedB, ComparisonPolarity.LowerIsBetter))
                return null;
        }

        /* "overall" is only true when nothing was left out of the sum. When the plans do not hold
           the same statements, or some were not timed, the sentence names what it covered. */
        var everyStatementSummed = summed.Count == totalStatements;
        var positionPairs = summed.Count(pair => pair.ByPosition);
        var count = summed.Count.ToString(provider);
        var statementWord = summed.Count == 1 ? "statement" : "statements";
        var untimedLeftOut = summed.Count < matchedPairs.Count;
        var qualifier = basis == "estimated cost" ? " (estimated cost)"
            : grantWait == GrantWaitUse.Added ? " (memory grant wait included)"
            : grantWait == GrantWaitUse.LeftOut ? " (memory grant wait not included)"
            : "";

        string scope;
        if (positionPairs == summed.Count)
        {
            var timedWord = untimedLeftOut ? "timed " : "";
            scope = $"across the {count} {timedWord}{statementWord} paired by position{qualifier}";
        }
        else
        {
            var coveredWord = untimedLeftOut ? "timed" : "paired";
            scope = (everyStatementSummed ? "overall" : $"across the {count} {coveredWord} {statementWord}") + qualifier;

            // "overall" names no statements for "of them" to point back to.
            if (positionPairs > 0)
            {
                var ofWhich = everyStatementSummed ? $"the {count} statements" : "them";
                scope += $", {positionPairs.ToString(provider)} of {ofWhich} paired by position";
            }
        }

        if (IsUnchanged(valueA, valueB))
        {
            return new ComparisonVerdict
            {
                Text = $"Plan A and Plan B are effectively the same {scope}",
                Direction = ComparisonDirection.Neutral,
                Basis = basis
            };
        }

        var improved = valueB < valueA;
        /* A side at 0ms ran in under 1ms. It is still the faster of the two, but a Plan A of 0 has
           nothing to be a percentage of, and "100% faster" would say that Plan B took no time. */
        var size = valueA > 0 && valueB > 0
            ? FormatChange(Math.Abs((valueB - valueA) / valueA) * 100, provider) + " "
            : "";
        return new ComparisonVerdict
        {
            Text = $"Plan B is {size}{(improved ? betterWord : worseWord)} {scope}",
            Direction = improved ? ComparisonDirection.Better : ComparisonDirection.Worse,
            Basis = basis
        };
    }

    // --- Statement matching --------------------------------------------------------------------

    private record StatementMatch(StatementResult? A, StatementResult? B, StatementMatchBasis? By);

    /// <summary>What a statement pairs on. <paramref name="Module"/> is the path of procedures it ran
    /// in, <paramref name="ModuleInSchema"/> the last two names of the innermost one, and
    /// <paramref name="ModuleName"/> the last. All three are the object id when that is what the
    /// plans have.</summary>
    private readonly record struct PairingKeys(
        string Hash, string Text, string Type, string Module, string ModuleInSchema, string ModuleName);

    /// <param name="paths">Whether both plans name procedures. In a plan that names none, a statement
    /// without a path can be of any procedure. In the other one it is of the batch.</param>
    /// <param name="ids">Whether an equal object id is one procedure (<see cref="IdsMatch"/>).</param>
    private static PairingKeys KeysOf(StatementResult statement, bool paths, bool ids)
    {
        string module = "", inSchema = "", name = "";
        if (paths && !string.IsNullOrEmpty(statement.ModulePath))
        {
            module = statement.ModulePath;
            inSchema = ModuleNameOf(module, parts: 2);
            name = ModuleNameOf(module, parts: 1);
        }
        else if (ids && statement.ParentObjectId is { } id)
        {
            module = inSchema = name = "#" + id.ToString(CultureInfo.InvariantCulture);
        }

        return new(statement.QueryHash ?? "",
            NormalizeStatementText(statement.StatementText),
            statement.StatementType.ToUpperInvariant(),
            module, inSchema, name);
    }

    /// <summary>
    /// "P" for "dbo.Outer > tempdb.dbo.[p]", and "DBO.P" with two parts. A plan has a procedure's name
    /// as the caller typed it, so one procedure can be p in one plan and dbo.p in the other.
    /// </summary>
    private static string ModuleNameOf(string path, int parts)
    {
        var innermost = path[(path.LastIndexOf('>') + 1)..];
        return string.Join('.', innermost.Split('.')
            .TakeLast(parts)
            .Select(part => part.Trim().Trim('[', ']', '"').ToUpperInvariant()));
    }

    /// <summary>
    /// Whether the object ids of the two plans can be compared. Every database hands out ids in the
    /// same steps from the same start, so an equal id in two databases is often another procedure.
    /// The ids count only when both plans have the same set, and nothing says that the plans come
    /// from two databases. Two databases with equal sets that nothing tells apart still pass.
    /// </summary>
    private static bool IdsMatch(AnalysisResult planA, AnalysisResult planB)
    {
        static HashSet<int> IdsOf(AnalysisResult plan) =>
            plan.Statements.Select(statement => statement.ParentObjectId ?? 0).Where(id => id != 0).ToHashSet();

        return IdsOf(planA).SetEquals(IdsOf(planB)) && !FromTwoDatabases(planA, planB);
    }

    private static bool FromTwoDatabases(AnalysisResult planA, AnalysisResult planB)
    {
        static bool Differ(string? a, string? b, StringComparison comparison) =>
            !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && !string.Equals(a, b, comparison);

        // A case-sensitive server can hold both Sales and sales.
        if (Differ(planA.ServerContext?.ServerName, planB.ServerContext?.ServerName, StringComparison.OrdinalIgnoreCase)
            || Differ(planA.ServerContext?.Database?.Name, planB.ServerContext?.Database?.Name, StringComparison.Ordinal))
            return true;

        /* One plan can leave out a database that the other reads, so only a name on each side that the
           other does not have tells them apart. */
        var namesA = DatabasesOf(planA);
        var namesB = DatabasesOf(planB);
        return !namesA.IsSubsetOf(namesB) && !namesB.IsSubsetOf(namesA);
    }

    /// <summary>The databases of the objects the plan reads, without tempdb and the resource
    /// database, which say nothing about where it ran.</summary>
    private static HashSet<string> DatabasesOf(AnalysisResult plan) =>
        plan.Statements
            .SelectMany(statement => Operators(statement.OperatorTree))
            .Select(node => node.DatabaseName ?? "")
            .Where(name => name.Length > 0
                && !name.Equals("tempdb", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("mssqlsystemresource", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static List<StatementMatch> MatchStatements(
        AnalysisResult planA, AnalysisResult planB)
    {
        bool InBoth(Func<StatementResult, bool> has) => planA.Statements.Any(has) && planB.Statements.Any(has);
        var paths = InBoth(statement => !string.IsNullOrEmpty(statement.ModulePath));
        var ids = InBoth(statement => statement.ParentObjectId != null) && IdsMatch(planA, planB);

        var keysA = planA.Statements.Select(statement => KeysOf(statement, paths, ids)).ToArray();
        var keysB = planB.Statements.Select(statement => KeysOf(statement, paths, ids)).ToArray();
        var partners = new (int Index, StatementMatchBasis By)?[keysA.Length];
        var usedB = new bool[keysB.Length];

        /* Pairs in order what is left on both sides with an equal key. A null key pairs with nothing.
           Queues keep each call linear in the number of statements. */
        void Pair(StatementMatchBasis by, Func<PairingKeys, (string, string, string)?> keyOf)
        {
            var waiting = new Dictionary<(string, string, string), Queue<int>>();
            for (int j = 0; j < keysB.Length; j++)
            {
                if (usedB[j] || keyOf(keysB[j]) is not { } key) continue;
                if (!waiting.TryGetValue(key, out var queue))
                    waiting[key] = queue = new Queue<int>();
                queue.Enqueue(j);
            }

            for (int i = 0; i < keysA.Length; i++)
            {
                if (partners[i] == null && keyOf(keysA[i]) is { } key
                    && waiting.TryGetValue(key, out var queue) && queue.TryDequeue(out var j))
                {
                    partners[i] = (j, by);
                    usedB[j] = true;
                }
            }
        }

        /* Each pass pairs within one procedure first, by its whole path, then by its name with
           the schema and then without. It takes any other statement last, so a renamed procedure
           still compares. Two procedures can
           hold the same SELECT, and calls in another order would otherwise swap them.

           Pass 1: match by QueryHash, equal text first. Statements that differ only in their
           literals share a hash, and pairing them in order alone set "id = 1" against "id = 2"
           while its own copy was listed as only in one plan. */
        Pair(StatementMatchBasis.QueryHash, k => k.Hash == "" ? null : (k.Hash, k.Module, k.Text));
        Pair(StatementMatchBasis.QueryHash, k => k.Hash == "" ? null : (k.Hash, k.Module, ""));
        Pair(StatementMatchBasis.QueryHash, k => k.Hash == "" ? null : (k.Hash, k.ModuleInSchema, k.Text));
        Pair(StatementMatchBasis.QueryHash, k => k.Hash == "" ? null : (k.Hash, k.ModuleInSchema, ""));
        Pair(StatementMatchBasis.QueryHash, k => k.Hash == "" ? null : (k.Hash, k.ModuleName, k.Text));
        Pair(StatementMatchBasis.QueryHash, k => k.Hash == "" ? null : (k.Hash, k.ModuleName, ""));
        Pair(StatementMatchBasis.QueryHash, k => k.Hash == "" ? null : (k.Hash, k.Text, ""));
        Pair(StatementMatchBasis.QueryHash, k => k.Hash == "" ? null : (k.Hash, "", ""));

        /* Pass 2: statements with no hash match (a statement that carries no QueryHash, such as a
           SET, or one whose hash changed) pair on equal statement text, in order. */
        Pair(StatementMatchBasis.StatementText, k => k.Text == "" ? null : (k.Text, k.Module, ""));
        Pair(StatementMatchBasis.StatementText, k => k.Text == "" ? null : (k.Text, k.ModuleInSchema, ""));
        Pair(StatementMatchBasis.StatementText, k => k.Text == "" ? null : (k.Text, k.ModuleName, ""));
        Pair(StatementMatchBasis.StatementText, k => k.Text == "" ? null : (k.Text, "", ""));

        /* Pass 3: what is left of each list pairs in order. Only statements of one StatementType
           pair: a SELECT against an UPDATE compares nothing. */
        Pair(StatementMatchBasis.Position, k => (k.Type, k.Module, ""));
        Pair(StatementMatchBasis.Position, k => (k.Type, k.ModuleInSchema, ""));
        Pair(StatementMatchBasis.Position, k => (k.Type, k.ModuleName, ""));
        Pair(StatementMatchBasis.Position, k => (k.Type, "", ""));

        var matches = new List<StatementMatch>();
        void AddPairs(StatementMatchBasis by)
        {
            for (int i = 0; i < partners.Length; i++)
            {
                if (partners[i] is { } partner && partner.By == by)
                    matches.Add(new StatementMatch(planA.Statements[i], planB.Statements[partner.Index], by));
            }
        }

        AddPairs(StatementMatchBasis.QueryHash);
        AddPairs(StatementMatchBasis.StatementText);
        for (int i = 0; i < partners.Length; i++)
        {
            if (partners[i] is not { } partner)
                matches.Add(new StatementMatch(planA.Statements[i], null, null));
            else if (partner.By == StatementMatchBasis.Position)
                matches.Add(new StatementMatch(planA.Statements[i], planB.Statements[partner.Index], partner.By));
        }

        for (int j = 0; j < usedB.Length; j++)
        {
            if (!usedB[j])
                matches.Add(new StatementMatch(null, planB.Statements[j], null));
        }

        return matches;
    }

    /// <summary>Statement text with runs of white space collapsed, so two copies of one statement
    /// that differ only in line breaks or indentation still pair.</summary>
    private static string NormalizeStatementText(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? ""
            : System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"\s+", " ");

    // --- Helpers -------------------------------------------------------------------------------

    /// <summary>
    /// A change smaller than this percentage of Plan A is no change. It is where the difference
    /// disappears into the one decimal place a percentage is printed to.
    /// </summary>
    public const double UnchangedBelowPercent = 0.05;

    /// <summary>The largest percentage written out. See <see cref="FormatChange"/>.</summary>
    private const double PercentLimit = 9999;

    private const string PositionNote = "The statements differ and were paired by their position.";

    /// <summary>The most characters of a statement's text that are shown.</summary>
    private const int TextLimit = 500;

    /// <summary>How much of what two texts share is shown before they part, when that is past the
    /// cut.</summary>
    private const int TextLead = 60;

    private const string Ellipsis = "...";

    /// <summary>
    /// The size of a change as the rows, the waits and the headline write it: "239%", or
    /// "more than 9,999%" above the limit, so a number that was cut does not read as exact.
    /// </summary>
    private static string FormatChange(double pct, IFormatProvider provider) =>
        pct > PercentLimit
            ? $"more than {FormatPercent(PercentLimit, provider)}%"
            : $"{FormatPercent(pct, provider)}%";

    /// <summary>What a side shows when it has no value at all. Text-report rows say "N/A"; this is
    /// for the paired wait rows, which the report does not print.</summary>
    private const string AbsentValue = "—";

    /// <summary>What a metric or a wait shows for a side whose plan does not have the figure.</summary>
    private const string NotRecordedValue = "not recorded";

    /// <summary>What a metric shows for a side without a value: a plan that ran did not record it.</summary>
    private static string Missing(bool ran) => ran ? NotRecordedValue : "N/A";

    // The per-metric display shapes. Costs and durations go through the shared
    // MetricFormatter so a number reads the same here as it does in the properties
    // panel; counts and megabytes are local because nothing else displays them.
    private static string FormatCost(double cost, IFormatProvider provider) =>
        MetricFormatter.FormatCost(cost, provider);
    private static string FormatDuration(double ms, IFormatProvider provider) =>
        MetricFormatter.FormatDuration((long)ms, provider);
    private static string FormatCount(double count, IFormatProvider provider) =>
        count.ToString("N0", provider);
    private static string FormatMegabytes(double mb, IFormatProvider provider) =>
        mb.ToString("N1", provider) + " MB";

    /// <summary>
    /// Percentages keep one decimal until they reach three digits, where the decimal is noise —
    /// "1,386% slower" rather than "1,386.4% slower".
    ///
    /// <para>A value below 100 never prints as 100. One decimal rounds anything from 99.95 up to
    /// "100.0", and "100% faster" reads as "took no time at all" — which a plan that went from
    /// 2,400ms to 1ms did not do. That last tenth is the difference between a near-total win and a
    /// claim the numbers do not support, so it rounds down to 99.9 instead of up to a falsehood.</para>
    /// </summary>
    private static string FormatPercent(double pct, IFormatProvider provider)
    {
        if (pct >= 100) return pct.ToString("N0", provider);

        var rounded = Math.Round(pct, 1, MidpointRounding.AwayFromZero);
        return rounded >= 100 ? 99.9.ToString("N1", provider) : rounded.ToString("N1", provider);
    }

    /// <summary>
    /// Whether any operator under <paramref name="root"/> has runtime figures. The mapper fills
    /// <see cref="OperatorResult.ActualRows"/> only for an operator that had RunTimeInformation, so
    /// a non-null value is presence, whatever the number says.
    /// </summary>
    private static bool HasOperatorRuntimeData(OperatorResult? root) =>
        Operators(root).Any(node => node.ActualRows != null);

    /// <summary>
    /// The warnings of one statement: its own and its operators', without suppressed findings
    /// (#651). The analysis summary also counts the "Wait: X" findings. They are left out here,
    /// because each wait has a row of its own, so the two counts differ for a plan with waits.
    /// </summary>
    private static int CountFindings(StatementResult statement, bool info) =>
        statement.Warnings
            .Concat(Operators(statement.OperatorTree).SelectMany(node => node.Warnings))
            .Count(w => !w.IsSuppressed && (w.Severity == "Info") == info
                && !w.Type.StartsWith("Wait: ", StringComparison.Ordinal));

    /// <summary>
    /// Whether a server of this build writes wait stats into an actual plan. SQL Server 2016 SP1
    /// (13.0.4001) was the first. 2012 SP4 and 2014 SP3 write query times and no waits. Azure SQL
    /// Database and Managed Instance report 12.0.2000 and do write them. SQL Server 2014 RTM has
    /// that number too, but it writes no query times, so its plans are never asked about here. A
    /// plan that names no build, or only part of one, is taken to come from a server that does.
    /// </summary>
    private static bool RecordsWaitStats(string? build)
    {
        if (!Version.TryParse(build, out var version) || version.Build < 0)
            return true;

        return version.Major switch
        {
            < 12 => false,
            12 => version.Build == 2000,
            13 => version.Build >= 4001,
            _ => true
        };
    }

    /// <summary>
    /// Whether a build that writes wait stats lists this type. The plan left CXPACKET out until
    /// SQL Server 2016 SP2 (13.0.5026) and 2017 CU3 (14.0.3015), KB4046914. CXCONSUMER was split
    /// from it in the same builds.
    /// </summary>
    private static bool RecordsWaitType(string? build, string waitType)
    {
        if (waitType is not ("CXPACKET" or "CXCONSUMER")
            || !Version.TryParse(build, out var version) || version.Build < 0)
            return true;

        return version.Major switch
        {
            13 => version.Build >= 5026,
            14 => version.Build >= 3015,
            _ => true
        };
    }

    private static IEnumerable<OperatorResult> Operators(OperatorResult? root)
    {
        if (root == null) yield break;

        // An explicit stack: plan trees can be deep (#430).
        var pending = new Stack<OperatorResult>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            yield return node;
            foreach (var child in node.Children)
                pending.Push(child);
        }
    }

    /// <summary>The read counters that some operator should have and the plan does not record.</summary>
    private static ReadCounters ReadsNotRecorded(OperatorResult? root) =>
        Operators(root).Aggregate(ReadCounters.None, (missing, node) => missing | node.ReadsNotRecorded);

    private static double? ReadsOf(long reads, bool ran, ReadCounters notRecorded, ReadCounters counter) =>
        ran && !notRecorded.HasFlag(counter) ? reads : null;

    private static (long logicalReads, long physicalReads, long readAheadReads,
        long lobLogicalReads, long lobPhysicalReads, long lobReadAheadReads) SumTreeIO(OperatorResult? root)
    {
        long logical = 0, physical = 0, readAhead = 0, lobLogical = 0, lobPhysical = 0, lobReadAhead = 0;
        foreach (var node in Operators(root))
        {
            logical += node.ActualLogicalReads ?? 0;
            physical += node.ActualPhysicalReads ?? 0;
            readAhead += node.ActualReadAheads ?? 0;
            lobLogical += node.ActualLobLogicalReads ?? 0;
            lobPhysical += node.ActualLobPhysicalReads ?? 0;
            lobReadAhead += node.ActualLobReadAheads ?? 0;
        }

        return (logical, physical, readAhead, lobLogical, lobPhysical, lobReadAhead);
    }

    /// <summary>
    /// The two texts of a pair that differ, as printed. Each is cut from its start, unless a cut
    /// stops short of the place where they part: the two would then read the same, so both are
    /// shown from a little before that place, white space collapsed.
    /// </summary>
    private static (string A, string B) ShownTexts(string textA, string textB)
    {
        var a = NormalizeStatementText(textA);
        var b = NormalizeStatementText(textB);
        var difference = a.AsSpan().CommonPrefixLength(b);

        if (CutReaches(textA, difference) && CutReaches(textB, difference))
            return (TruncateText(textA, TextLimit), TruncateText(textB, TextLimit));

        var start = Math.Max(0, difference - TextLead);
        if (start > 0 && char.IsLowSurrogate(a[start]))
            start--;

        return (Excerpt(a, start), Excerpt(b, start));
    }

    /// <summary>Whether the text cut from its start still shows its character at
    /// <paramref name="index"/>, counted with white space collapsed.</summary>
    private static bool CutReaches(string text, int index)
    {
        var singleLine = SingleLine(text);
        return singleLine.Length <= TextLimit
            || index < NormalizeStatementText(singleLine[..WholePairs(singleLine, TextLimit)]).Length;
    }

    /// <summary>At most <see cref="TextLimit"/> characters from <paramref name="start"/>, the dots
    /// that mark what was left out included.</summary>
    private static string Excerpt(string text, int start)
    {
        var front = start > 0 ? Ellipsis : "";
        if (front.Length + text.Length - start <= TextLimit)
            return front + text[start..];

        var end = WholePairs(text, start + TextLimit - front.Length - Ellipsis.Length);
        return front + text[start..end] + Ellipsis;
    }

    /// <summary>Where to cut at <paramref name="end"/> without splitting a surrogate pair.</summary>
    private static int WholePairs(string text, int end) =>
        char.IsHighSurrogate(text[end - 1]) ? end - 1 : end;

    private static string SingleLine(string text) =>
        text.Replace('\n', ' ').Replace('\r', ' ').Trim();

    private static string TruncateText(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var singleLine = SingleLine(text);
        return singleLine.Length <= maxLength
            ? singleLine
            : singleLine[..WholePairs(singleLine, maxLength)] + Ellipsis;
    }
}
