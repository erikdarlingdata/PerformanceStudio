using System;
using Avalonia;
using Avalonia.Controls;

namespace PlanViewer.App.Controls;

public partial class QueryStoreGridControl : UserControl
{
    /// <summary>The height the results keep in a short window: the headers and a few rows.</summary>
    private const double MinResultsHeight = 120;

    /// <summary>
    /// <see cref="MeasureOverride"/> works from the height of the line for a long status, and Avalonia
    /// does not measure this control again when that line alone comes, goes or grows.
    /// </summary>
    private void KeepResultsHeightUnderLongStatus()
    {
        LongStatus.SizeChanged += (_, _) => InvalidateMeasure();
        LongStatus.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
                InvalidateMeasure();
        };
    }

    /// <summary>
    /// The time range bar, the toolbar, the server filters and the chips take their own height, which
    /// in a small window can be all of it. They stop <see cref="MinResultsHeight"/> short of the bottom
    /// edge and scroll, so that Fetch and the results stay in reach (#947).
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        // The line for a long status takes its height first, and the results keep theirs.
        LongStatus.Measure(availableSize.WithHeight(double.PositiveInfinity));
        TopScroller.MaxHeight = Math.Max(0,
            availableSize.Height - MinResultsHeight - LongStatus.DesiredSize.Height);
        return base.MeasureOverride(availableSize);
    }
}
