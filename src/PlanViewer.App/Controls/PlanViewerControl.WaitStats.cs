using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class PlanViewerControl : UserControl
{
    /// <summary>
    /// One wait row's text, shared by the Wait Stats card and the Operator Properties panel: the time, then how many
    /// times the wait was recorded, with the noun agreeing with the count ("1,022 ms (1 wait)", "1,022 ms (3 waits)").
    /// Every number is written in the invariant culture, so the row reads the same on every desktop.
    /// </summary>
    internal static string WaitRowText(long waitTimeMs, long waitCount) =>
        string.Create(CultureInfo.InvariantCulture, $"{waitTimeMs:N0} ms ({waitCount:N0} {(waitCount == 1 ? "wait" : "waits")})");

    private void ShowWaitStats(PlanStatement statement)
    {
        var waits = statement.WaitStats;
        var benefits = statement.WaitBenefits;
        WaitStatsContent.Children.Clear();
        SetWaitStatsCardWidth(0);
        /* In an actual plan, a statement that has operators and no runtime figures did not run. One
           with no query plan (DECLARE, SET) has only the root that stands for it. */
        var ran = PlanStatements.HasActualStats(statement);
        var didNotRun = !ran && statement.RootNode?.Children.Count > 0 && _currentPlan != null
            && PlanStatements.HasActualStats(PlanStatements.EnumerateAll(_currentPlan));
        // An estimated plan cannot have waits, so its card is hidden. An actual plan with none says why.
        WaitStatsCard.IsVisible = waits.Count > 0 || ran || didNotRun;

        if (waits.Count == 0)
        {
            WaitStatsHeader.Text = "Wait Stats";
            // The populated branch hangs the previous statement's totals on this tooltip;
            // without clearing it, an empty statement still answers hover with stale numbers.
            ToolTip.SetTip(WaitStatsHeader, null);
            /* An actual plan with no QueryTimeStats may come from a server that records no waits,
               so it does not say that none were recorded. */
            WaitStatsEmpty.Text = didNotRun ? "This statement did not run"
                : statement.QueryTimeStats != null ? "No waits recorded"
                : "No wait stats in this plan";
            WaitStatsEmpty.IsVisible = true;
            SetInsightQuiet(WaitStatsHeader, true);
            return;
        }

        WaitStatsEmpty.IsVisible = false;
        SetInsightQuiet(WaitStatsHeader, false);

        // Build benefit lookup
        var benefitLookup = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var wb in benefits)
            benefitLookup[wb.WaitType] = wb.MaxBenefitPercent;

        var sorted = waits.OrderByDescending(w => w.WaitTimeMs).ToList();
        var maxWait = sorted[0].WaitTimeMs;
        var totalWait = sorted.Sum(w => w.WaitTimeMs);

        // The header ellipsizes in a narrow card, so the total it carries goes on a tooltip too. A count
        // agrees with its noun ("1 wait type", "3 wait types"), and every number in a sentence that carries
        // a count is written in the invariant culture, so the sentence reads the same on every desktop.
        WaitStatsHeader.Text = string.Create(CultureInfo.InvariantCulture, $"Wait Stats \u2014 {totalWait:N0}ms total");
        ToolTip.SetTip(WaitStatsHeader, string.Create(CultureInfo.InvariantCulture, $"{totalWait:N0} ms of waits across {sorted.Count} {(sorted.Count == 1 ? "wait type" : "wait types")}"));

        /* One Grid for all rows so the columns align (round-1 finding V4: rows clipped mid-word and
           the panel grew a sideways scrollbar to show the rest).

           The wait type and the duration are both star columns; the bar and the trailing
           "up to N%" are Auto. That split matters at the strip's 280px minimum, where there is
           roughly 244px of usable width and the four pieces want closer to 290. Star columns take
           whatever is left after the Auto ones and shrink to zero if they must, so the two text
           columns ellipsize (each with its full value on a tooltip) and nothing ever overflows the
           card. Make the wait type Auto instead and it overflows a narrow card with horizontal
           scrolling switched off, which is the original bug wearing a different hat.

           Star-sizing the name also left-aligns every bar into a column, which is what makes them
           comparable at a glance. */
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,*,Auto")
        };
        for (int i = 0; i < sorted.Count; i++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        var durationBrush = FindBrushResource("ForegroundBrush");
        var benefitBrush = FindBrushResource("ForegroundMutedBrush");

        for (int i = 0; i < sorted.Count; i++)
        {
            var w = sorted[i];
            var barFraction = maxWait > 0 ? (double)w.WaitTimeMs / maxWait : 0;
            /* The theme's wait palette is the one the Query Store charts use, and the category is Query Store's, so
               a wait type has one name and one colour in both. */
            var category = QueryStoreWaitCategory.Of(w.WaitType);
            var categoryBrush = FindBrushResource(QueryStoreWaitCategory.BrushKey(category));

            // Wait type name, colored by category
            var nameText = new TextBlock
            {
                Text = w.WaitType,
                FontSize = 12,
                Foreground = categoryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 10, 2),
                Background = Brushes.Transparent
            };
            ToolTip.SetTip(nameText, $"{w.WaitType}: {category} wait");
            Grid.SetRow(nameText, i);
            Grid.SetColumn(nameText, 0);
            grid.Children.Add(nameText);

            // Bar: the category color at low opacity, a compact proportional indicator
            var colorBar = new Border
            {
                Width = Math.Max(4, barFraction * 60),
                Height = 14,
                Background = categoryBrush,
                Opacity = 0.38,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 8, 2)
            };
            Grid.SetRow(colorBar, i);
            Grid.SetColumn(colorBar, 1);
            grid.Children.Add(colorBar);

            // Duration text: the flexible column, so this is what gives when the strip is narrow
            var waitNoun = w.WaitCount == 1 ? "wait" : "waits";
            var durationText = new TextBlock
            {
                Text = WaitRowText(w.WaitTimeMs, w.WaitCount),
                FontSize = 12,
                Foreground = durationBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 8, 2),
                Background = Brushes.Transparent
            };
            ToolTip.SetTip(durationText, string.Create(CultureInfo.InvariantCulture, $"{w.WaitTimeMs:N0} ms across {w.WaitCount:N0} {waitNoun}"));
            Grid.SetRow(durationText, i);
            Grid.SetColumn(durationText, 2);
            grid.Children.Add(durationText);

            // Benefit % (if available)
            if (benefitLookup.TryGetValue(w.WaitType, out var benefitPct) && MetricFormatter.ShowsBenefit(benefitPct, 0.5))
            {
                var benefitText = new TextBlock
                {
                    Text = string.Create(CultureInfo.InvariantCulture, $"up to {benefitPct:N0}%"),
                    FontSize = 11,
                    Foreground = benefitBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 2, 0, 2),
                    Background = Brushes.Transparent
                };
                ToolTip.SetTip(benefitText,
                    string.Create(CultureInfo.InvariantCulture, $"Up to {benefitPct:N0}% of this statement's runtime could be recovered by removing {w.WaitType} waits"));
                Grid.SetRow(benefitText, i);
                Grid.SetColumn(benefitText, 3);
                grid.Children.Add(benefitText);
            }
        }

        WaitStatsContent.Children.Add(grid);

        /* A plan can load before the viewer is in a window, and the cells take the window's font when it is, so the
           columns and the card are sized now and again when the grid is attached. */
        SizeWaitStatsCard(grid);
        grid.AttachedToVisualTree += (_, _) =>
        {
            if (WaitStatsContent.Children.Contains(grid))
                SizeWaitStatsCard(grid);
        };
    }

    /// <summary>The Wait Stats column's minimum before its rows ask for more.</summary>
    private const double WaitStatsCardDefaultMinWidth = 280;

    /// <summary>The most a wait type name, or the header, adds to the width the card asks for. A longer name is cut with an
    /// ellipsis and has its text in a tooltip, so one name cannot take the strip.</summary>
    private const double WaitNameMaxWidth = 280;

    /// <summary>What the Wait Stats rows on show need of their card, in px; 0 when there are none.</summary>
    private double _waitStatsCardNeeded;

    /// <summary>
    /// Sizes the Wait Stats card to its rows, as <see cref="SizeParametersCard"/> does for Parameters: the card's column
    /// is raised to what the four columns and the card's chrome need, and the strip scrolls sideways when the cards are
    /// wider than the window. The two text columns share the card in the ratio of their texts, so neither is cut while
    /// the other has room to spare.
    /// </summary>
    private void SizeWaitStatsCard(Grid grid)
    {
        // Name, bar, duration, benefit: the width of each column's widest cell, its margin included.
        var widths = new double[4];
        foreach (var cell in grid.Children)
        {
            cell.Measure(Size.Infinity);
            var column = Grid.GetColumn(cell);
            widths[column] = Math.Max(widths[column], Math.Ceiling(cell.DesiredSize.Width));
        }

        var nameWidth = Math.Min(widths[0], WaitNameMaxWidth);
        if (nameWidth <= 0 || widths[2] <= 0)
            return;

        grid.ColumnDefinitions[0].Width = new GridLength(nameWidth, GridUnitType.Star);
        grid.ColumnDefinitions[2].Width = new GridLength(widths[2], GridUnitType.Star);

        WaitStatsHeader.Measure(Size.Infinity);
        var headerWidth = Math.Min(Math.Ceiling(WaitStatsHeader.DesiredSize.Width), WaitNameMaxWidth);

        var rowWidth = nameWidth + widths[1] + widths[2] + widths[3];
        SetWaitStatsCardWidth(ParametersCardChrome + Math.Max(rowWidth, headerWidth));
    }

    /// <summary>Sets the Wait Stats column to hold at least <paramref name="needed"/> px (0 puts its minimum back).</summary>
    private void SetWaitStatsCardWidth(double needed)
    {
        _waitStatsCardNeeded = Math.Ceiling(needed);
        ArrangeInsightCards();
    }
}
