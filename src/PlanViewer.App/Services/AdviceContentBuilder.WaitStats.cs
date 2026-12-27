using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Services;

internal static partial class AdviceContentBuilder
{
    /// <summary>
    /// One wait type, its time, and a bar scaled against the largest wait in the group.
    ///
    /// <para><paramref name="benefitTag"/> rides alongside the value rather than inside it. The
    /// bar's width is parsed back out of <paramref name="waitValue"/>, so a tag folded into that
    /// string costs the line its bar — which is exactly what happens to the text view's tagged
    /// wait lines, and is why the card view passes the tag separately.</para>
    /// </summary>
    private static StackPanel CreateWaitStatLine(
        string waitName,
        string waitValue,
        double maxWaitMs,
        string? benefitTag = null)
    {
        var wrapper = new StackPanel
        {
            Margin = new Avalonia.Thickness(12, 1, 0, 1)
        };

        var tb = new SelectableTextBlock
        {
            FontFamily = MonoFont,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };

        var waitBrush = GetWaitCategoryBrush(waitName);
        tb.Inlines!.Add(new Run(waitName) { Foreground = waitBrush });
        tb.Inlines.Add(new Run(": " + waitValue) { Foreground = ValueBrush });
        if (!string.IsNullOrEmpty(benefitTag))
            tb.Inlines.Add(new Run(benefitTag) { Foreground = WarningBrush, FontSize = 11 });

        // Inline description label for the wait type
        var label = PlanAnalyzer.GetWaitLabel(waitName);
        if (!string.IsNullOrEmpty(label))
            tb.Inlines.Add(new Run("  " + label) { Foreground = MutedBrush, FontSize = 11 });

        wrapper.Children.Add(tb);

        // Proportional bar scaled to max wait in group
        var ms = ParseWaitMs(waitValue);
        if (ms > 0 && maxWaitMs > 0)
        {
            var barWidth = MaxBarWidth * (ms / maxWaitMs);
            wrapper.Children.Add(new Border
            {
                Width = Math.Max(2, barWidth),
                Height = 4,
                Background = waitBrush,
                CornerRadius = new Avalonia.CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Avalonia.Thickness(0, 0, 0, 2)
            });
        }

        return wrapper;
    }

    /// <summary>
    /// Renders a missing index impact line like "dbo.Posts (impact: 95%)" with
    /// the table name in value color and the impact colored by severity.
    /// </summary>
    private static SelectableTextBlock CreateMissingIndexImpactLine(string trimmed)
    {
        var tb = new SelectableTextBlock
        {
            FontFamily = MonoFont,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(12, 2, 0, 0)
        };

        var impactStart = trimmed.IndexOf("(impact:");
        var tableName = trimmed[..impactStart].TrimEnd();
        var impactPart = trimmed[impactStart..];

        // Parse the percentage to pick a color
        var pctStr = impactPart.Replace("(impact:", "").Replace("%)", "").Trim();
        var impactBrush = MutedBrush;
        if (double.TryParse(pctStr, out var pct))
        {
            impactBrush = pct >= 70 ? CriticalBrush : (pct >= 40 ? WarningBrush : InfoBrush);
        }

        tb.Inlines!.Add(new Run(tableName + " ") { Foreground = ValueBrush });
        tb.Inlines.Add(new Run(impactPart) { Foreground = impactBrush, FontWeight = FontWeight.SemiBold });

        return tb;
    }

    /// <summary>
    /// Parses a wait stat value like "1,234ms" into a double.
    /// </summary>
    private static double ParseWaitMs(string waitValue)
    {
        var numStr = waitValue.Replace("ms", "").Replace(",", "").Trim();
        return double.TryParse(numStr, out var val) ? val : 0;
    }

    /* The Query Store category's colour, as the Wait Stats card and the Query Store charts draw it. */
    private static SolidColorBrush GetWaitCategoryBrush(string waitType) =>
        FromTheme(QueryStoreWaitCategory.BrushKey(QueryStoreWaitCategory.Of(waitType)), "#676E73");

    /// <summary>
    /// The utilisation verdict on a memory grant: under a tenth of it used is waste worth calling
    /// out, under half is worth noticing, and anything above that is fine.
    /// </summary>
    private static SolidColorBrush MemoryGrantBrush(double usedPercent) =>
        usedPercent < 10 ? CriticalBrush
        : usedPercent < 50 ? WarningBrush
        : InfoBrush;

    /// <summary>
    /// What took at least 30% of the wait time, largest first. Log writes are apart from the other
    /// I/O because the fix differs, unless only the two together reach 30%. A wait type that has no
    /// word here goes by its own name.
    /// </summary>
    private static List<(string Word, long Ms)> WaitCauses(List<WaitStatResult> waits, long totalMs)
    {
        bool IsLarge(long ms) => ms * 100 / totalMs >= 30;

        var causes = waits
            .GroupBy(w => WaitCauseWord(w.WaitType) ?? w.WaitType)
            .Select(g => (Word: g.Key, Ms: g.Sum(w => w.WaitTimeMs)))
            .ToList();
        var large = causes.Where(c => IsLarge(c.Ms)).ToList();

        var allIoMs = causes.Where(c => c.Word is DataIo or LogIo).Sum(c => c.Ms);
        if (IsLarge(allIoMs) && !large.Any(c => c.Word is DataIo or LogIo))
            large.Add((DataIo, allIoMs));

        return large.OrderByDescending(c => c.Ms).ToList();
    }

    /// <summary>
    /// The least percentage of the run that the waits must be to be named as its cause: below it,
    /// a query with no waits at all would hardly be faster.
    /// </summary>
    private const int MinWaitPercentOfRun = 10;

    /// <summary>
    /// Waits that add up to this percentage of the elapsed time are named too, whatever the DOP: one
    /// thread that waits for the whole run is a small part of the run above DOP 10.
    /// </summary>
    private const int MinWaitPercentOfElapsed = 90;

    /// <summary>The least percentage of the run that must be CPU time to call the query CPU bound.</summary>
    private const int MinCpuPercentOfRun = 80;

    /// <summary>
    /// The line that says what the run spent its time on, or null when the plan does not show it. Each
    /// thread of a parallel plan adds its own waits and CPU time, so the run is elapsed time times DOP.
    /// CPU comes from the CPU time when the waits are short, because a query on CPU hardly waits. A plan
    /// with no run time cannot say whether the waits were the cause, so there they are only the largest.
    /// </summary>
    private static string? WaitHeadline(StatementResult stmt)
    {
        var totalMs = stmt.WaitStats.Sum(w => w.WaitTimeMs);
        var elapsedMs = stmt.QueryTime?.ElapsedTimeMs ?? 0;
        var runMs = (double)elapsedMs * Math.Max(1, stmt.DegreeOfParallelism);

        if (stmt.QueryTime is { } time && runMs > 0 && totalMs * 100.0 / runMs < MinWaitPercentOfRun)
        {
            if ((time.CpuTimeMs - time.ExternalWaitMs) * 100.0 / runMs >= MinCpuPercentOfRun)
                return $"CPU bound ({time.CpuTimeMs:N0}ms CPU time)";
            if (totalMs * 100.0 / elapsedMs < MinWaitPercentOfElapsed)
                return null;
        }

        if (totalMs <= 0)
            return null;

        var causes = WaitCauses(stmt.WaitStats, totalMs);
        if (causes.Count == 0)
            return null;

        var names = string.Join(" + ", causes.Select(c => c.Word));
        return runMs > 0
            ? $"{names} bound ({totalMs:N0}ms total wait time)"
            : $"Largest wait{(causes.Count == 1 ? "" : "s")}: {names} ({causes.Sum(c => c.Ms):N0}ms of {totalMs:N0}ms)";
    }

    private const string DataIo = "I/O";
    private const string LogIo = "log I/O";

    private static string? WaitCauseWord(string waitType) => QueryStoreWaitCategory.Of(waitType) switch
    {
        "Buffer IO" or "Other Disk IO" => DataIo,
        "Tran Log IO" => LogIo,
        "CPU" => "CPU",
        "Parallelism" => "parallelism",
        "Lock" => "lock contention",
        // Microsoft's table does not list every CX wait.
        _ when waitType.StartsWith("CX", StringComparison.OrdinalIgnoreCase) => "parallelism",
        _ => null
    };

    /// <summary>
    /// The block under a statement card's SQL: parallel efficiency and the dominant wait, or null
    /// when there is neither. The rest is said elsewhere on the card: the memory grant in full
    /// below, the warning and missing index counts by the header's chips, each spill by its finding.
    /// </summary>
    private static Border? CreateTriageSummaryCard(StatementResult stmt)
    {
        var items = new List<(string text, SolidColorBrush brush)>();

        // Parallel efficiency
        var dop = stmt.DegreeOfParallelism;
        if (stmt.QueryTime != null && BenefitScorer.ParallelEfficiencyPercent(
                stmt.QueryTime.CpuTimeMs, stmt.QueryTime.ExternalWaitMs,
                stmt.QueryTime.ElapsedTimeMs, dop) is { } efficiency)
        {
            var effBrush = efficiency < 50 ? CriticalBrush : (efficiency < 75 ? WarningBrush : InfoBrush);
            var sign = efficiency < 75 ? "\u26A0 " : "";
            items.Add(($"{sign}{efficiency:F0}% parallel efficiency", effBrush));
        }

        // Wait profile classification
        if (WaitHeadline(stmt) is { } waitHeadline)
            items.Add((waitHeadline, InfoBrush));

        if (items.Count == 0)
            return null;

        var cardPanel = new StackPanel
        {
            Margin = new Avalonia.Thickness(4)
        };

        for (int idx = 0; idx < items.Count; idx++)
        {
            var (text, brush) = items[idx];
            var isHeadline = idx == 0;
            cardPanel.Children.Add(new SelectableTextBlock
            {
                Text = text,
                FontFamily = MonoFont,
                FontSize = isHeadline ? 13 : 12,
                FontWeight = isHeadline ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = brush,
                Margin = new Avalonia.Thickness(4, 2, 0, 2),
                TextWrapping = TextWrapping.Wrap
            });
        }

        return new Border
        {
            Background = CardBackgroundBrush,
            CornerRadius = new Avalonia.CornerRadius(6),
            Padding = new Avalonia.Thickness(8, 4, 8, 4),
            Margin = new Avalonia.Thickness(0, 4, 0, 6),
            Child = cardPanel
        };
    }
}
