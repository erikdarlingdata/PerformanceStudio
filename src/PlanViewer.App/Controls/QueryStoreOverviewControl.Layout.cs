using System;
using Avalonia;
using Avalonia.Controls;

namespace PlanViewer.App.Controls;

/// <summary>
/// The Overview's four rows, placed by position: the loading bar, the states, slicer and wait
/// chart, the legend, and the metric cards.
///
/// <para>Code rather than row definitions because the second row's height depends on what the
/// fourth needs, and neither an Auto row nor a star row says that: an Auto row measures the cards'
/// scroller with no limit, so it never scrolls, and star rows give the cards a fixed share however
/// little they draw.</para>
/// </summary>
public sealed class OverviewRowsPanel : Panel
{
    /// <summary>
    /// The states, slicer and wait chart row is not lower than this: under it the slicer's plot,
    /// what is left below its header, has no room to draw and still takes drags.
    /// </summary>
    internal const double TopRowMinHeight = 170;

    /// <summary>What the cards do not need goes to the top row up to this, or up to a third of the
    /// height where that is more.</summary>
    internal const double TopRowMaxHeight = 360;

    /// <summary>
    /// The top row has a third of the height and at least <see cref="TopRowMinHeight"/>, and takes
    /// what the cards do not need, up to the larger of <see cref="TopRowMaxHeight"/> and that third.
    /// The cards have what they need of the rest, and scroll when that is less. What neither takes
    /// stays empty at the bottom.
    /// </summary>
    private static (double Top, double Cards) Split(double room, double cardsNeed)
    {
        // A host with no limit on the height has no third to give.
        var third = double.IsInfinity(room) ? 0 : room / 3;
        var least = Math.Max(third, TopRowMinHeight);
        var most = Math.Max(third, TopRowMaxHeight);
        var top = Math.Min(room, Math.Min(most, Math.Max(least, room - cardsNeed)));
        return (top, Math.Min(cardsNeed, room - top));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (bar, topRow, legend, cards) = (Children[0], Children[1], Children[2], Children[3]);
        var width = availableSize.Width;

        bar.Measure(new Size(width, double.PositiveInfinity));
        legend.Measure(new Size(width, double.PositiveInfinity));
        var fixedRows = bar.DesiredSize.Height + legend.DesiredSize.Height;
        var room = Math.Max(0, availableSize.Height - fixedRows);

        /* Offered the whole room, not the share they end up with: a child measured at exactly its
           own height cannot ask for more, and cards that grew would scroll with room to spare. */
        cards.Measure(new Size(width, room));
        var (top, below) = Split(room, cards.DesiredSize.Height);

        /* Cards with more than their share are measured again in it. A scroller arranged lower
           than it was measured does not scroll: its grid keeps the measured height. */
        if (below < cards.DesiredSize.Height)
            cards.Measure(new Size(width, below));

        topRow.Measure(new Size(width, top));

        var widest = 0.0;
        foreach (var child in Children)
            widest = Math.Max(widest, child.DesiredSize.Width);

        return new Size(widest, fixedRows + top + below);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (bar, topRow, legend, cards) = (Children[0], Children[1], Children[2], Children[3]);
        var room = Math.Max(0, finalSize.Height - bar.DesiredSize.Height - legend.DesiredSize.Height);
        var (top, below) = Split(room, cards.DesiredSize.Height);

        var y = 0.0;
        foreach (var (child, height) in new[]
                 {
                     (bar, bar.DesiredSize.Height), (topRow, top),
                     (legend, legend.DesiredSize.Height), (cards, below)
                 })
        {
            child.Arrange(new Rect(0, y, finalSize.Width, height));
            y += height;
        }

        return finalSize;
    }
}
