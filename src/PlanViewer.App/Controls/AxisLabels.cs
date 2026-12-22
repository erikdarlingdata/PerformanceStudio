using System;
using Avalonia;
using Avalonia.Controls;

namespace PlanViewer.App.Controls;

/// <summary>
/// The labels along the time axis of a chart drawn on a Canvas: measured, and left out when they
/// would leave the chart at the right or touch the one before (#906, #911).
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
    /// Places a measured label at <paramref name="left"/>, at least <paramref name="inset"/> from the
    /// left edge, or takes it out of the canvas again when it would leave the chart at the right or
    /// touch the one before it in its row. It never moves a label left: that is for the caller, where
    /// the label does not belong to one line.
    /// </summary>
    internal static void Place(Canvas canvas, TextBlock label, double left, double top,
        double chartWidth, double inset, ref double rowEnd)
    {
        var width = label.DesiredSize.Width;
        left = Math.Max(inset, left);
        if (left + width > chartWidth - inset || left < rowEnd + Gap)
        {
            canvas.Children.Remove(label);
            return;
        }

        Canvas.SetLeft(label, left);
        Canvas.SetTop(label, top);
        rowEnd = left + width;
    }
}
