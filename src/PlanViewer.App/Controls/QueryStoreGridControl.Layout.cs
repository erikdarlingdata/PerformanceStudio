using System;
using Avalonia;
using Avalonia.Controls;

namespace PlanViewer.App.Controls;

public partial class QueryStoreGridControl : UserControl
{
    /// <summary>The height the results keep in a short window: the headers and a few rows.</summary>
    private const double MinResultsHeight = 120;

    /// <summary>
    /// The time range bar, the toolbar, the server filters and the chips take their own height, and in
    /// a small window that was all of it: Fetch and the results were under the bottom edge. They now
    /// stop short of <see cref="MinResultsHeight"/> and scroll (#947).
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        TopScroller.MaxHeight = Math.Max(0, availableSize.Height - MinResultsHeight);
        return base.MeasureOverride(availableSize);
    }
}
