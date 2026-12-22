using System;
using Avalonia;
using Avalonia.Controls;

namespace PlanViewer.App.Controls;

/// <summary>
/// The labels along the time axis of a chart drawn on a Canvas: measured, kept whole inside the
/// chart, and left out when they would touch the one before (#906, #911).
/// </summary>
internal static class AxisLabels
{
    private const double Gap = 4;

    /// <summary>Puts the label in the canvas, where it takes the font it is drawn in, and returns its width.</summary>
    internal static double Measure(Canvas canvas, TextBlock label)
    {
        canvas.Children.Add(label);
        label.Measure(Size.Infinity);
        return label.DesiredSize.Width;
    }

    /// <summary>
    /// Places a measured label at least <paramref name="inset"/> inside both edges of the chart, or
    /// takes it out of the canvas again when it would touch the one before it in its row.
    /// </summary>
    internal static void Place(Canvas canvas, TextBlock label, double left, double top,
        double chartWidth, double inset, ref double rowEnd)
    {
        var width = label.DesiredSize.Width;
        var last = chartWidth - inset - width;
        left = Math.Max(inset, Math.Min(left, last));
        if (last < inset || left < rowEnd + Gap)
        {
            canvas.Children.Remove(label);
            return;
        }

        Canvas.SetLeft(label, left);
        Canvas.SetTop(label, top);
        rowEnd = left + width;
    }
}
