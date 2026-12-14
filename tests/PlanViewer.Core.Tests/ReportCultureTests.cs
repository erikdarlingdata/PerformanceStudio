using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using PlanViewer.Core.Output;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The text report and the comparison report are what the CLI prints and what the MCP tools return
/// to a model, so the same plan has to give the same text on every machine. The warning sentences
/// inside them have always been invariant; the figures around them used to follow the machine's
/// culture, which put "1,50 GB" above a warning that said "1,536 MB".
///
/// <para>The desktop shows these reports on screen, and there the figures deliberately follow the
/// person's culture. That is the provider argument: invariant by default, the current culture when
/// a screen asks for it.</para>
/// </summary>
public class ReportCultureTests
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    [Fact]
    public void TheTextReportIsTheSameOnAGermanMachineAsOnAnInvariantOne()
    {
        var failures = new List<string>();

        foreach (var file in Fixtures())
        {
            var result = Analyze(file);
            var invariant = InCulture(CultureInfo.InvariantCulture, () => TextFormatter.Format(result));
            var german = InCulture(German, () => TextFormatter.Format(result));

            if (invariant != german)
                failures.Add(file);
        }

        Assert.True(failures.Count == 0, "Text report changes with the machine culture for: " + string.Join(", ", failures));
    }

    [Fact]
    public void TheTextReportWrittenToAWriterIsTheSameOnAGermanMachine()
    {
        var result = Analyze("memory_grant_wait_plan.sqlplan");

        string Write()
        {
            using var writer = new StringWriter();
            TextFormatter.WriteText(result, writer);
            return writer.ToString();
        }

        Assert.Equal(InCulture(CultureInfo.InvariantCulture, Write), InCulture(German, Write));
    }

    [Fact]
    public void TheComparisonReportIsTheSameOnAGermanMachineAsOnAnInvariantOne()
    {
        var files = Fixtures();
        var analyses = files.ToDictionary(file => file, Analyze, StringComparer.Ordinal);
        var failures = new List<string>();

        for (int i = 0; i < files.Count; i++)
        {
            var a = files[i];
            var b = files[(i + 1) % files.Count];

            var invariant = InCulture(CultureInfo.InvariantCulture,
                () => ComparisonFormatter.Compare(analyses[a], analyses[b], a, b));
            var german = InCulture(German,
                () => ComparisonFormatter.Compare(analyses[a], analyses[b], a, b));

            if (invariant != german)
                failures.Add($"{a} vs {b}");
        }

        Assert.True(failures.Count == 0, "Comparison report changes with the machine culture for: " + string.Join("; ", failures));
    }

    [Fact]
    public void AScreenThatPassesItsCultureStillGetsItsOwnFigures()
    {
        // The on-screen path: the desktop hands in the current culture and keeps reading figures the
        // way the rest of the screen does. If this equalled the invariant text the tests above
        // would prove nothing, so it also pins that a German figure really differs.
        var result = Analyze("memory_grant_wait_plan.sqlplan");

        var invariant = TextFormatter.Format(result);
        var german = TextFormatter.Format(result, German);

        Assert.NotEqual(invariant, german);
        Assert.Contains("Memory grant:", invariant);
        // A German figure groups with a dot and uses a decimal comma.
        Assert.Matches(@"Memory grant: .*\d,\d+ (MB|GB) granted|Memory grant: \d{1,3}(\.\d{3})* KB granted", german);
    }

    [Fact]
    public void TheComparisonWindowStructureCarriesTheCultureItWasBuiltWith()
    {
        var a = Analyze("memory_grant_wait_plan.sqlplan");
        var b = Analyze("row_goal_plan.sqlplan");

        var invariant = ComparisonFormatter.Build(a, b, "A", "B");
        var german = ComparisonFormatter.Build(a, b, "A", "B", German);

        Assert.Same(CultureInfo.InvariantCulture, invariant.FormatProvider);
        Assert.Same(German, german.FormatProvider);
        // Copying the report out of the window gives the text of what is on screen.
        Assert.Equal(
            InCulture(German, () => ComparisonFormatter.Compare(a, b, "A", "B", German)),
            ComparisonFormatter.Compare(german));
    }

    private static List<string> Fixtures() =>
        Directory.GetFiles("Plans", "*.sqlplan")
            .Select(path => Path.GetFileName(path)!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

    private static AnalysisResult Analyze(string planFile) =>
        ResultMapper.Map(PlanTestHelper.LoadAndAnalyze(planFile), planFile);

    private static T InCulture<T>(CultureInfo culture, Func<T> read)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = culture;
        try
        {
            return read();
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }
}
