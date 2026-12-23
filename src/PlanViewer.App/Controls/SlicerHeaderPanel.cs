using System;
using Avalonia;
using Avalonia.Controls;

namespace PlanViewer.App.Controls;

/// <summary>
/// The header of the time range bar. Its five children, in this order, are the icon, the title, the
/// range label, the metric's name and the preset buttons. They share one line while all of them fit.
/// When they do not, the range label takes a second line of its own, so that its end and its length
/// stay readable (#906). Where the title and the metric's name do not both fit beside the buttons, the
/// name joins the range label on that line, and is left out when it does not fit there either. The
/// buttons stay at the right edge either way.
/// </summary>
public class SlicerHeaderPanel : Panel
{
    private const int Icon = 0;
    private const int Title = 1;
    private const int Range = 2;
    private const int Metric = 3;
    private const int Buttons = 4;

    /// <summary>
    /// Fails with what is wrong when the header's XAML lost a child, where the layout would only
    /// throw an index out of range. The control calls it as it loads.
    /// </summary>
    internal void RequireChildren()
    {
        if (Children.Count <= Buttons)
        {
            throw new InvalidOperationException(
                $"The time range bar's header needs {Buttons + 1} children (icon, title, range, metric, buttons) and has {Children.Count}.");
        }
    }

    /// <summary>
    /// What must be free on one line before the range label goes back to it, and on the second line
    /// before a metric's name that was left out comes back. The label's length changes during a drag,
    /// from "(9h)" to "(29.0d)" at most, and without this the header went from one line to two and
    /// back, or the name came and went, under the pointer.
    /// </summary>
    private const double RoomToReturn = 24;

    private bool _twoLines;
    private bool _metricBelow;
    private bool _metricLeftOut;
    private double _titleWidth;
    private double _metricWidth;
    private double _firstLineHeight;

    /// <summary>The height of the range label's own line. 0 while everything is on one line.</summary>
    public double SecondLineHeight { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = availableSize.Width;
        double oneLine = 0, height = 0;
        foreach (var child in Children)
        {
            child.Measure(Size.Infinity);
            oneLine += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }

        _twoLines = oneLine + (_twoLines ? RoomToReturn : 0) > width;
        _metricBelow = false;
        SecondLineHeight = 0;
        _titleWidth = Children[Title].DesiredSize.Width;
        _metricWidth = Children[Metric].DesiredSize.Width;
        _firstLineHeight = height;
        if (!_twoLines)
        {
            _metricLeftOut = false;
            return new Size(oneLine, height);
        }

        // The title has its room first. It is cut only where it does not fit with nothing beside it.
        var room = Math.Max(0, width - Children[Buttons].DesiredSize.Width - Children[Icon].DesiredSize.Width);
        _titleWidth = Math.Min(_titleWidth, room);
        Children[Title].Measure(new Size(_titleWidth, double.PositiveInfinity));
        Children[Range].Measure(new Size(width, double.PositiveInfinity));
        _metricBelow = _titleWidth + _metricWidth > room;
        _metricLeftOut = _metricBelow
            && Children[Range].DesiredSize.Width + _metricWidth + (_metricLeftOut ? RoomToReturn : 0) > width;
        if (_metricLeftOut) _metricWidth = 0;

        Children[Metric].Measure(new Size(_metricWidth, double.PositiveInfinity));
        SecondLineHeight = Children[Range].DesiredSize.Height;
        return new Size(width, height + SecondLineHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        void Place(int index, double width)
        {
            Children[index].Arrange(new Rect(x, 0, width, _firstLineHeight));
            x += width;
        }

        Place(Icon, Children[Icon].DesiredSize.Width);
        Place(Title, _titleWidth);
        if (!_twoLines) Place(Range, Children[Range].DesiredSize.Width);
        if (!_metricBelow) Place(Metric, _metricWidth);

        var buttons = Children[Buttons].DesiredSize.Width;
        Children[Buttons].Arrange(new Rect(Math.Max(x, finalSize.Width - buttons), 0, buttons, _firstLineHeight));

        if (_twoLines)
        {
            var range = Children[Range].DesiredSize;
            Children[Range].Arrange(new Rect(0, _firstLineHeight, _metricBelow ? range.Width : finalSize.Width,
                range.Height));
            if (_metricBelow)
                Children[Metric].Arrange(new Rect(range.Width, _firstLineHeight, _metricWidth, range.Height));
        }

        return finalSize;
    }
}
