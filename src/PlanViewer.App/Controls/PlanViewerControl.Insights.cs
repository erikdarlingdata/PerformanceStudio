using System;
using System.Linq;
using Avalonia.Controls;

namespace PlanViewer.App.Controls;

public partial class PlanViewerControl : UserControl
{
    /// <summary>The widest a Plan Insights card grows, unless it takes the width the others leave.</summary>
    private const double InsightCardMaxWidth = 360;

    private const double RuntimeSummaryCardMinWidth = 180;
    private const double MissingIndexCardMinWidth = 200;

    /// <summary>The five insight cards, left to right.</summary>
    private Border[] InsightCards() =>
        [ServerContextBorder, RuntimeSummaryCard, MissingIndexCard, ParametersCard, WaitStatsCard];

    /// <summary>Lays the insight cards out for the statement on screen, and shows the panel when at least one card has
    /// something to say. The expander stays open or closed as it was.</summary>
    private void ShowInsightsPanel()
    {
        ArrangeInsightCards();
        InsightsPanel.IsVisible = InsightCards().Any(c => c.IsVisible);
        FitInsightsToHeight();
    }

    /// <summary>
    /// Gives each shown card its column, and a hidden card's column no width and no minimum. The last shown card has no
    /// divider on its right. One card takes the width the others leave: Wait Stats, or without it Missing Indexes, or
    /// without that Parameters, since those have the long text. Server Context and Runtime Summary stay at their size.
    /// </summary>
    private void ArrangeInsightCards()
    {
        var filler = WaitStatsCard.IsVisible ? WaitStatsCard
            : MissingIndexCard.IsVisible ? MissingIndexCard
            : ParametersCard.IsVisible ? ParametersCard
            : null;
        double Cap(Border card, double cap) => card == filler ? double.PositiveInfinity : cap;

        SetInsightColumn(ServerContextBorder, GridLength.Auto, 0, InsightCardMaxWidth);
        SetInsightColumn(RuntimeSummaryCard, GridLength.Auto, RuntimeSummaryCardMinWidth, InsightCardMaxWidth);
        SetInsightColumn(MissingIndexCard, GridLength.Star, MissingIndexCardMinWidth,
            Cap(MissingIndexCard, InsightCardMaxWidth));
        SetInsightColumn(ParametersCard, GridLength.Star,
            Math.Max(ParametersCardDefaultMinWidth, _parametersCardNeeded),
            Cap(ParametersCard, Math.Max(InsightCardMaxWidth, _parametersCardNeeded)));
        SetInsightColumn(WaitStatsCard, new GridLength(2, GridUnitType.Star),
            Math.Max(WaitStatsCardDefaultMinWidth, _waitStatsCardNeeded), double.PositiveInfinity);

        var last = InsightCards().LastOrDefault(c => c.IsVisible);
        foreach (var card in InsightCards())
            card.Classes.Set("trailing", card == last);
    }

    private void SetInsightColumn(Border card, GridLength width, double minWidth, double maxWidth)
    {
        var column = InsightsGrid.ColumnDefinitions[Grid.GetColumn(card)];
        var columnMaxWidth = maxWidth;
        if (!card.IsVisible)
        {
            width = new GridLength(0);
            minWidth = 0;
            // The cap too: a grid with width to spare rounds a pixel of it into each column that may still grow.
            columnMaxWidth = 0;
        }

        if (column.Width != width)
            column.Width = width;
        if (column.MinWidth != minWidth)
            column.MinWidth = minWidth;
        if (column.MaxWidth != columnMaxWidth)
            column.MaxWidth = columnMaxWidth;
        if (card.MaxWidth != maxWidth)
            card.MaxWidth = maxWidth;
    }
}
