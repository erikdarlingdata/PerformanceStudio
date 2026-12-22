using System;
using Avalonia;
using Avalonia.Controls;

namespace PlanViewer.App.Controls;

/// <summary>
/// Gives its child no more height than a whole number of text lines, so that a long text in a
/// scroll viewer is not cut through a line (#970).
/// </summary>
public sealed class WholeLines : Decorator
{
    /// <summary>The height of a line. The text inside sets its LineHeight to this.</summary>
    public const double LineHeight = 16;

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = double.IsInfinity(availableSize.Height)
            ? availableSize.Height
            : Math.Floor(availableSize.Height / LineHeight) * LineHeight;
        return base.MeasureOverride(availableSize.WithHeight(height));
    }
}
